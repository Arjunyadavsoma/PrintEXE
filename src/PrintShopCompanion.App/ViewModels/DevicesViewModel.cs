namespace PrintShopCompanion.App.ViewModels;

using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Infrastructure.Linking;
using PrintShopCompanion.Infrastructure.Sync;

/// <summary>
/// Devices page (nav key "Devices") — two surfaces, two credentials:
///
/// <para><b>Section 1 — "This device"</b> (device-token surface, works even
/// without a shopkeeper session): identity from <c>GET /agents/me</c> (via
/// <see cref="LinkingService.RefreshStatusAsync"/>), the live cloud state
/// (Socket.IO connection, heartbeat ack freshness, selected printer, printer
/// count, pending local jobs) and the operator actions "Send heartbeat now",
/// "Reconnect cloud", "Synchronize now" and "Rename this device".</para>
///
/// <para><b>Section 2 — "Shop fleet"</b> (shopkeeper-JWT surface,
/// <see cref="IShopBackend"/>): the device table from
/// <c>GET /shops/me/devices</c>, a per-device detail pane (health,
/// capabilities, printers, active tasks, last 20 commands) and the
/// management actions rename / enable-disable / revoke / rotate-token.</para>
///
/// <para>Live refresh: <see cref="SocketIoRealtimeClient"/> events
/// (<c>ConnectionChanged</c>, <c>DeviceConfigChanged</c>,
/// <c>AgentHeartbeat</c>) plus a 30s <see cref="DispatcherTimer"/> fallback.
/// The view calls <see cref="Attach"/> on Loaded and <see cref="Detach"/> on
/// Unloaded (the PrintQueueView leak-prevention pattern) so a transient VM
/// never accumulates subscriptions or timers. Server-reported IsOnline /
/// presence drive every status visual — never process-local state.</para>
/// </summary>
public partial class DevicesViewModel : ObservableObject
{
    private readonly IShopBackend _shop;
    private readonly IPrintShopBackend _deviceBackend;
    private readonly LinkingService _linking;
    private readonly DeviceLinkState _linkState;
    private readonly SocketIoRealtimeClient _realtime;
    private readonly SyncEngine _sync;
    private readonly IPrinterService _printers;
    private readonly IJobQueue _queue;
    private readonly INavigationService _nav;
    private readonly DispatcherTimer _poll;

    private bool _attached;
    private int _thisDeviceRefreshing;
    private int _fleetRefreshing;
    private DateTimeOffset _lastFleetRefreshUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastHeartbeatAck = DateTimeOffset.MinValue;

    public DevicesViewModel(
        IShopBackend shop,
        IPrintShopBackend deviceBackend,
        LinkingService linking,
        DeviceLinkState linkState,
        SocketIoRealtimeClient realtime,
        SyncEngine sync,
        IPrinterService printers,
        IJobQueue queue,
        INavigationService nav)
    {
        _shop = shop;
        _deviceBackend = deviceBackend;
        _linking = linking;
        _linkState = linkState;
        _realtime = realtime;
        _sync = sync;
        _printers = printers;
        _queue = queue;
        _nav = nav;

        // Poll fallback: realtime events cover the happy path; this covers
        // missed events and other-shop keepers changing THIS fleet from the
        // web dashboard (no socket event reaches us for those).
        _poll = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(30) };
        _poll.Tick += OnPollTick;
    }

    // ══════════════════════════ SECTION 1 — This device ══════════════════════════

    [ObservableProperty] private bool _isThisDeviceLoading;
    [ObservableProperty] private string? _thisDeviceError;
    [ObservableProperty] private bool _hasThisDevice;
    [ObservableProperty] private bool _isShopSessionAvailable;

    [ObservableProperty] private string _thisDeviceName = "—";
    [ObservableProperty] private string _thisDeviceId = "—";
    [ObservableProperty] private string _thisDeviceShop = "—";
    [ObservableProperty] private string _thisDeviceShopId = "—";
    [ObservableProperty] private string _thisDeviceMachineId = "—";
    [ObservableProperty] private string _thisDeviceOs = "—";
    [ObservableProperty] private string _thisDeviceAppVersion = "—";
    [ObservableProperty] private string _thisDeviceLinkedSince = "—";
    [ObservableProperty] private string _thisDeviceLastSeen = "—";

    /// <summary>Server-derived presence: "fresh" | "stale" | "offline", or "disabled".</summary>
    [ObservableProperty] private string _thisDevicePresence = "";
    [ObservableProperty] private bool _isThisDeviceEnabled = true;

    // ── Live status row ──
    [ObservableProperty] private bool _isRealtimeConnected;
    [ObservableProperty] private string _lastHeartbeatText = "—";
    [ObservableProperty] private string _activePrinterName = "—";
    [ObservableProperty] private int _printerCount;
    [ObservableProperty] private int _pendingJobsCount;

    public string RealtimeStatusText => IsRealtimeConnected ? "Connected" : "Disconnected";

    partial void OnIsRealtimeConnectedChanged(bool value) => OnPropertyChanged(nameof(RealtimeStatusText));

    // ── Busy flags / button labels (busy state shows on the button itself) ──
    [ObservableProperty] private bool _isHeartbeatBusy;
    [ObservableProperty] private bool _isReconnectBusy;
    [ObservableProperty] private bool _isSyncBusy;

    public string HeartbeatButtonText => IsHeartbeatBusy ? "Sending…" : "Send heartbeat now";
    public string ReconnectButtonText => IsReconnectBusy ? "Reconnecting…" : "Reconnect cloud";
    public string SyncButtonText => IsSyncBusy ? "Syncing…" : "Synchronize now";

    // ── Inline rename (this device) ──
    [ObservableProperty] private bool _isRenamingThisDevice;
    [ObservableProperty] private string _thisDeviceRenameInput = "";
    [ObservableProperty] private string? _thisDeviceRenameError;
    [ObservableProperty] private bool _isThisDeviceRenameBusy;

    public string SaveRenameThisDeviceText => IsThisDeviceRenameBusy ? "Saving…" : "Save name";

    /// <summary>Presence pill label (wire value → sentence case).</summary>
    public string ThisDevicePresenceLabel => ThisDevicePresence switch
    {
        "fresh" => "Online",
        "stale" => "Stale",
        "offline" => "Offline",
        "disabled" => "Disabled",
        _ => "Unknown",
    };

    partial void OnThisDevicePresenceChanged(string value) => OnPropertyChanged(nameof(ThisDevicePresenceLabel));
    partial void OnIsHeartbeatBusyChanged(bool value) => OnPropertyChanged(nameof(HeartbeatButtonText));
    partial void OnIsReconnectBusyChanged(bool value) => OnPropertyChanged(nameof(ReconnectButtonText));
    partial void OnIsSyncBusyChanged(bool value) => OnPropertyChanged(nameof(SyncButtonText));
    partial void OnIsThisDeviceRenameBusyChanged(bool value) => OnPropertyChanged(nameof(SaveRenameThisDeviceText));

    // ══════════════════════════ SECTION 2 — Shop fleet ══════════════════════════

    [ObservableProperty] private ObservableCollection<FleetDeviceRow> _devices = new();
    [ObservableProperty] private FleetDeviceRow? _selectedDevice;
    [ObservableProperty] private bool _isFleetLoading;
    [ObservableProperty] private string? _fleetError;
    [ObservableProperty] private bool _hasFleetError;
    [ObservableProperty] private bool _fleetSignInRequired;
    [ObservableProperty] private bool _isFleetActionBusy;

    /// <summary>Inline action error (danger) / success message for fleet actions.</summary>
    [ObservableProperty] private string? _fleetNotice;
    [ObservableProperty] private string? _fleetSuccess;

    public int OnlineCount => Devices.Count(d => d.IsOnline && d.IsEnabled);
    public int DisabledCount => Devices.Count(d => !d.IsEnabled);

    public bool HasSelectedDevice => SelectedDevice is not null;
    public string ToggleEnabledText => SelectedDevice?.IsEnabled == true ? "Disable device" : "Enable device";
    /// <summary>True when the pending toggle would DISABLE (the confirm case).</summary>
    public bool IsToggleDisabling => SelectedDevice?.IsEnabled == true;

    // ── Detail pane ──
    [ObservableProperty] private DeviceDetail? _detail;
    [ObservableProperty] private bool _isDetailLoading;
    [ObservableProperty] private string? _detailError;
    [ObservableProperty] private ObservableCollection<PrinterRow> _detailPrinters = new();
    [ObservableProperty] private ObservableCollection<TaskRow> _detailTasks = new();
    [ObservableProperty] private ObservableCollection<CommandRow> _detailCommands = new();
    [ObservableProperty] private ObservableCollection<string> _detailCapabilities = new();

    public string DetailHealthLabel => (Detail?.Health ?? "") switch
    {
        "online" => "Online",
        "stale" => "Stale",
        "offline" => "Offline",
        "disabled" => "Disabled",
        _ => "Unknown",
    };

    /// <summary>True once the dossier GET resolved — hides the health pill while loading.</summary>
    public bool HasDetail => Detail is not null;

    // ── Inline rename (fleet) ──
    [ObservableProperty] private bool _isRenamingFleetDevice;
    [ObservableProperty] private string _fleetRenameInput = "";
    [ObservableProperty] private string? _fleetRenameError;

    public string FleetSaveRenameText => IsFleetActionBusy ? "Saving…" : "Save name";

    // ── Rotated token (shown once) ──
    [ObservableProperty] private string? _rotationToken;
    [ObservableProperty] private string _rotatedDeviceName = "";
    [ObservableProperty] private string _rotationWarningText = "";
    [ObservableProperty] private bool _rotationTokenCopied;

    public string CopyRotationText => RotationTokenCopied ? "Copied ✓" : "Copy token";

    partial void OnDevicesChanged(ObservableCollection<FleetDeviceRow> value) => UpdateCounts();
    partial void OnRotationTokenCopiedChanged(bool value) => OnPropertyChanged(nameof(CopyRotationText));
    partial void OnIsFleetActionBusyChanged(bool value) => OnPropertyChanged(nameof(FleetSaveRenameText));
    partial void OnDetailChanged(DeviceDetail? value)
    {
        OnPropertyChanged(nameof(DetailHealthLabel));
        OnPropertyChanged(nameof(HasDetail));
    }

    partial void OnSelectedDeviceChanged(FleetDeviceRow? value)
    {
        OnPropertyChanged(nameof(HasSelectedDevice));
        OnPropertyChanged(nameof(ToggleEnabledText));
        OnPropertyChanged(nameof(IsToggleDisabling));
        CancelRenameFleetDevice();
        _ = LoadDetailAsync();
    }

    private void UpdateCounts()
    {
        OnPropertyChanged(nameof(OnlineCount));
        OnPropertyChanged(nameof(DisabledCount));
    }

    private void SetFleetError(string? message)
    {
        FleetError = message;
        HasFleetError = !string.IsNullOrWhiteSpace(message);
    }

    // ══════════════════════════ lifecycle (view Loaded/Unloaded) ══════════════════════════

    /// <summary>Subscribe to the live sources. Idempotent; called on Loaded.</summary>
    public void Attach()
    {
        if (_attached) return;
        _attached = true;
        _realtime.ConnectionChanged += OnRealtimeConnectionChanged;
        _realtime.DeviceConfigChanged += OnDeviceConfigChanged;
        _realtime.AgentHeartbeat += OnAgentHeartbeat;
        IsRealtimeConnected = _realtime.IsConnected;
        _poll.Start();
    }

    /// <summary>Unsubscribe + stop the poll timer. Called on Unloaded (the
    /// PrintQueueView P1-leak pattern — a transient VM must not keep a timer
    /// or singleton subscriptions alive after navigating away).</summary>
    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        _realtime.ConnectionChanged -= OnRealtimeConnectionChanged;
        _realtime.DeviceConfigChanged -= OnDeviceConfigChanged;
        _realtime.AgentHeartbeat -= OnAgentHeartbeat;
        _poll.Stop();
    }

    private void RunOnUi(Action action)
    {
        var app = Application.Current;
        if (app is null || app.CheckAccess()) action();
        else app.Dispatcher.Invoke(action);
    }

    private void OnRealtimeConnectionChanged(bool connected) => RunOnUi(() => IsRealtimeConnected = connected);

    private void OnDeviceConfigChanged(string eventName) => RunOnUi(() =>
    {
        // device.disabled / device.enabled / device.token_rotated — OUR row
        // changed server-side; re-read both surfaces.
        _ = LoadThisDeviceAsync(silent: true);
        _ = LoadFleetAsync(silent: true);
    });

    private void OnAgentHeartbeat() => RunOnUi(() =>
    {
        _lastHeartbeatAck = DateTimeOffset.Now;
        UpdateHeartbeatText();
        // Heartbeats land every ~15s; refetching the whole fleet per beat
        // would hammer shops/me/devices — throttle to the 30s poll cadence.
        if (_shop.IsAuthenticated && DateTimeOffset.UtcNow - _lastFleetRefreshUtc > TimeSpan.FromSeconds(20))
            _ = LoadFleetAsync(silent: true);
    });

    private void OnPollTick(object? sender, EventArgs e)
    {
        UpdateHeartbeatText();
        _ = RefreshLocalFactsAsync();
        if (_shop.IsAuthenticated)
        {
            _ = LoadFleetAsync(silent: true);
            if (SelectedDevice is not null) _ = LoadDetailAsync();
        }
    }

    private void UpdateHeartbeatText()
    {
        if (_lastHeartbeatAck == DateTimeOffset.MinValue)
        {
            LastHeartbeatText = "—";
            return;
        }
        var ago = DateTimeOffset.Now - _lastHeartbeatAck;
        LastHeartbeatText = ago.TotalSeconds < 5 ? "just now"
            : ago.TotalMinutes < 1 ? $"{(int)ago.TotalSeconds}s ago"
            : ago.TotalHours < 1 ? $"{(int)ago.TotalMinutes}m ago"
            : _lastHeartbeatAck.ToString("HH:mm");
    }

    // ══════════════════════════ loading ══════════════════════════

    /// <summary>Entry point from the view's Loaded handler.</summary>
    public async Task LoadAsync()
    {
        await LoadThisDeviceAsync();
        await LoadFleetAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await LoadThisDeviceAsync();
        await LoadFleetAsync();
    }

    /// <summary>Section 1 — agents/me via the device token. Never throws:
    /// degrades to the cached DeviceLinkState status, or the not-linked
    /// state when no device credential exists.</summary>
    private async Task LoadThisDeviceAsync(bool silent = false)
    {
        if (Interlocked.CompareExchange(ref _thisDeviceRefreshing, 1, 0) == 1)
        {
            await RefreshLocalFactsAsync();
            return;
        }
        if (!silent) IsThisDeviceLoading = true;
        try
        {
            try
            {
                var status = await _linking.RefreshStatusAsync();
                ApplyThisDevice(status);
                ThisDeviceError = null;
            }
            catch (DeviceTokenRejectedException)
            {
                ApplyCachedOrUnlinked("This device's credential was rejected by the server. Re-link this PC from the Device Link page.");
            }
            catch (DeviceDisabledException)
            {
                ApplyCachedOrUnlinked("This device is disabled by the shopkeeper. It will not receive jobs until re-enabled.", disabled: true);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                // Network down, or no device credential at all — show the
                // last server-validated status when we have one.
                ApplyCachedOrUnlinked(null);
                if (HasThisDevice && !silent)
                    ThisDeviceError = $"Could not refresh this device's status: {ex.Message}";
            }
        }
        finally
        {
            IsThisDeviceLoading = false;
            Interlocked.Exchange(ref _thisDeviceRefreshing, 0);
        }
        await RefreshLocalFactsAsync();
    }

    private void ApplyThisDevice(DeviceLinkStatus s)
    {
        HasThisDevice = true;
        ThisDeviceName = s.Name;
        ThisDeviceId = s.AgentId;
        ThisDeviceShop = string.IsNullOrWhiteSpace(s.ShopName) ? "—" : s.ShopName!;
        ThisDeviceShopId = s.ShopId;
        ThisDeviceMachineId = string.IsNullOrWhiteSpace(s.MachineId) ? "—" : s.MachineId!;
        ThisDeviceOs = string.IsNullOrWhiteSpace(s.Os) ? "—" : s.Os!;
        ThisDeviceAppVersion = string.IsNullOrWhiteSpace(s.AppVersion) ? AppVersion.Short : s.AppVersion!;
        ThisDeviceLinkedSince = s.RegisteredAt?.ToLocalTime().ToString("d MMM yyyy") ?? "—";
        ThisDeviceLastSeen = s.LastSeenAt?.ToLocalTime().ToString("dd MMM, HH:mm") ?? "—";
        IsThisDeviceEnabled = s.IsEnabled;
        ThisDevicePresence = s.IsEnabled ? s.Presence : "disabled";
    }

    private void ApplyCachedOrUnlinked(string? message, bool disabled = false)
    {
        var cached = _linkState.Status;
        if (cached is not null)
        {
            ApplyThisDevice(cached);
            if (disabled) ThisDevicePresence = "disabled";
            if (message is not null) ThisDeviceError = message;
        }
        else if (HasThisDevice)
        {
            // We already hold an agents/me result from an earlier load — a
            // transient failure must not flip the card to "not linked".
            if (disabled) ThisDevicePresence = "disabled";
            if (message is not null) ThisDeviceError = message;
        }
        else if (disabled)
        {
            // 403 DEVICE_DISABLED proves the device EXISTS server-side even
            // though we never got a status payload for it.
            HasThisDevice = true;
            ThisDevicePresence = "disabled";
            IsThisDeviceEnabled = false;
            ThisDeviceError = message;
        }
        else
        {
            HasThisDevice = false;
            ThisDeviceError = null;
        }
    }

    /// <summary>Local facts for the live row: selected printer, printer count,
    /// pending local jobs, socket state. All cheap, all failure-tolerant.</summary>
    private async Task RefreshLocalFactsAsync()
    {
        IsShopSessionAvailable = _shop.IsAuthenticated;
        try
        {
            var selected = await Task.Run(() => _printers.GetSelectedPrinter());
            ActivePrinterName = selected is null ? "—"
                : string.IsNullOrWhiteSpace(selected.DisplayName) ? selected.FullName
                : selected.DisplayName;
        }
        catch { ActivePrinterName = "—"; }

        try
        {
            var all = await Task.Run(() => _printers.DiscoverPrinters());
            PrinterCount = all.Count;
        }
        catch { PrinterCount = 0; }

        try
        {
            var pending = await _queue.ListAsync(JobStatus.Pending);
            PendingJobsCount = pending.Count;
        }
        catch { PendingJobsCount = 0; }

        IsRealtimeConnected = _realtime.IsConnected;
    }

    // ══════════════════════════ Section 1 actions ══════════════════════════

    [RelayCommand]
    private async Task SendHeartbeatAsync()
    {
        if (IsHeartbeatBusy) return;
        IsHeartbeatBusy = true;
        ThisDeviceError = null;
        try
        {
            var result = await _deviceBackend.HeartbeatAsync();
            _lastHeartbeatAck = DateTimeOffset.Now;
            UpdateHeartbeatText();
            if (!result.TokenStillValid)
                ThisDeviceError = "The server reports this device's token is no longer valid. Re-link this PC from the Device Link page.";
            await LoadThisDeviceAsync(silent: true);
        }
        catch (DeviceTokenRejectedException)
        {
            ThisDeviceError = "The device token was rejected. Re-link this PC from the Device Link page.";
        }
        catch (DeviceDisabledException ex)
        {
            ThisDeviceError = ex.Message;
        }
        catch (InvalidOperationException)
        {
            ThisDeviceError = "This PC is not linked — there is no device token to send a heartbeat with.";
        }
        catch (Exception ex)
        {
            ThisDeviceError = $"Heartbeat failed: {ex.Message}";
        }
        finally
        {
            IsHeartbeatBusy = false;
        }
    }

    [RelayCommand]
    private async Task ReconnectCloudAsync()
    {
        if (IsReconnectBusy) return;
        IsReconnectBusy = true;
        ThisDeviceError = null;
        try
        {
            await _realtime.ForceReconnectAsync();
        }
        catch (Exception ex)
        {
            ThisDeviceError = $"Reconnect failed: {ex.Message}";
        }
        finally
        {
            IsReconnectBusy = false;
        }
    }

    [RelayCommand]
    private async Task SyncNowAsync()
    {
        if (IsSyncBusy) return;
        IsSyncBusy = true;
        ThisDeviceError = null;
        try
        {
            await _sync.SyncNowAsync();
            await LoadThisDeviceAsync(silent: true);
        }
        catch (Exception ex)
        {
            ThisDeviceError = $"Synchronize failed: {ex.Message}";
        }
        finally
        {
            IsSyncBusy = false;
        }
    }

    [RelayCommand]
    private void OpenDeviceLink() => _nav.NavigateTo("DeviceLink");

    [RelayCommand]
    private void StartRenameThisDevice()
    {
        if (!HasThisDevice || !IsShopSessionAvailable) return;
        ThisDeviceRenameInput = ThisDeviceName;
        ThisDeviceRenameError = null;
        IsRenamingThisDevice = true;
    }

    [RelayCommand]
    private async Task SaveRenameThisDeviceAsync()
    {
        if (!IsRenamingThisDevice || IsThisDeviceRenameBusy) return;
        var (name, error) = ValidateName(ThisDeviceRenameInput);
        if (error is not null)
        {
            ThisDeviceRenameError = error;
            return;
        }
        IsThisDeviceRenameBusy = true;
        ThisDeviceRenameError = null;
        try
        {
            var updated = await _shop.RenameDeviceAsync(ThisDeviceId, name!);
            ThisDeviceName = updated.Name;
            IsRenamingThisDevice = false;
            await LoadFleetAsync(silent: true);
        }
        catch (PrintShopApiException ex)
        {
            ThisDeviceRenameError = ex.ErrorCode == "VALIDATION_ERROR"
                ? "Name must be 2–120 characters."
                : $"Rename failed: {ex.Message}";
        }
        catch (InvalidOperationException)
        {
            ThisDeviceRenameError = "Sign in required to rename devices.";
        }
        catch (Exception ex)
        {
            ThisDeviceRenameError = $"Rename failed: {ex.Message}";
        }
        finally
        {
            IsThisDeviceRenameBusy = false;
        }
    }

    [RelayCommand]
    private void CancelRenameThisDevice()
    {
        IsRenamingThisDevice = false;
        ThisDeviceRenameError = null;
    }

    // ══════════════════════════ Section 2 — fleet loading ══════════════════════════

    private async Task LoadFleetAsync(bool silent = false)
    {
        IsShopSessionAvailable = _shop.IsAuthenticated;
        if (!_shop.IsAuthenticated)
        {
            FleetSignInRequired = true;
            IsFleetLoading = false;
            SetFleetError(null);
            Devices = new ObservableCollection<FleetDeviceRow>();
            SelectedDevice = null;
            return;
        }
        FleetSignInRequired = false;
        if (Interlocked.CompareExchange(ref _fleetRefreshing, 1, 0) == 1) return;
        if (!silent) IsFleetLoading = true;
        SetFleetError(null);
        try
        {
            var fleet = await _shop.ListDevicesDetailedAsync();
            var rows = fleet.Devices.Select(ToFleetRow).ToList();
            var fresh = new ObservableCollection<FleetDeviceRow>(rows);
            var kept = SelectedDevice;
            Devices = fresh;
            if (kept is not null)
            {
                var match = fresh.FirstOrDefault(r => r.Id == kept.Id);
                if (match is not null)
                {
                    // Preserve the selected ROW INSTANCE across refreshes: a
                    // silent poll must not wipe an in-progress rename or
                    // retrigger the detail GET — copy the fresh server values
                    // onto the kept row and swap it back into the table.
                    kept.CopyFrom(match);
                    fresh[fresh.IndexOf(match)] = kept;
                }
                else
                {
                    // The selected device vanished from the fleet (revoked or
                    // reassigned elsewhere) — drop the selection + detail pane.
                    SelectedDevice = null;
                }
            }
            _lastFleetRefreshUtc = DateTimeOffset.UtcNow;
        }
        catch (PrintShopApiException ex) when (ex.ErrorCode == "UNAUTHORIZED")
        {
            FleetSignInRequired = true;
            SetFleetError("Your session has expired. Sign in again to manage the fleet.");
            SelectedDevice = null;
        }
        catch (PrintShopApiException ex)
        {
            // Silent (poll/heartbeat) failures keep the last good table —
            // never flash an error card over data the user is reading.
            if (!silent || Devices.Count == 0)
                SetFleetError($"Could not load the fleet: {ex.Message}");
        }
        catch (NotSupportedException)
        {
            if (!silent || Devices.Count == 0)
                SetFleetError("This backend does not expose the device-fleet API.");
        }
        catch (Exception ex)
        {
            if (!silent || Devices.Count == 0)
                SetFleetError($"Connection error: {ex.Message}");
        }
        finally
        {
            IsFleetLoading = false;
            Interlocked.Exchange(ref _fleetRefreshing, 0);
        }
    }

    private FleetDeviceRow ToFleetRow(FleetDevice d) => new()
    {
        Id = d.Id,
        Name = d.Name,
        IsOnline = d.IsOnline,
        IsEnabled = d.IsEnabled,
        LastSeenAt = d.LastSeenAt,
        PrinterName = d.PrinterName,
        Version = d.Version,
        Os = d.Os,
        CreatedAt = d.CreatedAt,
        IsThisDevice = HasThisDevice && d.Id == ThisDeviceId,
    };

    private async Task LoadDetailAsync()
    {
        var row = SelectedDevice;
        if (row is null)
        {
            Detail = null;
            DetailError = null;
            DetailPrinters = new ObservableCollection<PrinterRow>();
            DetailTasks = new ObservableCollection<TaskRow>();
            DetailCommands = new ObservableCollection<CommandRow>();
            DetailCapabilities = new ObservableCollection<string>();
            return;
        }
        if (!_shop.IsAuthenticated) return;
        IsDetailLoading = true;
        DetailError = null;
        try
        {
            var d = await _shop.GetDeviceDetailAsync(row.Id);
            if (SelectedDevice?.Id != row.Id) return; // selection moved on — drop the stale response
            Detail = d;
            DetailPrinters = new ObservableCollection<PrinterRow>(d.Printers.Select(p => new PrinterRow(p)));
            DetailTasks = new ObservableCollection<TaskRow>(d.ActiveTasks.Select(t => new TaskRow(t)));
            DetailCommands = new ObservableCollection<CommandRow>(d.Commands.Select(c => new CommandRow(c)));
            DetailCapabilities = new ObservableCollection<string>(d.Capabilities);
        }
        catch (PrintShopApiException ex) when (ex.ErrorCode == "UNAUTHORIZED")
        {
            DetailError = "Your session has expired. Sign in again to manage the fleet.";
        }
        catch (Exception ex)
        {
            DetailError = $"Could not load device details: {ex.Message}";
        }
        finally
        {
            IsDetailLoading = false;
        }
    }

    // ══════════════════════════ Section 2 — per-device actions ══════════════════════════

    [RelayCommand]
    private async Task ToggleEnabledAsync()
    {
        var row = SelectedDevice;
        if (row is null || IsFleetActionBusy) return;
        IsFleetActionBusy = true;
        FleetNotice = null;
        FleetSuccess = null;
        try
        {
            var target = !row.IsEnabled;
            await _shop.SetDeviceEnabledAsync(row.Id, target);
            row.IsEnabled = target;
            UpdateCounts();
            FleetSuccess = target
                ? $"{row.Name} re-enabled — it can receive jobs again."
                : $"{row.Name} disabled — it will stop receiving new jobs.";
            await LoadFleetAsync(silent: true);
            await LoadDetailAsync();
        }
        catch (InvalidOperationException)
        {
            FleetNotice = "Sign in required to manage the fleet.";
        }
        catch (Exception ex)
        {
            FleetNotice = $"Could not update the device: {ex.Message}";
        }
        finally
        {
            IsFleetActionBusy = false;
        }
    }

    [RelayCommand]
    private async Task RevokeAsync()
    {
        var row = SelectedDevice;
        if (row is null || IsFleetActionBusy) return;
        IsFleetActionBusy = true;
        FleetNotice = null;
        FleetSuccess = null;
        try
        {
            var result = await _shop.RevokeDeviceByIdAsync(row.Id);
            FleetSuccess = result.CancelledJobs > 0
                ? $"Revoked {result.Name}. {result.CancelledJobs} queued job(s) were cancelled."
                : $"Revoked {result.Name}. No queued jobs needed cancelling.";
            SelectedDevice = null;
            await LoadFleetAsync(silent: true);
        }
        catch (InvalidOperationException)
        {
            FleetNotice = "Sign in required to manage the fleet.";
        }
        catch (Exception ex)
        {
            FleetNotice = $"Revoke failed: {ex.Message}";
        }
        finally
        {
            IsFleetActionBusy = false;
        }
    }

    [RelayCommand]
    private async Task RotateTokenAsync()
    {
        var row = SelectedDevice;
        if (row is null || IsFleetActionBusy) return;
        IsFleetActionBusy = true;
        FleetNotice = null;
        FleetSuccess = null;
        try
        {
            var result = await _shop.RotateDeviceTokenAsync(row.Id);
            RotatedDeviceName = result.Name;
            RotationWarningText = string.IsNullOrWhiteSpace(result.Warning)
                ? "This token is shown only once — the server stores just a verifier. Copy it now; the old token keeps working only for a short overlap window."
                : result.Warning!;
            RotationTokenCopied = false;
            RotationToken = result.DeviceToken; // shown once, copyable box
            await LoadFleetAsync(silent: true);
        }
        catch (InvalidOperationException)
        {
            FleetNotice = "Sign in required to manage the fleet.";
        }
        catch (Exception ex)
        {
            FleetNotice = $"Token rotation failed: {ex.Message}";
        }
        finally
        {
            IsFleetActionBusy = false;
        }
    }

    [RelayCommand]
    private void CopyRotationToken()
    {
        var token = RotationToken;
        if (string.IsNullOrEmpty(token)) return;
        try
        {
            var app = Application.Current;
            if (app is null) return;
            if (app.CheckAccess()) Clipboard.SetText(token);
            else app.Dispatcher.Invoke(() => Clipboard.SetText(token));
            RotationTokenCopied = true;
        }
        catch (Exception ex)
        {
            FleetNotice = $"Could not copy to the clipboard: {ex.Message}";
        }
    }

    [RelayCommand]
    private void DismissRotation()
    {
        RotationToken = null;
        RotationTokenCopied = false;
    }

    [RelayCommand]
    private void StartRenameFleetDevice()
    {
        if (SelectedDevice is null) return;
        FleetRenameInput = SelectedDevice.Name;
        FleetRenameError = null;
        IsRenamingFleetDevice = true;
    }

    [RelayCommand]
    private async Task SaveRenameFleetDeviceAsync()
    {
        var row = SelectedDevice;
        if (row is null || !IsRenamingFleetDevice || IsFleetActionBusy) return;
        var (name, error) = ValidateName(FleetRenameInput);
        if (error is not null)
        {
            FleetRenameError = error;
            return;
        }
        IsFleetActionBusy = true;
        FleetRenameError = null;
        try
        {
            var updated = await _shop.RenameDeviceAsync(row.Id, name!);
            row.Name = updated.Name;
            if (row.IsThisDevice) ThisDeviceName = updated.Name;
            IsRenamingFleetDevice = false;
            await LoadDetailAsync();
            await LoadFleetAsync(silent: true);
        }
        catch (PrintShopApiException ex)
        {
            FleetRenameError = ex.ErrorCode == "VALIDATION_ERROR"
                ? "Name must be 2–120 characters."
                : $"Rename failed: {ex.Message}";
        }
        catch (InvalidOperationException)
        {
            FleetRenameError = "Sign in required to rename devices.";
        }
        catch (Exception ex)
        {
            FleetRenameError = $"Rename failed: {ex.Message}";
        }
        finally
        {
            IsFleetActionBusy = false;
        }
    }

    [RelayCommand]
    private void CancelRenameFleetDevice()
    {
        IsRenamingFleetDevice = false;
        FleetRenameError = null;
    }

    private static (string? Name, string? Error) ValidateName(string? input)
    {
        var name = (input ?? "").Trim();
        if (name.Length < 2 || name.Length > 120)
            return (null, "Name must be 2–120 characters.");
        return (name, null);
    }

    // ══════════════════════════ row models ══════════════════════════

    /// <summary>One row of the fleet table (wraps <see cref="FleetDevice"/>
    /// so a rename/enable toggle updates the row in place without a full
    /// table rebuild). Online/enabled are the SERVER's verdicts.</summary>
    public sealed partial class FleetDeviceRow : ObservableObject
    {
        public required string Id { get; init; }
        [ObservableProperty] private string _name = "";
        [ObservableProperty] private bool _isOnline;
        [ObservableProperty] private bool _isEnabled = true;
        [ObservableProperty] private bool _isThisDevice;
        [ObservableProperty] private DateTimeOffset? _lastSeenAt;
        [ObservableProperty] private string? _printerName;
        [ObservableProperty] private string? _version;
        [ObservableProperty] private string? _os;
        public DateTimeOffset CreatedAt { get; init; }

        /// <summary>Live = online AND enabled (a disabled device shows a gray/red dot, not green).</summary>
        public bool IsLive => IsOnline && IsEnabled;
        partial void OnIsOnlineChanged(bool value) => OnPropertyChanged(nameof(IsLive));
        partial void OnIsEnabledChanged(bool value) => OnPropertyChanged(nameof(IsLive));

        public string VersionText => string.IsNullOrWhiteSpace(Version) ? "—" : Version!;
        public string OsText => string.IsNullOrWhiteSpace(Os) ? "—" : Os!;
        public string PrinterText => string.IsNullOrWhiteSpace(PrinterName) ? "—" : PrinterName!;

        /// <summary>Copy fresh server values onto this row (used when a fleet
        /// refresh preserves the selected row's instance identity).</summary>
        public void CopyFrom(FleetDeviceRow other)
        {
            Name = other.Name;
            IsOnline = other.IsOnline;
            IsEnabled = other.IsEnabled;
            IsThisDevice = other.IsThisDevice;
            LastSeenAt = other.LastSeenAt;
            PrinterName = other.PrinterName;
            Version = other.Version;
            Os = other.Os;
        }
    }

    /// <summary>One printer in the device detail dossier.</summary>
    public sealed class PrinterRow
    {
        public PrinterRow(DevicePrinter p)
        {
            SystemName = p.SystemName;
            DisplayName = p.DisplayName ?? "";
            StatusText = string.IsNullOrWhiteSpace(p.Status) ? "unknown" : p.Status;
            SupportsColor = p.SupportsColor;
            SupportsDuplex = p.SupportsDuplex;
            IsEnabled = p.Enabled;
            LastSeenAt = p.LastSeenAt;
            PaperSizesText = p.PaperSizes.Count == 0 ? "" : string.Join(", ", p.PaperSizes);
        }

        public string SystemName { get; }
        public string DisplayName { get; }
        public string StatusText { get; }
        public bool SupportsColor { get; }
        public bool SupportsDuplex { get; }
        public bool IsEnabled { get; }
        public DateTimeOffset? LastSeenAt { get; }
        public string PaperSizesText { get; }

        public string DisplayNameText => string.IsNullOrWhiteSpace(DisplayName) ? "—" : DisplayName;
    }

    /// <summary>One task the device has claimed (detail dossier activeTasks[]).</summary>
    public sealed class TaskRow
    {
        public TaskRow(DeviceActiveTask t)
        {
            Id = t.Id;
            Status = t.Status;
            ClaimLeaseExpiresAt = t.ClaimLeaseExpiresAt;
            Version = t.Version;
        }

        public string Id { get; }
        public string Status { get; }
        public DateTimeOffset? ClaimLeaseExpiresAt { get; }
        public int Version { get; }
    }

    /// <summary>One recent remote command (detail dossier commands[] — last 20).</summary>
    public sealed class CommandRow
    {
        public CommandRow(DeviceCommand c)
        {
            Id = c.Id;
            CommandType = c.CommandType;
            Status = c.Status;
            InitiatedBy = string.IsNullOrWhiteSpace(c.InitiatedBy) ? "—" : c.InitiatedBy!;
            ExecutedAt = c.ExecutedAt;
            CreatedAt = c.CreatedAt;
        }

        public string Id { get; }
        public string CommandType { get; }
        public string Status { get; }
        public string InitiatedBy { get; }
        public DateTimeOffset? ExecutedAt { get; }
        public DateTimeOffset CreatedAt { get; }
    }
}
