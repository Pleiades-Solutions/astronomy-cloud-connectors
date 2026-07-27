using System.ComponentModel;
using System.Diagnostics;
using AstronomyCloud.ConnectorCore;
using AstronomyCloud.SyncAgent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AstronomyCloud.Sync.Gui;

public sealed class MainWindow : Window
{
    private static readonly IBrush PageBackground = Brush("#080D1A");
    private static readonly IBrush Surface = Brush("#11182A");
    private static readonly IBrush SurfaceRaised = Brush("#172139");
    private static readonly IBrush BorderColor = Brush("#263451");
    private static readonly IBrush PrimaryText = Brush("#F7F9FF");
    private static readonly IBrush SecondaryText = Brush("#A9B5CF");
    private static readonly IBrush Accent = Brush("#6C8CFF");
    private static readonly IBrush AccentStrong = Brush("#496EF0");
    private static readonly IBrush Success = Brush("#54D6A0");
    private static readonly IBrush Warning = Brush("#FFCA6A");
    private static readonly IBrush Danger = Brush("#FF7588");
    private readonly TextBlock connectionStatus = new();
    private readonly TextBlock integrationStatus = new();
    private readonly TextBlock transferStatus = new();
    private readonly TextBlock previewStatus = new();
    private readonly TextBlock backgroundStatus = new();
    private readonly TextBlock backgroundErrorText = new();
    private readonly TextBlock updateStatus = new();
    private readonly Border backgroundErrorBanner = new() { IsVisible = false };
    private readonly Border updateBanner = new() { IsVisible = false };
    private readonly StackPanel roots = new() { Spacing = 8 };
    private readonly StackPanel integrationList = new() { Spacing = 8 };
    private readonly Button connectButton = new() { Content = GuiText.ConnectAccount };
    private readonly Button scanIntegrationsButton = new()
    {
        Content = GuiText.ScanAgain,
    };
    private readonly Button installAllIntegrationsButton = new()
    {
        Content = GuiText.InstallAll,
        IsVisible = false,
    };
    private readonly Button chooseFolderButton = new()
    {
        Content = GuiText.ChooseCaptureFolder,
    };
    private readonly Button confirmFolderButton = new()
    {
        Content = GuiText.StartImporting,
        IsEnabled = false,
    };
    private readonly Button pauseButton = new() { Content = GuiText.PauseUploads };
    private readonly Button retryButton = new() { Content = GuiText.RetryUploads };
    private readonly Button installUpdateButton = new()
    {
        Content = GuiText.InstallUpdate,
    };
    private readonly Button postponeUpdateButton = new()
    {
        Content = GuiText.PostponeUpdate,
    };
    private readonly DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromHours(1) };
    private readonly DesktopIntegrationSetup integrationSetup = new();
    private readonly BackgroundSyncManager backgroundSync = new();
    private readonly DesktopUpdateCoordinator updates = new();
    private readonly CancellationTokenSource lifetimeCancellation = new();
    private SyncAgentHost? agent;
    private IReadOnlyList<DesktopIntegration> detectedIntegrations = [];
    private string? pendingFolder;
    private bool connected;
    private bool paused;
    private bool backgroundSyncReady;
    private bool integrationSetupInProgress;
    private bool rootMutationInProgress;
    private bool interactiveEnabled;
    private bool closeInProgress;
    private bool closeAllowed;
    private bool updateCheckInProgress;
    private bool updateInProgress;
    private SyncUpdateManifest? availableUpdate;

    public MainWindow()
    {
        Title = GuiText.AppName;
        Width = 980;
        Height = 820;
        MinWidth = 680;
        MinHeight = 560;
        Background = PageBackground;
        ConfigureButtons();
        Content = BuildContent();
        Opened += OnOpened;
        Closing += OnClosing;
        connectButton.Click += ConnectClicked;
        chooseFolderButton.Click += ChooseFolderClicked;
        confirmFolderButton.Click += ConfirmFolderClicked;
        scanIntegrationsButton.Click += ScanIntegrationsClicked;
        installAllIntegrationsButton.Click += InstallAllIntegrationsClicked;
        pauseButton.Click += PauseClicked;
        retryButton.Click += RetryClicked;
        installUpdateButton.Click += InstallUpdateClicked;
        postponeUpdateButton.Click += PostponeUpdateClicked;
        statusTimer.Tick += RefreshStatus;
        updateTimer.Tick += CheckForUpdatesTick;
    }

    private Control BuildContent()
    {
        var panel = new StackPanel
        {
            Margin = new Thickness(32, 28, 32, 40),
            Spacing = 16,
            MaxWidth = 940,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        panel.Children.Add(BuildHeader());
        updateStatus.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        updateStatus.Foreground = PrimaryText;
        updateBanner.Padding = new Thickness(18);
        updateBanner.CornerRadius = new CornerRadius(14);
        updateBanner.Background = Brush("#18254B");
        updateBanner.BorderThickness = new Thickness(1);
        updateBanner.BorderBrush = Accent;
        updateBanner.Child = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                updateStatus,
                ButtonRow(installUpdateButton, postponeUpdateButton),
            },
        };
        panel.Children.Add(updateBanner);
        backgroundErrorText.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        backgroundErrorText.Foreground = PrimaryText;
        backgroundErrorBanner.Padding = new Thickness(18);
        backgroundErrorBanner.CornerRadius = new CornerRadius(14);
        backgroundErrorBanner.Background = Brush("#361A26");
        backgroundErrorBanner.BorderThickness = new Thickness(1);
        backgroundErrorBanner.BorderBrush = Danger;
        backgroundErrorBanner.Child = backgroundErrorText;
        panel.Children.Add(backgroundErrorBanner);
        ConfigureStatusText(connectionStatus);
        panel.Children.Add(
            SectionCard(
                GuiText.AccountStep,
                connectionStatus,
                ButtonRow(connectButton)));
        integrationStatus.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        ConfigureStatusText(integrationStatus);
        panel.Children.Add(
            SectionCard(
                GuiText.SoftwareStep,
                integrationStatus,
                integrationList,
                ButtonRow(
                    installAllIntegrationsButton,
                    scanIntegrationsButton)));
        previewStatus.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        ConfigureStatusText(previewStatus);
        panel.Children.Add(
            SectionCard(
                GuiText.FolderStep,
                roots,
                ButtonRow(chooseFolderButton, confirmFolderButton),
                previewStatus));
        backgroundStatus.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        ConfigureStatusText(backgroundStatus);
        panel.Children.Add(
            SectionCard(
                GuiText.BackgroundStep,
                backgroundStatus));
        transferStatus.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        ConfigureStatusText(transferStatus);
        panel.Children.Add(
            SectionCard(
                GuiText.ImportsStep,
                transferStatus,
                ButtonRow(pauseButton, retryButton)));
        return new ScrollViewer
        {
            Content = panel,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives
                .ScrollBarVisibility.Disabled,
        };
    }

    private Control BuildHeader()
    {
        var logo = new Border
        {
            Width = 58,
            Height = 58,
            CornerRadius = new CornerRadius(18),
            Background = AccentStrong,
            Child = new TextBlock
            {
                Text = "✦",
                FontSize = 29,
                Foreground = PrimaryText,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var identity = new StackPanel
        {
            Spacing = 3,
            Margin = new Thickness(16, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = GuiText.AppName,
                    FontSize = 28,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = PrimaryText,
                },
                new TextBlock
                {
                    Text = GuiText.Intro,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = SecondaryText,
                    FontSize = 14,
                },
            },
        };
        var version = new Border
        {
            Padding = new Thickness(10, 5),
            CornerRadius = new CornerRadius(20),
            Background = SurfaceRaised,
            BorderBrush = BorderColor,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = $"v{updates.CurrentVersion}",
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = SecondaryText,
            },
        };
        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
        };
        headerGrid.Children.Add(logo);
        Grid.SetColumn(identity, 1);
        headerGrid.Children.Add(identity);
        Grid.SetColumn(version, 2);
        headerGrid.Children.Add(version);
        return new Border
        {
            Padding = new Thickness(24),
            CornerRadius = new CornerRadius(18),
            Background = Surface,
            BorderBrush = BorderColor,
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 18,
                Children =
                {
                    headerGrid,
                    new Border
                    {
                        Padding = new Thickness(14, 11),
                        CornerRadius = new CornerRadius(10),
                        Background = Brush("#0D2B28"),
                        Child = new TextBlock
                        {
                            Text = $"✓  {GuiText.AdditiveSafety}",
                            TextWrapping = TextWrapping.Wrap,
                            Foreground = Success,
                            FontSize = 13,
                        },
                    },
                },
            },
        };
    }

    private static Border SectionCard(string title, params Control[] content)
    {
        var body = new StackPanel { Spacing = 13 };
        body.Children.Add(
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 11,
                Children =
                {
                    new Border
                    {
                        Width = 4,
                        Height = 25,
                        CornerRadius = new CornerRadius(4),
                        Background = Accent,
                    },
                    new TextBlock
                    {
                        Text = title,
                        FontSize = 18,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = PrimaryText,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            });
        foreach (var control in content)
        {
            body.Children.Add(control);
        }

        return new Border
        {
            Padding = new Thickness(20),
            CornerRadius = new CornerRadius(15),
            Background = Surface,
            BorderBrush = BorderColor,
            BorderThickness = new Thickness(1),
            Child = body,
        };
    }

    private static WrapPanel ButtonRow(params Control[] controls)
    {
        var row = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
        };
        foreach (var control in controls)
        {
            control.Margin = new Thickness(0, 0, 10, 8);
            row.Children.Add(control);
        }

        return row;
    }

    private static void ConfigureStatusText(TextBlock text)
    {
        text.Foreground = SecondaryText;
        text.FontSize = 14;
        text.LineHeight = 21;
    }

    private void ConfigureButtons()
    {
        ConfigureButton(connectButton, primary: true);
        ConfigureButton(chooseFolderButton, primary: true);
        ConfigureButton(confirmFolderButton, primary: true);
        ConfigureButton(installAllIntegrationsButton, primary: true);
        ConfigureButton(installUpdateButton, primary: true);
        ConfigureButton(scanIntegrationsButton);
        ConfigureButton(pauseButton);
        ConfigureButton(retryButton);
        ConfigureButton(postponeUpdateButton);
    }

    private static void ConfigureButton(
        Button button,
        bool primary = false,
        bool danger = false)
    {
        button.MinHeight = 40;
        button.Padding = new Thickness(16, 8);
        button.CornerRadius = new CornerRadius(9);
        button.FontWeight = FontWeight.SemiBold;
        button.FontSize = 13;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.Background = primary
            ? AccentStrong
            : danger
                ? Brush("#3A1C28")
                : SurfaceRaised;
        button.Foreground = danger ? Danger : PrimaryText;
        button.BorderBrush = primary
            ? AccentStrong
            : danger
                ? Brush("#613042")
                : BorderColor;
        button.BorderThickness = new Thickness(1);
    }

    private static IBrush Brush(string value) =>
        new SolidColorBrush(Color.Parse(value));

    private async void OnOpened(object? sender, EventArgs eventArgs)
    {
        SetInteractive(false);
        connectionStatus.Text = GuiText.Loading;
        backgroundStatus.Text = backgroundSync.RequiresInstalledApplication
            ? GuiText.BackgroundMoveToApplications
            : GuiText.BackgroundPausing;
        try
        {
            var stopResult = await backgroundSync.StopForInteractiveUseAsync(
                lifetimeCancellation.Token);
            backgroundSyncReady =
                stopResult.WasConfigured && stopResult.EngineAvailable;
            backgroundStatus.Text = !stopResult.EngineAvailable
                ? GuiText.BackgroundStillRunning
                : backgroundSync.RequiresInstalledApplication
                    ? GuiText.BackgroundMoveToApplications
                    : GuiText.BackgroundPaused;

            var configuration = await new SyncConfigurationStore().LoadAsync();
            agent = await SyncAgentHost.CreateAsync(
                credentialStore: CredentialStore(configuration),
                logger: new ConsoleConnectorLogger());
            await agent.StartAsync();
            await RefreshConnectionAsync();
            RefreshRoots();
            await RefreshTransferStatusAsync();
            statusTimer.Start();
            SetInteractive(true);
            await EnsureBackgroundSyncAsync();
            await RefreshIntegrationsAsync();
        }
        catch (OperationCanceledException) when (
            lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch (SyncAgentAlreadyRunningException)
        {
            await RefreshConnectionAsync();
            RefreshRoots();
            await RefreshTransferStatusAsync();
            connectionStatus.Text = GuiText.AlreadyRunning;
            statusTimer.Start();
            connectButton.IsEnabled = false;
            chooseFolderButton.IsEnabled = false;
            pauseButton.IsEnabled = false;
            retryButton.IsEnabled = true;
            scanIntegrationsButton.IsEnabled = true;
            backgroundSyncReady = false;
            backgroundStatus.Text = GuiText.BackgroundStillRunning;
            await RefreshIntegrationsAsync();
        }
        catch (Exception)
        {
            connectionStatus.Text = GuiText.StartFailed;
            chooseFolderButton.IsEnabled = false;
            pauseButton.IsEnabled = false;
            connectButton.IsEnabled = true;
            scanIntegrationsButton.IsEnabled = true;
            if (!backgroundSync.RequiresInstalledApplication)
            {
                backgroundStatus.Text = GuiText.BackgroundSetupFailed;
            }
            await RefreshIntegrationsAsync();
        }
        finally
        {
            updateTimer.Start();
            await CheckForUpdatesAsync();
        }
    }

    private async void CheckForUpdatesTick(object? sender, EventArgs eventArgs) =>
        await CheckForUpdatesAsync();

    private async Task CheckForUpdatesAsync()
    {
        if (updateCheckInProgress || updateInProgress || availableUpdate is not null)
        {
            return;
        }

        updateCheckInProgress = true;
        try
        {
            var configuration = await new SyncConfigurationStore().LoadAsync(
                lifetimeCancellation.Token);
            availableUpdate = await updates.CheckIfDueAsync(
                configuration,
                lifetimeCancellation.Token);
            if (availableUpdate is not null)
            {
                updateStatus.Text = GuiText.UpdateAvailable(
                    availableUpdate.Version);
                installUpdateButton.IsEnabled = true;
                postponeUpdateButton.IsEnabled = true;
                updateBanner.IsVisible = true;
                updateBanner.BringIntoView();
            }
        }
        catch (OperationCanceledException) when (
            lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch
        {
        }
        finally
        {
            updateCheckInProgress = false;
        }
    }

    private async void InstallUpdateClicked(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        if (availableUpdate is null || updateInProgress)
        {
            return;
        }

        installUpdateButton.IsEnabled = false;
        postponeUpdateButton.IsEnabled = false;
        updateStatus.Text = GuiText.DownloadingUpdate;
        SetInteractive(false);
        try
        {
            var configuration = await new SyncConfigurationStore().LoadAsync(
                lifetimeCancellation.Token);
            await updates.LaunchUpdaterAsync(
                availableUpdate,
                configuration,
                lifetimeCancellation.Token);
            updateInProgress = true;
            updateStatus.Text = GuiText.InstallingUpdate;
            Close();
        }
        catch (OperationCanceledException) when (
            lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch
        {
            updateStatus.Text = GuiText.UpdateFailed;
            installUpdateButton.IsEnabled = true;
            postponeUpdateButton.IsEnabled = true;
            SetInteractive(true);
        }
    }

    private void PostponeUpdateClicked(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        availableUpdate = null;
        updateBanner.IsVisible = false;
    }

    private async void ConnectClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        if (agent is null)
        {
            return;
        }

        connectButton.IsEnabled = false;
        try
        {
            var flow = await agent.Connector.BeginDeviceAuthorizationAsync();
            connectionStatus.Text = GuiText.PairingCode(flow.Authorization.UserCode);
            TryOpenBrowser(
                flow.Authorization.VerificationUriComplete
                ?? flow.Authorization.VerificationUri);
            await agent.Connector.CompleteDeviceAuthorizationAsync(flow);
            await AgentPairingState.MarkPairedAsync();
            connected = true;
            connectionStatus.Text = GuiText.Connected;
            chooseFolderButton.IsEnabled = true;
            await EnsureBackgroundSyncAsync();
        }
        catch (CloudApiException)
        {
            connectionStatus.Text = GuiText.ConnectionFailed;
        }
        catch (Exception)
        {
            connectionStatus.Text = GuiText.ConnectionFailed;
        }
        finally
        {
            connectButton.IsEnabled = true;
        }
    }

    private async void ChooseFolderClicked(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        if (agent is null || rootMutationInProgress)
        {
            return;
        }

        var selected = await StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions
            {
                Title = GuiText.FolderPickerTitle,
                AllowMultiple = false,
            });
        var path = selected.FirstOrDefault()?.TryGetLocalPath();
        if (path is null)
        {
            return;
        }

        chooseFolderButton.IsEnabled = false;
        confirmFolderButton.IsEnabled = false;
        previewStatus.Text = GuiText.CheckingFolder;
        try
        {
            var preview = await agent.PreviewRootAsync(path);
            pendingFolder = path;
            previewStatus.Text = GuiText.PreviewReady(
                preview.FileCount,
                FormatBytes(preview.TotalBytes));
            confirmFolderButton.IsEnabled = true;
        }
        catch (Exception)
        {
            pendingFolder = null;
            previewStatus.Text = GuiText.FolderUnavailable;
        }
        finally
        {
            chooseFolderButton.IsEnabled = true;
        }
    }

    private async void ConfirmFolderClicked(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        if (agent is null || pendingFolder is null || rootMutationInProgress)
        {
            return;
        }

        confirmFolderButton.IsEnabled = false;
        try
        {
            await agent.AddRootAsync(pendingFolder);
            pendingFolder = null;
            previewStatus.Text = GuiText.ImportStarted;
            RefreshRoots();
            await EnsureBackgroundSyncAsync();
        }
        catch (Exception)
        {
            previewStatus.Text = GuiText.FolderAddFailed;
        }
    }

    private async void PauseClicked(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        if (agent is null)
        {
            return;
        }

        if (paused)
        {
            await agent.Connector.ResumeAsync();
            paused = false;
            pauseButton.Content = GuiText.PauseUploads;
        }
        else
        {
            await agent.Connector.PauseAsync();
            paused = true;
            pauseButton.Content = GuiText.ResumeUploads;
        }

        await RefreshTransferStatusAsync();
    }

    private async void RefreshStatus(object? sender, EventArgs eventArgs)
    {
        await RefreshTransferStatusAsync();
    }

    private async void RetryClicked(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        if (agent is null)
        {
            return;
        }

        retryButton.IsEnabled = false;
        await agent.Connector.RetryFailedAsync();
        await RefreshTransferStatusAsync();
        retryButton.IsEnabled = true;
    }

    private async Task RefreshTransferStatusAsync()
    {
        if (agent is null)
        {
            return;
        }

        try
        {
            var status = await agent.Connector.GetStatusAsync();
            transferStatus.Text = GuiText.TransferStatus(
                status.UploadingCount,
                status.PendingCount,
                status.FailedCount,
                status.CompletedCount);
        }
        catch (Exception)
        {
            transferStatus.Text = GuiText.TransferStatusUnavailable;
        }
    }

    private async Task RefreshConnectionAsync()
    {
        if (agent is null)
        {
            return;
        }

        connected = await agent.Connector.Client.HasCredentialsAsync();
        connectionStatus.Text = connected
            ? GuiText.Connected
            : GuiText.ConnectPrompt;
        chooseFolderButton.IsEnabled = connected;
    }

    private void RefreshRoots()
    {
        roots.Children.Clear();
        var configuredRoots = agent?.Configuration.Roots ?? [];
        if (configuredRoots.Count == 0)
        {
            roots.Children.Add(
                new Border
                {
                    Padding = new Thickness(14),
                    CornerRadius = new CornerRadius(10),
                    Background = Brush("#0D1424"),
                    BorderBrush = BorderColor,
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = GuiText.NoCaptureFolders,
                        Foreground = SecondaryText,
                        TextWrapping = TextWrapping.Wrap,
                    },
                });
            return;
        }

        foreach (var root in configuredRoots)
        {
            roots.Children.Add(BuildRootCard(root));
        }
    }

    private Control BuildRootCard(SyncRootConfiguration root)
    {
        var path = new TextBlock
        {
            Text = root.Path,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = PrimaryText,
            FontWeight = FontWeight.Medium,
        };
        var stopButton = new Button
        {
            Content = GuiText.StopSynchronizing,
            IsEnabled = interactiveEnabled && !rootMutationInProgress,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ConfigureButton(stopButton, danger: true);
        stopButton.Click += async (_, _) => await RemoveRootAsync(root.Id);
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
        };
        var details = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new Border
                {
                    Width = 32,
                    Height = 32,
                    CornerRadius = new CornerRadius(9),
                    Background = Brush("#1B2A52"),
                    Child = new TextBlock
                    {
                        Text = "↗",
                        Foreground = Accent,
                        FontSize = 16,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
                path,
            },
        };
        grid.Children.Add(details);
        Grid.SetColumn(stopButton, 1);
        grid.Children.Add(stopButton);
        return new Border
        {
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(11),
            Background = SurfaceRaised,
            BorderThickness = new Thickness(1),
            BorderBrush = BorderColor,
            Child = grid,
        };
    }

    private async Task RemoveRootAsync(string rootId)
    {
        if (agent is null || rootMutationInProgress)
        {
            return;
        }

        rootMutationInProgress = true;
        chooseFolderButton.IsEnabled = false;
        confirmFolderButton.IsEnabled = false;
        previewStatus.Text = GuiText.StoppingFolderSync;
        RefreshRoots();
        try
        {
            await agent.RemoveRootAsync(rootId);
            previewStatus.Text = GuiText.FolderSyncStopped;
            await EnsureBackgroundSyncAsync();
        }
        catch
        {
            previewStatus.Text = GuiText.FolderRemoveFailed;
        }
        finally
        {
            rootMutationInProgress = false;
            chooseFolderButton.IsEnabled = interactiveEnabled && connected;
            confirmFolderButton.IsEnabled =
                interactiveEnabled && pendingFolder is not null;
            RefreshRoots();
        }
    }

    private async Task EnsureBackgroundSyncAsync()
    {
        if (backgroundSync.RequiresInstalledApplication)
        {
            backgroundStatus.Text = GuiText.BackgroundMoveToApplications;
            return;
        }

        if (agent is null
            || !connected
            || agent.Configuration.Roots.Count == 0)
        {
            backgroundSyncReady = false;
            backgroundStatus.Text = GuiText.BackgroundWaiting;
            return;
        }

        backgroundStatus.Text = GuiText.BackgroundPreparing;
        try
        {
            await AgentPairingState.MarkPairedAsync(lifetimeCancellation.Token);
            var result = await backgroundSync.ConfigureAsync(
                lifetimeCancellation.Token);
            backgroundSyncReady =
                result.State == BackgroundSyncSetupState.Ready;
            backgroundStatus.Text = result.State switch
            {
                BackgroundSyncSetupState.Ready => GuiText.BackgroundReady,
                BackgroundSyncSetupState.RequiresInstalledApplication =>
                    GuiText.BackgroundMoveToApplications,
                BackgroundSyncSetupState.Unavailable =>
                    GuiText.BackgroundUnavailable,
                _ => GuiText.BackgroundSetupFailed,
            };
        }
        catch (OperationCanceledException) when (
            lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch
        {
            backgroundSyncReady = false;
            backgroundStatus.Text = GuiText.BackgroundSetupFailed;
        }
    }

    private async void ScanIntegrationsClicked(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        if (integrationSetupInProgress)
        {
            return;
        }

        await RefreshIntegrationsAsync();
    }

    private async void InstallAllIntegrationsClicked(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs eventArgs)
    {
        if (integrationSetupInProgress)
        {
            return;
        }

        var pending = detectedIntegrations
            .Where(integration => integration.CanInstall)
            .ToArray();
        if (pending.Length == 0)
        {
            return;
        }

        await InstallIntegrationsAsync(pending);
    }

    private async Task InstallIntegrationsAsync(
        IReadOnlyList<DesktopIntegration> pending)
    {
        if (integrationSetupInProgress)
        {
            return;
        }

        integrationSetupInProgress = true;
        SetIntegrationButtons(false);
        RenderIntegrations();
        integrationStatus.Text = GuiText.SettingUpApps;
        try
        {
            var results = new List<DesktopIntegration>(detectedIntegrations);
            foreach (var integration in pending)
            {
                var result = await integrationSetup.InstallAsync(
                    integration,
                    lifetimeCancellation.Token);
                ReplaceIntegration(results, result);
                detectedIntegrations = results;
                RenderIntegrations();
                integrationStatus.Text = GuiText.SettingUpApps;
            }

            await RefreshIntegrationsAsync(integrationLockHeld: true);
        }
        catch (OperationCanceledException) when (
            lifetimeCancellation.IsCancellationRequested)
        {
        }
        finally
        {
            integrationSetupInProgress = false;
            RenderIntegrations();
            SetIntegrationButtons(true);
        }
    }

    private async Task RefreshIntegrationsAsync(bool integrationLockHeld = false)
    {
        if (!integrationLockHeld && integrationSetupInProgress)
        {
            return;
        }

        var ownsIntegrationLock = !integrationLockHeld;
        if (ownsIntegrationLock)
        {
            integrationSetupInProgress = true;
        }

        SetIntegrationButtons(false);
        RenderIntegrations();
        integrationStatus.Text = GuiText.LookingForApps;
        var enableButtons = true;
        string? finalStatus = null;
        try
        {
            if (backgroundSync.RequiresInstalledApplication)
            {
                detectedIntegrations = [];
                enableButtons = false;
                finalStatus = GuiText.MoveToApplicationsBeforeSetup;
                return;
            }

            detectedIntegrations = await integrationSetup.DetectAsync(
                lifetimeCancellation.Token);
        }
        catch (OperationCanceledException) when (
            lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch
        {
            detectedIntegrations = [];
            finalStatus = GuiText.AppScanFailed;
        }
        finally
        {
            if (ownsIntegrationLock)
            {
                integrationSetupInProgress = false;
            }

            RenderIntegrations();
            if (finalStatus is not null)
            {
                integrationStatus.Text = finalStatus;
            }

            SetIntegrationButtons(enableButtons);
        }
    }

    private void RenderIntegrations()
    {
        integrationList.Children.Clear();
        if (detectedIntegrations.Count == 0)
        {
            integrationStatus.Text = GuiText.NoAppsFound;
            installAllIntegrationsButton.IsVisible = false;
            return;
        }

        integrationStatus.Text = GuiText.AppsFound;
        foreach (var integration in detectedIntegrations)
        {
            integrationList.Children.Add(BuildIntegrationCard(integration));
        }

        installAllIntegrationsButton.IsVisible = detectedIntegrations.Any(
            integration => integration.CanInstall);
    }

    private Control BuildIntegrationCard(DesktopIntegration integration)
    {
        var details = new StackPanel
        {
            Spacing = 7,
            Children =
            {
                new TextBlock
                {
                    Text = integration.Name,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = PrimaryText,
                    FontSize = 15,
                },
                IntegrationStateRow(integration),
            },
        };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
        };
        grid.Children.Add(details);
        if (integration.CanInstall)
        {
            var installButton = new Button
            {
                Content = integration.State == DesktopIntegrationState.Error
                    ? GuiText.Retry
                    : GuiText.Setup,
                IsEnabled = !integrationSetupInProgress,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
            };
            ConfigureButton(installButton, primary: true);
            installButton.Click += async (_, _) =>
            {
                if (integrationSetupInProgress)
                {
                    return;
                }

                integrationSetupInProgress = true;
                SetIntegrationButtons(false);
                RenderIntegrations();
                integrationStatus.Text = GuiText.SettingUp(integration.Name);
                try
                {
                    var result = await integrationSetup.InstallAsync(
                        integration,
                        lifetimeCancellation.Token);
                    var items = detectedIntegrations.ToList();
                    ReplaceIntegration(items, result);
                    detectedIntegrations = items;
                    RenderIntegrations();
                    if (result.State == DesktopIntegrationState.Installed)
                    {
                        await RefreshIntegrationsAsync(integrationLockHeld: true);
                    }
                }
                catch (OperationCanceledException) when (
                    lifetimeCancellation.IsCancellationRequested)
                {
                }
                finally
                {
                    integrationSetupInProgress = false;
                    RenderIntegrations();
                    SetIntegrationButtons(true);
                }
            };
            Grid.SetColumn(installButton, 1);
            grid.Children.Add(installButton);
        }

        return new Border
        {
            Padding = new Thickness(15),
            CornerRadius = new CornerRadius(11),
            Background = SurfaceRaised,
            BorderThickness = new Thickness(1),
            BorderBrush = BorderColor,
            Child = grid,
        };
    }

    private static Grid IntegrationStateRow(DesktopIntegration integration)
    {
        var summary = new TextBlock
        {
            Text = integration.Summary,
            TextWrapping = TextWrapping.Wrap,
            Foreground = SecondaryText,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 0, 0),
        };
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
        };
        row.Children.Add(StateBadge(integration.State));
        Grid.SetColumn(summary, 1);
        row.Children.Add(summary);
        return row;
    }

    private static Border StateBadge(DesktopIntegrationState state)
    {
        var (foreground, background) = state switch
        {
            DesktopIntegrationState.Installed =>
                (Success, Brush("#123329")),
            DesktopIntegrationState.Error =>
                (Danger, Brush("#3A1C28")),
            DesktopIntegrationState.Detected =>
                (Warning, Brush("#332A16")),
            _ =>
                (SecondaryText, Brush("#20283A")),
        };
        return new Border
        {
            Padding = new Thickness(8, 3),
            CornerRadius = new CornerRadius(12),
            Background = background,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = StateLabel(state),
                Foreground = foreground,
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
            },
        };
    }

    private void SetIntegrationButtons(bool enabled)
    {
        var available = enabled && !integrationSetupInProgress;
        scanIntegrationsButton.IsEnabled = available;
        installAllIntegrationsButton.IsEnabled = available;
    }

    private static string StateLabel(DesktopIntegrationState state) =>
        state switch
        {
            DesktopIntegrationState.Detected => GuiText.StateDetected,
            DesktopIntegrationState.Installed => GuiText.StateInstalled,
            DesktopIntegrationState.Error => GuiText.StateError,
            _ => GuiText.StateUnknown,
        };

    private static void ReplaceIntegration(
        IList<DesktopIntegration> integrations,
        DesktopIntegration replacement)
    {
        var index = integrations
            .Select((integration, position) => (integration, position))
            .FirstOrDefault(
                item => string.Equals(
                    item.integration.Id,
                    replacement.Id,
                    StringComparison.OrdinalIgnoreCase))
            .position;
        if (index >= 0
            && index < integrations.Count
            && string.Equals(
                integrations[index].Id,
                replacement.Id,
                StringComparison.OrdinalIgnoreCase))
        {
            integrations[index] = replacement;
        }
        else
        {
            integrations.Add(replacement);
        }
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs eventArgs)
    {
        if (closeAllowed)
        {
            return;
        }

        eventArgs.Cancel = true;
        if (closeInProgress)
        {
            return;
        }

        closeInProgress = true;
        backgroundErrorBanner.IsVisible = false;
        statusTimer.Stop();
        updateTimer.Stop();
        SetInteractive(false);
        var agentStopped = agent is null;
        if (agent is not null)
        {
            try
            {
                await agent.DisposeAsync();
                agentStopped = true;
            }
            catch
            {
                agentStopped = false;
            }
            finally
            {
                agent = null;
            }
        }

        var backgroundStarted = updateInProgress || !backgroundSyncReady;
        if (!updateInProgress && backgroundSyncReady && agentStopped)
        {
            backgroundStatus.Text = GuiText.BackgroundStarting;
            using var startTimeout = new CancellationTokenSource(
                TimeSpan.FromSeconds(25));
            try
            {
                backgroundStarted = await backgroundSync.StartAsync(
                    startTimeout.Token);
            }
            catch
            {
                backgroundStarted = false;
            }
        }

        if (!agentStopped || !backgroundStarted)
        {
            ShowBackgroundStartFailure();
            await RestoreInteractiveAgentAsync();
            closeInProgress = false;
            return;
        }

        lifetimeCancellation.Cancel();
        lifetimeCancellation.Dispose();
        closeAllowed = true;
        Close();
    }

    private void ShowBackgroundStartFailure()
    {
        backgroundStatus.Text = GuiText.BackgroundStartFailed;
        backgroundErrorText.Text = GuiText.BackgroundStartFailed;
        backgroundErrorBanner.IsVisible = true;
        backgroundErrorBanner.BringIntoView();
        Activate();
    }

    private async Task RestoreInteractiveAgentAsync()
    {
        SyncAgentHost? restoredAgent = null;
        try
        {
            using var restoreTimeout = new CancellationTokenSource(
                TimeSpan.FromSeconds(35));
            var stopResult = await backgroundSync.StopForInteractiveUseAsync(
                restoreTimeout.Token);
            backgroundSyncReady =
                backgroundSyncReady || stopResult.WasConfigured;
            if (!stopResult.EngineAvailable)
            {
                return;
            }

            var configuration = await new SyncConfigurationStore().LoadAsync(
                restoreTimeout.Token);
            restoredAgent = await SyncAgentHost.CreateAsync(
                credentialStore: CredentialStore(configuration),
                logger: new ConsoleConnectorLogger(),
                cancellationToken: restoreTimeout.Token);
            await restoredAgent.StartAsync(restoreTimeout.Token);
            agent = restoredAgent;
            restoredAgent = null;
            await RefreshConnectionAsync();
            RefreshRoots();
            await RefreshTransferStatusAsync();
            statusTimer.Start();
            SetInteractive(true);
        }
        catch
        {
            var failedAgent = agent;
            agent = null;
            if (failedAgent is not null)
            {
                try
                {
                    await failedAgent.DisposeAsync();
                }
                catch
                {
                }
            }
        }
        finally
        {
            if (restoredAgent is not null)
            {
                try
                {
                    await restoredAgent.DisposeAsync();
                }
                catch
                {
                }
            }
        }
    }

    private void SetInteractive(bool enabled)
    {
        interactiveEnabled = enabled;
        connectButton.IsEnabled = enabled;
        chooseFolderButton.IsEnabled =
            enabled && connected && !rootMutationInProgress;
        confirmFolderButton.IsEnabled =
            enabled && pendingFolder is not null && !rootMutationInProgress;
        SetIntegrationButtons(enabled);
        pauseButton.IsEnabled = enabled;
        retryButton.IsEnabled = enabled;
        RefreshRoots();
    }

    private static ISecureCredentialStore CredentialStore(
        SyncAgentConfiguration configuration)
    {
        var credentialFile = Environment.GetEnvironmentVariable(
            "ASTRONOMY_CLOUD_CREDENTIAL_FILE");
        if (configuration.ConnectionType == ConnectorConnectionType.Docker
            || !string.IsNullOrWhiteSpace(credentialFile))
        {
            return new EnvironmentSeededCredentialStore(
                new RestrictedFileCredentialStore(
                    credentialFile
                    ?? Path.Combine(AgentPaths.StateDirectory, "credentials.json")));
        }

        return new PlatformSecureCredentialStore();
    }

    private static string FormatBytes(long bytes)
    {
        var units = GuiText.FileSizeUnits;
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1000 && unit + 1 < units.Count)
        {
            value /= 1000;
            unit++;
        }

        return GuiText.FormatFileSize(value, units[unit]);
    }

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
}
