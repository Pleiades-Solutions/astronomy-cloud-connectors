using System.ComponentModel;
using System.Diagnostics;
using AstronomyCloud.ConnectorCore;
using AstronomyCloud.SyncAgent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AstronomyCloud.Sync.Gui;

public sealed class MainWindow : Window
{
    private readonly TextBlock connectionStatus = new();
    private readonly TextBlock integrationStatus = new();
    private readonly TextBlock transferStatus = new();
    private readonly TextBlock previewStatus = new();
    private readonly TextBlock backgroundStatus = new();
    private readonly TextBlock backgroundErrorText = new();
    private readonly Border backgroundErrorBanner = new() { IsVisible = false };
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
    private readonly DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DesktopIntegrationSetup integrationSetup = new();
    private readonly BackgroundSyncManager backgroundSync = new();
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

    public MainWindow()
    {
        Title = GuiText.AppName;
        Width = 820;
        Height = 760;
        MinWidth = 620;
        MinHeight = 480;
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
        statusTimer.Tick += RefreshStatus;
    }

    private Control BuildContent()
    {
        var panel = new StackPanel
        {
            Margin = new Thickness(28),
            Spacing = 14,
        };
        panel.Children.Add(
            new TextBlock
            {
                Text = GuiText.AppName,
                FontSize = 28,
                FontWeight = Avalonia.Media.FontWeight.SemiBold,
            });
        panel.Children.Add(
            new TextBlock
            {
                Text = GuiText.Intro,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Opacity = 0.75,
            });
        panel.Children.Add(
            new Border
            {
                Padding = new Thickness(12),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = Avalonia.Media.Brushes.Gray,
                Child = new TextBlock
                {
                    Text = GuiText.AdditiveSafety,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                },
            });
        backgroundErrorText.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        backgroundErrorBanner.Padding = new Thickness(12);
        backgroundErrorBanner.CornerRadius = new CornerRadius(8);
        backgroundErrorBanner.BorderThickness = new Thickness(2);
        backgroundErrorBanner.BorderBrush = Avalonia.Media.Brushes.IndianRed;
        backgroundErrorBanner.Child = backgroundErrorText;
        panel.Children.Add(backgroundErrorBanner);
        panel.Children.Add(SectionTitle(GuiText.AccountStep));
        panel.Children.Add(connectionStatus);
        panel.Children.Add(connectButton);
        panel.Children.Add(SectionTitle(GuiText.SoftwareStep));
        integrationStatus.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        panel.Children.Add(integrationStatus);
        panel.Children.Add(integrationList);
        panel.Children.Add(
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                Children =
                {
                    installAllIntegrationsButton,
                    scanIntegrationsButton,
                },
            });
        panel.Children.Add(SectionTitle(GuiText.FolderStep));
        roots.MinHeight = 110;
        panel.Children.Add(roots);
        panel.Children.Add(
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                Children =
                {
                    chooseFolderButton,
                    confirmFolderButton,
                },
            });
        previewStatus.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        panel.Children.Add(previewStatus);
        panel.Children.Add(SectionTitle(GuiText.BackgroundStep));
        backgroundStatus.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        panel.Children.Add(backgroundStatus);
        panel.Children.Add(SectionTitle(GuiText.ImportsStep));
        panel.Children.Add(transferStatus);
        panel.Children.Add(
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                Children =
                {
                    pauseButton,
                    retryButton,
                },
            });
        return new ScrollViewer { Content = panel };
    }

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
                new TextBlock
                {
                    Text = GuiText.NoCaptureFolders,
                    Opacity = 0.75,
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
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var stopButton = new Button
        {
            Content = GuiText.StopSynchronizing,
            IsEnabled = interactiveEnabled && !rootMutationInProgress,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        stopButton.Click += async (_, _) => await RemoveRootAsync(root.Id);
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
        };
        grid.Children.Add(path);
        Grid.SetColumn(stopButton, 1);
        grid.Children.Add(stopButton);
        return new Border
        {
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = Avalonia.Media.Brushes.Gray,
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
            Spacing = 2,
            Children =
            {
                new TextBlock
                {
                    Text = integration.Name,
                    FontWeight = Avalonia.Media.FontWeight.SemiBold,
                },
                new TextBlock
                {
                    Text = $"{StateLabel(integration.State)} — {integration.Summary}",
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Opacity = 0.75,
                },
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
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = Avalonia.Media.Brushes.Gray,
            Child = grid,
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

        var backgroundStarted = !backgroundSyncReady;
        if (backgroundSyncReady && agentStopped)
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

    private static TextBlock SectionTitle(string text) =>
        new()
        {
            Text = text,
            FontSize = 18,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
            Margin = new Thickness(0, 8, 0, 0),
        };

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
