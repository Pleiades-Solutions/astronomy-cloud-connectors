using System.Text.Json;

namespace AstronomyCloud.ConnectorCore;

public sealed record ConnectorRuntimeOptions
{
    public required ConnectorClientOptions Client { get; init; }

    public required string DatabasePath { get; init; }

    public UploadCoordinatorOptions Uploads { get; init; } = new();

    public IConnectorLogger? Logger { get; init; }

    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromMinutes(1);
}

public sealed class ConnectorRuntime : IAsyncDisposable
{
    private readonly ConnectorRuntimeOptions options;
    private readonly SqliteTransferStore store;
    private readonly IConnectorLogger logger;
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private CancellationTokenSource? runCancellation;
    private Task? runTask;

    private ConnectorRuntime(
        ConnectorRuntimeOptions options,
        CloudConnectorClient client,
        SqliteTransferStore store,
        UploadCoordinator uploads)
    {
        this.options = options;
        Client = client;
        this.store = store;
        Uploads = uploads;
        logger = options.Logger ?? NullConnectorLogger.Instance;
        Uploads.ProgressChanged += (_, progress) => ProgressChanged?.Invoke(this, progress);
    }

    public CloudConnectorClient Client { get; }

    public UploadCoordinator Uploads { get; }

    public event EventHandler<TransferProgress>? ProgressChanged;

    public static async Task<ConnectorRuntime> CreateAsync(
        ConnectorRuntimeOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var store = new SqliteTransferStore(options.DatabasePath);
        await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await store.RecoverInterruptedAsync(cancellationToken).ConfigureAwait(false);
        var client = new CloudConnectorClient(options.Client);
        var uploads = new UploadCoordinator(client, store, options.Uploads, options.Logger);
        return new ConnectorRuntime(options, client, store, uploads);
    }

    public Task<DeviceAuthorizationFlow> BeginDeviceAuthorizationAsync(
        CancellationToken cancellationToken = default) =>
        Client.BeginDeviceAuthorizationAsync(cancellationToken);

    public Task<ConnectorCredentials> PollDeviceAuthorizationAsync(
        DeviceAuthorizationFlow flow,
        CancellationToken cancellationToken = default) =>
        Client.PollDeviceAuthorizationAsync(flow, cancellationToken);

    public Task<ConnectorCredentials> CompleteDeviceAuthorizationAsync(
        DeviceAuthorizationFlow flow,
        CancellationToken cancellationToken = default) =>
        Client.CompleteDeviceAuthorizationAsync(flow, cancellationToken);

    public Task DisconnectAsync(CancellationToken cancellationToken = default) =>
        Client.DisconnectAsync(cancellationToken);

    public Task<TransferRecord> EnqueueAsync(
        UploadCandidate candidate,
        CancellationToken cancellationToken = default) =>
        Uploads.EnqueueAsync(candidate, cancellationToken);

    public Task PauseAsync(CancellationToken cancellationToken = default) =>
        Uploads.PauseAsync(cancellationToken);

    public Task ResumeAsync(CancellationToken cancellationToken = default) =>
        Uploads.ResumeAsync(cancellationToken);

    public Task<TransferStatus> GetStatusAsync(
        CancellationToken cancellationToken = default) =>
        Uploads.GetStatusAsync(cancellationToken);

    public Task<int> RetryFailedAsync(CancellationToken cancellationToken = default) =>
        Uploads.RetryFailedAsync(cancellationToken);

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (runTask is { IsCompleted: false })
            {
                return;
            }

            runCancellation?.Dispose();
            runCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            runTask = RunRuntimeAsync(runCancellation.Token);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task? pending;
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            runCancellation?.Cancel();
            pending = runTask;
        }
        finally
        {
            lifecycleGate.Release();
        }

        if (pending is not null)
        {
            try
            {
                await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                runCancellation?.IsCancellationRequested == true)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        runCancellation?.Dispose();
        lifecycleGate.Dispose();
        await Client.DisposeAsync().ConfigureAwait(false);
        await store.DisposeAsync().ConfigureAwait(false);
    }

    private async Task RunRuntimeAsync(CancellationToken cancellationToken)
    {
        var uploadTask = Uploads.RunAsync(cancellationToken);
        var heartbeatTask = HeartbeatLoopAsync(cancellationToken);
        try
        {
            await Task.WhenAll(uploadTask, heartbeatTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (await Client.HasCredentialsAsync(cancellationToken).ConfigureAwait(false))
                {
                    var status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);
                    var state = JsonSerializer.SerializeToElement(
                        new
                        {
                            pendingCount = status.PendingCount,
                            uploadingCount = status.UploadingCount,
                            failedCount = status.FailedCount,
                            paused = status.Paused,
                        },
                        ConnectorJson.Options);
                    await Client.HeartbeatAsync(
                        new ConnectorHeartbeat
                        {
                            ClientVersion = options.Client.ClientVersion,
                            State = state,
                        },
                        cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (
                exception is CloudApiException
                    or HttpRequestException
                    or IOException
                    or TimeoutException
                || exception is OperationCanceledException
                    && !cancellationToken.IsCancellationRequested)
            {
                logger.Write(ConnectorLogLevel.Warning, "heartbeat.failed");
            }

            await Task.Delay(options.HeartbeatInterval, cancellationToken).ConfigureAwait(false);
        }
    }
}
