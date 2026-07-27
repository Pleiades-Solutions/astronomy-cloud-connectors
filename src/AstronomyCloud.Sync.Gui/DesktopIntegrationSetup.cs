using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace AstronomyCloud.Sync.Gui;

internal enum DesktopIntegrationState
{
    Detected,
    Installed,
    Error,
}

internal sealed record DesktopIntegration(
    string Id,
    string Name,
    DesktopIntegrationState State,
    string Summary,
    bool CanInstall,
    string? InstallerPath = null);

internal sealed class DesktopIntegrationSetup
{
    private const string NinaIntegrationId = "nina";
    private const string NinaPluginDirectoryName = "Astronomy Cloud";
    private const string NinaPluginAssemblyName = "AstronomyCloud.NinaPlugin.dll";
    private const string NinaPluginCompatibilityDirectory = "3.0.0";
    private const string PythonAssistantName = "astronomy-cloud-setup";
    private static readonly TimeSpan AssistantTimeout = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public async Task<IReadOnlyList<DesktopIntegration>> DetectAsync(
        CancellationToken cancellationToken)
    {
        var integrations = new List<DesktopIntegration>();
        var nina = DetectNina();
        if (nina is not null)
        {
            integrations.Add(nina);
        }

        var assistantPath = FindPythonAssistant();
        if (assistantPath is null)
        {
            return integrations;
        }

        try
        {
            var result = await RunAssistantAsync(
                    assistantPath,
                    ["--dry-run", "--json"],
                    cancellationToken)
                .ConfigureAwait(false);
            integrations.AddRange(
                result.Results
                    .Where(item => item.Detected)
                    .Select(item => ToDesktopIntegration(item, assistantPath)));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            integrations.Add(
                new DesktopIntegration(
                    "python-assistant",
                    GuiText.AstronomySoftware,
                    DesktopIntegrationState.Error,
                    GuiText.AutomaticSetupCheckFailed,
                    false,
                    assistantPath));
        }

        return integrations;
    }

    public async Task<DesktopIntegration> InstallAsync(
        DesktopIntegration integration,
        CancellationToken cancellationToken)
    {
        if (integration.Id == NinaIntegrationId)
        {
            return await InstallNinaPluginAsync(cancellationToken).ConfigureAwait(false);
        }

        var assistantPath = integration.InstallerPath ?? FindPythonAssistant();
        if (assistantPath is null)
        {
            return integration with
            {
                State = DesktopIntegrationState.Error,
                Summary = GuiText.AutomaticSetupUnavailable,
                CanInstall = false,
            };
        }

        try
        {
            var result = await RunAssistantAsync(
                    assistantPath,
                    ["--yes", "--json", "--only", integration.Id],
                    cancellationToken)
                .ConfigureAwait(false);
            var installed = result.Results.FirstOrDefault(
                item => string.Equals(
                    item.Integration,
                    integration.Id,
                    StringComparison.OrdinalIgnoreCase));
            return installed is null
                ? integration with
                {
                    State = DesktopIntegrationState.Error,
                    Summary = GuiText.SetupFailed,
                    CanInstall = true,
                }
                : ToDesktopIntegration(installed, assistantPath);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return integration with
            {
                State = DesktopIntegrationState.Error,
                Summary = GuiText.SetupFailed,
                CanInstall = true,
            };
        }
    }

    private static DesktopIntegration? DetectNina()
    {
        if (!OperatingSystem.IsWindows() || !IsNinaInstalled())
        {
            return null;
        }

        var localData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        var installedAssembly = Path.Combine(
            localData,
            "NINA",
            "Plugins",
            NinaPluginCompatibilityDirectory,
            NinaPluginDirectoryName,
            NinaPluginAssemblyName);
        if (IsCurrentNinaPluginAssembly(installedAssembly))
        {
            return new DesktopIntegration(
                NinaIntegrationId,
                "N.I.N.A.",
                DesktopIntegrationState.Installed,
                GuiText.NinaReady,
                false);
        }

        var stagedAssembly = Path.Combine(
            localData,
            "NINA",
            "PluginStaging",
            NinaPluginCompatibilityDirectory,
            NinaPluginDirectoryName,
            NinaPluginAssemblyName);
        if (IsCurrentNinaPluginAssembly(stagedAssembly))
        {
            return new DesktopIntegration(
                NinaIntegrationId,
                "N.I.N.A.",
                DesktopIntegrationState.Installed,
                GuiText.NinaRestart,
                false);
        }

        var packagePath = FindNinaPackage();
        return new DesktopIntegration(
            NinaIntegrationId,
            "N.I.N.A.",
            DesktopIntegrationState.Detected,
            packagePath is null
                ? GuiText.NinaUnavailable
                : GuiText.NinaDetected,
            packagePath is not null,
            packagePath);
    }

    private static bool IsCurrentNinaPluginAssembly(string path)
    {
        if (!File.Exists(path) || PathUsesReparsePoint(path))
        {
            return false;
        }

        try
        {
            var installedVersion = AssemblyName.GetAssemblyName(path).Version;
            var expectedVersion = typeof(DesktopIntegrationSetup).Assembly
                .GetName()
                .Version;
            return installedVersion is not null
                && expectedVersion is not null
                && installedVersion == expectedVersion;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
        catch (FileLoadException)
        {
            return false;
        }
    }

    private static bool IsNinaInstalled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var localData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        string[] programDirectories =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        ];
        var knownExecutables = programDirectories
            .Where(directory => !string.IsNullOrWhiteSpace(directory))
            .SelectMany(
                directory => new[]
                {
                    Path.Combine(
                        directory,
                        "N.I.N.A. - Nighttime Imaging 'N' Astronomy",
                        "NINA.exe"),
                    Path.Combine(directory, "N.I.N.A.", "NINA.exe"),
                })
            .Append(Path.Combine(localData, "NINA", "NINA.exe"))
            .Append(Path.Combine(localData, "Programs", "NINA", "NINA.exe"));
        var pathExecutables = (
                Environment.GetEnvironmentVariable("PATH")
                ?? string.Empty)
            .Split(
                Path.PathSeparator,
                StringSplitOptions.RemoveEmptyEntries
                | StringSplitOptions.TrimEntries)
            .Select(directory => Path.Combine(directory, "NINA.exe"));
        return knownExecutables
                .Concat(pathExecutables)
                .Any(File.Exists)
            || IsNinaRunning()
            || IsNinaRegistered();
    }

    private static bool IsNinaRunning()
    {
        var processes = Process.GetProcessesByName("NINA");
        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool IsNinaRegistered()
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var appPath = baseKey.OpenSubKey(
                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\NINA.exe");
                    if (RegistryExecutableExists(appPath?.GetValue(null) as string))
                    {
                        return true;
                    }

                    using var uninstall = baseKey.OpenSubKey(
                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                    foreach (var name in uninstall?.GetSubKeyNames() ?? [])
                    {
                        using var application = uninstall?.OpenSubKey(name);
                        var displayName = application?.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(displayName)
                            || !displayName.Contains(
                                "N.I.N.A.",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (RegistryExecutableExists(
                                application?.GetValue("DisplayIcon") as string)
                            || RegistryExecutableExists(
                                application?.GetValue("InstallLocation") as string))
                        {
                            return true;
                        }
                    }
                }
                catch (Exception exception) when (
                    exception is IOException
                        or SecurityException
                        or UnauthorizedAccessException)
                {
                }
            }
        }

        return false;
    }

    private static bool RegistryExecutableExists(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var candidate = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
        var suffix = candidate.LastIndexOf(',');
        if (suffix > 0
            && int.TryParse(candidate[(suffix + 1)..], out _))
        {
            candidate = candidate[..suffix].Trim().Trim('"');
        }

        return File.Exists(candidate)
            || Directory.Exists(candidate)
            && File.Exists(Path.Combine(candidate, "NINA.exe"));
    }

    private static string? FindNinaPackage()
    {
        var candidates = new List<string>
        {
            Path.Combine(
                AppContext.BaseDirectory,
                "connectors",
                "nina",
                "AstronomyCloud.NinaPlugin.zip"),
        };
        var programFiles = Environment.GetFolderPath(
            Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            candidates.Add(
                Path.Combine(
                    programFiles,
                    "Astronomy Cloud Sync",
                    "connectors",
                    "nina",
                    "AstronomyCloud.NinaPlugin.zip"));
        }

        return candidates.FirstOrDefault(
            path => File.Exists(path)
                && File.Exists($"{path}.sha256")
                && !PathUsesReparsePoint(path)
                && !PathUsesReparsePoint($"{path}.sha256"));
    }

    private static async Task<DesktopIntegration> InstallNinaPluginAsync(
        CancellationToken cancellationToken)
    {
        var packagePath = FindNinaPackage();
        if (packagePath is null)
        {
            return new DesktopIntegration(
                NinaIntegrationId,
                "N.I.N.A.",
                DesktopIntegrationState.Error,
                GuiText.AutomaticSetupUnavailable,
                false);
        }

        try
        {
            await VerifySha256Async(
                    packagePath,
                    $"{packagePath}.sha256",
                    cancellationToken)
                .ConfigureAwait(false);
            var localData = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);
            var stagingVersionDirectory = Path.Combine(
                localData,
                "NINA",
                "PluginStaging",
                NinaPluginCompatibilityDirectory);
            ThrowIfPathUsesReparsePoint(stagingVersionDirectory);
            Directory.CreateDirectory(stagingVersionDirectory);
            ThrowIfPathUsesReparsePoint(stagingVersionDirectory);
            var temporaryDirectory = Path.Combine(
                stagingVersionDirectory,
                $".astronomy-cloud-{Guid.NewGuid():N}");
            var destinationDirectory = Path.Combine(
                stagingVersionDirectory,
                NinaPluginDirectoryName);
            ThrowIfPathUsesReparsePoint(temporaryDirectory);
            ThrowIfPathUsesReparsePoint(destinationDirectory);
            Directory.CreateDirectory(temporaryDirectory);
            ThrowIfPathUsesReparsePoint(temporaryDirectory);
            try
            {
                await ExtractArchiveAsync(
                        packagePath,
                        temporaryDirectory,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!File.Exists(
                        Path.Combine(temporaryDirectory, NinaPluginAssemblyName)))
                {
                    throw new InvalidDataException(
                        "The N.I.N.A. plugin package is incomplete.");
                }

                ThrowIfPathUsesReparsePoint(temporaryDirectory);
                ThrowIfPathUsesReparsePoint(destinationDirectory);
                if (Directory.Exists(destinationDirectory))
                {
                    Directory.Delete(destinationDirectory, true);
                }

                ThrowIfPathUsesReparsePoint(stagingVersionDirectory);
                Directory.Move(temporaryDirectory, destinationDirectory);
            }
            finally
            {
                if (Directory.Exists(temporaryDirectory)
                    && !PathUsesReparsePoint(temporaryDirectory))
                {
                    Directory.Delete(temporaryDirectory, true);
                }
            }

            return new DesktopIntegration(
                NinaIntegrationId,
                "N.I.N.A.",
                DesktopIntegrationState.Installed,
                GuiText.NinaRestart,
                false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new DesktopIntegration(
                NinaIntegrationId,
                "N.I.N.A.",
                DesktopIntegrationState.Error,
                GuiText.SetupFailed,
                true,
                packagePath);
        }
    }

    private static async Task VerifySha256Async(
        string packagePath,
        string checksumPath,
        CancellationToken cancellationToken)
    {
        var checksumText = await File.ReadAllTextAsync(
                checksumPath,
                cancellationToken)
            .ConfigureAwait(false);
        var expected = checksumText
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        if (expected is null || expected.Length != 64)
        {
            throw new InvalidDataException("The package checksum is invalid.");
        }

        await using var stream = new FileStream(
            packagePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var actual = Convert.ToHexString(
            await SHA256.HashDataAsync(stream, cancellationToken)
                .ConfigureAwait(false));
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(expected),
                Convert.FromHexString(actual)))
        {
            throw new InvalidDataException("The package checksum does not match.");
        }
    }

    private static async Task ExtractArchiveAsync(
        string packagePath,
        string destinationDirectory,
        CancellationToken cancellationToken)
    {
        var destinationRoot = Path.GetFullPath(destinationDirectory)
            .TrimEnd(Path.DirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(packagePath);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfPathUsesReparsePoint(destinationRoot);
            var destinationPath = Path.GetFullPath(
                Path.Combine(destinationRoot, entry.FullName));
            if (!destinationPath.StartsWith(
                    destinationRoot,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The package contains an invalid path.");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            Directory.CreateDirectory(
                Path.GetDirectoryName(destinationPath)
                ?? destinationRoot);
            await using var source = entry.Open();
            await using var destination = new FileStream(
                destinationPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous);
            await source.CopyToAsync(destination, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static void ThrowIfPathUsesReparsePoint(string path)
    {
        if (PathUsesReparsePoint(path))
        {
            throw new InvalidDataException(
                "The N.I.N.A. plugin directory cannot use symbolic links.");
        }
    }

    private static bool PathUsesReparsePoint(string path)
    {
        var current = new DirectoryInfo(Path.GetFullPath(path));
        while (current is not null)
        {
            try
            {
                current.Refresh();
                if (current.LinkTarget is not null
                    || current.Exists
                    && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                return true;
            }

            current = current.Parent;
        }

        return false;
    }

    private static string? FindPythonAssistant()
    {
        var executableName = OperatingSystem.IsWindows()
            ? $"{PythonAssistantName}.exe"
            : PythonAssistantName;
        string[] candidates =
        {
            Path.Combine(AppContext.BaseDirectory, executableName),
            Path.Combine(
                AppContext.BaseDirectory,
                "connectors",
                "setup",
                executableName),
            Path.GetFullPath(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "..",
                    "Resources",
                    "connectors",
                    "setup",
                    executableName)),
        };
        return candidates
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(
                path => File.Exists(path)
                    && File.Exists($"{path}.sha256")
                    && !PathUsesReparsePoint(path)
                    && !PathUsesReparsePoint($"{path}.sha256"));
    }

    private static async Task<PythonAssistantResponse> RunAssistantAsync(
        string assistantPath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var checksumPath = $"{assistantPath}.sha256";
        if (!File.Exists(assistantPath)
            || !File.Exists(checksumPath)
            || PathUsesReparsePoint(assistantPath)
            || PathUsesReparsePoint(checksumPath))
        {
            throw new SecurityException(
                "The packaged setup assistant path is unsafe.");
        }

        await VerifySha256Async(
                assistantPath,
                checksumPath,
                cancellationToken)
            .ConfigureAwait(false);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = assistantPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        if (!process.Start())
        {
            throw new InvalidOperationException("The setup assistant could not start.");
        }

        using var timeout = new CancellationTokenSource(AssistantTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);
        var standardOutput = process.StandardOutput.ReadToEndAsync(linked.Token);
        var standardError = process.StandardError.ReadToEndAsync(linked.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            await standardError.ConfigureAwait(false);
            var response = JsonSerializer.Deserialize<PythonAssistantResponse>(
                    await standardOutput.ConfigureAwait(false),
                    JsonOptions)
                ?? throw new InvalidDataException(
                    "The setup assistant returned no result.");
            if (process.ExitCode is < 0 or > 1)
            {
                throw new InvalidOperationException(
                    "The setup assistant could not complete.");
            }

            return response;
        }
        catch (OperationCanceledException)
        {
            TryTerminate(process);
            throw;
        }
    }

    private static DesktopIntegration ToDesktopIntegration(
        PythonAssistantResult result,
        string assistantPath)
    {
        var installed = IsInstalled(result);
        var failed = IsFailed(result);
        var canInstall = !installed
            && !string.Equals(
                result.Status,
                "unavailable",
                StringComparison.OrdinalIgnoreCase)
            && (string.Equals(
                    result.Action,
                    "install",
                    StringComparison.OrdinalIgnoreCase)
                || string.Equals(
                    result.Action,
                    "update",
                    StringComparison.OrdinalIgnoreCase));
        return new DesktopIntegration(
            result.Integration,
            DisplayName(result.Integration),
            failed
                ? DesktopIntegrationState.Error
                : installed
                    ? DesktopIntegrationState.Installed
                    : DesktopIntegrationState.Detected,
            failed
                ? FailureSummary(result)
                : installed
                    ? NeedsJupyterRestart(result)
                        ? GuiText.JupyterRestart
                        : UsesFirstUploadPairing(result.Integration)
                        ? GuiText.IntegrationFirstUploadPairing
                        : GuiText.IntegrationReady
                    : GuiText.IntegrationDetected,
            canInstall,
            assistantPath);
    }

    private static string FailureSummary(PythonAssistantResult result) =>
        result.IssueCode switch
        {
            "PIXINSIGHT_SCRIPTS_DIRECTORY_UNKNOWN" =>
                GuiText.PixInsightScriptsDirectoryUnknown,
            "PIXINSIGHT_SCRIPTS_DIRECTORY_NOT_WRITABLE" =>
                GuiText.PixInsightScriptsDirectoryNotWritable,
            _ when string.Equals(
                result.Status,
                "unavailable",
                StringComparison.OrdinalIgnoreCase) =>
                GuiText.IntegrationVersionUnavailable,
            _ => GuiText.SetupFailed,
        };

    private static bool IsInstalled(PythonAssistantResult result) =>
        string.Equals(
            result.Status,
            "already-installed",
            StringComparison.OrdinalIgnoreCase)
        || string.Equals(
            result.Status,
            "installed",
            StringComparison.OrdinalIgnoreCase)
        || string.Equals(
            result.Status,
            "updated",
            StringComparison.OrdinalIgnoreCase);

    private static bool IsFailed(PythonAssistantResult result) =>
        string.Equals(
            result.Status,
            "failed",
            StringComparison.OrdinalIgnoreCase)
        || string.Equals(
            result.Status,
            "unavailable",
            StringComparison.OrdinalIgnoreCase);

    private static bool UsesFirstUploadPairing(string integration) =>
        integration.Equals("ds9", StringComparison.OrdinalIgnoreCase)
        || integration.Equals("siril", StringComparison.OrdinalIgnoreCase)
        || integration.Equals("pixinsight", StringComparison.OrdinalIgnoreCase)
        || integration.Equals("jupyter", StringComparison.OrdinalIgnoreCase);

    private static bool NeedsJupyterRestart(PythonAssistantResult result) =>
        result.Integration.Equals("jupyter", StringComparison.OrdinalIgnoreCase)
        && (string.Equals(
                result.Status,
                "installed",
                StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                result.Status,
                "updated",
                StringComparison.OrdinalIgnoreCase));

    private static string DisplayName(string integration) =>
        integration.ToLowerInvariant() switch
        {
            "ds9" => "SAOImage DS9",
            "siril" => "Siril",
            "pixinsight" => "PixInsight",
            "jupyter" => "Jupyter",
            _ => integration,
        };

    private static void TryTerminate(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(true);
            }
        }
        catch
        {
        }
    }

    private sealed record PythonAssistantResponse(
        IReadOnlyList<PythonAssistantResult> Results);

    private sealed record PythonAssistantResult(
        string Integration,
        bool Detected,
        string? Destination,
        string? Action,
        string? Status,
        string? Message,
        string? IssueCode);
}
