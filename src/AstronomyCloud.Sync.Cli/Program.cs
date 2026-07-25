using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using AstronomyCloud.ConnectorCore;
using AstronomyCloud.SyncAgent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

return await SyncCommand.RunAsync(args).ConfigureAwait(false);

internal static class SyncCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
            {
                PrintUsage();
                return 0;
            }

            var command = args[0].ToLowerInvariant();
            var arguments = CommandArguments.Parse(args[1..]);
            return command switch
            {
                "configure" => await ConfigureAsync(arguments).ConfigureAwait(false),
                "connect" => await ConnectAsync(arguments).ConfigureAwait(false),
                "disconnect" => await DisconnectAsync().ConfigureAwait(false),
                "preview" => await PreviewAsync(arguments).ConfigureAwait(false),
                "add" => await AddAsync(arguments).ConfigureAwait(false),
                "remove" => await RemoveAsync(arguments).ConfigureAwait(false),
                "folders" => await FoldersAsync().ConfigureAwait(false),
                "enqueue" => await EnqueueAsync(arguments).ConfigureAwait(false),
                "status" => await StatusAsync().ConfigureAwait(false),
                "retry-failed" => await RetryFailedAsync().ConfigureAwait(false),
                "check-update" => await CheckUpdateAsync(stage: false).ConfigureAwait(false),
                "stage-update" => await CheckUpdateAsync(stage: true).ConfigureAwait(false),
                "once" => await OnceAsync().ConfigureAwait(false),
                "run" or "service" => await RunServiceAsync().ConfigureAwait(false),
                _ => throw new ArgumentException($"Unknown command: {command}"),
            };
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(SafeError(exception));
            return 1;
        }
    }

    private static async Task<int> ConfigureAsync(CommandArguments arguments)
    {
        var store = new SyncConfigurationStore();
        var current = await store.LoadAsync().ConfigureAwait(false);
        var baseUri = arguments.Optional("base-url") is { } baseValue
            ? new Uri(baseValue, UriKind.Absolute)
            : current.BaseUri;
        var deviceName = arguments.Optional("name") ?? current.DeviceName;
        var connectionType = arguments.Optional("connection-type") is { } typeValue
            ? ParseConnectionType(typeValue)
            : current.ConnectionType;
        var bandwidth = arguments.OptionalDouble("bandwidth-mbps") is { } megabits
            ? checked((long)(megabits * 1_000_000 / 8))
            : current.BandwidthBytesPerSecond;
        var stability = arguments.OptionalDouble("stability-seconds") is { } seconds
            ? TimeSpan.FromSeconds(seconds)
            : current.StabilityWindow;
        var reconciliation = arguments.OptionalDouble("scan-minutes") is { } minutes
            ? TimeSpan.FromMinutes(minutes)
            : current.ReconciliationInterval;
        var workerCount = arguments.OptionalInt("workers") ?? current.UploadWorkerCount;
        var updateManifestUri = arguments.Optional("update-manifest") is { } manifestValue
            ? new Uri(manifestValue, UriKind.Absolute)
            : current.UpdateManifestUri;
        var updatePublicKey = arguments.Optional("update-public-key-file") is { } keyPath
            ? await File.ReadAllTextAsync(keyPath).ConfigureAwait(false)
            : current.UpdatePublicKeyPem;
        if (workerCount is < 1 or > 16
            || stability < TimeSpan.FromSeconds(1)
            || reconciliation < TimeSpan.FromSeconds(10)
            || bandwidth < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(arguments),
                "The synchronization settings are outside their supported ranges.");
        }

        await store.SaveAsync(
            current with
            {
                BaseUri = baseUri,
                DeviceName = deviceName,
                ConnectionType = connectionType,
                BandwidthBytesPerSecond = bandwidth,
                StabilityWindow = stability,
                ReconciliationInterval = reconciliation,
                UploadWorkerCount = workerCount,
                UpdateManifestUri = updateManifestUri,
                UpdatePublicKeyPem = updatePublicKey,
            }).ConfigureAwait(false);
        Console.WriteLine("Configuration saved.");
        return 0;
    }

    private static async Task<int> ConnectAsync(CommandArguments arguments)
    {
        await using var host = await CreateAgentAsync().ConfigureAwait(false);
        var flow = await host.Connector.BeginDeviceAuthorizationAsync().ConfigureAwait(false);
        Console.WriteLine($"Open: {flow.Authorization.VerificationUri}");
        Console.WriteLine($"Code: {flow.Authorization.UserCode}");
        if (!arguments.Has("no-browser"))
        {
            TryOpenBrowser(
                flow.Authorization.VerificationUriComplete
                ?? flow.Authorization.VerificationUri);
        }

        await host.Connector.CompleteDeviceAuthorizationAsync(flow).ConfigureAwait(false);
        await AgentPairingState.MarkPairedAsync().ConfigureAwait(false);
        Console.WriteLine("Astronomy Cloud connection approved.");
        return 0;
    }

    private static async Task<int> DisconnectAsync()
    {
        await using var host = await CreateAgentAsync().ConfigureAwait(false);
        await host.Connector.DisconnectAsync().ConfigureAwait(false);
        AgentPairingState.Clear();
        Console.WriteLine("Local connector credentials removed.");
        return 0;
    }

    private static async Task<int> PreviewAsync(CommandArguments arguments)
    {
        var folder = arguments.Required("folder");
        var includedExtensions = ExtensionList(
            arguments.Optional("include-extensions"));
        var excludedExtensions = ExtensionList(
            arguments.Optional("exclude-extensions"));
        await using var host = await CreateAgentAsync().ConfigureAwait(false);
        var preview = await host.PreviewRootAsync(
                folder,
                includedExtensions,
                excludedExtensions)
            .ConfigureAwait(false);
        PrintPreview(preview);
        return 0;
    }

    private static async Task<int> AddAsync(CommandArguments arguments)
    {
        var folder = arguments.Required("folder");
        var includedExtensions = ExtensionList(
            arguments.Optional("include-extensions"));
        var excludedExtensions = ExtensionList(
            arguments.Optional("exclude-extensions"));
        await using var host = await CreateAgentAsync().ConfigureAwait(false);
        var preview = await host.PreviewRootAsync(
                folder,
                includedExtensions,
                excludedExtensions)
            .ConfigureAwait(false);
        PrintPreview(preview);
        if (!arguments.Has("yes"))
        {
            if (Console.IsInputRedirected)
            {
                throw new InvalidOperationException(
                    "Use --yes after reviewing the historical import preview.");
            }

            Console.Write("Add this folder for additive synchronization? [y/N] ");
            if (!string.Equals(
                    Console.ReadLine()?.Trim(),
                    "y",
                    StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Folder not added.");
                return 0;
            }
        }

        var destination = arguments.Optional("project-id") is { } projectId
            ? new ImportDestination
            {
                ProjectId = projectId,
                SessionId = arguments.Optional("session-id"),
            }
            : null;
        var root = await host.AddRootAsync(
                folder,
                destination,
                includedExtensions,
                excludedExtensions)
            .ConfigureAwait(false);
        Console.WriteLine($"Synchronization folder added ({root.Id}).");
        return 0;
    }

    private static async Task<int> RemoveAsync(CommandArguments arguments)
    {
        var rootId = arguments.Required("id");
        await using var host = await CreateAgentAsync().ConfigureAwait(false);
        await host.RemoveRootAsync(rootId).ConfigureAwait(false);
        Console.WriteLine("Synchronization stopped for this folder. No Cloud data was deleted.");
        return 0;
    }

    private static async Task<int> FoldersAsync()
    {
        var configuration = await new SyncConfigurationStore().LoadAsync().ConfigureAwait(false);
        foreach (var root in configuration.Roots)
        {
            Console.WriteLine($"{root.Id}\t{(root.Enabled ? "enabled" : "disabled")}\t{root.Path}");
        }

        return 0;
    }

    private static async Task<int> EnqueueAsync(CommandArguments arguments)
    {
        var file = arguments.Required("file");
        await using var host = await CreateAgentAsync().ConfigureAwait(false);
        var transfer = await host.EnqueueFileAsync(file).ConfigureAwait(false);
        Console.WriteLine($"Queued transfer {transfer.Id}.");
        return 0;
    }

    private static async Task<int> StatusAsync()
    {
        await using var host = await CreateAgentAsync().ConfigureAwait(false);
        var status = await host.Connector.GetStatusAsync().ConfigureAwait(false);
        Console.WriteLine(
            $"pending={status.PendingCount} uploading={status.UploadingCount} failed={status.FailedCount} completed={status.CompletedCount} paused={status.Paused}");
        return 0;
    }

    private static async Task<int> OnceAsync()
    {
        await using var host = await CreateAgentAsync().ConfigureAwait(false);
        var processed = await host.Connector.Uploads.RunOnceAsync().ConfigureAwait(false);
        Console.WriteLine(processed ? "One transfer processed." : "No ready transfer.");
        return 0;
    }

    private static async Task<int> RetryFailedAsync()
    {
        await using var host = await CreateAgentAsync().ConfigureAwait(false);
        var count = await host.Connector.RetryFailedAsync().ConfigureAwait(false);
        Console.WriteLine($"{count} failed transfers queued for retry.");
        return 0;
    }

    private static async Task<int> CheckUpdateAsync(bool stage)
    {
        var configuration = await new SyncConfigurationStore().LoadAsync().ConfigureAwait(false);
        if (configuration.UpdateManifestUri is null
            || string.IsNullOrWhiteSpace(configuration.UpdatePublicKeyPem))
        {
            throw new InvalidOperationException(
                "Configure --update-manifest and --update-public-key-file first.");
        }

        using var updates = new SignedUpdateService();
        var manifest = await updates.FetchVerifiedManifestAsync(
            configuration.UpdateManifestUri,
            configuration.UpdatePublicKeyPem).ConfigureAwait(false);
        Console.WriteLine(
            $"Verified update manifest: version {manifest.Version}, published {manifest.PublishedAt:O}.");
        if (!stage)
        {
            return 0;
        }

        var destination = await updates.StageCurrentPlatformAsync(
            manifest,
            Path.Combine(AgentPaths.StateDirectory, "updates")).ConfigureAwait(false);
        Console.WriteLine(
            $"Verified update staged at {destination}. Installation was not started automatically.");
        return 0;
    }

    private static async Task<int> RunServiceAsync()
    {
        var agent = await CreateAgentAsync().ConfigureAwait(false);
        try
        {
            await agent.StartAsync().ConfigureAwait(false);
        }
        catch
        {
            await agent.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddSingleton(agent);
        builder.Services.AddHostedService<SyncBackgroundService>();
        builder.Services.AddWindowsService(options =>
            options.ServiceName = "Astronomy Cloud Sync");
        builder.Services.AddSystemd();
        var host = builder.Build();
        try
        {
            await host.RunAsync().ConfigureAwait(false);
        }
        finally
        {
            if (host is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                host.Dispose();
            }
        }

        return 0;
    }

    private static async Task<SyncAgentHost> CreateAgentAsync()
    {
        var configuration = await new SyncConfigurationStore().LoadAsync().ConfigureAwait(false);
        return await SyncAgentHost.CreateAsync(
            credentialStore: CredentialStore(configuration),
            logger: new ConsoleConnectorLogger()).ConfigureAwait(false);
    }

    private static ISecureCredentialStore CredentialStore(
        SyncAgentConfiguration configuration)
    {
        var explicitFile = Environment.GetEnvironmentVariable(
            "ASTRONOMY_CLOUD_CREDENTIAL_FILE");
        if (configuration.ConnectionType == ConnectorConnectionType.Docker
            || !string.IsNullOrWhiteSpace(explicitFile)
            || !string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("ASTRONOMY_CLOUD_CREDENTIALS_JSON")))
        {
            var file = string.IsNullOrWhiteSpace(explicitFile)
                ? Path.Combine(AgentPaths.StateDirectory, "credentials.json")
                : explicitFile;
            return new EnvironmentSeededCredentialStore(
                new RestrictedFileCredentialStore(file));
        }

        return new PlatformSecureCredentialStore();
    }

    private static ConnectorConnectionType ParseConnectionType(string value) =>
        value.Trim().ToUpperInvariant() switch
        {
            "NINA_PLUGIN" => ConnectorConnectionType.NinaPlugin,
            "SYNC_AGENT" => ConnectorConnectionType.SyncAgent,
            "CLI" => ConnectorConnectionType.Cli,
            "DOCKER" => ConnectorConnectionType.Docker,
            "PYTHON_PACKAGE" => ConnectorConnectionType.PythonPackage,
            "ASTROPY_PACKAGE" => ConnectorConnectionType.AstropyPackage,
            "JUPYTER_EXTENSION" => ConnectorConnectionType.JupyterExtension,
            "DS9_PLUGIN" => ConnectorConnectionType.Ds9Plugin,
            "CARTA_PLUGIN" => ConnectorConnectionType.CartaPlugin,
            "SIRIL_PLUGIN" => ConnectorConnectionType.SirilPlugin,
            "PIXINSIGHT_PLUGIN" => ConnectorConnectionType.PixInsightPlugin,
            _ => throw new ArgumentException("Unsupported connection type."),
        };

    private static void PrintPreview(FolderPreview preview) =>
        Console.WriteLine(
            $"Historical import preview: {preview.FileCount} files, {FormatBytes(preview.TotalBytes)}, {preview.UnreadableDirectoryCount} unreadable folders.");

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1000 && unit + 1 < units.Length)
        {
            value /= 1000;
            unit++;
        }

        return $"{value:0.##} {units[unit]}";
    }

    private static IReadOnlyList<string> ExtensionList(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(
                [',', ';'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void TryOpenBrowser(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or Win32Exception)
        {
        }
    }

    private static string SafeError(Exception exception) =>
        exception switch
        {
            CloudApiException cloud =>
                $"{cloud.Code ?? "CLOUD_ERROR"}: Astronomy Cloud rejected the request (HTTP {(int)cloud.StatusCode}).",
            FileNotFoundException => "The selected file is unavailable.",
            DirectoryNotFoundException => "The selected folder is unavailable.",
            UnauthorizedAccessException => "The selected source cannot be read.",
            ArgumentException argument => argument.Message,
            InvalidDataException invalidData => invalidData.Message,
            InvalidOperationException operation => operation.Message,
            _ => "The command failed unexpectedly.",
        };

    private static void PrintUsage()
    {
        Console.WriteLine(
            """
            Astronomy Cloud Sync

              configure [--base-url URL] [--name NAME] [--bandwidth-mbps N]
                        [--stability-seconds N] [--scan-minutes N] [--workers N]
                        [--connection-type SYNC_AGENT|CLI|DOCKER|PYTHON_PACKAGE|
                                           ASTROPY_PACKAGE|JUPYTER_EXTENSION|DS9_PLUGIN|
                                           CARTA_PLUGIN|SIRIL_PLUGIN|PIXINSIGHT_PLUGIN]
                        [--update-manifest HTTPS_URL] [--update-public-key-file PATH]
              connect [--no-browser]
              disconnect
              preview --folder PATH [--include-extensions LIST] [--exclude-extensions LIST]
              add --folder PATH [--project-id ID] [--session-id ID]
                  [--include-extensions LIST] [--exclude-extensions LIST] [--yes]
              remove --id ROOT_ID
              folders
              enqueue --file PATH
              status
              retry-failed
              check-update
              stage-update
              once
              run
              service
            """);
    }
}

internal sealed class SyncBackgroundService(SyncAgentHost agent) : BackgroundService
{
    public override Task StartAsync(CancellationToken cancellationToken) =>
        StartAgentAsync(cancellationToken);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await agent.StopAsync(cancellationToken).ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task StartAgentAsync(CancellationToken cancellationToken)
    {
        await agent.StartAsync(cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class CommandArguments
{
    private readonly Dictionary<string, string?> values;

    private CommandArguments(Dictionary<string, string?> values)
    {
        this.values = values;
    }

    public static CommandArguments Parse(IReadOnlyList<string> arguments)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (!argument.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Unexpected argument: {argument}");
            }

            var key = argument[2..];
            if (key.Length == 0)
            {
                throw new ArgumentException("An empty option is not valid.");
            }

            if (index + 1 < arguments.Count
                && !arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                values[key] = arguments[++index];
            }
            else
            {
                values[key] = null;
            }
        }

        return new CommandArguments(values);
    }

    public bool Has(string key) => values.ContainsKey(key);

    public string Required(string key) =>
        Optional(key) ?? throw new ArgumentException($"--{key} is required.");

    public string? Optional(string key) =>
        values.TryGetValue(key, out var value) ? value : null;

    public double? OptionalDouble(string key) =>
        Optional(key) is { } value
            ? double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture)
            : null;

    public int? OptionalInt(string key) =>
        Optional(key) is { } value
            ? int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture)
            : null;
}
