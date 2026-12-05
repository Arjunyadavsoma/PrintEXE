namespace PrintShopCompanion.Infrastructure.Linking;

using System.Security.Cryptography;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Infrastructure.Backend;

/// <summary>
/// The app version reported at registration (same value the App's
/// <c>AppVersion.Short</c> surfaces: Directory.Build.props sets one Version
/// for every project in the solution, so the Infrastructure assembly's
/// version IS the app version). Kept in short "X.Y.Z" form for the wire.
/// </summary>
internal static class LinkingAppVersion
{
    public static string Short
    {
        get
        {
            var v = typeof(LinkingAppVersion).Assembly.GetName().Version;
            return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }
}

/// <summary>
/// Outcome of a link / re-link attempt. The DeviceLinkViewModel maps each to
/// a distinct user-facing state (docs/device-linking/DEVICE-STATE-MACHINE.md T5–T9).
/// </summary>
public enum LinkOutcome
{
    /// <summary>Linked + validated. <see cref="LinkResult.Status"/> is non-null.</summary>
    Success,
    /// <summary>409 DEVICE_ALREADY_LINKED — this machine already has an enabled row; offer explicit re-link.</summary>
    AlreadyLinked,
    /// <summary>403 ENTITLEMENT_REQUIRED — plan limit; offer explicit slot-freeing.</summary>
    EntitlementRequired,
    /// <summary>Account session died mid-link (refresh dead). Device token untouched.</summary>
    SessionExpired,
    /// <summary>Network/DNS/TLS/timeout — credentials preserved, retry with backoff.</summary>
    NetworkError,
    /// <summary>Any other failure (surfaces the message).</summary>
    Failed,
}

/// <summary>Result of a link / re-link attempt.</summary>
public sealed record LinkResult(LinkOutcome Outcome, DeviceLinkStatus? Status, string? Message, string? ExistingAgentName)
{
    public static LinkResult Ok(DeviceLinkStatus s) => new(LinkOutcome.Success, s, null, null);
    public static LinkResult Err(LinkOutcome o, string? m = null, string? existing = null) => new(o, null, m, existing);
}

/// <summary>
/// Device linking (Phase 3): single-flight orchestration behind PrintEXE's
/// explicit "Link this device" / "Re-link" / "Unlink" actions.
///
/// <para>The retired silent auto-repair path (<c>App.xaml.cs.TryAutoRepairPairingAsync</c>)
/// did register → validate → persist automatically on a 401. This service
/// performs the SAME primitives, but only when the shopkeeper explicitly
/// clicks the action — never as a side effect of a rejected heartbeat. No
/// slot-freeing (disabling other devices) happens without a confirmation
/// dialog in the DeviceLinkViewModel.</para>
///
/// <para>Credential rules (docs/device-linking/ARCHITECTURE.md R1–R5):
/// the account session and the device credential stay independent. A link
/// failure never wipes the session; an unlink revokes server-side FIRST and
/// clears the local device credential only on success (the session, machineId,
/// and local queue are always preserved).</para>
/// </summary>
public sealed class LinkingService
{
    private readonly ICredentialStore _store;
    private readonly Func<HttpShopBackend?> _shopBackend;
    private readonly Func<HttpPrintShopBackend?> _printBackend;
    private readonly SemaphoreSlim _linkGate = new(1, 1);

    /// <summary>Construct. The backend factories return null when the DI-resolved
    /// instance isn't the HTTP concrete type (test fakes) — callers surface a
    /// clear "backend not available" error instead of a cast crash.</summary>
    public LinkingService(
        ICredentialStore store,
        Func<HttpShopBackend?> shopBackend,
        Func<HttpPrintShopBackend?> printBackend)
    {
        _store = store;
        _shopBackend = shopBackend;
        _printBackend = printBackend;
    }

    /// <summary>
    /// Re-fetch the current-device status from GET /agents/me. Used by the
    /// Device Link page's "Refresh connection" action and the Reconnect path.
    /// Throws <see cref="DeviceTokenRejectedException"/> on 401 (caller →
    /// DeviceRejected) and surfaces 403 DEVICE_DISABLED. Network failures
    /// throw <see cref="HttpRequestException"/>/<see cref="TaskCanceledException"/>
    /// (caller → Reconnecting with backoff — never a credential verdict).
    /// </summary>
    public async Task<DeviceLinkStatus> RefreshStatusAsync(CancellationToken ct = default)
    {
        var printBackend = _printBackend();
        if (printBackend is null)
            throw new InvalidOperationException("Backend not available.");
        return await printBackend.GetAgentStatusAsync(ct);
    }

    /// <summary>
    /// Ensure a stable machineId exists in the DPAPI bundle, generating + persisting
    /// one on first link. Merge semantics: never wipes Session or DeviceToken.
    /// </summary>
    public async Task<string> EnsureMachineIdAsync(CancellationToken ct = default)
    {
        var existing = await _store.LoadAsync(ct);
        if (existing is { MachineId: { Length: >= 8 } mid })
            return mid;

        // 32 hex chars (Guid N format) — fits the server's min 8 / max 64
        // validation, no hyphens (URL/JSON-safe). NON-SECRET: a dedupe hint.
        var generated = Guid.NewGuid().ToString("N");
        await _store.SaveAsync((existing ?? new StoredCredentials()) with { MachineId = generated }, ct);
        return generated;
    }

    /// <summary>
    /// Link this device: ensure machineId → register (account JWT) → validate
    /// + DPAPI-persist the token (via the existing PairWithDeviceTokenAsync
    /// path) → fetch /agents/me to confirm enabled → merge the new DeviceToken
    /// + machineId into the bundle. The token is never displayed; it transits
    /// TLS → DPAPI in one motion.
    /// </summary>
    public async Task<LinkResult> LinkAsync(string deviceName, CancellationToken ct = default)
    {
        var shopBackend = _shopBackend();
        var printBackend = _printBackend();
        if (shopBackend is null || printBackend is null)
            return LinkResult.Err(LinkOutcome.Failed, "Backend not available.");
        if (string.IsNullOrWhiteSpace(deviceName))
            return LinkResult.Err(LinkOutcome.Failed, "Enter a name for this computer.");

        // Single-flight: two concurrent "Link" clicks share one in-flight
        // registration (mirrors the refresh single-flight lesson).
        await _linkGate.WaitAsync(ct);
        try
        {
            var machineId = await EnsureMachineIdAsync(ct);

            // 1. Register (account JWT). Server resolves the shop; machineId
            //    dedupes → 409 if this PC already has an enabled row.
            DeviceToken token;
            try
            {
                token = await shopBackend.RegisterDeviceForLinkAsync(
                    deviceName.Trim(),
                    os: "win32",
                    version: LinkingAppVersion.Short,
                    printerName: null,
                    machineId: machineId,
                    platform: "windows",
                    appVersion: LinkingAppVersion.Short,
                    ct: ct);
            }
            catch (PrintShopApiException ex) when (ex.ErrorCode == "DEVICE_ALREADY_LINKED")
            {
                return LinkResult.Err(LinkOutcome.AlreadyLinked,
                    "This computer is already linked to this shop. Use Re-link to replace it.",
                    existing: ex.Message);
            }
            catch (PrintShopApiException ex) when (ex.ErrorCode == "ENTITLEMENT_REQUIRED" || ex.ErrorCode == "QUOTA_EXCEEDED")
            {
                // P1 fix (release audit M2): the SaaS's device-limit denial is
                // 402 QUOTA_EXCEEDED (requireQuota 'maxDevices' — app-error.ts,
                // quota-gate.ts) with error.details {limit, planKey, renewalRoute};
                // ENTITLEMENT_REQUIRED (403) is the documented legacy code.
                // Accept BOTH so the EntitlementRequired outcome (state machine
                // T8 — explicit slot-free UI) actually fires.
                return LinkResult.Err(LinkOutcome.EntitlementRequired, ex.Message);
            }
            catch (PrintShopApiException ex) when (ex.ErrorCode == "UNAUTHORIZED" || ex.ErrorCode == "DEVICE_REFRESH_INVALID" || ex.ErrorCode == "DEVICE_REFRESH_REPLAYED" || ex.ErrorCode == "DEVICE_REFRESH_EXPIRED")
            {
                // Session died mid-link. Device token (if any) is untouched.
                return LinkResult.Err(LinkOutcome.SessionExpired, "Your session has expired. Sign in again, then link the device.");
            }
            catch (PrintShopApiException ex)
            {
                return LinkResult.Err(LinkOutcome.Failed, ex.Message);
            }
            catch (HttpRequestException)
            {
                return LinkResult.Err(LinkOutcome.NetworkError, "Cannot reach the server. Check your connection and try again.");
            }
            catch (TaskCanceledException)
            {
                return LinkResult.Err(LinkOutcome.NetworkError, "The server took too long to respond. Try again.");
            }

            // 2. Validate + DPAPI-persist the token (existing path: heartbeat
            //    + PersistDeviceTokenAsync). This also primes printBackend's
            //    in-memory _token so GetAgentStatusAsync can call /agents/me.
            try
            {
                await printBackend.PairWithDeviceTokenAsync(token.Token, ct);
            }
            catch (InvalidOperationException ex)
            {
                // PairWithDeviceTokenAsync wraps heartbeat rejection here.
                return LinkResult.Err(LinkOutcome.Failed, $"Device token validation failed: {ex.Message}");
            }
            catch (HttpRequestException)
            {
                return LinkResult.Err(LinkOutcome.NetworkError, "Linked, but could not validate against the server. Retry or Reconnect.");
            }
            catch (TaskCanceledException)
            {
                return LinkResult.Err(LinkOutcome.NetworkError, "Linked, but validation timed out. Retry or Reconnect.");
            }

            // 3. Confirm enabled via /agents/me (the reliable status path).
            DeviceLinkStatus status;
            try
            {
                status = await printBackend.GetAgentStatusAsync(ct);
            }
            catch (DeviceTokenRejectedException)
            {
                // Registered but immediately rejected — should not happen on a
                // fresh registration, but fail safely if it does.
                return LinkResult.Err(LinkOutcome.Failed, "The device was registered but the server rejected its token. Try Re-link.");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // Network failure AFTER successful registration + persist:
                // the link DID succeed (token is persisted); the status check
                // is best-effort. Return Success with a best-effort status.
                return LinkResult.Ok(new DeviceLinkStatus
                {
                    AgentId = token.AgentId,
                    Name = deviceName.Trim(),
                    MachineId = machineId,
                    ShopId = token.ShopId,
                    ShopName = token.ShopName,
                    IsEnabled = true,
                    Presence = "offline",
                    LastSeenAt = null,
                    RegisteredAt = DateTimeOffset.UtcNow,
                    AppVersion = LinkingAppVersion.Short,
                    Os = "win32",
                });
            }

            // 4. Merge the new DeviceToken + machineId into the bundle (the
            //    raw-token file was already written by PairWithDeviceTokenAsync;
            //    this keeps the bundle coherent for restart restore).
            var bundle = await _store.LoadAsync(ct);
            await _store.SaveAsync((bundle ?? new StoredCredentials()) with
            {
                Session = bundle?.Session,           // preserved
                DeviceToken = token,
                MachineId = machineId,
            }, ct);

            return LinkResult.Ok(status);
        }
        finally
        {
            _linkGate.Release();
        }
    }

    /// <summary>
    /// Unlink this device: revoke server-side FIRST (DELETE /agents/{id}),
    /// then clear the local device credential from the bundle. The account
    /// session, machineId, and local queue are always preserved. Returns false
    /// on network failure (never a revocation verdict) so the caller can
    /// surface "unlink failed; try again".
    /// </summary>
    public async Task<bool> UnlinkAsync(CancellationToken ct = default)
    {
        var shopBackend = _shopBackend();
        if (shopBackend is null)
            return false;

        var bundle = await _store.LoadAsync(ct);
        var agentId = bundle?.DeviceToken?.AgentId;
        if (string.IsNullOrWhiteSpace(agentId))
            return true; // nothing to unlink locally — treat as success

        var revoked = await shopBackend.RevokeDeviceAsync(agentId, ct);
        if (!revoked)
            return false;

        // Server confirmed revocation → clear the LOCAL device credential.
        // Preserve Session, MachineId, and the local queue (R3 + R5).
        await _store.SaveAsync((bundle ?? new StoredCredentials()) with
        {
            Session = bundle?.Session,
            DeviceToken = null,
            MachineId = bundle?.MachineId,
        }, ct);
        return true;
    }

    /// <summary>
    /// Re-link: revoke the existing row (if any) then link a fresh one. A
    /// confirmed, explicit action — never silent. If revoke fails on a
    /// network error, the link proceeds anyway only when the old token is
    /// already rejected server-side (DeviceTokenRejectedException); otherwise
    /// it returns a SessionExpired/NetworkError result so the user can retry.
    /// </summary>
    public async Task<LinkResult> RelinkAsync(string deviceName, CancellationToken ct = default)
    {
        var printBackend = _printBackend();
        // Best-effort revoke of the old row. If the old token is already dead
        // server-side, revoke is a no-op (404 → true). If the network is down,
        // we do NOT proceed — re-linking over a possibly-still-live old row
        // would race the entitlement limit.
        var bundle = await _store.LoadAsync(ct);
        if (bundle?.DeviceToken?.AgentId is { Length: > 0 } oldAgentId)
        {
            var revoked = await UnlinkAsync(ct);
            if (!revoked)
            {
                // Confirm the old token is actually dead server-side before
                // proceeding (otherwise an entitlement wall is likely).
                if (printBackend is not null)
                {
                    try
                    {
                        // Prime the backend with the old token for the status check.
                        // (PairWithDeviceTokenAsync sets _token; if the old token is
                        // already in the raw file, RestoreAsync would have primed it.)
                        _ = await printBackend.GetAgentStatusAsync(ct);
                        // Token still valid server-side → do NOT re-link over it.
                        return LinkResult.Err(LinkOutcome.NetworkError,
                            "Could not revoke the existing link (the server may be unreachable). Try again.");
                    }
                    catch (DeviceTokenRejectedException)
                    {
                        // Old token is dead — safe to proceed with a fresh link.
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                    {
                        return LinkResult.Err(LinkOutcome.NetworkError,
                            "Cannot reach the server to verify the old link. Try again.");
                    }
                }
                else
                {
                    return LinkResult.Err(LinkOutcome.NetworkError,
                        "Could not revoke the existing link. Try again.");
                }
            }
        }

        return await LinkAsync(deviceName, ct);
    }
}
