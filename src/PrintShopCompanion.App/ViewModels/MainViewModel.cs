namespace PrintShopCompanion.App.ViewModels;

using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Infrastructure.Notification;
using PrintShopCompanion.Infrastructure.Sync;

/// <summary>
/// Shell view-model — the single owner of the persistent top bar and status
/// strip facts: shop identity, cloud connectivity, agent state, unread
/// notifications, sync freshness, active printer and pending-job count.
/// Formerly dead code (v1.0.4 shell wiring); every displayed value is backed
/// by a live source (realtime events, SyncEngine, ShopDataStore, the local
/// queue or the notification history) — nothing here is faked.
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private readonly SocketIoRealtimeClient _realtime;
    private readonly SyncEngine _sync;
    private readonly ShopDataStore _store;
    private readonly AuthSessionState _auth;
    private readonly IQueueController _queueController;
    private readonly IPrinterService _printers;
    private readonly IJobQueue _queue;
    private readonly NotificationService _notifications;

    private DispatcherTimer? _refreshTimer;
    private bool _attached;

    public MainViewModel(
        SocketIoRealtimeClient realtime,
        SyncEngine sync,
        ShopDataStore store,
        AuthSessionState auth,
        IQueueController queueController,
        IPrinterService printers,
        IJobQueue queue,
        NotificationService notifications)
    {
        _realtime = realtime;
        _sync = sync;
        _store = store;
        _auth = auth;
        _queueController = queueController;
        _printers = printers;
        _queue = queue;
        _notifications = notifications;
    }

    // ── Identity (top bar / sidebar account strip) ─────────────────────────

    [ObservableProperty] private string? _shopName;
    [ObservableProperty] private string _userInitial = "S";
    [ObservableProperty] private string _userLabel = "Shopkeeper";
    [ObservableProperty] private string _userSubtitle = "Not signed in";

    // ── Cloud / agent / sync (top bar pills) ───────────────────────────────

    [ObservableProperty] private bool _isCloudConnected;
    [ObservableProperty] private string _connectionText = "Connecting…";
    [ObservableProperty] private string _agentStatusText = "Running";
    [ObservableProperty] private bool _isAgentPaused;
    [ObservableProperty] private string _syncStatusText = "Not synced yet";
    [ObservableProperty] private string _lastSyncText = "—";

    // ── Status strip facts ─────────────────────────────────────────────────

    [ObservableProperty] private string _activePrinterText = "—";
    [ObservableProperty] private string _pendingJobsText = "0";

    // ── Notifications (top bar bell) ───────────────────────────────────────

    [ObservableProperty] private int _unreadNotifications;
    [ObservableProperty] private bool _hasUnreadNotifications;

    partial void OnUnreadNotificationsChanged(int value)
    {
        HasUnreadNotifications = value > 0;
    }

    // ── Lifecycle ──────────────────────────────────────────────────────────

    /// <summary>Attach live sources. Called once from MainWindow.Loaded (UI thread).</summary>
    public void Attach()
    {
        if (_attached) return;
        _attached = true;

        _realtime.ConnectionChanged += OnRealtimeConnectionChanged;
        _sync.OnlineStatusChanged += OnSyncOnlineChanged;
        _sync.SyncCompleted += OnSyncCompleted;
        _store.PropertyChanged += OnStorePropertyChanged;
        _auth.SessionChanged += OnSessionChanged;
        _notifications.History.PropertyChanged += OnHistoryPropertyChanged;

        // 15s cadence for the facts that have no push signal (agent pause
        // state, selected printer, pending-job counts) — cheap, UI thread,
        // async so a slow local queue never freezes the shell.
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _refreshTimer.Tick += async (_, _) => await RefreshFactsAsync();
        _refreshTimer.Start();

        _ = RefreshFactsAsync();
        RefreshIdentity();
    }

    /// <summary>Detach live sources (shutdown/restart_application).</summary>
    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        _realtime.ConnectionChanged -= OnRealtimeConnectionChanged;
        _sync.OnlineStatusChanged -= OnSyncOnlineChanged;
        _sync.SyncCompleted -= OnSyncCompleted;
        _store.PropertyChanged -= OnStorePropertyChanged;
        _auth.SessionChanged -= OnSessionChanged;
        _notifications.History.PropertyChanged -= OnHistoryPropertyChanged;
        _refreshTimer?.Stop();
        _refreshTimer = null;
    }

    private void OnRealtimeConnectionChanged(bool connected)
    {
        Run(() =>
        {
            IsCloudConnected = connected;
            ConnectionText = connected ? "Live" : "Offline";
        });
    }

    private void OnSyncOnlineChanged(bool online)
    {
        Run(() => SyncStatusText = online ? SyncStatusText : "Sync offline");
    }

    private void OnSyncCompleted()
    {
        Run(() =>
        {
            var last = _sync.LastSyncTime;
            LastSyncText = last == DateTimeOffset.MinValue ? "—" : last.LocalDateTime.ToString("HH:mm");
            SyncStatusText = _sync.IsOnline ? $"Synced {LastSyncText}" : "Sync offline";
        });
    }

    private void OnStorePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShopDataStore.ShopName) or nameof(ShopDataStore.LastSyncText))
        {
            Run(() =>
            {
                ShopName = _store.ShopName;
                if (_store.LastSync != DateTimeOffset.MinValue)
                {
                    LastSyncText = _store.LastSync.LocalDateTime.ToString("HH:mm");
                }
            });
        }
    }

    private void OnSessionChanged(ShopSession? session)
    {
        Run(RefreshIdentity);
    }

    private void OnHistoryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NotificationHistory.UnreadCount))
        {
            Run(() => UnreadNotifications = _notifications.History.UnreadCount);
        }
    }

    /// <summary>Pull-based facts: agent pause state, active printer, pending jobs.</summary>
    private async Task RefreshFactsAsync()
    {
        IsAgentPaused = _queueController.IsPaused;
        AgentStatusText = _queueController.IsPaused ? "Paused" : "Running";

        try
        {
            var selected = _printers.GetSelectedPrinter();
            ActivePrinterText = selected is null
                ? "—"
                : string.IsNullOrWhiteSpace(selected.DisplayName) ? selected.FullName : selected.DisplayName;
        }
        catch
        {
            ActivePrinterText = "—"; // printer enumeration must never break the shell
        }

        // Pending = every non-terminal state the processor may still act on.
        // A failed count must never render a fake number — keep the last one.
        try
        {
            var jobs = await _queue.ListAsync(null);
            var pending = jobs.Count(j => j.Status is JobStatus.Pending or JobStatus.Downloading
                or JobStatus.Rendering or JobStatus.Spooled);
            PendingJobsText = pending.ToString();
        }
        catch
        {
            // keep the previous value; the next tick retries
        }

        SyncStatusText = _sync.IsOnline
            ? (_sync.LastSyncTime == DateTimeOffset.MinValue ? "Not synced yet" : $"Synced {LastSyncText}")
            : "Sync offline";
    }

    private void RefreshIdentity()
    {
        ShopName = _store.ShopName;

        var session = _auth.CurrentSession;
        if (session?.User is { Email: { } email } user)
        {
            UserLabel = email;
            UserSubtitle = string.IsNullOrWhiteSpace(user.Role) ? "Shopkeeper" : user.Role!;
            UserInitial = email.Length > 0 ? char.ToUpperInvariant(email[0]).ToString() : "S";
        }
        else
        {
            UserLabel = "Shopkeeper";
            UserSubtitle = "Not signed in";
            UserInitial = "S";
        }
    }

    private static void Run(Action action)
    {
        var app = Application.Current;
        if (app is null || app.Dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            app.Dispatcher.Invoke(action);
        }
    }
}
