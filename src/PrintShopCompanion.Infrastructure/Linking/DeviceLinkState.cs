namespace PrintShopCompanion.Infrastructure.Linking;

using PrintShopCompanion.Core.Models;

/// <summary>
/// Device linking (Phase 3): the explicit authentication/linking state
/// machine owner for PrintEXE (docs/device-linking/DEVICE-STATE-MACHINE.md §1).
///
/// <para>Replaces the implicit <c>devicePaired</c> / <c>sessionRestored</c> /
/// <c>LastRestoreWasAuthRejection</c> booleans scattered through
/// <c>App.xaml.cs</c> with a single source of truth. UI, navigation, and
/// service-start decisions read from this enum — never from parallel flags.</para>
///
/// <para>The transitions themselves (T1–T22) are driven by the callers
/// (startup restore, LinkingService consumers, the DeviceLinkViewModel),
/// which call <see cref="Transition"/> with the target state + payload. This
/// keeps the coordinator a simple, testable observable rather than embedding
/// a state-machine engine — the classification rules (confirmed-rejection vs
/// network) live at the call sites that have the HTTP context.</para>
/// </summary>
public sealed class DeviceLinkState
{
    private DeviceLinkPhase _state = DeviceLinkPhase.SignedOut;
    private DeviceLinkStatus? _status;
    private string? _message;

    /// <summary>Raised on whatever thread called <see cref="Transition"/> —
    /// subscribers (ViewModels) marshal to the UI thread themselves.</summary>
    public event Action? Changed;

    /// <summary>The current state. One of <see cref="DeviceLinkPhase"/>.</summary>
    public DeviceLinkPhase State
    {
        get => _state;
        private set { _state = value; Changed?.Invoke(); }
    }

    /// <summary>The last server-validated device status (non-secret), or null
    /// when the device is not linked / status unknown. Bound by the Device
    /// Link page's status fields.</summary>
    public DeviceLinkStatus? Status
    {
        get => _status;
        private set { _status = value; Changed?.Invoke(); }
    }

    /// <summary>Human-readable context for the current state (error reason,
    /// "linking…", recovery instructions). Bound by the UI.</summary>
    public string? Message
    {
        get => _message;
        private set { _message = value; Changed?.Invoke(); }
    }

    // ── Convenience booleans for XAML binding (States A–E, ARCHITECTURE.md §6) ──
    public bool IsUnlinked => _state == DeviceLinkPhase.AuthenticatedUnlinked;
    public bool IsLinking => _state == DeviceLinkPhase.LinkingDevice;
    public bool IsLinked => _state == DeviceLinkPhase.Linked;
    public bool IsReconnecting => _state == DeviceLinkPhase.Reconnecting;
    public bool NeedsSignIn => _state == DeviceLinkPhase.SignedOut || _state == DeviceLinkPhase.SessionExpired || _state == DeviceLinkPhase.Authenticating;
    public bool IsDeviceRejected => _state == DeviceLinkPhase.DeviceRejected;
    public bool IsDeviceDisabled => _state == DeviceLinkPhase.DeviceDisabled;
    public bool IsNetworkUnavailable => _state == DeviceLinkPhase.NetworkUnavailable;

    /// <summary>Atomically transition to a new state with an optional status
    /// payload + message. All fields update together (one Changed event).</summary>
    public void Transition(DeviceLinkPhase next, DeviceLinkStatus? status = null, string? message = null)
    {
        _state = next;
        _status = status ?? _status; // keep last status unless caller clears it
        _message = message;
        Changed?.Invoke();
    }

    /// <summary>Clear the device status (e.g. after unlink clears the local credential).</summary>
    public void ClearStatus()
    {
        _status = null;
        _message = null;
        Changed?.Invoke();
    }
}

/// <summary>
/// The PrintEXE authentication/linking states (DEVICE-STATE-MACHINE.md §1).
/// Orthogonal recovery states (Reconnecting, SessionExpired, DeviceRejected,
/// DeviceDisabled, NetworkUnavailable) are reachable from Linked/Auth'd states.
/// </summary>
public enum DeviceLinkPhase
{
    /// <summary>No account session and no valid device credential.</summary>
    SignedOut,
    /// <summary>Sign-in submitted, awaiting the server response.</summary>
    Authenticating,
    /// <summary>Account signed in, device NOT linked. State A — the Device Link page's primary state.</summary>
    AuthenticatedUnlinked,
    /// <summary>"Link this device" in flight (register → persist → validate). State B.</summary>
    LinkingDevice,
    /// <summary>Device linked + validated; heartbeat/sync/Socket.IO running. State C.</summary>
    Linked,
    /// <summary>Transient network/DNS/TLS failure or 5xx during a cloud op — bounded backoff, credentials preserved.</summary>
    Reconnecting,
    /// <summary>Account session expired beyond refresh. Device credential preserved. State D.</summary>
    SessionExpired,
    /// <summary>Device token rejected (401 DEVICE_TOKEN_INVALID). Session + queue preserved. State E (rejected).</summary>
    DeviceRejected,
    /// <summary>Device admin-disabled (403 DEVICE_DISABLED). Session + queue preserved. State E (disabled).</summary>
    DeviceDisabled,
    /// <summary>Backend unreachable at startup / during a cloud op; credentials preserved; retrying.</summary>
    NetworkUnavailable,
}
