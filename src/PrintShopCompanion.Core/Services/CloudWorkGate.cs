namespace PrintShopCompanion.Core.Services;

/// <summary>
/// Unified-device-control — Incident C closure (program brief §7/§26 rules
/// 13-14): a shared circuit breaker that STOPS all non-essential cloud work
/// (printer inventory pushes, sync pulls) the moment the device credential is
/// REJECTED or the device is DISABLED — while local-only operation (the local
/// queue, local printing, diagnostics) keeps working by design.
///
/// Who trips it: the app's existing 401/403 circuit breakers
/// (HandleDeviceCredentialRejected / HandleDeviceDisabled) and the same
/// verdicts observed inside PrinterSyncService/SyncEngine call paths.
/// Who clears it: a successful authenticated cloud call (heartbeat OK,
/// explicit re-link, device re-enable) — never a timer (a transient network
/// failure must NOT trip this gate; only AUTH VERDICTS do).
/// </summary>
public sealed class CloudWorkGate
{
    private volatile bool _blocked;
    private volatile string? _reason;

    /// <summary>True when cloud work must stop (auth verdict received). Cloud calls would 401/403.</summary>
    public bool IsBlocked => _blocked;

    /// <summary>Why the gate is blocked (for logs/diagnostics; never credential material).</summary>
    public string? Reason => _reason;

    /// <summary>Trip the gate — call ONLY on a confirmed auth verdict (401 device-token rejected / 403 disabled), never on network errors.</summary>
    public void Trip(string reason)
    {
        if (!_blocked)
        {
            _blocked = true;
            _reason = reason;
        }
    }

    /// <summary>Clear the gate — a successful authenticated cloud call proves the credential works again.</summary>
    public void Clear()
    {
        if (_blocked)
        {
            _blocked = false;
            _reason = null;
        }
    }
}
