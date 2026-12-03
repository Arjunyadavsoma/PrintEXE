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

    // ── Unified device control: the program brief's target-state extensions ──
    /// <summary>True while the auto-updater is applying an update (Installing/Restarting window).</summary>
    public bool IsUpdating => _state == DeviceLinkPhase.Updating;
    /// <summary>True when the cloud connection has been down beyond the reconnect window (local-only operation; UI must say "offline or not responding", program brief §12.2).</summary>
    public bool IsOffline => _state == DeviceLinkPhase.Offline;
    /// <summary>True when the local queue database was quarantined after corruption and a fresh one was created (local queue empty; diagnostics shows the quarantine path).</summary>
    public bool IsRecoveryRequired => _state == DeviceLinkPhase.RecoveryRequired;

    // ── Unified device control: offline-vs-reconnecting bookkeeping ──
    private DateTimeOffset? _cloudOfflineSince;

    /// <summary>
    /// Record a cloud-connectivity observation (the App feeds this from
    /// SyncEngine.OnlineStatusChanged). Online clears the offline-since
    /// marker and restores Linked from Offline; offline starts (or keeps) the
    /// marker so <see cref="EvaluateOfflineTransition"/> can promote a
    /// prolonged outage from Reconnecting/NetworkUnavailable to
    /// <see cref="DeviceLinkPhase.Offline"/> on the next periodic tick.
    /// </summary>
    public void NoteCloudConnectivity(bool online)
    {
        if (online)
        {
            _cloudOfflineSince = null;
            if (_state == DeviceLinkPhase.Offline)
                Transition(DeviceLinkPhase.Linked, message: "Cloud connection restored");
        }
        else
        {
            _cloudOfflineSince ??= DateTimeOffset.UtcNow;
        }
    }

    /// <summary>
    /// Promote a PROLONGED outage to <see cref="DeviceLinkPhase.Offline"/>
    /// (distinct from Reconnecting: bounded active retry vs. local-only
    /// operation). Call on a periodic tick (the App uses 60s). No-op unless
    /// the outage has persisted past <paramref name="offlineAfter"/> AND the
    /// state is still a connectivity state — never overrides auth/rejection
    /// verdicts (T-series invariant).
    /// </summary>
    public void EvaluateOfflineTransition(TimeSpan offlineAfter)
    {
        if (_cloudOfflineSince is not { } since) return;
        if (_state != DeviceLinkPhase.Reconnecting && _state != DeviceLinkPhase.NetworkUnavailable) return;
        if (DateTimeOffset.UtcNow - since < offlineAfter) return;
        Transition(DeviceLinkPhase.Offline,
            message: "Offline — cloud connection unavailable for a prolonged period; running local-only (queue prints when the connection returns)");
    }

    /// <summary>Test-only backdoor: back-date the offline-since marker to
    /// simulate a PROLONGED outage without sleeping (production code sets it
    /// via <see cref="NoteCloudConnectivity"/>).</summary>
    internal void SetCloudOfflineSinceForTest(DateTimeOffset since) => _cloudOfflineSince = since;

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
/// <para>Unified device control extends the set toward the program brief's
/// target lifecycle: <see cref="Updating"/>, <see cref="Offline"/> (prolonged,
/// distinct from Reconnecting), and <see cref="RecoveryRequired"/>. All are
/// ADDITIVE — the T1–T22 transition suite is unchanged.</para>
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

    // ── Unified device control: target-state extensions (program brief) ──

    /// <summary>The auto-updater is applying an update (Installing →
    /// Restarting window). Entered from any state when the swap begins;
    /// a FAILED install restores the prior phase; a successful install ends
    /// in application restart (fresh state on relaunch). In-flight print
    /// jobs finish first — the updater never swaps mid-print (ADR-14.4).</summary>
    Updating,

    /// <summary>PROLONGED cloud disconnection — distinct from Reconnecting's
    /// bounded active retry. The device runs local-only (local queue is the
    /// local authority); the UI must say "offline or not responding" and
    /// never infer power state (program brief §12.2). Reached from
    /// Reconnecting/NetworkUnavailable when the outage outlasts the offline
    /// window; returns to Linked on a restored connection.</summary>
    Offline,

    /// <summary>The local queue database was quarantined after corruption and
    /// a fresh one was created (classify → quarantine → recreate). Cloud jobs
    /// keep flowing into the new queue; the quarantined copy is preserved for
    /// diagnostics. Local-only operation continues — the device is NOT
    /// blocked, but the state is surfaced so the shopkeeper knows local queue
    /// history was reset.</summary>
    RecoveryRequired,
}
