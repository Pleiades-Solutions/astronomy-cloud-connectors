using System.Security.Cryptography;
using System.Text;
using AstronomyCloud.ConnectorCore;

namespace AstronomyCloud.SyncAgent;

public sealed class SyncAgentHost : IAsyncDisposable
{
    private readonly SyncConfigurationStore configurationStore;
    private readonly ImportCapabilitiesCacheStore capabilitiesCache;
    private readonly IConnectorLogger logger;
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private SyncAgentConfiguration configuration;
    private CancellationTokenSource? capabilitiesCancellation;
    private Task? capabilitiesTask;
    private FileStream? engineLock;

    private SyncAgentHost(
        SyncConfigurationStore configurationStore,
        ImportCapabilitiesCacheStore capabilitiesCache,
        SyncAgentConfiguration configuration,
        ConnectorRuntime connector,
        FolderSyncService folders,
        IConnectorLogger logger)
    {
        this.configurationStore = configurationStore;
        this.capabilitiesCache = capabilitiesCache;
        this.configuration = configuration;
        Connector = connector;
        Folders = folders;
        this.logger = logger;
    }

    public ConnectorRuntime Connector { get; }

    public FolderSyncService Folders { get; }

    public SyncAgentConfiguration Configuration => configuration;

    public static async Task<SyncAgentHost> CreateAsync(
        SyncConfigurationStore? configurationStore = null,
        ISecureCredentialStore? credentialStore = null,
        IConnectorLogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        configurationStore ??= new SyncConfigurationStore();
        logger ??= new ConsoleConnectorLogger();
        var configuration = await configurationStore.LoadAsync(cancellationToken)
            .ConfigureAwait(false);
        var credentialKey = CredentialKey(configuration);
        var connector = await ConnectorRuntime.CreateAsync(
            new ConnectorRuntimeOptions
            {
                Client = new ConnectorClientOptions
                {
                    BaseUri = configuration.BaseUri,
                    ConnectionType = configuration.ConnectionType,
                    DeviceName = configuration.DeviceName,
                    ClientVersion = configuration.ClientVersion,
                    CredentialKey = credentialKey,
                    CredentialStore = credentialStore,
                    RequestTimeout = TimeSpan.FromMinutes(30),
                },
                DatabasePath = AgentPaths.QueueDatabasePath,
                Uploads = new UploadCoordinatorOptions
                {
                    WorkerCount = configuration.UploadWorkerCount,
                    BandwidthBytesPerSecond = configuration.BandwidthBytesPerSecond,
                },
                Logger = logger,
            },
            cancellationToken).ConfigureAwait(false);
        var capabilitiesCache = new ImportCapabilitiesCacheStore();
        var cachedCapabilities = await capabilitiesCache
            .LoadAsync(configuration.BaseUri, cancellationToken)
            .ConfigureAwait(false);
        var remoteCapabilities = await TryGetImportCapabilitiesAsync(
                connector.Client,
                logger,
                cancellationToken)
            .ConfigureAwait(false);
        var capabilities = remoteCapabilities
            ?? cachedCapabilities
            ?? new ImportCapabilities(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                null);
        if (remoteCapabilities is not null)
        {
            await TrySaveImportCapabilitiesAsync(
                    capabilitiesCache,
                    configuration.BaseUri,
                    remoteCapabilities,
                    logger,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var folders = new FolderSyncService(connector, configuration, capabilities, logger);
        return new SyncAgentHost(
            configurationStore,
            capabilitiesCache,
            configuration,
            connector,
            folders,
            logger);
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (engineLock is not null)
            {
                return;
            }

            Directory.CreateDirectory(AgentPaths.StateDirectory);
            try
            {
                engineLock = new FileStream(
                    AgentPaths.EngineLockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
            }
            catch (IOException)
            {
                throw new SyncAgentAlreadyRunningException();
            }

            try
            {
                await Connector.StartAsync(cancellationToken).ConfigureAwait(false);
                await Folders.StartAsync(cancellationToken).ConfigureAwait(false);
                capabilitiesCancellation?.Dispose();
                capabilitiesCancellation =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                capabilitiesTask = RefreshImportCapabilitiesAsync(
                    capabilitiesCancellation.Token);
            }
            catch
            {
                await Folders.StopAsync(CancellationToken.None).ConfigureAwait(false);
                await Connector.StopAsync(CancellationToken.None).ConfigureAwait(false);
                engineLock.Dispose();
                engineLock = null;
                throw;
            }
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (engineLock is null)
            {
                return;
            }

            capabilitiesCancellation?.Cancel();
            if (capabilitiesTask is not null)
            {
                try
                {
                    await capabilitiesTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (
                    capabilitiesCancellation?.IsCancellationRequested == true)
                {
                }
            }

            await Folders.StopAsync(cancellationToken).ConfigureAwait(false);
            await Connector.StopAsync(cancellationToken).ConfigureAwait(false);
            capabilitiesTask = null;
        }
        finally
        {
            engineLock?.Dispose();
            engineLock = null;
            lifecycleGate.Release();
        }
    }

    public Task<FolderPreview> PreviewRootAsync(
        string folderPath,
        CancellationToken cancellationToken = default) =>
        Folders.PreviewAsync(folderPath, cancellationToken);

    public Task<FolderPreview> PreviewRootAsync(
        string folderPath,
        IEnumerable<string>? includedExtensions,
        IEnumerable<string>? excludedExtensions,
        CancellationToken cancellationToken = default) =>
        Folders.PreviewAsync(
            folderPath,
            includedExtensions,
            excludedExtensions,
            cancellationToken);

    public Task<SyncRootConfiguration> AddRootAsync(
        string folderPath,
        ImportDestination? destination = null,
        CancellationToken cancellationToken = default) =>
        AddRootAsync(
            folderPath,
            destination,
            [],
            [],
            cancellationToken);

    public async Task<SyncRootConfiguration> AddRootAsync(
        string folderPath,
        ImportDestination? destination,
        IEnumerable<string>? includedExtensions,
        IEnumerable<string>? excludedExtensions,
        CancellationToken cancellationToken = default)
    {
        var normalized = SyncRootValidator.ValidateNewRoot(folderPath, configuration.Roots);
        Folders.ValidateExtensionFilters(includedExtensions, excludedExtensions);
        var root = new SyncRootConfiguration
        {
            Id = Guid.NewGuid().ToString("N"),
            Path = normalized,
            Destination = destination,
            IncludedExtensions = SyncExtensionFilters.Normalize(includedExtensions),
            ExcludedExtensions = SyncExtensionFilters.Normalize(excludedExtensions),
        };
        configuration = configuration with
        {
            Roots = [.. configuration.Roots, root],
        };
        await configurationStore.SaveAsync(configuration, cancellationToken).ConfigureAwait(false);
        await Folders.ReplaceRootsAsync(configuration.Roots, cancellationToken)
            .ConfigureAwait(false);
        return root;
    }

    public async Task RemoveRootAsync(
        string rootId,
        CancellationToken cancellationToken = default)
    {
        configuration = configuration with
        {
            Roots = configuration.Roots.Where(root => root.Id != rootId).ToArray(),
        };
        await configurationStore.SaveAsync(configuration, cancellationToken).ConfigureAwait(false);
        await Folders.ReplaceRootsAsync(configuration.Roots, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<TransferRecord> EnqueueFileAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(filePath);
        var stableKey = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(fullPath)))
            .ToLowerInvariant();
        var candidate = UploadCandidate.FromFile(
            fullPath,
            stableKey,
            configuration.ConnectionType.ToWireValue());
        var metadata = await AstroMetadataReader.ReadAsync(
            fullPath,
            candidate.RelativePath,
            new DateTimeOffset(File.GetLastWriteTime(fullPath)),
            cancellationToken).ConfigureAwait(false);
        return await Connector.EnqueueAsync(
            candidate with
            {
                CaptureMetadata = metadata.CaptureMetadata,
                TargetName = metadata.TargetName,
                ProjectKind = metadata.ProjectKind,
                ObservedAt = metadata.ObservedAt,
                FrameType = metadata.FrameType,
                SidecarMetadata = metadata.SidecarMetadata,
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await Folders.DisposeAsync().ConfigureAwait(false);
        await Connector.DisposeAsync().ConfigureAwait(false);
        capabilitiesCancellation?.Dispose();
        lifecycleGate.Dispose();
    }

    private async Task RefreshImportCapabilitiesAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMinutes(5), cancellationToken)
                .ConfigureAwait(false);
            var capabilities = await TryGetImportCapabilitiesAsync(
                    Connector.Client,
                    logger,
                    cancellationToken)
                .ConfigureAwait(false);
            if (capabilities is null)
            {
                continue;
            }

            await Folders.UpdateCapabilitiesAsync(capabilities, cancellationToken)
                .ConfigureAwait(false);
            await TrySaveImportCapabilitiesAsync(
                    capabilitiesCache,
                    configuration.BaseUri,
                    capabilities,
                    logger,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task<ImportCapabilities?> TryGetImportCapabilitiesAsync(
        CloudConnectorClient client,
        IConnectorLogger logger,
        CancellationToken cancellationToken)
    {
        using var timeout =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            return await client.GetImportCapabilitiesAsync(timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            !cancellationToken.IsCancellationRequested
            && exception is HttpRequestException
                or CloudApiException
                or IOException
                or InvalidDataException
                or OperationCanceledException)
        {
            logger.Write(ConnectorLogLevel.Warning, "capabilities.unavailable");
            return null;
        }
    }

    private static async Task TrySaveImportCapabilitiesAsync(
        ImportCapabilitiesCacheStore cache,
        Uri baseUri,
        ImportCapabilities capabilities,
        IConnectorLogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            await cache.SaveAsync(baseUri, capabilities, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            logger.Write(ConnectorLogLevel.Warning, "capabilities.cache_write_failed");
        }
    }

    private static string CredentialKey(SyncAgentConfiguration configuration)
    {
        var value =
            $"{configuration.BaseUri.GetLeftPart(UriPartial.Authority)}\n{configuration.ConnectionType.ToWireValue()}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))
            .ToLowerInvariant();
    }
}

public sealed class SyncAgentAlreadyRunningException : InvalidOperationException
{
    internal SyncAgentAlreadyRunningException()
        : base("Astronomy Cloud synchronization is already running for this user.")
    {
    }
}
