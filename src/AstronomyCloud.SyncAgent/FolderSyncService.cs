using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using AstronomyCloud.ConnectorCore;

namespace AstronomyCloud.SyncAgent;

public sealed class FolderSyncService : IAsyncDisposable
{
    private readonly ConnectorRuntime runtime;
    private readonly SyncAgentConfiguration configuration;
    private ImportCapabilities capabilities;
    private readonly IConnectorLogger logger;
    private readonly ConcurrentDictionary<string, PendingFile> pending;
    private readonly Channel<FileSignal> signals =
        Channel.CreateUnbounded<FileSignal>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
    private readonly SemaphoreSlim watcherGate = new(1, 1);
    private readonly Dictionary<string, FileSystemWatcher> watchers = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, SyncRootConfiguration> roots;
    private CancellationTokenSource? cancellation;
    private Task? runTask;
    private volatile bool watchersDirty;

    public FolderSyncService(
        ConnectorRuntime runtime,
        SyncAgentConfiguration configuration,
        ImportCapabilities capabilities,
        IConnectorLogger? logger = null)
    {
        this.runtime = runtime;
        this.configuration = configuration;
        this.capabilities = capabilities;
        this.logger = logger ?? NullConnectorLogger.Instance;
        pending = new ConcurrentDictionary<string, PendingFile>(
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal);
        roots = ValidateRoots(configuration.Roots);
    }

    public Task<FolderPreview> PreviewAsync(
        string folderPath,
        CancellationToken cancellationToken = default) =>
        PreviewAsync(folderPath, [], [], cancellationToken);

    public Task<FolderPreview> PreviewAsync(
        string folderPath,
        IEnumerable<string>? includedExtensions,
        IEnumerable<string>? excludedExtensions,
        CancellationToken cancellationToken = default) =>
        FolderPreviewScanner.ScanAsync(
            folderPath,
            SyncExtensionFilters.Apply(
                Volatile.Read(ref capabilities),
                includedExtensions,
                excludedExtensions,
                validate: true),
            cancellationToken);

    public void ValidateExtensionFilters(
        IEnumerable<string>? includedExtensions,
        IEnumerable<string>? excludedExtensions) =>
        SyncExtensionFilters.Apply(
            Volatile.Read(ref capabilities),
            includedExtensions,
            excludedExtensions,
            validate: true);

    public async Task UpdateCapabilitiesAsync(
        ImportCapabilities nextCapabilities,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nextCapabilities);
        if (nextCapabilities.SupportedExtensions.Count == 0)
        {
            throw new InvalidDataException(
                "At least one server-provided import extension is required.");
        }

        Interlocked.Exchange(ref capabilities, nextCapabilities);
        pending.Clear();
        foreach (var root in roots.Values.Where(root => root.Enabled))
        {
            await ReconcileRootAsync(root, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ReplaceRootsAsync(
        IReadOnlyList<SyncRootConfiguration> nextRoots,
        CancellationToken cancellationToken = default)
    {
        roots = ValidateRoots(nextRoots);
        pending.Clear();
        await RecreateWatchersAsync(cancellationToken).ConfigureAwait(false);
        foreach (var root in roots.Values.Where(root => root.Enabled))
        {
            await ReconcileRootAsync(root, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (runTask is { IsCompleted: false })
        {
            return;
        }

        cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await RecreateWatchersAsync(cancellation.Token).ConfigureAwait(false);
        runTask = RunAsync(cancellation.Token);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        cancellation?.Cancel();
        if (runTask is not null)
        {
            try
            {
                await runTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation?.IsCancellationRequested == true)
            {
            }
        }

        await DisposeWatchersAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        cancellation?.Dispose();
        watcherGate.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var eventTask = ProcessSignalsAsync(cancellationToken);
        var stabilityTask = ProcessStableFilesAsync(cancellationToken);
        var reconciliationTask = ReconciliationLoopAsync(cancellationToken);
        try
        {
            await Task.WhenAll(eventTask, stabilityTask, reconciliationTask)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task ProcessSignalsAsync(CancellationToken cancellationToken)
    {
        await foreach (var signal in signals.Reader.ReadAllAsync(cancellationToken)
                           .ConfigureAwait(false))
        {
            if (roots.TryGetValue(signal.RootId, out var root) && root.Enabled)
            {
                Observe(root, signal.FilePath, verifyContent: true);
            }
        }
    }

    private async Task ProcessStableFilesAsync(CancellationToken cancellationToken)
    {
        var checkInterval = TimeSpan.FromSeconds(Math.Clamp(
            configuration.StabilityWindow.TotalSeconds / 3,
            1,
            5));
        while (!cancellationToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var pair in pending.ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var observed = pair.Value;
                FileInfo current;
                try
                {
                    current = new FileInfo(pair.Key);
                    if (!current.Exists
                        || SyncRootValidator.PathUsesSymbolicLink(current.FullName)
                        || !FolderPreviewScanner.IsEligible(
                            current,
                            CapabilitiesFor(observed.Root)))
                    {
                        pending.TryRemove(pair.Key, out _);
                        continue;
                    }
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if (current.Length != observed.ByteSize
                    || current.LastWriteTimeUtc != observed.ModifiedAtUtc)
                {
                    pending[pair.Key] = observed with
                    {
                        ByteSize = current.Length,
                        ModifiedAtUtc = current.LastWriteTimeUtc,
                        StableSince = now,
                    };
                    continue;
                }

                if (now - observed.StableSince < configuration.StabilityWindow)
                {
                    continue;
                }

                if (pending.TryRemove(pair.Key, out var ready))
                {
                    try
                    {
                        await EnqueueAsync(ready, current, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        logger.Write(ConnectorLogLevel.Warning, "folder.enqueue_retry");
                        pending[pair.Key] = ready with
                        {
                            StableSince = DateTimeOffset.UtcNow,
                        };
                    }
                }
            }

            await Task.Delay(checkInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ReconciliationLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (watchersDirty)
            {
                await RecreateWatchersAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var root in roots.Values.Where(root => root.Enabled))
            {
                await ReconcileRootAsync(root, cancellationToken).ConfigureAwait(false);
            }

            await Task.Delay(configuration.ReconciliationInterval, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private Task ReconcileRootAsync(
        SyncRootConfiguration root,
        CancellationToken cancellationToken) =>
        Task.Run(
            () =>
            {
                try
                {
                    foreach (var filePath in FolderPreviewScanner.EnumerateEligibleFiles(
                                 root.Path,
                                 CapabilitiesFor(root),
                                 () => logger.Write(
                                     ConnectorLogLevel.Warning,
                                     "folder.unreadable"),
                                 cancellationToken))
                    {
                        var hasValidAsiairSidecar =
                            Path.GetExtension(filePath).Equals(
                                ".avi",
                                StringComparison.OrdinalIgnoreCase)
                            && HasValidAsiairSidecar(filePath);
                        Observe(
                            root,
                            filePath,
                            verifyContent: hasValidAsiairSidecar,
                            createVerificationTransferOnDuplicate: false);
                    }
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException)
                {
                    logger.Write(ConnectorLogLevel.Warning, "folder.reconciliation_failed");
                }
            },
            cancellationToken);

    private void Observe(
        SyncRootConfiguration root,
        string filePath,
        bool verifyContent,
        bool createVerificationTransferOnDuplicate = true)
    {
        if (filePath.EndsWith(".avi.txt", StringComparison.OrdinalIgnoreCase))
        {
            filePath = filePath[..^4];
        }

        try
        {
            var fullPath = Path.GetFullPath(filePath);
            var relativePath = Path.GetRelativePath(root.Path, fullPath);
            if (relativePath == ".."
                || relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || Path.IsPathRooted(relativePath))
            {
                return;
            }

            var file = new FileInfo(fullPath);
            if (!FolderPreviewScanner.IsEligible(
                    file,
                    CapabilitiesFor(root))
                || SyncRootValidator.PathUsesSymbolicLink(fullPath))
            {
                return;
            }

            pending.AddOrUpdate(
                fullPath,
                _ => new PendingFile(
                    root,
                    fullPath,
                    relativePath,
                    file.Length,
                    file.LastWriteTimeUtc,
                    DateTimeOffset.UtcNow,
                    verifyContent,
                    createVerificationTransferOnDuplicate),
                (_, existing) =>
                    existing.ByteSize == file.Length
                    && existing.ModifiedAtUtc == file.LastWriteTimeUtc
                        ? existing with
                        {
                            StableSince = verifyContent
                                ? DateTimeOffset.UtcNow
                                : existing.StableSince,
                            VerifyContent = existing.VerifyContent || verifyContent,
                            CreateVerificationTransferOnDuplicate =
                                existing.CreateVerificationTransferOnDuplicate
                                || createVerificationTransferOnDuplicate,
                        }
                        : existing with
                        {
                            ByteSize = file.Length,
                            ModifiedAtUtc = file.LastWriteTimeUtc,
                            StableSince = DateTimeOffset.UtcNow,
                            VerifyContent = existing.VerifyContent || verifyContent,
                            CreateVerificationTransferOnDuplicate =
                                existing.CreateVerificationTransferOnDuplicate
                                || createVerificationTransferOnDuplicate,
                        });
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
    }

    private async Task EnqueueAsync(
        PendingFile ready,
        FileInfo file,
        CancellationToken cancellationToken)
    {
        if (SyncRootValidator.PathUsesSymbolicLink(file.FullName))
        {
            return;
        }

        var metadata = await AstroMetadataReader.ReadAsync(
            file.FullName,
            ready.RelativePath,
            new DateTimeOffset(file.LastWriteTime),
            cancellationToken).ConfigureAwait(false);
        var sourceKey = StableSourceKey(ready.Root.Id, ready.RelativePath);
        var candidate = UploadCandidate.FromFile(
            file.FullName,
            sourceKey,
            configuration.ConnectionType.ToWireValue(),
            ready.RelativePath,
            ready.Root.Destination) with
        {
            CaptureMetadata = metadata.CaptureMetadata,
            TargetName = metadata.TargetName,
            ProjectKind = metadata.ProjectKind,
            ObservedAt = metadata.ObservedAt,
            FrameType = metadata.FrameType,
            SidecarMetadata = metadata.SidecarMetadata,
            VerifyContentOnDuplicate = ready.VerifyContent,
            CreateVerificationTransferOnDuplicate =
                ready.CreateVerificationTransferOnDuplicate,
        };
        await runtime.EnqueueAsync(candidate, cancellationToken).ConfigureAwait(false);
    }

    private static bool HasValidAsiairSidecar(string aviPath)
    {
        try
        {
            var sidecar = new FileInfo($"{aviPath}.txt");
            return sidecar.Exists
                && sidecar.Length is > 0 and <= 1024 * 1024
                && !SyncRootValidator.IsSymbolicLink(sidecar);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task RecreateWatchersAsync(CancellationToken cancellationToken)
    {
        await watcherGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var watcher in watchers.Values)
            {
                watcher.Dispose();
            }

            watchers.Clear();
            watchersDirty = false;
            foreach (var root in roots.Values.Where(root => root.Enabled))
            {
                try
                {
                    if (!Directory.Exists(root.Path))
                    {
                        watchersDirty = true;
                        continue;
                    }

                    var watcher = new FileSystemWatcher(root.Path)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName
                            | NotifyFilters.LastWrite
                            | NotifyFilters.Size
                            | NotifyFilters.CreationTime,
                        InternalBufferSize = 64 * 1024,
                        EnableRaisingEvents = false,
                    };
                    watcher.Created += (_, eventArguments) =>
                        Signal(root.Id, eventArguments.FullPath);
                    watcher.Changed += (_, eventArguments) =>
                        Signal(root.Id, eventArguments.FullPath);
                    watcher.Renamed += (_, eventArguments) =>
                        Signal(root.Id, eventArguments.FullPath);
                    watcher.Error += (_, _) => watchersDirty = true;
                    watcher.EnableRaisingEvents = true;
                    watchers[root.Id] = watcher;
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    watchersDirty = true;
                    logger.Write(ConnectorLogLevel.Warning, "folder.watcher_unavailable");
                }
            }
        }
        finally
        {
            watcherGate.Release();
        }
    }

    private async Task DisposeWatchersAsync()
    {
        await watcherGate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var watcher in watchers.Values)
            {
                watcher.Dispose();
            }

            watchers.Clear();
        }
        finally
        {
            watcherGate.Release();
        }
    }

    private void Signal(string rootId, string filePath) =>
        signals.Writer.TryWrite(new FileSignal(rootId, filePath));

    private static IReadOnlyDictionary<string, SyncRootConfiguration> ValidateRoots(
        IReadOnlyList<SyncRootConfiguration> candidates)
    {
        var validated = new Dictionary<string, SyncRootConfiguration>(StringComparer.Ordinal);
        var accepted = new List<SyncRootConfiguration>();
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate.Id)
                || validated.ContainsKey(candidate.Id))
            {
                throw new InvalidDataException("Every synchronization root must have a unique ID.");
            }

            var path = candidate.Enabled && Directory.Exists(candidate.Path)
                ? SyncRootValidator.ValidateNewRoot(candidate.Path, accepted)
                : SyncRootValidator.Normalize(candidate.Path);
            if (SyncRootValidator.IsVolumeRoot(path))
            {
                throw new InvalidDataException(
                    "A filesystem volume root cannot be synchronized.");
            }
            if (accepted.Any(root => SyncRootValidator.RootsOverlap(root.Path, path)))
            {
                throw new InvalidDataException("Synchronization roots cannot overlap.");
            }
            var normalized = candidate with { Path = path };
            accepted.Add(normalized);
            validated.Add(normalized.Id, normalized);
        }

        return validated;
    }

    private ImportCapabilities CapabilitiesFor(SyncRootConfiguration root) =>
        SyncExtensionFilters.Apply(
            Volatile.Read(ref capabilities),
            root.IncludedExtensions,
            root.ExcludedExtensions,
            validate: false);

    private static string StableSourceKey(string rootId, string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{rootId}\n{normalized}"));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private sealed record FileSignal(string RootId, string FilePath);

    private sealed record PendingFile(
        SyncRootConfiguration Root,
        string FilePath,
        string RelativePath,
        long ByteSize,
        DateTime ModifiedAtUtc,
        DateTimeOffset StableSince,
        bool VerifyContent,
        bool CreateVerificationTransferOnDuplicate);
}
