using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using AstronomyCloud.SyncAgent;

namespace AstronomyCloud.Sync.Gui;

internal sealed record AutomaticUpdateState
{
    public DateTimeOffset LastCheckAt { get; init; }
}

internal sealed class DesktopUpdateCoordinator
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string statePath = Path.Combine(
        AgentPaths.StateDirectory,
        "automatic-update-state.json");

    public string CurrentVersion =>
        Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.0.0";

    public async Task<SyncUpdateManifest?> CheckIfDueAsync(
        SyncAgentConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (configuration.UpdateManifestUri is null
            || string.IsNullOrWhiteSpace(configuration.UpdatePublicKeyPem))
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var state = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
        if (state is not null
            && state.LastCheckAt <= now
            && now - state.LastCheckAt < CheckInterval)
        {
            return null;
        }

        await SaveStateAsync(
            new AutomaticUpdateState { LastCheckAt = now },
            cancellationToken).ConfigureAwait(false);
        using var updates = new SignedUpdateService();
        var manifest = await updates.FetchVerifiedManifestAsync(
            configuration.UpdateManifestUri,
            configuration.UpdatePublicKeyPem,
            cancellationToken).ConfigureAwait(false);
        return SignedUpdateService.IsNewerVersion(
            manifest.Version,
            CurrentVersion)
                ? manifest
                : null;
    }

    public async Task LaunchUpdaterAsync(
        SyncUpdateManifest manifest,
        SyncAgentConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (configuration.UpdateManifestUri is null
            || string.IsNullOrWhiteSpace(configuration.UpdatePublicKeyPem))
        {
            throw new InvalidOperationException(
                "The signed update configuration is unavailable.");
        }

        var updatesDirectory = Path.Combine(AgentPaths.StateDirectory, "updates");
        using var updates = new SignedUpdateService();
        var installerPath = await updates.StageCurrentPlatformAsync(
            manifest,
            updatesDirectory,
            cancellationToken).ConfigureAwait(false);
        var sourceUpdater = ResolvePackagedUpdater();
        if (!File.Exists(sourceUpdater))
        {
            throw new FileNotFoundException(
                "The installed updater is unavailable.",
                sourceUpdater);
        }

        Directory.CreateDirectory(updatesDirectory);
        var updaterExtension = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        var stagedUpdater = Path.Combine(
            updatesDirectory,
            $"astronomy-cloud-updater-{manifest.Version}-{Guid.NewGuid():N}"
            + updaterExtension);
        File.Copy(sourceUpdater, stagedUpdater);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(
                stagedUpdater,
                UnixFileMode.UserRead
                | UnixFileMode.UserWrite
                | UnixFileMode.UserExecute);
        }

        var startInfo = new ProcessStartInfo(stagedUpdater)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("--parent-pid");
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString());
        startInfo.ArgumentList.Add("--installer");
        startInfo.ArgumentList.Add(installerPath);
        startInfo.ArgumentList.Add("--application");
        startInfo.ArgumentList.Add(ResolveApplicationTarget());
        startInfo.ArgumentList.Add("--version");
        startInfo.ArgumentList.Add(manifest.Version);
        var artifact = manifest.Artifacts.Single(candidate =>
            candidate.RuntimeIdentifier.Equals(
                CurrentRuntimeIdentifier(),
                StringComparison.OrdinalIgnoreCase));
        startInfo.ArgumentList.Add("--sha256");
        startInfo.ArgumentList.Add(artifact.Sha256);
        startInfo.ArgumentList.Add("--byte-size");
        startInfo.ArgumentList.Add(artifact.ByteSize.ToString());
        startInfo.ArgumentList.Add("--log");
        startInfo.ArgumentList.Add(Path.Combine(AgentPaths.StateDirectory, "updater.log"));
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The updater could not start.");
    }

    private async Task<AutomaticUpdateState?> LoadStateAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(statePath))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(statePath);
            return await JsonSerializer.DeserializeAsync<AutomaticUpdateState>(
                stream,
                JsonOptions,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private async Task SaveStateAsync(
        AutomaticUpdateState state,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(AgentPaths.StateDirectory);
        var temporaryPath = $"{statePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             16 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(
                    stream,
                    state,
                    JsonOptions,
                    cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporaryPath, statePath, overwrite: true);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                File.SetUnixFileMode(
                    statePath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static string ResolvePackagedUpdater()
    {
        var fileName = OperatingSystem.IsWindows()
            ? "AstronomyCloud.Sync.Updater.exe"
            : "AstronomyCloud.Sync.Updater";
        return OperatingSystem.IsMacOS()
            ? Path.GetFullPath(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "..",
                    "Resources",
                    "bin",
                    fileName))
            : Path.Combine(AppContext.BaseDirectory, fileName);
    }

    private static string CurrentRuntimeIdentifier()
    {
        var os = OperatingSystem.IsWindows()
            ? "win"
            : OperatingSystem.IsMacOS()
                ? "osx"
                : OperatingSystem.IsLinux()
                    ? "linux"
                    : throw new PlatformNotSupportedException();
        var architecture = System.Runtime.InteropServices.RuntimeInformation
            .ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 => "x64",
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            _ => throw new PlatformNotSupportedException(
                "Only x64 and arm64 updates are supported."),
        };
        return $"{os}-{architecture}";
    }

    private static string ResolveApplicationTarget()
    {
        if (OperatingSystem.IsMacOS())
        {
            var bundle = Path.GetFullPath(
                Path.Combine(AppContext.BaseDirectory, "..", ".."));
            if (!bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Astronomy Cloud Sync must be installed as a macOS application.");
            }

            return bundle;
        }

        return Environment.ProcessPath
            ?? throw new InvalidOperationException(
                "The current application path is unavailable.");
    }
}
