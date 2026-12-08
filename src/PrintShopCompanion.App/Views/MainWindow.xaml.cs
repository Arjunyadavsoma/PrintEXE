namespace PrintShopCompanion.App.Views;

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Extensions.DependencyInjection;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.App.Tray;
using PrintShopCompanion.App.ViewModels;
using PrintShopCompanion.Core.Contracts;

public partial class MainWindow : Window
{
    private readonly IServiceProvider _services;
    private readonly INavigationService _nav;
    private readonly MainViewModel _shell;
    private IUpdateService? _updateService;

    // Guards against the user double-clicking "Update Now" and triggering
    // multiple concurrent downloads. The log showed 6 download attempts in
    // 13 seconds, which means the button was clicked 6 times.
    private bool _updateInProgress;

    public MainWindow(IServiceProvider services, INavigationService nav, MainViewModel shell)
    {
        _services = services;
        _nav = nav;
        _shell = shell;
        InitializeComponent();

        // Read the version from the assembly so the sidebar label and
        // startup log always reflect the actually-running build, not a
        // hardcoded literal.
        VersionLabel.Text = AppVersion.Prefixed;

        // Shell wiring (v1.0.4): the persistent top bar + status strip are
        // driven by the shell view-model. Attach on first Loaded, mirror
        // every property change onto the named elements, detach on close.
        _shell.PropertyChanged += OnShellPropertyChanged;
        Loaded += (_, _) => _shell.Attach();
        ApplyShellSnapshot();

        _nav.ViewChanged += OnViewChanged;
        OnViewChanged();

        // CRITICAL: App.xaml sets ShutdownMode="OnExplicitShutdown" so the
        // process keeps running when the window closes (intentional — the
        // tray icon keeps the app alive). But this means clicking the X
        // button just hides the window without releasing the single-instance
        // mutex. The next launch hits "Another instance is already running"
        // and the user has to kill the process from Task Manager.
        //
        // Fix: wire the Closing event. When the user clicks X:
        //   - If MinimizeToTrayOnClose is true (the App option), minimize to
        //     tray instead of shutting down. This is the "app lives in tray"
        //     behavior some users want.
        //   - Otherwise, call Application.Shutdown() so OnExit fires, the
        //     mutex is released, and the process exits cleanly. The user
        //     can immediately relaunch.
        //
        // The default is to shut down — this fixes the "cannot reopen after
        // closing" bug. Users who want tray behavior can enable it in
        // Settings → Application → Minimize to tray on close.
        Closing += OnMainWindowClosing;
    }

    // ── Shell (top bar + status strip) ─────────────────────────────────────

    /// <summary>Push the current shell-VM snapshot onto the named elements once.</summary>
    private void ApplyShellSnapshot()
    {
        TopBarShopName.Text = _shell.ShopName ?? "PrintShop";
        ConnectionText.Text = _shell.ConnectionText;
        ConnectionDot.Fill = _shell.IsCloudConnected
            ? TryFindResource("SuccessBrush") as Brush ?? Brushes.SeaGreen
            : TryFindResource("TextSubtleBrush") as Brush ?? Brushes.Gray;
        AgentStatusText.Text = _shell.AgentStatusText;
        SyncStatusText.Text = _shell.SyncStatusText;
        StatusCloudDot.Fill = ConnectionDot.Fill;
        StatusAgent.Text = _shell.AgentStatusText;
        StatusPrinter.Text = _shell.ActivePrinterText;
        StatusPending.Text = _shell.PendingJobsText;
        StatusLastSync.Text = _shell.LastSyncText == "—" ? "Last sync —" : $"Last sync {_shell.LastSyncText}";
        TopBarUserInitial.Text = _shell.UserInitial;
        TopBarUserName.Text = _shell.UserLabel;
        TopBarUserSub.Text = _shell.UserSubtitle;
        UserInitial.Text = _shell.UserInitial;
        UserLabel.Text = _shell.UserLabel;
        UserSubtitle.Text = _shell.UserSubtitle;
        UpdateNotificationBadge();
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => OnShellPropertyChanged(sender, e));
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(MainViewModel.ShopName):
                TopBarShopName.Text = _shell.ShopName ?? "PrintShop";
                break;
            case nameof(MainViewModel.IsCloudConnected):
            case nameof(MainViewModel.ConnectionText):
                ConnectionText.Text = _shell.ConnectionText;
                ConnectionDot.Fill = _shell.IsCloudConnected
                    ? TryFindResource("SuccessBrush") as Brush ?? Brushes.SeaGreen
                    : TryFindResource("TextSubtleBrush") as Brush ?? Brushes.Gray;
                StatusCloudDot.Fill = ConnectionDot.Fill;
                break;
            case nameof(MainViewModel.AgentStatusText):
                AgentStatusText.Text = _shell.AgentStatusText;
                StatusAgent.Text = _shell.AgentStatusText;
                break;
            case nameof(MainViewModel.SyncStatusText):
                SyncStatusText.Text = _shell.SyncStatusText;
                break;
            case nameof(MainViewModel.LastSyncText):
                StatusLastSync.Text = _shell.LastSyncText == "—" ? "Last sync —" : $"Last sync {_shell.LastSyncText}";
                break;
            case nameof(MainViewModel.ActivePrinterText):
                StatusPrinter.Text = _shell.ActivePrinterText;
                break;
            case nameof(MainViewModel.PendingJobsText):
                StatusPending.Text = _shell.PendingJobsText;
                break;
            case nameof(MainViewModel.UserInitial):
            case nameof(MainViewModel.UserLabel):
            case nameof(MainViewModel.UserSubtitle):
                TopBarUserInitial.Text = _shell.UserInitial;
                TopBarUserName.Text = _shell.UserLabel;
                TopBarUserSub.Text = _shell.UserSubtitle;
                UserInitial.Text = _shell.UserInitial;
                UserLabel.Text = _shell.UserLabel;
                UserSubtitle.Text = _shell.UserSubtitle;
                break;
            case nameof(MainViewModel.UnreadNotifications):
                UpdateNotificationBadge();
                break;
        }
    }

    private void UpdateNotificationBadge()
    {
        var unread = _shell.UnreadNotifications;
        NotificationBadgeText.Text = unread > 99 ? "99+" : unread.ToString();
        NotificationBadge.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NotificationsBell_Click(object sender, RoutedEventArgs e)
    {
        _nav.NavigateTo("Notifications");
    }

    private void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        // Detach the shell's live sources before anything else so late
        // property changes can't hit a disposed window.
        try { _shell.Detach(); }
        catch { /* never block a close */ }

        // Read the MinimizeToTrayOnClose option from the App options.
        // Default is false (close = exit), which fixes the "cannot reopen"
        // bug. If the user opts in, close = minimize to tray.
        try
        {
            var opts = _services.GetService<Microsoft.Extensions.Options.IOptionsMonitor<PrintShopCompanion.Core.Options.AppOptions>>();
            if (opts?.CurrentValue?.MinimizeToTrayOnClose == true)
            {
                // Minimize to tray instead of closing.
                e.Cancel = true;
                Hide();
                var tray = _services.GetService<TrayIconHost>();
                tray?.ShowBalloon("PrintShop Companion",
                    "Still running in the background. Click the tray icon to reopen.",
                    PrintShopCompanion.App.Services.NotificationService.Severity.Success);
                return;
            }
        }
        catch
        {
            // If option-reading fails, fall through to the default (close =
            // exit). Don't keep the user's window stuck open.
        }

        // Default: actually shut down the app so the mutex is released and
        // the user can reopen immediately.
        // We DON'T cancel the close — the window will close, but because
        // ShutdownMode is OnExplicitShutdown, the process would stay alive.
        // So we explicitly call Shutdown() here, which fires OnExit, which
        // releases the mutex.
        System.Windows.Application.Current.Shutdown();
    }

    private void OnViewChanged()
    {
        var current = _nav.CurrentView;

        // Show/hide sidebar + shell chrome based on view. Login is the only
        // full-screen pre-auth surface; everything else (including the
        // in-shell Device Link page) keeps the top bar + status strip.
        if (current == "Login")
        {
            SidebarCol.Width = new GridLength(0);
            Sidebar.Visibility = Visibility.Collapsed;
            TopBar.Visibility = Visibility.Collapsed;
            StatusStrip.Visibility = Visibility.Collapsed;
        }
        else
        {
            SidebarCol.Width = new GridLength(232);
            Sidebar.Visibility = Visibility.Visible;
            TopBar.Visibility = Visibility.Visible;
            StatusStrip.Visibility = Visibility.Visible;
        }

        // Highlight the active nav button (and demote the rest). OrderDetails
        // is reached FROM Orders — keep the Orders rail item highlighted.
        //
        // v0.7.18 CRASH FIX: this line still referenced the style keys
        // "NavItem"/"NavItemActive" that the v0.7.15 UI revamp renamed to
        // "NavRailItem"/"NavRailItemActive" (MainWindow.xaml line 49+ +
        // Themes/Components.xaml). FindResource threw
        // ResourceReferenceKeyNotFoundException on the missing key, and the
        // TryFindResource/UnsetValue variant produced the companion crash
        // "Unable to cast object of type 'MS.Internal.NamedObject' to type
        // 'System.Windows.Style'" — both killed the app ON STARTUP (this
        // method runs from the constructor). Two layers of defense now:
        //   1. Use the style keys that actually exist.
        //   2. TryFindResource + `is Style` — a missing or non-style resource
        //      (WPF returns the UnsetValue sentinel object) leaves the
        //      button's XAML-assigned style in place instead of crashing.
        var navHighlight = current switch
        {
            "OrderDetails" => "Orders",
            // v1.2.0 consolidation: these pages stay reachable but highlight
            // their parent destination (device jobs → Print Queue; sync +
            // diagnostics → Settings).
            "PrintJobs" => "PrintQueue",
            "SyncCenter" or "Diagnostics" or "Help" => "Settings",
            _ => current,
        };
        foreach (var name in new[]
                 {
                     "Overview", "PrintQueue", "Orders", "Printers", "Devices",
                     "Notifications", "Settings",
                 })
        {
            var btn = FindName("Nav" + name) as Button;
            if (btn == null) continue;
            var isActive = name == navHighlight;
            if (TryFindResource(isActive ? "NavRailItemActive" : "NavRailItem") is Style navStyle)
            {
                btn.Style = navStyle;
            }
        }

        // Show the right view. OrderDetails consumes the navigation parameter
        // (the order id) BEFORE its Loaded handler fires LoadAsync.
        if (current == "OrderDetails")
        {
            var detailsVm = _services.GetRequiredService<OrderDetailsViewModel>();
            detailsVm.OrderId = _nav.CurrentParam as string;
            ContentArea.Content = _services.GetRequiredService<OrderDetailsView>();
            // The view resolves its own VM from DI; handing it the VM we
            // parameterised keeps id/VM/view consistent.
            var view = (OrderDetailsView)ContentArea.Content;
            view.AttachViewModel(detailsVm);
            return;
        }

        ContentArea.Content = current switch
        {
            "Login" => _services.GetRequiredService<LoginView>(),
            "Overview" => _services.GetRequiredService<OverviewView>(),
            "Orders" => _services.GetRequiredService<OrdersView>(),
            // "Print Queue" = the live CLOUD queue board (shop-wide task
            // board from GET /shop/queue + server-confirmed operations).
            "PrintQueue" => _services.GetRequiredService<CloudQueueView>(),
            // "Print Jobs" = this device's local execution queue (download →
            // verify → print → report), previously the "Print Queue" page.
            "PrintJobs" => _services.GetRequiredService<PrintQueueView>(),
            "Printers" => _services.GetRequiredService<PrintersView>(),
            "Devices" => _services.GetRequiredService<DevicesView>(),
            "Notifications" => _services.GetRequiredService<NotificationsView>(),
            "SyncCenter" => _services.GetRequiredService<SyncCenterView>(),
            "Diagnostics" => _services.GetRequiredService<DiagnosticsView>(),
            "DeviceLink" => _services.GetRequiredService<DeviceLinkView>(),
            "Settings" => _services.GetRequiredService<SettingsView>(),
            "Help" => _services.GetRequiredService<HelpView>(),
            _ => _services.GetRequiredService<OverviewView>()
        };
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string s) _nav.NavigateTo(s);
    }

    private async void Logout_Click(object sender, RoutedEventArgs e)
    {
        // Sign out of the shopkeeper session AND clear the persisted session
        // from the credential bundle. The previous code only cleared the
        // in-memory session — the DPAPI file kept the old session, so the next
        // launch auto-restored it and the user appeared logged in again
        // without ever signing in (the "app opens showing orders" bug).
        // The device pairing token (if present) is deliberately KEPT: pairing
        // is a device-level grant, not a user session.
        try
        {
            var backend = _services.GetService<IShopBackend>();
            if (backend != null) await backend.SignOutAsync();

            var store = _services.GetService<ICredentialStore>();
            if (store != null)
            {
                var creds = await store.LoadAsync();
                var cleared = creds is null
                    ? new PrintShopCompanion.Core.Models.StoredCredentials { Session = null }
                    : creds with { Session = null };
                await store.SaveAsync(cleared);
            }
        }
        catch (System.Exception ex)
        {
            Serilog.Log.Warning(ex, "Logout: clearing the persisted session failed (non-fatal)");
        }
        _nav.NavigateTo("Login");
    }

    public void ShowUpdateBanner(IUpdateService updateService)
    {
        _updateService = updateService;
        UpdateBannerState(UpdateState.Available, $"A new version is available — v{updateService.CurrentVersion} → v{updateService.LatestVersion}");
        UpdateBanner.Visibility = Visibility.Visible;

        // Subscribe to state changes so the banner updates live as the
        // install progresses through Downloading -> Verifying -> Extracting
        // -> Installing -> Restarting.
        updateService.StateChanged += OnUpdateStateChanged;
    }

    private void OnUpdateStateChanged(UpdateState state)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => OnUpdateStateChanged(state));
            return;
        }
        UpdateBannerState(state, StateToLabel(state));
    }

    private static string StateToLabel(UpdateState state) => state switch
    {
        UpdateState.Idle => "Update check idle",
        UpdateState.Checking => "Checking for updates...",
        UpdateState.Available => "A new version is available",
        UpdateState.Downloading => "Downloading update...",
        UpdateState.Verifying => "Verifying download integrity...",
        UpdateState.Extracting => "Extracting files...",
        UpdateState.Installing => "Installing update...",
        UpdateState.Restarting => "Restarting...",
        UpdateState.UpToDate => "You're up to date",
        UpdateState.Failed => "Update failed — click Update Now to retry",
        _ => state.ToString()
    };

    private void UpdateBannerState(UpdateState state, string label)
    {
        UpdateText.Text = label;
        // Show progress bar for the in-flight states
        var showProgress = state is UpdateState.Downloading or UpdateState.Verifying
            or UpdateState.Extracting or UpdateState.Installing or UpdateState.Restarting;
        UpdateProgress.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgressText.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;

        // Update button label
        UpdateButton.Content = state switch
        {
            UpdateState.Downloading => "Downloading...",
            UpdateState.Verifying => "Verifying...",
            UpdateState.Extracting => "Extracting...",
            UpdateState.Installing => "Installing...",
            UpdateState.Restarting => "Restarting...",
            UpdateState.Failed => "Retry",
            _ => "Update Now"
        };
        UpdateButton.IsEnabled = state is UpdateState.Available or UpdateState.Failed;

        // Color the state icon
        UpdateStateIcon.Foreground = state switch
        {
            UpdateState.Downloading or UpdateState.Verifying or UpdateState.Extracting
                => new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06)),
            UpdateState.Installing or UpdateState.Restarting
                => new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06)),
            UpdateState.Failed
                => new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)),
            _
                => new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06))
        };
    }

    private void UpdateDismiss_Click(object sender, RoutedEventArgs e)
    {
        // Hide the banner. The next time the app checks for updates (on
        // restart), the banner will reappear if a new version is still
        // available.
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_updateService == null) return;

        // Hard guard — even if the user mashes the button, only one install
        // can run at a time.
        if (_updateInProgress) return;
        _updateInProgress = true;
        UpdateButton.IsEnabled = false;
        UpdateButton.Content = "Preparing...";
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateProgressText.Visibility = Visibility.Visible;
        UpdateProgressText.Text = "Starting download...";

        var progress = new Progress<int>(p =>
        {
            if (!Dispatcher.CheckAccess())
                Dispatcher.Invoke(() => UpdateProgressUI(p));
            else
                UpdateProgressUI(p);
        });

        try
        {
            await _updateService.InstallUpdateAsync(progress);
            // The install method calls Shutdown() at the end. If we somehow
            // reach here, the shutdown was deferred — fall through.
        }
        catch (System.Exception ex)
        {
            MessageBox.Show($"Update failed: {ex.Message}\n\nYou can download the latest version manually from:\nhttps://github.com/Arjunyadavsoma/PrintEXE/releases/latest",
                "Update failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            // Reset state so the user can try again later
            _updateInProgress = false;
            UpdateButton.IsEnabled = true;
            UpdateButton.Content = "Update Now";
            UpdateProgress.Visibility = Visibility.Collapsed;
            UpdateProgressText.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateProgressUI(int percent)
    {
        UpdateProgress.Value = percent;
        UpdateProgressText.Text = percent switch
        {
            < 10 => "Connecting to GitHub...",
            < 40 => "Downloading update...",
            < 50 => "Verifying SHA-256...",
            < 65 => "Extracting files...",
            < 85 => "Preparing updater...",
            _   => "Restarting..."
        };
        UpdateButton.Content = percent < 100 ? "Updating..." : "Restarting...";
    }
}
