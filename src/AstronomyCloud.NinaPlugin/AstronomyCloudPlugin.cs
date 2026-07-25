using System.Collections.Concurrent;
using System.ComponentModel;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using AstronomyCloud.ConnectorCore;
using NINA.Core.Utility;
using NINA.Plugin;
using NINA.Plugin.Interfaces;
using NINA.Profile;
using NINA.Profile.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;

namespace AstronomyCloud.NinaPlugin;

[Export(typeof(IPluginManifest))]
public sealed class AstronomyCloudPlugin :
    PluginBase,
    INotifyPropertyChanged,
    INinaCaptureSink
{
    private const string DefaultApiBaseUrl = "https://cloud.astronomy.store";
    private const string ApiBaseUrlSetting = "ApiBaseUrl";
    private const string EnabledSetting = "Enabled";
    private const string PausedSetting = "Paused";
    private const string BandwidthSetting = "BandwidthLimitMbps";
    private static readonly TimeSpan FinalQueueFlushTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ImportCapabilitiesRefreshInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ImportCapabilitiesRequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ImportCapabilitiesMaximumAge = TimeSpan.FromHours(24);

    private readonly IProfileService profileService;
    private readonly IPluginOptionsAccessor settings;
    private readonly NinaImageSaveListener imageListener;
    private readonly NinaConnectorLogger connectorLogger = new();
    private readonly SemaphoreSlim runtimeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, string> transferNames =
        new(StringComparer.Ordinal);
    private readonly CancellationTokenSource lifetimeCancellation = new();
    private readonly AsyncCommand connectCommand;
    private readonly AsyncCommand disconnectCommand;
    private readonly AsyncCommand pauseCommand;
    private readonly AsyncCommand resumeCommand;
    private readonly DelegateCommand openVerificationPageCommand;

    private ConnectorRuntime? runtime;
    private Uri? runtimeBaseUri;
    private ImportCapabilities? importCapabilities;
    private long importCapabilitiesRefreshedAtUnixSeconds;
    private CancellationTokenSource? authorizationCancellation;
    private Task? statusTask;
    private Task? pairingTask;
    private bool initialized;
    private bool teardownStarted;
    private bool isConnected;
    private bool isConnecting;
    private string connectionStatusText = "Initializing Astronomy Cloud…";
    private string runtimeStatusText = "The local queue is initializing.";
    private string deviceCode = string.Empty;
    private string verificationUri = string.Empty;
    private string? verificationUriComplete;
    private int pendingCount;
    private int activeCount;
    private int completedCount;
    private int failedCount;
    private string currentFileName = string.Empty;
    private double currentProgressPercent;
    private string lastError = string.Empty;

    [ImportingConstructor]
    public AstronomyCloudPlugin(
        IProfileService profileService,
        IImageSaveMediator imageSaveMediator)
    {
        this.profileService = profileService;
        settings = new PluginOptionsAccessor(profileService, Guid.Parse(Identifier));
        imageListener = new NinaImageSaveListener(
            imageSaveMediator,
            this,
            () => IsEnabled && !teardownStarted,
            ReportCaptureError);

        connectCommand = new AsyncCommand(
            RunTrackedPairingAsync,
            () => initialized && !teardownStarted && !IsConnected && !IsConnecting);
        disconnectCommand = new AsyncCommand(
            DisconnectAsync,
            () => initialized && !teardownStarted && IsConnected && !IsConnecting);
        pauseCommand = new AsyncCommand(
            PauseAsync,
            () => initialized && !teardownStarted && !IsPaused);
        resumeCommand = new AsyncCommand(
            ResumeAsync,
            () => initialized && !teardownStarted && IsPaused);
        openVerificationPageCommand = new DelegateCommand(
            OpenVerificationPage,
            () => Uri.TryCreate(
                verificationUriComplete ?? VerificationUri,
                UriKind.Absolute,
                out _));

        profileService.ProfileChanged += OnProfileChanged;
    }

    public ICommand ConnectCommand => connectCommand;

    public ICommand DisconnectCommand => disconnectCommand;

    public ICommand PauseCommand => pauseCommand;

    public ICommand ResumeCommand => resumeCommand;

    public ICommand OpenVerificationPageCommand => openVerificationPageCommand;

    public string ApiBaseUrl
    {
        get => settings.GetValueString(ApiBaseUrlSetting, DefaultApiBaseUrl);
        set
        {
            var normalized = value?.Trim().TrimEnd('/') ?? string.Empty;
            if (!TryGetHttpUri(normalized, out _))
            {
                LastError = "Enter a valid HTTP or HTTPS Astronomy Cloud service URL.";
                RaisePropertyChanged();
                return;
            }

            if (IsConnected
                && runtimeBaseUri is not null
                && !Uri.Compare(
                        runtimeBaseUri,
                        new Uri(normalized),
                        UriComponents.HttpRequestUrl,
                        UriFormat.SafeUnescaped,
                        StringComparison.OrdinalIgnoreCase)
                    .Equals(0))
            {
                LastError = "Disconnect before changing the Astronomy Cloud service URL.";
                RaisePropertyChanged();
                return;
            }

            settings.SetValueString(ApiBaseUrlSetting, normalized);
            LastError = string.Empty;
            RaisePropertyChanged();
        }
    }

    public bool IsEnabled
    {
        get => settings.GetValueBoolean(EnabledSetting, true);
        set
        {
            settings.SetValueBoolean(EnabledSetting, value);
            RaisePropertyChanged();
            RuntimeStatusText = value
                ? IsPaused
                    ? "New captures are queued locally; network uploads are paused."
                    : "New captures are queued and uploaded in the background."
                : "New captures are not queued. Existing imports are preserved.";
        }
    }

    public bool IsPaused
    {
        get => settings.GetValueBoolean(PausedSetting, false);
        private set
        {
            settings.SetValueBoolean(PausedSetting, value);
            RaisePropertyChanged();
            RefreshCommandStates();
        }
    }

    public int BandwidthLimitMbps
    {
        get => settings.GetValueInt32(BandwidthSetting, 0);
        set
        {
            var normalized = Math.Clamp(value, 0, 100_000);
            settings.SetValueInt32(BandwidthSetting, normalized);
            RaisePropertyChanged();
            if (initialized)
            {
                RuntimeStatusText =
                    "The bandwidth limit will apply after N.I.N.A. restarts or the service URL changes.";
            }
        }
    }

    public bool IsConnected
    {
        get => isConnected;
        private set
        {
            if (!SetField(ref isConnected, value))
            {
                return;
            }

            RefreshCommandStates();
        }
    }

    public bool IsConnecting
    {
        get => isConnecting;
        private set
        {
            if (!SetField(ref isConnecting, value))
            {
                return;
            }

            RefreshCommandStates();
        }
    }

    public string ConnectionStatusText
    {
        get => connectionStatusText;
        private set => SetField(ref connectionStatusText, value);
    }

    public string RuntimeStatusText
    {
        get => runtimeStatusText;
        private set => SetField(ref runtimeStatusText, value);
    }

    public string DeviceCode
    {
        get => deviceCode;
        private set => SetField(ref deviceCode, value);
    }

    public string VerificationUri
    {
        get => verificationUri;
        private set
        {
            if (SetField(ref verificationUri, value))
            {
                openVerificationPageCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public int PendingCount
    {
        get => pendingCount;
        private set => SetField(ref pendingCount, value);
    }

    public int ActiveCount
    {
        get => activeCount;
        private set => SetField(ref activeCount, value);
    }

    public int CompletedCount
    {
        get => completedCount;
        private set => SetField(ref completedCount, value);
    }

    public int FailedCount
    {
        get => failedCount;
        private set => SetField(ref failedCount, value);
    }

    public string CurrentFileName
    {
        get => currentFileName;
        private set => SetField(ref currentFileName, value);
    }

    public double CurrentProgressPercent
    {
        get => currentProgressPercent;
        private set => SetField(ref currentProgressPercent, value);
    }

    public string LastError
    {
        get => lastError;
        private set => SetField(ref lastError, value);
    }

    public override async Task Initialize()
    {
        if (initialized)
        {
            return;
        }

        try
        {
            await EnsureRuntimeAsync(forceRecreate: false, lifetimeCancellation.Token)
                .ConfigureAwait(false);
            var activeRuntime = runtime
                ?? throw new InvalidOperationException("The connector runtime was not created.");
            var hasCredentials = await activeRuntime.Client
                .HasCredentialsAsync(lifetimeCancellation.Token)
                .ConfigureAwait(false);
            var initiallyPaused = IsPaused;
            if (initiallyPaused)
            {
                await activeRuntime.PauseAsync(lifetimeCancellation.Token).ConfigureAwait(false);
            }

            if (hasCredentials)
            {
                await activeRuntime.StartAsync(lifetimeCancellation.Token).ConfigureAwait(false);
            }

            initialized = true;
            OnUi(
                () =>
                {
                    IsConnected = hasCredentials;
                    ConnectionStatusText = hasCredentials
                        ? "Connected to Astronomy Cloud."
                        : "Not connected. Pair this N.I.N.A. installation in your browser.";
                    RuntimeStatusText = initiallyPaused
                        ? "New captures are queued locally; network uploads are paused."
                        : "The durable upload queue is ready.";
                    RefreshCommandStates();
                });
            imageListener.Start();
            statusTask = StatusLoopAsync(lifetimeCancellation.Token);
            await RefreshStatusAsync(lifetimeCancellation.Token).ConfigureAwait(false);
            Logger.Info("[Astronomy Cloud] N.I.N.A. plugin initialized.");
            await base.Initialize().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.Error(
                $"[Astronomy Cloud] Plugin initialization failed ({exception.GetType().Name}).");
            OnUi(
                () =>
                {
                    ConnectionStatusText = "Astronomy Cloud could not initialize.";
                    LastError =
                        "The local Astronomy Cloud queue could not be opened. Restart N.I.N.A. and try again.";
                });
        }
    }

    async Task<bool> INinaCaptureSink.PersistAsync(
        NinaCaptureDescriptor capture,
        CancellationToken cancellationToken)
    {
        if (!CaptureIsWithinImportCapabilities(capture))
        {
            return false;
        }

        await runtimeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var activeRuntime = runtime
                ?? throw new InvalidOperationException("The Astronomy Cloud queue is not initialized.");
            using var metadata = JsonDocument.Parse(capture.CaptureMetadataJson);
            var candidate = UploadCandidate.FromFile(
                    capture.LocalPath,
                    capture.SourceKey,
                    "NINA_PLUGIN")
            with
            {
                CaptureMetadata = metadata.RootElement.Clone(),
                TargetName = capture.SuggestedTarget,
                ProjectKind = capture.SuggestedProjectKind,
                ObservedAt = capture.CapturedAt,
                FrameType = capture.SuggestedFrameType,
                SidecarMetadata = capture.SidecarMetadata,
                VerifyContentOnDuplicate = true
            };
            var persisted = await activeRuntime
                .EnqueueAsync(candidate, cancellationToken)
                .ConfigureAwait(false);
            transferNames[persisted.Id] = Path.GetFileName(capture.LocalPath);
        }
        finally
        {
            runtimeGate.Release();
        }

        await RefreshStatusAsync(CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    public override async Task Teardown()
    {
        if (teardownStarted)
        {
            return;
        }

        teardownStarted = true;
        OnUi(RefreshCommandStates);
        profileService.ProfileChanged -= OnProfileChanged;
        authorizationCancellation?.Cancel();
        imageListener.Stop();
        await imageListener.FlushAsync(FinalQueueFlushTimeout).ConfigureAwait(false);
        lifetimeCancellation.Cancel();

        var activePairing = pairingTask;
        if (activePairing is not null)
        {
            try
            {
                await activePairing.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (statusTask is not null)
        {
            try
            {
                await statusTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        await runtimeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (runtime is not null)
            {
                runtime.ProgressChanged -= OnTransferProgress;
                await runtime.DisposeAsync().ConfigureAwait(false);
                runtime = null;
            }
        }
        finally
        {
            runtimeGate.Release();
        }

        authorizationCancellation?.Dispose();
        lifetimeCancellation.Dispose();
        runtimeGate.Dispose();
        imageListener.Dispose();
        Logger.Info("[Astronomy Cloud] N.I.N.A. plugin stopped cleanly.");
        await base.Teardown().ConfigureAwait(false);
    }

    private async Task ConnectAsync()
    {
        IsConnecting = true;
        LastError = string.Empty;
        ConnectionStatusText = "Requesting a secure device code…";
        authorizationCancellation?.Cancel();
        authorizationCancellation?.Dispose();
        authorizationCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            lifetimeCancellation.Token);

        try
        {
            await EnsureRuntimeAsync(forceRecreate: RuntimeEndpointChanged(), authorizationCancellation.Token)
                .ConfigureAwait(false);
            var activeRuntime = runtime
                ?? throw new InvalidOperationException("The connector runtime was not created.");
            var flow = await activeRuntime
                .BeginDeviceAuthorizationAsync(authorizationCancellation.Token)
                .ConfigureAwait(false);
            OnUi(
                () =>
                {
                    DeviceCode = flow.Authorization.UserCode;
                    VerificationUri = flow.Authorization.VerificationUri;
                    verificationUriComplete =
                        flow.Authorization.VerificationUriComplete ?? flow.Authorization.VerificationUri;
                    openVerificationPageCommand.RaiseCanExecuteChanged();
                    ConnectionStatusText =
                        "Approve this N.I.N.A. installation in your browser. Waiting for authorization…";
                    OpenVerificationPage();
                });

            await activeRuntime
                .CompleteDeviceAuthorizationAsync(flow, authorizationCancellation.Token)
                .ConfigureAwait(false);
            await TryRefreshImportCapabilitiesAsync(authorizationCancellation.Token)
                .ConfigureAwait(false);
            if (IsPaused)
            {
                await activeRuntime.PauseAsync(authorizationCancellation.Token).ConfigureAwait(false);
            }

            await activeRuntime.StartAsync(lifetimeCancellation.Token).ConfigureAwait(false);
            OnUi(
                () =>
                {
                    IsConnected = true;
                    DeviceCode = string.Empty;
                    VerificationUri = string.Empty;
                    verificationUriComplete = null;
                    ConnectionStatusText = "Connected to Astronomy Cloud.";
                    RuntimeStatusText = IsPaused
                        ? "New captures are queued locally; network uploads are paused."
                        : "Queued captures upload automatically in the background.";
                });
        }
        catch (OperationCanceledException) when (
            authorizationCancellation.IsCancellationRequested)
        {
            OnUi(
                () =>
                {
                    DeviceCode = string.Empty;
                    VerificationUri = string.Empty;
                    verificationUriComplete = null;
                    ConnectionStatusText = "Astronomy Cloud pairing was cancelled.";
                });
        }
        catch (Exception exception)
        {
            Logger.Warning(
                $"[Astronomy Cloud] Device pairing failed ({exception.GetType().Name}).");
            OnUi(
                () =>
                {
                    IsConnected = false;
                    DeviceCode = string.Empty;
                    VerificationUri = string.Empty;
                    verificationUriComplete = null;
                    ConnectionStatusText = "Astronomy Cloud pairing was not completed.";
                    LastError = FriendlyConnectionError(exception);
                });
        }
        finally
        {
            OnUi(() => IsConnecting = false);
        }
    }

    private Task RunTrackedPairingAsync()
    {
        var task = ConnectAsync();
        pairingTask = task;
        return AwaitTrackedPairingAsync(task);
    }

    private async Task AwaitTrackedPairingAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        finally
        {
            if (ReferenceEquals(pairingTask, task))
            {
                pairingTask = null;
            }
        }
    }

    private async Task DisconnectAsync()
    {
        LastError = string.Empty;
        authorizationCancellation?.Cancel();

        try
        {
            await runtimeGate.WaitAsync(lifetimeCancellation.Token).ConfigureAwait(false);
            try
            {
                if (runtime is not null)
                {
                    await runtime.StopAsync(lifetimeCancellation.Token).ConfigureAwait(false);
                    await runtime.DisconnectAsync(lifetimeCancellation.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                runtimeGate.Release();
            }

            OnUi(
                () =>
                {
                    IsConnected = false;
                    ConnectionStatusText = "Disconnected. The local queue is preserved.";
                    RuntimeStatusText =
                        "New captures remain queued locally and will upload after the next connection.";
                });
        }
        catch (Exception exception)
        {
            Logger.Warning(
                $"[Astronomy Cloud] Disconnect failed ({exception.GetType().Name}).");
            OnUi(
                () =>
                    LastError =
                        "Astronomy Cloud could not be disconnected cleanly. Restart N.I.N.A. before reconnecting.");
        }
    }

    private async Task PauseAsync()
    {
        try
        {
            await runtimeGate.WaitAsync(lifetimeCancellation.Token).ConfigureAwait(false);
            try
            {
                if (runtime is not null)
                {
                    await runtime.PauseAsync(lifetimeCancellation.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                runtimeGate.Release();
            }

            OnUi(
                () =>
                {
                    IsPaused = true;
                    RuntimeStatusText =
                        "New captures are queued locally; network uploads are paused.";
                });
            await RefreshStatusAsync(lifetimeCancellation.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.Warning(
                $"[Astronomy Cloud] Pause failed ({exception.GetType().Name}).");
            OnUi(() => LastError = "The Astronomy Cloud upload queue could not be paused.");
        }
    }

    private async Task ResumeAsync()
    {
        try
        {
            await runtimeGate.WaitAsync(lifetimeCancellation.Token).ConfigureAwait(false);
            try
            {
                if (runtime is not null)
                {
                    await runtime.ResumeAsync(lifetimeCancellation.Token).ConfigureAwait(false);
                    if (IsConnected)
                    {
                        await runtime.StartAsync(lifetimeCancellation.Token).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                runtimeGate.Release();
            }

            OnUi(
                () =>
                {
                    IsPaused = false;
                    RuntimeStatusText = IsConnected
                        ? "Queued captures upload automatically in the background."
                        : "Uploads will resume after Astronomy Cloud is connected.";
                });
            await RefreshStatusAsync(lifetimeCancellation.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.Warning(
                $"[Astronomy Cloud] Resume failed ({exception.GetType().Name}).");
            OnUi(() => LastError = "The Astronomy Cloud upload queue could not be resumed.");
        }
    }

    private async Task EnsureRuntimeAsync(
        bool forceRecreate,
        CancellationToken cancellationToken)
    {
        await runtimeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (runtime is not null && !forceRecreate)
            {
                return;
            }

            if (runtime is not null)
            {
                runtime.ProgressChanged -= OnTransferProgress;
                await runtime.DisposeAsync().ConfigureAwait(false);
                runtime = null;
            }

            runtimeBaseUri = ConfiguredUri();
            var dataDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NINA",
                "AstronomyCloud");
            var endpointIdentity = runtimeBaseUri.AbsoluteUri.TrimEnd('/');
            var endpointKey = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(endpointIdentity)))
                .ToLowerInvariant()[..16];
            var databasePath = Path.Combine(dataDirectory, $"transfers-{endpointKey}.db");
            Volatile.Write(ref importCapabilities, null);
            Interlocked.Exchange(ref importCapabilitiesRefreshedAtUnixSeconds, 0);
            var version = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyFileVersionAttribute>()
                ?.Version;
            var bytesPerSecond = checked((long)BandwidthLimitMbps * 1_000_000L / 8L);
            runtime = await ConnectorRuntime.CreateAsync(
                    new ConnectorRuntimeOptions
                    {
                        Client = new ConnectorClientOptions
                        {
                            BaseUri = runtimeBaseUri,
                            ConnectionType = ConnectorConnectionType.NinaPlugin,
                            DeviceName = $"N.I.N.A. on {Environment.MachineName}",
                            Platform = "Windows",
                            ClientVersion = version,
                            CredentialKey = $"nina-plugin:{endpointKey}"
                        },
                        DatabasePath = databasePath,
                        Logger = connectorLogger,
                        Uploads = new UploadCoordinatorOptions
                        {
                            WorkerCount = 2,
                            BandwidthBytesPerSecond = bytesPerSecond
                        },
                        HeartbeatInterval = TimeSpan.FromMinutes(1)
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            runtime.ProgressChanged += OnTransferProgress;
        }
        finally
        {
            runtimeGate.Release();
        }
    }

    private bool RuntimeEndpointChanged()
    {
        var configured = ConfiguredUri();
        return runtimeBaseUri is null
            || Uri.Compare(
                    runtimeBaseUri,
                    configured,
                    UriComponents.HttpRequestUrl,
                    UriFormat.SafeUnescaped,
                    StringComparison.OrdinalIgnoreCase)
                != 0;
    }

    private Uri ConfiguredUri()
    {
        var configured = ApiBaseUrl;
        return TryGetHttpUri(configured, out var uri)
            ? uri
            : new Uri(DefaultApiBaseUrl, UriKind.Absolute);
    }

    private bool CaptureIsWithinImportCapabilities(NinaCaptureDescriptor capture)
    {
        var capabilities = Volatile.Read(ref importCapabilities);
        var refreshedAt = Interlocked.Read(ref importCapabilitiesRefreshedAtUnixSeconds);
        if (capabilities is null
            || refreshedAt <= 0
            || DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(refreshedAt)
                > ImportCapabilitiesMaximumAge)
        {
            return true;
        }

        var file = new FileInfo(capture.LocalPath);
        var extension = file.Extension.Trim().TrimStart('.').ToLowerInvariant();
        if (!capabilities.SupportedExtensions.Contains(extension))
        {
            connectorLogger.Write(
                ConnectorLogLevel.Warning,
                "capture.unsupported_extension",
                new Dictionary<string, object?>
                {
                    ["extension"] = extension
                });
            OnUi(
                () =>
                    LastError =
                        $"Astronomy Cloud does not currently accept .{extension} captures.");
            return false;
        }

        if (capabilities.MaximumFileBytes is > 0
            && file.Length > capabilities.MaximumFileBytes)
        {
            connectorLogger.Write(
                ConnectorLogLevel.Warning,
                "capture.maximum_size_exceeded",
                new Dictionary<string, object?>
                {
                    ["byteSize"] = file.Length,
                    ["extension"] = extension
                });
            OnUi(
                () =>
                    LastError =
                        "This capture exceeds the current Astronomy Cloud file-size limit.");
            return false;
        }

        return true;
    }

    private async Task TryRefreshImportCapabilitiesAsync(
        CancellationToken cancellationToken)
    {
        ConnectorRuntime? activeRuntime;
        await runtimeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            activeRuntime = runtime;
        }
        finally
        {
            runtimeGate.Release();
        }

        if (activeRuntime is null)
        {
            return;
        }

        ImportCapabilities next;
        using var timeout =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ImportCapabilitiesRequestTimeout);
        try
        {
            next = await activeRuntime.Client
                .GetImportCapabilitiesAsync(timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            !cancellationToken.IsCancellationRequested
            && exception is HttpRequestException
                or CloudApiException
                or IOException
                or InvalidDataException
                or OperationCanceledException
                or ObjectDisposedException)
        {
            connectorLogger.Write(
                ConnectorLogLevel.Warning,
                "capabilities.unavailable");
            return;
        }

        var extensions = next.SupportedExtensions
            .Where(extension => !string.IsNullOrWhiteSpace(extension))
            .Select(extension => extension.Trim().TrimStart('.').ToLowerInvariant())
            .Where(extension => extension.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (extensions.Count == 0)
        {
            connectorLogger.Write(
                ConnectorLogLevel.Warning,
                "capabilities.unavailable");
            return;
        }

        await runtimeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(runtime, activeRuntime))
            {
                return;
            }

            Volatile.Write(
                ref importCapabilities,
                new ImportCapabilities(extensions, next.MaximumFileBytes));
            Interlocked.Exchange(
                ref importCapabilitiesRefreshedAtUnixSeconds,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        finally
        {
            runtimeGate.Release();
        }
    }

    private async Task StatusLoopAsync(CancellationToken cancellationToken)
    {
        var nextCapabilitiesRefresh = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    await RefreshStatusAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is not OperationCanceledException
                    && !cancellationToken.IsCancellationRequested)
                {
                    Logger.Warning(
                        $"[Astronomy Cloud] Queue status refresh failed ({exception.GetType().Name}).");
                }

                var now = DateTimeOffset.UtcNow;
                if (now >= nextCapabilitiesRefresh)
                {
                    nextCapabilitiesRefresh = now + ImportCapabilitiesRefreshInterval;
                    await TryRefreshImportCapabilitiesAsync(cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task RefreshStatusAsync(CancellationToken cancellationToken)
    {
        ConnectorRuntime? activeRuntime;
        await runtimeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            activeRuntime = runtime;
            if (activeRuntime is null)
            {
                return;
            }

            var status = await activeRuntime
                .GetStatusAsync(cancellationToken)
                .ConfigureAwait(false);
            OnUi(
                () =>
                {
                    PendingCount = status.PendingCount;
                    ActiveCount = status.UploadingCount;
                    FailedCount = status.FailedCount;
                    CompletedCount = status.CompletedCount;
                    if (status.Paused != IsPaused)
                    {
                        IsPaused = status.Paused;
                    }
                });
        }
        finally
        {
            runtimeGate.Release();
        }
    }

    private void OnTransferProgress(object? sender, TransferProgress progress)
    {
        var displayName = transferNames.TryGetValue(progress.TransferId, out var name)
            ? name
            : "Queued capture";
        OnUi(
            () =>
            {
                CurrentFileName = displayName;
                CurrentProgressPercent = progress.TotalBytes <= 0
                    ? 0
                    : Math.Clamp(
                        progress.UploadedBytes * 100d / progress.TotalBytes,
                        0,
                        100);
                RuntimeStatusText = progress.State switch
                {
                    TransferState.Hashing => "Verifying the capture checksum…",
                    TransferState.Preparing => "Preparing the Astronomy Cloud import…",
                    TransferState.Uploading => "Uploading a capture…",
                    TransferState.Finalizing => "Finalizing the Astronomy Cloud asset…",
                    TransferState.Completed => "Capture imported successfully.",
                    TransferState.Retry => "Transfer interrupted; it will resume automatically.",
                    TransferState.Failed => "A capture needs attention.",
                    TransferState.Superseded => "The changed capture was queued as a new revision.",
                    _ => RuntimeStatusText
                };
                if (progress.State == TransferState.Failed)
                {
                    LastError =
                        $"A queued capture failed ({progress.ErrorCode ?? "UNEXPECTED_ERROR"}).";
                }
            });
        if (progress.State is TransferState.Completed
            or TransferState.Failed
            or TransferState.Superseded)
        {
            transferNames.TryRemove(progress.TransferId, out _);
        }

        _ = RefreshStatusAfterProgressAsync();
    }

    private async Task RefreshStatusAfterProgressAsync()
    {
        try
        {
            await RefreshStatusAsync(lifetimeCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (teardownStarted)
        {
        }
    }

    private void OpenVerificationPage()
    {
        var value = verificationUriComplete ?? VerificationUri;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            return;
        }

        try
        {
            Process.Start(
                new ProcessStartInfo(uri.AbsoluteUri)
                {
                    UseShellExecute = true
                });
        }
        catch (Exception exception)
        {
            Logger.Warning(
                $"[Astronomy Cloud] Approval page could not open ({exception.GetType().Name}).");
            LastError = "Open the displayed approval URL in your browser.";
        }
    }

    private void OnProfileChanged(object? sender, EventArgs eventArgs)
    {
        OnUi(
            () =>
            {
                RaisePropertyChanged(nameof(ApiBaseUrl));
                RaisePropertyChanged(nameof(IsEnabled));
                RaisePropertyChanged(nameof(IsPaused));
                RaisePropertyChanged(nameof(BandwidthLimitMbps));
                RefreshCommandStates();
            });
    }

    private void ReportCaptureError(string message) => OnUi(() => LastError = message);

    private void RefreshCommandStates()
    {
        connectCommand.RaiseCanExecuteChanged();
        disconnectCommand.RaiseCanExecuteChanged();
        pauseCommand.RaiseCanExecuteChanged();
        resumeCommand.RaiseCanExecuteChanged();
        openVerificationPageCommand.RaiseCanExecuteChanged();
    }

    private void OnUi(Action update)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            update();
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            update();
            return;
        }

        _ = dispatcher.BeginInvoke(update);
    }

    private static bool TryGetHttpUri(string? value, out Uri uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var candidate)
            && candidate.Scheme is "http" or "https")
        {
            uri = candidate;
            return true;
        }

        uri = null!;
        return false;
    }

    private static string FriendlyConnectionError(Exception exception) =>
        exception switch
        {
            CloudApiException cloud when cloud.Code is "expired_token"
                or "DEVICE_CODE_EXPIRED"
                or "DEVICE_AUTHORIZATION_EXPIRED" =>
                "The approval code expired. Select Connect to request a new one.",
            CloudApiException cloud when cloud.Code is "access_denied"
                or "DEVICE_AUTHORIZATION_UNAVAILABLE" =>
                "The Astronomy Cloud authorization was declined.",
            CloudApiException =>
                "Astronomy Cloud rejected the pairing request. Verify your account and try again.",
            HttpRequestException or TimeoutException =>
                "Astronomy Cloud is unreachable. Check the network and service URL, then try again.",
            _ =>
                "Astronomy Cloud pairing failed. Try again or restart N.I.N.A."
        };

    private bool SetField<T>(
        ref T field,
        T value,
        [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        RaisePropertyChanged(propertyName);
        return true;
    }

    private void RaisePropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public event PropertyChangedEventHandler? PropertyChanged;
}
