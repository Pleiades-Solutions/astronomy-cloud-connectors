using System.Net;

namespace AstronomyCloud.ConnectorCore;

public sealed record UploadCoordinatorOptions
{
    public int WorkerCount { get; init; } = 2;

    public long BandwidthBytesPerSecond { get; init; }

    public TimeSpan IdlePollInterval { get; init; } = TimeSpan.FromSeconds(2);

    public int RequestAttempts { get; init; } = 5;

    public string IngestionStreamKey { get; init; } = "connector-continuous";
}

public sealed class UploadCoordinator
{
    private readonly CloudConnectorClient client;
    private readonly ITransferStore store;
    private readonly UploadCoordinatorOptions options;
    private readonly IConnectorLogger logger;
    private readonly DirectMultipartUploader uploader;
    private volatile bool paused;

    public UploadCoordinator(
        CloudConnectorClient client,
        ITransferStore store,
        UploadCoordinatorOptions? options = null,
        IConnectorLogger? logger = null)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.options = options ?? new UploadCoordinatorOptions();
        if (this.options.WorkerCount is < 1 or > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "WorkerCount must be 1 through 16.");
        }
        if (string.IsNullOrWhiteSpace(this.options.IngestionStreamKey)
            || this.options.IngestionStreamKey.Length > 512)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "The ingestion stream key must contain 1 through 512 characters.");
        }

        this.logger = logger ?? NullConnectorLogger.Instance;
        uploader = new DirectMultipartUploader(
            client,
            new BandwidthLimiter(this.options.BandwidthBytesPerSecond),
            this.options.RequestAttempts);
    }

    public event EventHandler<TransferProgress>? ProgressChanged;

    public bool IsPaused => paused;

    public Task<TransferRecord> EnqueueAsync(
        UploadCandidate candidate,
        CancellationToken cancellationToken = default) =>
        store.EnqueueAsync(candidate, cancellationToken);

    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        paused = true;
        return Task.CompletedTask;
    }

    public Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        paused = false;
        return Task.CompletedTask;
    }

    public Task<TransferStatus> GetStatusAsync(
        CancellationToken cancellationToken = default) =>
        store.GetStatusAsync(paused, cancellationToken);

    public Task<int> RetryFailedAsync(CancellationToken cancellationToken = default) =>
        store.RetryFailedAsync(cancellationToken);

    public async Task<bool> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        if (paused)
        {
            return false;
        }

        var transfer = await store.ClaimNextAsync(cancellationToken).ConfigureAwait(false);
        if (transfer is null)
        {
            return false;
        }

        await ProcessAsync(transfer, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await store.RecoverInterruptedAsync(cancellationToken).ConfigureAwait(false);
        var workers = Enumerable.Range(0, options.WorkerCount)
            .Select(_ => WorkerAsync(cancellationToken))
            .ToArray();
        await Task.WhenAll(workers).ConfigureAwait(false);
    }

    private async Task WorkerAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (paused || !await RunOnceAsync(cancellationToken).ConfigureAwait(false))
            {
                await Task.Delay(options.IdlePollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ProcessAsync(
        TransferRecord initial,
        CancellationToken cancellationToken)
    {
        var transfer = initial;
        try
        {
            Emit(transfer, 0);
            var snapshot = SourceFileSnapshot.Capture(transfer.Candidate.FilePath);
            AssertMatchesCandidate(transfer.Candidate, snapshot);
            var checksum = transfer.ChecksumSha256
                ?? await SourceFileIntegrity.ComputeSha256Async(
                    transfer.Candidate.FilePath,
                    snapshot,
                    cancellationToken).ConfigureAwait(false);
            transfer = await store.SaveAsync(
                transfer with
                {
                    ChecksumSha256 = checksum,
                    State = TransferState.Preparing,
                },
                cancellationToken).ConfigureAwait(false);
            Emit(transfer, 0);

            var alreadyCompleted = await store.FindCompletedAsync(
                transfer.Candidate.SourceType,
                transfer.Candidate.SourceKey,
                checksum,
                transfer.Id,
                cancellationToken).ConfigureAwait(false);
            if (alreadyCompleted is not null
                && (string.Equals(
                        alreadyCompleted.Candidate.ImportMetadataKey,
                        transfer.Candidate.ImportMetadataKey,
                        StringComparison.Ordinal)
                    || IsSidecarRemoval(
                        alreadyCompleted.Candidate,
                        transfer.Candidate)))
            {
                transfer = await store.SaveAsync(
                    transfer with
                    {
                        State = TransferState.Completed,
                        AssetId = alreadyCompleted.AssetId,
                        InspectionJobId = alreadyCompleted.InspectionJobId,
                    },
                    cancellationToken).ConfigureAwait(false);
                Emit(transfer, snapshot.ByteSize);
                return;
            }

            var preparation = await client.PrepareImportAsync(
                new PrepareImportRequest
                {
                    Source = transfer.Candidate.ToSourceDescriptor(checksum),
                    Destination = transfer.Candidate.Destination,
                    Ingestion = new IngestionSelection
                    {
                        StreamKey = options.IngestionStreamKey,
                    },
                },
                cancellationToken).ConfigureAwait(false);
            if (preparation.AssetId is not null && preparation.Upload is null)
            {
                transfer = await store.SaveAsync(
                    transfer with
                    {
                        State = TransferState.Completed,
                        AssetId = preparation.AssetId,
                    },
                    cancellationToken).ConfigureAwait(false);
                Emit(transfer, snapshot.ByteSize);
                return;
            }

            var upload = preparation.Upload
                ?? throw new CloudApiException(
                    HttpStatusCode.Conflict,
                    "IMPORT_UPLOAD_NOT_READY",
                    "Astronomy Cloud did not return an upload for this import.");
            if (!long.TryParse(
                    upload.ExpectedBytes,
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var expectedBytes)
                || expectedBytes != snapshot.ByteSize)
            {
                throw new InvalidDataException(
                    "The prepared upload length differs from the source file.");
            }

            transfer = await store.SaveAsync(
                transfer with
                {
                    State = TransferState.Uploading,
                    Upload = upload,
                    AssetId = upload.AssetId,
                },
                cancellationToken).ConfigureAwait(false);
            Emit(transfer, 0);
            await uploader.UploadAsync(
                transfer,
                upload,
                snapshot,
                uploaded => Emit(transfer, uploaded),
                cancellationToken).ConfigureAwait(false);
            snapshot.AssertUnchanged(transfer.Candidate.FilePath);
            transfer = await store.SaveAsync(
                transfer with { State = TransferState.Finalizing },
                cancellationToken).ConfigureAwait(false);
            Emit(transfer, snapshot.ByteSize);
            var finalized = await client.FinalizeUploadAsync(
                upload,
                checksum,
                cancellationToken).ConfigureAwait(false);
            transfer = await store.SaveAsync(
                transfer with
                {
                    State = TransferState.Completed,
                    AssetId = finalized.AssetId,
                    InspectionJobId = finalized.InspectionJobId,
                    Upload = null,
                    ErrorCode = null,
                    SafeErrorMessage = null,
                },
                cancellationToken).ConfigureAwait(false);
            Emit(transfer, snapshot.ByteSize);
            logger.Write(
                ConnectorLogLevel.Information,
                "transfer.completed",
                SafeProperties(transfer, snapshot.ByteSize));
        }
        catch (SourceChangedException)
        {
            transfer = await SaveTerminalAsync(
                transfer,
                TransferState.Superseded,
                "SOURCE_CHANGED",
                "The source changed while it was being read. A new revision was queued.")
                .ConfigureAwait(false);
            await QueueCurrentRevisionAsync(transfer.Candidate).ConfigureAwait(false);
            Emit(transfer, 0);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await SaveRetryAsync(
                transfer,
                "PROCESS_INTERRUPTED",
                "The interrupted transfer will resume.",
                TimeSpan.Zero).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            await HandleFailureAsync(transfer, exception).ConfigureAwait(false);
        }
    }

    private async Task HandleFailureAsync(TransferRecord transfer, Exception exception)
    {
        var classification = Classify(exception);
        if (classification.Transient)
        {
            var attempt = transfer.Attempts + 1;
            var delay = classification.RetryAfter
                ?? RetryPolicy.ApplyJitter(RetryPolicy.Backoff(attempt));
            transfer = await SaveRetryAsync(
                transfer with { Attempts = attempt },
                classification.Code,
                classification.SafeMessage,
                delay).ConfigureAwait(false);
            logger.Write(
                ConnectorLogLevel.Warning,
                "transfer.retry",
                SafeProperties(transfer, null, delay));
        }
        else
        {
            transfer = await SaveTerminalAsync(
                transfer,
                TransferState.Failed,
                classification.Code,
                classification.SafeMessage).ConfigureAwait(false);
            logger.Write(
                ConnectorLogLevel.Error,
                "transfer.failed",
                SafeProperties(transfer, null));
        }

        Emit(transfer, 0);
    }

    private async Task QueueCurrentRevisionAsync(UploadCandidate candidate)
    {
        try
        {
            var file = new FileInfo(candidate.FilePath);
            if (!file.Exists)
            {
                return;
            }

            await store.EnqueueAsync(
                candidate with
                {
                    ByteSize = file.Length,
                    ModifiedAt = file.LastWriteTimeUtc,
                    ObservedAt = candidate.ObservedAt ?? file.LastWriteTimeUtc,
                    VerifyContentOnDuplicate = true,
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private Task<TransferRecord> SaveTerminalAsync(
        TransferRecord transfer,
        TransferState state,
        string code,
        string safeMessage) =>
        store.SaveAsync(
            transfer with
            {
                State = state,
                NextAttemptAt = null,
                ErrorCode = code,
                SafeErrorMessage = safeMessage,
                Upload = null,
            },
            CancellationToken.None);

    private Task<TransferRecord> SaveRetryAsync(
        TransferRecord transfer,
        string code,
        string safeMessage,
        TimeSpan delay) =>
        store.SaveAsync(
            transfer with
            {
                State = TransferState.Retry,
                NextAttemptAt = DateTimeOffset.UtcNow.Add(delay),
                ErrorCode = code,
                SafeErrorMessage = safeMessage,
            },
            CancellationToken.None);

    private void Emit(TransferRecord transfer, long uploadedBytes) =>
        ProgressChanged?.Invoke(
            this,
            new TransferProgress(
                transfer.Id,
                transfer.State,
                Math.Clamp(uploadedBytes, 0, transfer.Candidate.ByteSize),
                transfer.Candidate.ByteSize,
                transfer.ErrorCode));

    private static void AssertMatchesCandidate(
        UploadCandidate candidate,
        SourceFileSnapshot snapshot)
    {
        if (candidate.ByteSize != snapshot.ByteSize
            || candidate.ModifiedAt.UtcDateTime != snapshot.LastWriteTimeUtc)
        {
            throw new SourceChangedException();
        }
    }

    private static FailureClassification Classify(Exception exception) =>
        exception switch
        {
            CloudApiException cloud when cloud.IsTransient =>
                new(true, cloud.Code ?? "CLOUD_TEMPORARY_ERROR", "Astronomy Cloud is temporarily unavailable.", cloud.RetryAfter),
            CloudApiException cloud =>
                new(false, cloud.Code ?? $"HTTP_{(int)cloud.StatusCode}", "Astronomy Cloud rejected the import.", null),
            HttpRequestException =>
                new(true, "NETWORK_UNAVAILABLE", "The network is unavailable. The transfer will resume.", null),
            TimeoutException =>
                new(true, "NETWORK_TIMEOUT", "The network timed out. The transfer will resume.", null),
            OperationCanceledException =>
                new(true, "NETWORK_TIMEOUT", "The network timed out. The transfer will resume.", null),
            FileNotFoundException or DirectoryNotFoundException =>
                new(true, "SOURCE_UNAVAILABLE", "The source is unavailable. The transfer will resume.", TimeSpan.FromMinutes(1)),
            IOException =>
                new(true, "SOURCE_IO_ERROR", "The source could not be read. The transfer will resume.", TimeSpan.FromMinutes(1)),
            UnauthorizedAccessException =>
                new(false, "SOURCE_ACCESS_DENIED", "The source cannot be read with the current permissions.", null),
            InvalidOperationException when exception.Message.Contains(
                "not paired",
                StringComparison.OrdinalIgnoreCase) =>
                new(false, "CONNECTOR_NOT_PAIRED", "The connector must be paired with Astronomy Cloud.", null),
            InvalidDataException =>
                new(false, "SOURCE_OR_RESPONSE_INVALID", "The import data is invalid.", null),
            _ =>
                new(false, "UNEXPECTED_ERROR", "The transfer failed unexpectedly.", null),
        };

    private static bool IsSidecarRemoval(
        UploadCandidate completed,
        UploadCandidate current) =>
        completed.HasAcquisitionSidecar
        && !current.HasAcquisitionSidecar
        && string.Equals(
            completed.ImportMetadataKeyWithoutSidecar,
            current.ImportMetadataKeyWithoutSidecar,
            StringComparison.Ordinal);

    private static IReadOnlyDictionary<string, object?> SafeProperties(
        TransferRecord transfer,
        long? uploadedBytes,
        TimeSpan? delay = null) =>
        new Dictionary<string, object?>
        {
            ["attempt"] = transfer.Attempts,
            ["byteSize"] = transfer.Candidate.ByteSize,
            ["delaySeconds"] = delay is null ? null : Math.Round(delay.Value.TotalSeconds),
            ["extension"] = Path.GetExtension(transfer.Candidate.Name).TrimStart('.').ToLowerInvariant(),
            ["state"] = transfer.State,
            ["transferId"] = transfer.Id,
            ["uploadedBytes"] = uploadedBytes,
        };

    private sealed record FailureClassification(
        bool Transient,
        string Code,
        string SafeMessage,
        TimeSpan? RetryAfter);
}
