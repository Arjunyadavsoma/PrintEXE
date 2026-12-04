namespace PrintShopCompanion.Core.Services;

using PrintShopCompanion.Core.Models;

/// <summary>
/// The SINGLE authoritative, thread-safe authentication-state store for the
/// whole companion process (2026-12-04 incident remediation).
///
/// <para>ROOT CAUSE this fixes: <see cref="Infrastructure.Backend.HttpShopBackend"/>
/// and <see cref="Infrastructure.Backend.HttpPrintShopBackend"/> are registered
/// as TYPED HTTP CLIENTS — transient by design (HTTP transport lifetime).
/// Each used to keep the account session / device token in an INSTANCE
/// field, so every DI resolution produced a fresh instance with
/// <c>_session == null</c>. The shopkeeper signed in on one instance, then
/// clicked "Link this device"; <c>LinkingService</c> resolved a DIFFERENT
/// instance and <c>EnsureAuthenticated()</c> threw
/// <see cref="InvalidOperationException"/>: "Not signed in" — the 2026-12-04
/// crash stack (DeviceLinkViewModel → LinkingService → RegisterDeviceForLinkAsync
/// → SendAuthedAsync → EnsureAuthenticated). <see cref="Infrastructure.Backend.HttpPrintShopBackend"/>
/// carried a per-instance lazy disk-restore band-aid for the DEVICE token;
/// the ACCOUNT session had none, and the band-aid still let two instances
/// diverge after a rotation.</para>
///
/// <para>ARCHITECTURE: transport stays transient (typed clients keep their
/// socket hygiene); only the STATE is shared. Every consumer — the backends,
/// LinkingService, JobProcessor, SyncEngine, Socket.IO manager, command
/// poller, heartbeat — resolves THIS singleton and observes the same
/// session/token at the same moment. Writes raise change events exactly
/// once per transition, regardless of which instance performed them.</para>
///
/// <para>Separation of concerns (docs/device-linking/ARCHITECTURE.md R1–R5):
/// the ACCOUNT session (shopkeeper identity) and the DEVICE credential
/// (machine identity) are independent stores in one provider. An account
/// sign-out never touches the device token; a device unlink never touches
/// the session.</para>
/// </summary>
public sealed class AuthSessionState
{
    private readonly object _gate = new();

    private ShopSession? _session;
    private ShopInfo? _shop;
    private DeviceToken? _deviceToken;
    private DeviceRegistration? _device;

    // ── Change notifications ────────────────────────────────────────
    // Raised OUTSIDE the gate (never hold a lock across user code).
    // Handlers run on the writer's thread — UI subscribers must marshal.

    /// <summary>Account session set, refreshed, restored or cleared. Null = signed out.</summary>
    public event Action<ShopSession?>? SessionChanged;

    /// <summary>The backend CONFIRMED the refresh token is dead (server 401) — sign-in required.</summary>
    public event Action? SessionRevoked;

    /// <summary>Device token set (pair/link/rotation/restore) or cleared (unlink). Null = not paired.</summary>
    public event Action<DeviceToken?>? DeviceTokenChanged;

    /// <summary>Device registration snapshot set or cleared (pair status refresh).</summary>
    public event Action<DeviceRegistration?>? DeviceChanged;

    // ── Account session ─────────────────────────────────────────────

    /// <summary>The current account session, or null when signed out. Thread-safe snapshot.</summary>
    public ShopSession? CurrentSession
    {
        get { lock (_gate) return _session; }
    }

    /// <summary>True when a session exists AND its access token has not expired.</summary>
    public bool IsAuthenticated
    {
        get { lock (_gate) return _session is not null && _session.AccessExpiresAt > DateTimeOffset.UtcNow; }
    }

    /// <summary>
    /// Set/replace the session (login, refresh rotation, startup restore).
    /// Fires <see cref="SessionChanged"/> once with the new snapshot.
    /// </summary>
    public void SetSession(ShopSession session)
    {
        ShopSession snapshot;
        lock (_gate)
        {
            _session = session;
            snapshot = session;
        }
        RaiseSessionChanged(snapshot);
    }

    /// <summary>
    /// Clear the session (explicit sign-out, or a server-confirmed revocation).
    /// Does NOT touch the device credential. Fires <see cref="SessionChanged"/> with null.
    /// </summary>
    public void ClearSession()
    {
        lock (_gate) _session = null;
        RaiseSessionChanged(null);
    }

    /// <summary>
    /// The server CONFIRMED the credential is dead (401 on refresh). Clears
    /// the session and fires <see cref="SessionRevoked"/> — exactly once per
    /// confirmation, no matter how many transient backend instances observed it.
    /// </summary>
    public void RevokeSession()
    {
        lock (_gate) _session = null;
        RaiseSessionChanged(null);
        SessionRevoked?.Invoke();
    }

    // ── Cached shop profile (mirrors the session's shop; display data) ──

    public ShopInfo? CurrentShop
    {
        get { lock (_gate) return _shop; }
    }

    public void SetShop(ShopInfo shop)
    {
        lock (_gate) _shop = shop;
    }

    public void ClearShop()
    {
        lock (_gate) _shop = null;
    }

    // ── Device credential (machine identity — independent of the account) ──

    /// <summary>The current device token, or null when this machine is not paired.</summary>
    public DeviceToken? CurrentDeviceToken
    {
        get { lock (_gate) return _deviceToken; }
    }

    /// <summary>True when a device credential is present (not the same as server-side enabled).</summary>
    public bool HasDeviceToken
    {
        get { lock (_gate) return _deviceToken is not null; }
    }

    /// <summary>
    /// Set/replace the device token (link, rotation, lazy disk restore).
    /// Fires <see cref="DeviceTokenChanged"/> once with the new snapshot.
    /// </summary>
    public void SetDeviceToken(DeviceToken token)
    {
        DeviceToken snapshot;
        lock (_gate)
        {
            _deviceToken = token;
            snapshot = token;
        }
        DeviceTokenChanged?.Invoke(snapshot);
    }

    /// <summary>
    /// Clear the device credential (unlink — server-side revoke already done).
    /// Does NOT touch the account session.
    /// </summary>
    public void ClearDeviceToken()
    {
        lock (_gate) _deviceToken = null;
        DeviceTokenChanged?.Invoke(null);
    }

    // ── Device registration snapshot (display/registration state) ──

    public DeviceRegistration? CurrentDevice
    {
        get { lock (_gate) return _device; }
    }

    public void SetDevice(DeviceRegistration device)
    {
        lock (_gate) _device = device;
        DeviceChanged?.Invoke(device);
    }

    public void ClearDevice()
    {
        lock (_gate) _device = null;
        DeviceChanged?.Invoke(null);
    }

    // ── Raising (outside the gate; handler failures never break state) ──

    private void RaiseSessionChanged(ShopSession? snapshot)
    {
        try { SessionChanged?.Invoke(snapshot); }
        catch
        {
            // A failed subscriber must never roll back a state transition.
        }
    }
}
