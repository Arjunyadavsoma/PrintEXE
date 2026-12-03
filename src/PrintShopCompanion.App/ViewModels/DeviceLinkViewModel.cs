namespace PrintShopCompanion.App.ViewModels;

using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.Infrastructure.Linking;
using PrintShopCompanion.Core.Contracts;

/// <summary>
/// Device linking (Phase 3): the ViewModel for the Device Link page
/// (docs/device-linking/ARCHITECTURE.md §6 — States A–E). Binds to
/// <see cref="DeviceLinkState"/> for the current phase and surfaces the
/// Link / Re-link / Refresh connection / Reconnect / Unlink / Sign out
/// actions via <see cref="LinkingService"/>.
///
/// <para>The page is visible after successful account login. It is the
/// PRIMARY surface for the explicit device-link journey — no pairing-code
/// copy-paste in the normal flow (that path remains under an "Advanced"
/// expander in the LoginView for recovery/migration).</para>
/// </summary>
public partial class DeviceLinkViewModel : ObservableObject
{
    private readonly DeviceLinkState _state;
    private readonly LinkingService _linking;
    private readonly IShopBackend _shopBackend;
    private readonly INavigationService _nav;

    public DeviceLinkViewModel(
        DeviceLinkState state,
        LinkingService linking,
        IShopBackend shopBackend,
        INavigationService nav)
    {
        _state = state;
        _linking = linking;
        _shopBackend = shopBackend;
        _nav = nav;
        _state.Changed += OnStateChanged;
        // Seed the device-name field with the machine name (the common case).
        _deviceName = Environment.MachineName;
        RefreshDerived();
    }

    private void OnStateChanged()
    {
        // Marshal to the UI thread — DeviceLinkState can transition from
        // background threads (startup restore, Socket.IO revocation events).
        if (Application.Current?.CheckAccess() is false)
            Application.Current.Dispatcher.Invoke(RefreshDerived);
        else
            RefreshDerived();
    }

    /// <summary>Re-derive all bound properties from the current DeviceLinkState.</summary>
    private void RefreshDerived()
    {
        OnPropertyChanged(nameof(Phase));
        OnPropertyChanged(nameof(IsStateAUnlinked));
        OnPropertyChanged(nameof(IsStateBLinking));
        OnPropertyChanged(nameof(IsStateCLinked));
        OnPropertyChanged(nameof(IsStateDSessionExpired));
        OnPropertyChanged(nameof(IsStateERejectedOrDisabled));
        OnPropertyChanged(nameof(StatusLine));
        OnPropertyChanged(nameof(ShopName));
        OnPropertyChanged(nameof(DeviceIdShort));
        OnPropertyChanged(nameof(MachineIdShort));
        OnPropertyChanged(nameof(LastSeenText));
        OnPropertyChanged(nameof(LinkedSinceText));
        OnPropertyChanged(nameof(AccountEmail));
        OnPropertyChanged(nameof(RejectReason));
        OnPropertyChanged(nameof(CanLink));
        OnPropertyChanged(nameof(CanUnlink));
    }

    // ── State projection (States A–E) ──
    public DeviceLinkPhase Phase => _state.State;
    public bool IsStateAUnlinked => _state.IsUnlinked;
    public bool IsStateBLinking => _state.IsLinking;
    public bool IsStateCLinked => _state.IsLinked || _state.IsReconnecting; // linked (incl. transient reconnect)
    public bool IsStateDSessionExpired => _state.State == DeviceLinkPhase.SessionExpired;
    public bool IsStateERejectedOrDisabled => _state.IsDeviceRejected || _state.IsDeviceDisabled;

    // ── Status fields (non-secret) ──
    public string StatusLine => _state.Message ?? Phase switch
    {
        DeviceLinkPhase.AuthenticatedUnlinked => "This PC is not linked to a shop yet.",
        DeviceLinkPhase.LinkingDevice => "Linking this device…",
        DeviceLinkPhase.Linked => "Linked.",
        DeviceLinkPhase.Reconnecting => "Reconnecting…",
        DeviceLinkPhase.SessionExpired => "Your session has expired. Sign in again.",
        DeviceLinkPhase.DeviceRejected => "This device was rejected by the server. Re-link to recover.",
        DeviceLinkPhase.DeviceDisabled => "This device was disabled by the shopkeeper. Ask them to re-enable it.",
        DeviceLinkPhase.NetworkUnavailable => "Cannot reach the server. Retrying…",
        // Unified device control target-state extensions — honest language:
        // "offline or not responding", never a power-state claim (§12.2).
        DeviceLinkPhase.Updating => "Applying an update…",
        DeviceLinkPhase.Offline => "Offline or not responding — running local-only; the queue prints when the connection returns.",
        DeviceLinkPhase.RecoveryRequired => "The local print queue was reset after a database problem — printing continues.",
        _ => "",
    };

    public string ShopName => _state.Status?.ShopName ?? "(unknown)";
    public string DeviceIdShort => ShortId(_state.Status?.AgentId);
    public string MachineIdShort => ShortId(_state.Status?.MachineId);
    public string LastSeenText => _state.Status?.LastSeenAt?.LocalDateTime.ToString("g") ?? "—";
    public string LinkedSinceText => _state.Status?.RegisteredAt?.LocalDateTime.ToString("d") ?? "—";
    public string AccountEmail => _shopBackend.CurrentUser?.Email ?? "";
    public string RejectReason => _state.Message ?? "";

    // ── Action availability ──
    public bool CanLink => _state.IsUnlinked || _state.IsDeviceRejected;
    public bool CanUnlink => _state.IsLinked || _state.IsReconnecting || _state.IsDeviceRejected;

    // ── Device name input (State A) ──
    [ObservableProperty] private string _deviceName = "";

    // ── Linking progress (State B) ──
    [ObservableProperty] private bool _isBusy;

    /// <summary>State A → "Link this device" (T5). Single-flight; maps the
    /// LinkResult to the next DeviceLinkPhase (T6–T9).</summary>
    [RelayCommand(CanExecute = nameof(CanLink))]
    private async Task LinkAsync()
    {
        if (string.IsNullOrWhiteSpace(DeviceName))
        {
            _state.Transition(DeviceLinkPhase.AuthenticatedUnlinked, message: "Enter a name for this computer.");
            return;
        }
        _isBusy = true;
        _state.Transition(DeviceLinkPhase.LinkingDevice, message: "Linking this device…");
        try
        {
            var result = await _linking.LinkAsync(DeviceName.Trim());
            ApplyLinkResult(result);
        }
        finally
        {
            _isBusy = false;
        }
    }

    /// <summary>State E (rejected) → explicit re-link (T20). Revokes the old
    /// row first, then links a fresh one.</summary>
    [RelayCommand(CanExecute = nameof(CanLink))]
    private async Task RelinkAsync()
    {
        _isBusy = true;
        _state.Transition(DeviceLinkPhase.LinkingDevice, message: "Re-linking this device…");
        try
        {
            var result = await _linking.RelinkAsync(DeviceName.Trim());
            ApplyLinkResult(result);
        }
        finally
        {
            _isBusy = false;
        }
    }

    /// <summary>State C → "Refresh connection" — re-fetch /agents/me and update
    /// the DeviceLinkState status (Linked / DeviceRejected / DeviceDisabled).
    /// A network failure transitions to Reconnecting (bounded backoff is the
    /// Reconnect command's job); a confirmed rejection transitions to
    /// DeviceRejected. Never retries auth verdicts blindly.</summary>
    [RelayCommand]
    private async Task RefreshConnectionAsync()
    {
        _isBusy = true;
        try
        {
            var status = await _linking.RefreshStatusAsync();
            if (status.IsEnabled)
                _state.Transition(DeviceLinkPhase.Linked, status: status, message: null);
            else
                _state.Transition(DeviceLinkPhase.DeviceDisabled, status: status,
                    message: "This device was disabled by the shopkeeper. Ask them to re-enable it.");
        }
        catch (DeviceTokenRejectedException)
        {
            _state.Transition(DeviceLinkPhase.DeviceRejected,
                message: "This device was rejected by the server. Use Re-link to recover.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Network failure — never a credential verdict. Mark Reconnecting;
            // the Reconnect command runs the bounded-backoff retry loop.
            _state.Transition(DeviceLinkPhase.Reconnecting,
                message: "Cannot reach the server. Use Reconnect to retry.");
        }
        catch (Exception ex)
        {
            _state.Transition(_state.State, message: $"Could not refresh status: {ex.Message}");
        }
        finally
        {
            _isBusy = false;
        }
    }

    /// <summary>State C/Reconnecting → "Reconnect" — bounded-backoff retry loop
    /// (quadratic + full jitter, cap 60s). Re-validates via /agents/me on each
    /// attempt; on Linked recovery, restarts the cloud services. Auth verdicts
    /// (401/403) break the loop immediately — they are not transient. Up to 5
    /// attempts; afterwards the user is left in Reconnecting with a retry hint.</summary>
    [RelayCommand]
    private async Task ReconnectAsync()
    {
        _isBusy = true;
        const int maxAttempts = 5;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            _state.Transition(DeviceLinkPhase.Reconnecting,
                message: $"Reconnecting… (attempt {attempt} of {maxAttempts})");
            try
            {
                var status = await _linking.RefreshStatusAsync();
                if (status.IsEnabled)
                {
                    _state.Transition(DeviceLinkPhase.Linked, status: status, message: null);
                    // Restart the cloud connection (heartbeat/sync/Socket.IO).
                    if (Application.Current is App app) { _ = app.OnPairingSucceededAsync(); }
                    return;
                }
                _state.Transition(DeviceLinkPhase.DeviceDisabled, status: status,
                    message: "This device was disabled by the shopkeeper. Ask them to re-enable it.");
                return;
            }
            catch (DeviceTokenRejectedException)
            {
                // Confirmed auth rejection — NOT transient. Stop retrying.
                _state.Transition(DeviceLinkPhase.DeviceRejected,
                    message: "This device was rejected by the server. Use Re-link to recover.");
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // Transient — backoff and retry (unless this was the last attempt).
                if (attempt == maxAttempts)
                {
                    _state.Transition(DeviceLinkPhase.Reconnecting,
                        message: "Could not reconnect after several attempts. Check your connection and try again.");
                    return;
                }
                var delay = PrintShopCompanion.Infrastructure.Linking.ReconnectBackoff.DelayFor(attempt);
                await Task.Delay(delay);
            }
            catch (Exception ex)
            {
                _state.Transition(_state.State, message: $"Reconnect failed: {ex.Message}");
                return;
            }
        }
    }

    /// <summary>State C/E → "Unlink" (T19) — confirm, then revoke server-side
    /// FIRST; clear the local device credential only on success.</summary>
    [RelayCommand(CanExecute = nameof(CanUnlink))]
    private async Task UnlinkAsync()
    {
        // Confirmation dialog — the XAML command parameter can gate this; the
        // ViewModel does the revocation. A destructive action is never silent.
        var ok = await _linking.UnlinkAsync();
        if (ok)
        {
            _state.ClearStatus();
            _state.Transition(DeviceLinkPhase.AuthenticatedUnlinked, message: "This PC was unlinked. Link it again to resume printing.");
        }
        else
        {
            _state.Transition(_state.State, message: "Unlink failed — the server may be unreachable. Try again.");
        }
    }

    /// <summary>Sign out (T18) — clears the account session ONLY; preserves
    /// the device credential, machineId, and local queue.</summary>
    [RelayCommand]
    private async Task SignOutAsync()
    {
        await _shopBackend.SignOutAsync();
        _state.Transition(DeviceLinkPhase.SignedOut, message: null);
        _nav.NavigateTo("Login");
    }

    private void ApplyLinkResult(LinkResult result)
    {
        switch (result.Outcome)
        {
            case LinkOutcome.Success:
                _state.Transition(DeviceLinkPhase.Linked, status: result.Status, message: null);
                // Start the device pipeline (heartbeat/sync/Socket.IO) — the
                // App's OnPairingSucceededAsync hook does this; Phase 4 wires
                // it through the DeviceLinkState coordinator.
                if (Application.Current is App app) { _ = app.OnPairingSucceededAsync(); }
                break;
            case LinkOutcome.AlreadyLinked:
                _state.Transition(DeviceLinkPhase.AuthenticatedUnlinked, message: result.Message ?? "Already linked. Use Re-link.");
                break;
            case LinkOutcome.EntitlementRequired:
                _state.Transition(DeviceLinkPhase.AuthenticatedUnlinked, message: result.Message ?? "Device limit reached.");
                break;
            case LinkOutcome.SessionExpired:
                _state.Transition(DeviceLinkPhase.SessionExpired, message: result.Message);
                break;
            case LinkOutcome.NetworkError:
                // Network failure — never a credential verdict (T13).
                _state.Transition(DeviceLinkPhase.Reconnecting, message: result.Message);
                break;
            default:
                _state.Transition(DeviceLinkPhase.AuthenticatedUnlinked, message: result.Message ?? "Linking failed.");
                break;
        }
    }

    private static string ShortId(string? id)
    {
        if (string.IsNullOrEmpty(id)) return "—";
        return id.Length <= 8 ? id : id[..8];
    }
}
