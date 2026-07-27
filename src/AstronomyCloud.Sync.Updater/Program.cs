using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

return await UpdaterCommand.RunAsync(args).ConfigureAwait(false);

internal sealed record UpdaterArguments(
    int ParentProcessId,
    string InstallerPath,
    string ApplicationPath,
    string Version,
    string Sha256,
    long ByteSize,
    string LogPath)
{
    public static UpdaterArguments Parse(string[] args)
    {
        if (args.Length != 14)
        {
            throw new ArgumentException("The updater arguments are incomplete.");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index += 2)
        {
            if (!args[index].StartsWith("--", StringComparison.Ordinal)
                || !values.TryAdd(args[index][2..], args[index + 1]))
            {
                throw new ArgumentException("The updater arguments are invalid.");
            }
        }

        if (!int.TryParse(Required(values, "parent-pid"), out var parentProcessId)
            || parentProcessId <= 0)
        {
            throw new ArgumentException("The parent process id is invalid.");
        }

        var version = Required(values, "version");
        if (!System.Version.TryParse(version, out var parsedVersion)
            || parsedVersion.Build < 0
            || parsedVersion.Revision >= 0)
        {
            throw new ArgumentException(
                "The update version must contain exactly three numeric parts.");
        }

        var sha256 = Required(values, "sha256");
        if (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("The update SHA-256 is invalid.");
        }

        if (!long.TryParse(Required(values, "byte-size"), out var byteSize)
            || byteSize <= 0)
        {
            throw new ArgumentException("The update byte size is invalid.");
        }

        return new UpdaterArguments(
            parentProcessId,
            Path.GetFullPath(Required(values, "installer")),
            Path.GetFullPath(Required(values, "application")),
            version,
            sha256,
            byteSize,
            Path.GetFullPath(Required(values, "log")));
    }

    private static string Required(
        IReadOnlyDictionary<string, string> values,
        string name) =>
        values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException($"The updater argument --{name} is required.");
}

internal static class UpdaterCommand
{
    private static readonly TimeSpan ParentExitTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan InstallerTimeout = TimeSpan.FromMinutes(30);
    private const string MacBundleIdentifier = "com.astronomy.cloud.sync";
    private const string MacTeamIdentifier = "5E2CNR9H47";
    private static string? logPath;

    public static async Task<int> RunAsync(string[] args)
    {
        UpdaterArguments arguments;
        try
        {
            arguments = UpdaterArguments.Parse(args);
            logPath = arguments.LogPath;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 2;
        }

        var parentExited = false;
        try
        {
            Log($"Updater {arguments.Version} started.");
            await WaitForParentExitAsync(arguments.ParentProcessId).ConfigureAwait(false);
            parentExited = true;
            await InstallAsync(arguments).ConfigureAwait(false);
            Log($"Update {arguments.Version} installed.");
            return 0;
        }
        catch (Exception exception)
        {
            Log(exception.ToString());
            return 1;
        }
        finally
        {
            if (parentExited)
            {
                try
                {
                    Relaunch(arguments.ApplicationPath);
                    Log("Astronomy Cloud Sync relaunched.");
                }
                catch (Exception exception)
                {
                    Log($"Relaunch failed: {exception}");
                }
            }

            try
            {
                File.Delete(arguments.InstallerPath);
            }
            catch (Exception exception)
            {
                Log($"Installer cleanup failed: {exception.Message}");
            }
        }
    }

    private static async Task WaitForParentExitAsync(int processId)
    {
        Process? parent;
        try
        {
            parent = Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            return;
        }

        using (parent)
        using (var timeout = new CancellationTokenSource(ParentExitTimeout))
        {
            try
            {
                await parent.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException(
                    "Astronomy Cloud Sync did not close before the update timeout.");
            }
        }
    }

    private static async Task InstallAsync(UpdaterArguments arguments)
    {
        if (!File.Exists(arguments.InstallerPath))
        {
            throw new FileNotFoundException(
                "The verified update installer is unavailable.",
                arguments.InstallerPath);
        }

        await VerifyInstallerAsync(arguments).ConfigureAwait(false);
        if (OperatingSystem.IsWindows())
        {
            RequireExtension(arguments.InstallerPath, ".msi");
            await InstallWindowsAsync(arguments.InstallerPath).ConfigureAwait(false);
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            RequireExtension(arguments.InstallerPath, ".dmg");
            await InstallMacAsync(
                arguments.InstallerPath,
                arguments.ApplicationPath).ConfigureAwait(false);
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            RequireExtension(arguments.InstallerPath, ".deb");
            await InstallLinuxAsync(arguments.InstallerPath).ConfigureAwait(false);
            return;
        }

        throw new PlatformNotSupportedException();
    }

    private static async Task VerifyInstallerAsync(UpdaterArguments arguments)
    {
        await using var stream = new FileStream(
            arguments.InstallerPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length != arguments.ByteSize)
        {
            throw new CryptographicException(
                "The update installer size changed after download.");
        }

        var checksum = Convert.ToHexString(
                await SHA256.HashDataAsync(stream).ConfigureAwait(false))
            .ToLowerInvariant();
        if (!checksum.Equals(arguments.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new CryptographicException(
                "The update installer changed after download.");
        }
    }

    private static async Task InstallWindowsAsync(string installerPath)
    {
        var exitCode = await RunProcessAsync(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "msiexec.exe"),
            ["/i", installerPath, "/passive", "/norestart"],
            InstallerTimeout).ConfigureAwait(false);
        if (exitCode is not 0 and not 3010)
        {
            throw new InvalidOperationException(
                $"The Windows installer failed with exit code {exitCode}.");
        }
    }

    private static async Task InstallLinuxAsync(string installerPath)
    {
        string executable;
        IReadOnlyList<string> arguments;
        if (GetEffectiveUserId() == 0)
        {
            executable = "/usr/bin/dpkg";
            arguments = ["--install", installerPath];
        }
        else
        {
            executable = "/usr/bin/pkexec";
            arguments = ["/usr/bin/dpkg", "--install", installerPath];
        }

        var exitCode = await RunProcessAsync(
            executable,
            arguments,
            InstallerTimeout).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"The Linux installer failed with exit code {exitCode}.");
        }
    }

    private static async Task InstallMacAsync(
        string installerPath,
        string applicationPath)
    {
        if (!applicationPath.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            || !Directory.Exists(applicationPath))
        {
            throw new InvalidOperationException(
                "The installed macOS application bundle is unavailable.");
        }

        var mountPoint = Path.Combine(
            Path.GetTempPath(),
            $"astronomy-cloud-update-mount-{Guid.NewGuid():N}");
        Directory.CreateDirectory(mountPoint);
        var mounted = false;
        try
        {
            EnsureSuccess(
                await RunProcessAsync(
                    "/usr/bin/hdiutil",
                    [
                        "attach",
                        installerPath,
                        "-readonly",
                        "-nobrowse",
                        "-mountpoint",
                        mountPoint,
                    ],
                    TimeSpan.FromMinutes(5)).ConfigureAwait(false),
                "The macOS update image could not be mounted.");
            mounted = true;
            var applications = Directory
                .EnumerateDirectories(
                    mountPoint,
                    "*.app",
                    SearchOption.TopDirectoryOnly)
                .ToArray();
            if (applications.Length != 1)
            {
                throw new InvalidDataException(
                    "The macOS update image does not contain exactly one application.");
            }

            await VerifyMacApplicationAsync(applications[0]).ConfigureAwait(false);
            try
            {
                await ReplaceMacApplicationAsync(
                    applications[0],
                    applicationPath).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Log($"Direct macOS replacement failed: {exception.Message}");
                await ReplaceMacApplicationWithPrivilegesAsync(
                    applications[0],
                    applicationPath).ConfigureAwait(false);
            }

            await VerifyMacApplicationAsync(applicationPath).ConfigureAwait(false);
        }
        finally
        {
            if (mounted)
            {
                try
                {
                    await RunProcessAsync(
                        "/usr/bin/hdiutil",
                        ["detach", mountPoint, "-force"],
                        TimeSpan.FromMinutes(2)).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    Log($"Update image detach failed: {exception.Message}");
                }
            }

            try
            {
                Directory.Delete(mountPoint, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static async Task VerifyMacApplicationAsync(string applicationPath)
    {
        EnsureSuccess(
            await RunProcessAsync(
                "/usr/bin/codesign",
                ["--verify", "--deep", "--strict", applicationPath],
                TimeSpan.FromMinutes(2)).ConfigureAwait(false),
            "The macOS update signature is invalid.");
        var details = await RunProcessWithOutputAsync(
            "/usr/bin/codesign",
            ["--display", "--verbose=4", applicationPath],
            TimeSpan.FromMinutes(2)).ConfigureAwait(false);
        if (details.ExitCode != 0
            || !details.Output.Contains(
                $"Identifier={MacBundleIdentifier}",
                StringComparison.Ordinal)
            || !details.Output.Contains(
                $"TeamIdentifier={MacTeamIdentifier}",
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "The macOS update identity is invalid.");
        }

        EnsureSuccess(
            await RunProcessAsync(
                "/usr/sbin/spctl",
                ["--assess", "--type", "execute", applicationPath],
                TimeSpan.FromMinutes(2)).ConfigureAwait(false),
            "macOS rejected the updated application.");
    }

    private static async Task ReplaceMacApplicationAsync(
        string source,
        string target)
    {
        var stage = $"{target}.update-{Guid.NewGuid():N}";
        var backup = $"{target}.backup-{Guid.NewGuid():N}";
        try
        {
            EnsureSuccess(
                await RunProcessAsync(
                    "/usr/bin/ditto",
                    [source, stage],
                    TimeSpan.FromMinutes(10)).ConfigureAwait(false),
                "The macOS update could not be copied.");
            Directory.Move(target, backup);
            try
            {
                Directory.Move(stage, target);
            }
            catch
            {
                Directory.Move(backup, target);
                throw;
            }

            Directory.Delete(backup, recursive: true);
        }
        finally
        {
            TryDeleteDirectory(stage);
            if (Directory.Exists(backup) && !Directory.Exists(target))
            {
                Directory.Move(backup, target);
            }
        }
    }

    private static async Task ReplaceMacApplicationWithPrivilegesAsync(
        string source,
        string target)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException();
        }

        var script = Path.Combine(
            Path.GetTempPath(),
            $"astronomy-cloud-update-{Guid.NewGuid():N}.sh");
        var stage = $"{target}.update-{Guid.NewGuid():N}";
        var backup = $"{target}.backup-{Guid.NewGuid():N}";
        var content = $$"""
            #!/bin/sh
            set -eu
            source_app={{ShellQuote(source)}}
            target_app={{ShellQuote(target)}}
            stage_app={{ShellQuote(stage)}}
            backup_app={{ShellQuote(backup)}}
            cleanup() {
              /bin/rm -rf -- "$stage_app"
            }
            trap cleanup EXIT
            /usr/bin/ditto "$source_app" "$stage_app"
            /bin/mv "$target_app" "$backup_app"
            if /bin/mv "$stage_app" "$target_app"; then
              /bin/rm -rf -- "$backup_app"
            else
              /bin/mv "$backup_app" "$target_app"
              exit 1
            fi
            """;
        await File.WriteAllTextAsync(script, content).ConfigureAwait(false);
        File.SetUnixFileMode(
            script,
            UnixFileMode.UserRead
            | UnixFileMode.UserWrite
            | UnixFileMode.UserExecute);
        try
        {
            var appleScriptPath = script
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal);
            EnsureSuccess(
                await RunProcessAsync(
                    "/usr/bin/osascript",
                    [
                        "-e",
                        $"do shell script \"{appleScriptPath}\" with administrator privileges",
                    ],
                    InstallerTimeout).ConfigureAwait(false),
                "Administrator authorization for the macOS update failed.");
        }
        finally
        {
            File.Delete(script);
        }
    }

    private static void Relaunch(string applicationPath)
    {
        if (OperatingSystem.IsMacOS())
        {
            Process.Start(
                new ProcessStartInfo("/usr/bin/open")
                {
                    UseShellExecute = false,
                    ArgumentList = { applicationPath },
                });
            return;
        }

        if (!File.Exists(applicationPath))
        {
            throw new FileNotFoundException(
                "The updated application executable is unavailable.",
                applicationPath);
        }

        Process.Start(
            new ProcessStartInfo(applicationPath)
            {
                UseShellExecute = true,
            });
    }

    private static async Task<int> RunProcessAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan timeout)
    {
        var result = await RunProcessWithOutputAsync(
            executable,
            arguments,
            timeout).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(result.Output))
        {
            Log(result.Output.Trim());
        }

        return result.ExitCode;
    }

    private static async Task<(int ExitCode, string Output)> RunProcessWithOutputAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan timeout)
    {
        if (!File.Exists(executable))
        {
            throw new FileNotFoundException(
                "A required system update tool is unavailable.",
                executable);
        }

        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException(
                $"The update tool {Path.GetFileName(executable)} could not start.");
        var output = new StringBuilder();
        process.OutputDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not null)
            {
                output.AppendLine(eventArgs.Data);
            }
        };
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not null)
            {
                output.AppendLine(eventArgs.Data);
            }
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException(
                $"The update tool {Path.GetFileName(executable)} timed out.");
        }

        return (process.ExitCode, output.ToString());
    }

    private static void EnsureSuccess(int exitCode, string message)
    {
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"{message} Exit code: {exitCode}.");
        }
    }

    private static void RequireExtension(string path, string expected)
    {
        if (!Path.GetExtension(path).Equals(
                expected,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"The update installer must use the {expected} format.");
        }
    }

    private static string ShellQuote(string value) =>
        $"'{value.Replace("'", "'\"'\"'", StringComparison.Ordinal)}'";

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private static void Log(string message)
    {
        if (logPath is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(
                Path.GetDirectoryName(logPath)
                ?? throw new InvalidOperationException());
            File.AppendAllText(
                logPath,
                $"{DateTimeOffset.UtcNow:O} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    [DllImport("libc")]
    private static extern uint geteuid();

    private static uint GetEffectiveUserId() =>
        OperatingSystem.IsWindows() ? 0 : geteuid();
}
