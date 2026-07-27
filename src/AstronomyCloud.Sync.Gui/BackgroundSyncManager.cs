using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using AstronomyCloud.SyncAgent;

namespace AstronomyCloud.Sync.Gui;

internal enum BackgroundSyncSetupState
{
    Ready,
    RequiresInstalledApplication,
    Unavailable,
    Failed,
}

internal readonly record struct BackgroundSyncSetupResult(
    BackgroundSyncSetupState State);

internal readonly record struct BackgroundSyncStopResult(
    bool WasConfigured,
    bool EngineAvailable);

internal sealed class BackgroundSyncManager
{
    private const string WindowsTaskName = "Astronomy Cloud Sync";
    private const string ServiceName = "astronomy-cloud-sync.service";
    private const string MacServiceLabel = "com.astronomy.cloud.sync";
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan EngineStopTimeout = TimeSpan.FromSeconds(12);

    public bool RequiresInstalledApplication =>
        OperatingSystem.IsMacOS() && IsEphemeralMacApplication();

    public async Task<BackgroundSyncStopResult> StopForInteractiveUseAsync(
        CancellationToken cancellationToken)
    {
        var wasConfigured = await IsConfiguredAsync(cancellationToken)
            .ConfigureAwait(false);

        if (OperatingSystem.IsWindows())
        {
            var taskScheduler = WindowsSystemTool("schtasks.exe");
            if (taskScheduler is not null)
            {
                await RunAsync(
                        taskScheduler,
                        ["/End", "/TN", WindowsTaskName],
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            await RunAsync(
                    "/bin/launchctl",
                    [
                        "bootout",
                        $"gui/{GetEffectiveUserId()}/{MacServiceLabel}",
                    ],
                    cancellationToken)
                .ConfigureAwait(false);
        }
        else if (OperatingSystem.IsLinux())
        {
            var systemctl = LinuxSystemctl();
            if (systemctl is not null)
            {
                await RunAsync(
                        systemctl,
                        ["--user", "stop", ServiceName],
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        var engineAvailable = await WaitForEngineAsync(cancellationToken)
            .ConfigureAwait(false);
        return new BackgroundSyncStopResult(wasConfigured, engineAvailable);
    }

    public async Task<BackgroundSyncSetupResult> ConfigureAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(AgentPaths.ConfigurationPath)
            || !File.Exists(AgentPaths.PairingMarkerPath))
        {
            return new BackgroundSyncSetupResult(BackgroundSyncSetupState.Failed);
        }

        if (OperatingSystem.IsWindows())
        {
            return await ConfigureWindowsAsync(cancellationToken).ConfigureAwait(false);
        }

        if (OperatingSystem.IsMacOS())
        {
            return await ConfigureMacAsync(start: false, cancellationToken)
                .ConfigureAwait(false);
        }

        if (OperatingSystem.IsLinux())
        {
            return await ConfigureLinuxAsync(cancellationToken).ConfigureAwait(false);
        }

        return new BackgroundSyncSetupResult(BackgroundSyncSetupState.Unavailable);
    }

    public async Task<bool> StartAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            var taskScheduler = WindowsSystemTool("schtasks.exe");
            if (taskScheduler is null)
            {
                return false;
            }

            var enableExitCode = await RunAsync(
                    taskScheduler,
                    ["/Change", "/TN", WindowsTaskName, "/Enable"],
                    cancellationToken)
                .ConfigureAwait(false);
            var startExitCode = await RunAsync(
                    taskScheduler,
                    ["/Run", "/TN", WindowsTaskName],
                    cancellationToken)
                .ConfigureAwait(false);
            return enableExitCode == 0 && startExitCode == 0;
        }

        if (OperatingSystem.IsMacOS())
        {
            if (RequiresInstalledApplication)
            {
                var launchAgent = MacLaunchAgentPath();
                var domain = $"gui/{GetEffectiveUserId()}";
                if (!IsTrustedInstalledFile(launchAgent))
                {
                    return false;
                }

                var enableExitCode = await RunAsync(
                        "/bin/launchctl",
                        ["enable", $"{domain}/{MacServiceLabel}"],
                        cancellationToken)
                    .ConfigureAwait(false);
                var bootstrapExitCode = await RunAsync(
                        "/bin/launchctl",
                        ["bootstrap", domain, launchAgent],
                        cancellationToken)
                    .ConfigureAwait(false);
                var startExitCode = await RunAsync(
                        "/bin/launchctl",
                        ["kickstart", "-k", $"{domain}/{MacServiceLabel}"],
                        cancellationToken)
                    .ConfigureAwait(false);
                return enableExitCode == 0
                    && bootstrapExitCode == 0
                    && startExitCode == 0;
            }

            var result = await ConfigureMacAsync(start: true, cancellationToken)
                .ConfigureAwait(false);
            return result.State == BackgroundSyncSetupState.Ready;
        }

        if (OperatingSystem.IsLinux())
        {
            var systemctl = LinuxSystemctl();
            return systemctl is not null
                && await RunAsync(
                        systemctl,
                        ["--user", "start", ServiceName],
                        cancellationToken)
                    .ConfigureAwait(false)
                    == 0;
        }

        return false;
    }

    private static async Task<BackgroundSyncSetupResult> ConfigureWindowsAsync(
        CancellationToken cancellationToken)
    {
        var helper = Path.Combine(
            AppContext.BaseDirectory,
            "install-user-background-sync.ps1");
        var executable = Path.Combine(
            AppContext.BaseDirectory,
            "astronomy-cloud-sync.exe");
        var powerShell = WindowsPowerShell();
        if (powerShell is null
            || !IsTrustedInstalledFile(helper)
            || !IsTrustedInstalledFile(executable))
        {
            return new BackgroundSyncSetupResult(
                BackgroundSyncSetupState.Unavailable);
        }

        var exitCode = await RunAsync(
                powerShell,
                [
                    "-NoLogo",
                    "-NoProfile",
                    "-NonInteractive",
                    "-ExecutionPolicy",
                    "Bypass",
                    "-File",
                    helper,
                    "-ExecutablePath",
                    executable,
                    "-DoNotStart",
                ],
                cancellationToken)
            .ConfigureAwait(false);
        return new BackgroundSyncSetupResult(
            exitCode == 0
                ? BackgroundSyncSetupState.Ready
                : BackgroundSyncSetupState.Failed);
    }

    private BackgroundSyncSetupResult RequiresInstalledMacApplication() =>
        new(BackgroundSyncSetupState.RequiresInstalledApplication);

    private async Task<BackgroundSyncSetupResult> ConfigureMacAsync(
        bool start,
        CancellationToken cancellationToken)
    {
        if (RequiresInstalledApplication)
        {
            return RequiresInstalledMacApplication();
        }

        var helper = Path.GetFullPath(
            Path.Combine(
                AppContext.BaseDirectory,
                "..",
                "Resources",
                "bin",
                "astronomy-cloud-sync-enable-background"));
        if (!IsTrustedInstalledFile(helper))
        {
            return new BackgroundSyncSetupResult(
                BackgroundSyncSetupState.Unavailable);
        }

        var arguments = start
            ? Array.Empty<string>()
            : new[] { "--no-start" };
        var exitCode = await RunAsync(helper, arguments, cancellationToken)
            .ConfigureAwait(false);
        return new BackgroundSyncSetupResult(
            exitCode switch
            {
                0 => BackgroundSyncSetupState.Ready,
                20 => BackgroundSyncSetupState.RequiresInstalledApplication,
                _ => BackgroundSyncSetupState.Failed,
            });
    }

    private static async Task<BackgroundSyncSetupResult> ConfigureLinuxAsync(
        CancellationToken cancellationToken)
    {
        var systemctl = LinuxSystemctl();
        if (systemctl is null
            || !IsTrustedInstalledFile(
                "/usr/lib/systemd/user/astronomy-cloud-sync.service")
            || !IsTrustedInstalledFile("/usr/bin/astronomy-cloud-sync"))
        {
            return new BackgroundSyncSetupResult(
                BackgroundSyncSetupState.Unavailable);
        }

        var reloadExitCode = await RunAsync(
                systemctl,
                ["--user", "daemon-reload"],
                cancellationToken)
            .ConfigureAwait(false);
        var enableExitCode = await RunAsync(
                systemctl,
                ["--user", "enable", ServiceName],
                cancellationToken)
            .ConfigureAwait(false);
        return new BackgroundSyncSetupResult(
            reloadExitCode == 0 && enableExitCode == 0
                ? BackgroundSyncSetupState.Ready
                : BackgroundSyncSetupState.Failed);
    }

    private static async Task<bool> IsConfiguredAsync(
        CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            var taskScheduler = WindowsSystemTool("schtasks.exe");
            return taskScheduler is not null
                && await RunAsync(
                        taskScheduler,
                        ["/Query", "/TN", WindowsTaskName],
                        cancellationToken)
                    .ConfigureAwait(false)
                    == 0;
        }

        if (OperatingSystem.IsMacOS())
        {
            return IsTrustedInstalledFile(MacLaunchAgentPath());
        }

        if (OperatingSystem.IsLinux())
        {
            var systemctl = LinuxSystemctl();
            return systemctl is not null
                && await RunAsync(
                        systemctl,
                        ["--user", "is-enabled", "--quiet", ServiceName],
                        cancellationToken)
                    .ConfigureAwait(false)
                    == 0;
        }

        return false;
    }

    private static async Task<bool> WaitForEngineAsync(
        CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < EngineStopTimeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CanAcquireEngineLock())
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken)
                .ConfigureAwait(false);
        }

        return CanAcquireEngineLock();
    }

    private static bool CanAcquireEngineLock()
    {
        if (!File.Exists(AgentPaths.EngineLockPath))
        {
            return true;
        }

        try
        {
            using var stream = new FileStream(
                AgentPaths.EngineLockPath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<int?> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
        {
            return null;
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        try
        {
            if (!process.Start())
            {
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
            timeout.CancelAfter(CommandTimeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return process.ExitCode;
            }
            catch (OperationCanceledException)
            {
                TryTerminate(process);
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                return null;
            }
        }
        catch (Exception exception) when (
            exception is Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    private static void TryTerminate(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (
            exception is InvalidOperationException
                or Win32Exception
                or NotSupportedException)
        {
        }
    }

    private static bool IsTrustedInstalledFile(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            FileSystemInfo? current = new FileInfo(fullPath);
            if (!current.Exists)
            {
                return false;
            }

            while (current is not null)
            {
                current.Refresh();
                if (current.LinkTarget is not null
                    || (current.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                current = current switch
                {
                    FileInfo file => file.Directory,
                    DirectoryInfo directory => directory.Parent,
                    _ => null,
                };
            }

            return true;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or ArgumentException)
        {
            return false;
        }
    }

    private static string? WindowsPowerShell()
    {
        var systemDirectory = Environment.GetFolderPath(
            Environment.SpecialFolder.System);
        var path = Path.Combine(
            systemDirectory,
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        return File.Exists(path) ? path : null;
    }

    private static string? WindowsSystemTool(string fileName)
    {
        var systemDirectory = Environment.GetFolderPath(
            Environment.SpecialFolder.System);
        var path = Path.Combine(systemDirectory, fileName);
        return File.Exists(path) ? path : null;
    }

    private static string? LinuxSystemctl()
    {
        foreach (var candidate in new[] { "/usr/bin/systemctl", "/bin/systemctl" })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string MacLaunchAgentPath()
    {
        var userProfile = Environment.GetFolderPath(
            Environment.SpecialFolder.UserProfile);
        return Path.Combine(
            userProfile,
            "Library",
            "LaunchAgents",
            "com.astronomy.cloud.sync.plist");
    }

    private static bool IsEphemeralMacApplication()
    {
        var baseDirectory = Path.GetFullPath(AppContext.BaseDirectory)
            .Replace('\\', '/');
        return baseDirectory.StartsWith("/Volumes/", StringComparison.Ordinal)
            || baseDirectory.Contains(
                "/AppTranslocation/",
                StringComparison.Ordinal);
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();
}
