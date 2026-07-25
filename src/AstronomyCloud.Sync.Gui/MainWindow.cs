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
    private readonly TextBlock transferStatus = new();
    private readonly TextBlock previewStatus = new();
    private readonly ListBox roots = new();
    private readonly Button connectButton = new() { Content = "Connect Astronomy Cloud" };
    private readonly Button chooseFolderButton = new() { Content = "Choose folder" };
    private readonly Button confirmFolderButton = new()
    {
        Content = "Add and synchronize",
        IsEnabled = false,
    };
    private readonly Button pauseButton = new() { Content = "Pause uploads" };
    private readonly Button retryButton = new() { Content = "Retry failed uploads" };
    private readonly DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private SyncAgentHost? agent;
    private string? pendingFolder;
    private bool paused;

    public MainWindow()
    {
        Title = "Astronomy Cloud Sync";
        Width = 760;
        Height = 620;
        MinWidth = 620;
        MinHeight = 480;
        Content = BuildContent();
        Opened += OnOpened;
        Closing += OnClosing;
        connectButton.Click += ConnectClicked;
        chooseFolderButton.Click += ChooseFolderClicked;
        confirmFolderButton.Click += ConfirmFolderClicked;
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
                Text = "Astronomy Cloud Sync",
                FontSize = 28,
                FontWeight = Avalonia.Media.FontWeight.SemiBold,
            });
        panel.Children.Add(
            new TextBlock
            {
                Text = "Additive folder synchronization. Local and Cloud deletions are never propagated.",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Opacity = 0.75,
            });
        panel.Children.Add(SectionTitle("Connection"));
        panel.Children.Add(connectionStatus);
        panel.Children.Add(connectButton);
        panel.Children.Add(SectionTitle("Folders"));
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
        panel.Children.Add(SectionTitle("Transfers"));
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
        connectionStatus.Text = "Loading…";
        try
        {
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
        }
        catch (SyncAgentAlreadyRunningException)
        {
            await RefreshConnectionAsync();
            RefreshRoots();
            await RefreshTransferStatusAsync();
            connectionStatus.Text =
                "Background synchronization is already active for this user. Stop it before changing folders or reconnecting.";
            statusTimer.Start();
            connectButton.IsEnabled = false;
            chooseFolderButton.IsEnabled = false;
            pauseButton.IsEnabled = false;
            retryButton.IsEnabled = true;
        }
        catch (Exception)
        {
            connectionStatus.Text = "The sync agent could not start.";
            chooseFolderButton.IsEnabled = false;
            pauseButton.IsEnabled = false;
            connectButton.IsEnabled = true;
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
            connectionStatus.Text =
                $"Enter code {flow.Authorization.UserCode} in your browser.";
            TryOpenBrowser(
                flow.Authorization.VerificationUriComplete
                ?? flow.Authorization.VerificationUri);
            await agent.Connector.CompleteDeviceAuthorizationAsync(flow);
            await AgentPairingState.MarkPairedAsync();
            connectionStatus.Text = "Connected to Astronomy Cloud.";
        }
        catch (CloudApiException exception)
        {
            connectionStatus.Text =
                $"Connection failed ({exception.Code ?? ((int)exception.StatusCode).ToString()}).";
        }
        catch (Exception)
        {
            connectionStatus.Text = "Connection failed.";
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
        if (agent is null)
        {
            return;
        }

        var selected = await StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions
            {
                Title = "Choose an astronomy capture folder",
                AllowMultiple = false,
            });
        var path = selected.FirstOrDefault()?.TryGetLocalPath();
        if (path is null)
        {
            return;
        }

        chooseFolderButton.IsEnabled = false;
        confirmFolderButton.IsEnabled = false;
        previewStatus.Text = "Scanning the existing files…";
        try
        {
            var preview = await agent.PreviewRootAsync(path);
            pendingFolder = path;
            previewStatus.Text =
                $"Historical import preview: {preview.FileCount:N0} files, {FormatBytes(preview.TotalBytes)}. Review this volume before enabling sync.";
            confirmFolderButton.IsEnabled = true;
        }
        catch (Exception)
        {
            pendingFolder = null;
            previewStatus.Text =
                "This folder cannot be synchronized. Check access, symbolic links, and overlapping roots.";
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
        if (agent is null || pendingFolder is null)
        {
            return;
        }

        confirmFolderButton.IsEnabled = false;
        try
        {
            await agent.AddRootAsync(pendingFolder);
            pendingFolder = null;
            previewStatus.Text =
                "Folder added. Existing stable files and future captures will be imported.";
            RefreshRoots();
        }
        catch (Exception)
        {
            previewStatus.Text = "The folder could not be added.";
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
            pauseButton.Content = "Pause uploads";
        }
        else
        {
            await agent.Connector.PauseAsync();
            paused = true;
            pauseButton.Content = "Resume uploads";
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
            transferStatus.Text =
                $"{status.UploadingCount} uploading · {status.PendingCount} pending · {status.FailedCount} failed · {status.CompletedCount} completed";
        }
        catch (Exception)
        {
            transferStatus.Text = "Transfer status unavailable.";
        }
    }

    private async Task RefreshConnectionAsync()
    {
        if (agent is null)
        {
            return;
        }

        connectionStatus.Text = await agent.Connector.Client.HasCredentialsAsync()
            ? "Connected to Astronomy Cloud."
            : "Not connected.";
    }

    private void RefreshRoots()
    {
        roots.ItemsSource = agent?.Configuration.Roots
            .Select(root => root.Path)
            .ToArray()
            ?? [];
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs eventArgs)
    {
        statusTimer.Stop();
        if (agent is not null)
        {
            await agent.DisposeAsync();
            agent = null;
        }
    }

    private void SetInteractive(bool enabled)
    {
        connectButton.IsEnabled = enabled;
        chooseFolderButton.IsEnabled = enabled;
        pauseButton.IsEnabled = enabled;
        retryButton.IsEnabled = enabled;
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
