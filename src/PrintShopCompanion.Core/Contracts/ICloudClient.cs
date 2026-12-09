namespace PrintShopCompanion.Core.Contracts;

using PrintShopCompanion.Core.Models;

/// <summary>
/// The single cloud connection surface of the companion (rebuilt from scratch,
/// v2.0). One client owns the whole agent protocol of COMPANION_V1_CONTRACT
/// v1.3 — pairing, liveness, job dispatch/claim/lease, remote commands and
/// printer inventory. The previous generation split this across five
/// overlapping classes (HttpPrintShopBackend, HttpShopBackend,
/// SocketIoRealtimeClient, CommandPoller, SyncEngine); the rebuild collapses
/// them into one honest implementation.
///
/// <para>Authenticating model: <b>device token only</b> (contract §3,
/// <c>Authorization: Bearer &lt;deviceToken&gt;</c>). There is no shopkeeper
/// session login in this build — the desktop app is a paired print agent.</para>
///
/// <para>Failure semantics (contract §14), implemented by the client:</para>
/// <list type="bullet">
///  <item>401 → <see cref="DeviceTokenRejectedException"/> — never retried; the credential is revoked/rotated-away. The caller must clear the credential and stop.</item>
///  <item>403 DEVICE_DISABLED → <see cref="DeviceDisabledException"/> — never retried; surfaced to the shopkeeper.</item>
///  <item>429 → honoured <c>Retry-After</c>, one in-flight retry cap.</item>
///  <item>5xx / network → exponential backoff 1s, 2s, 4s, 8s (cap 30s), max 5 attempts.</item>
/// </list>
/// </summary>
public interface ICloudClient : IDisposable
{
    // ─── Pairing & credentials ────────────────────────────────────────────

    /// <summary>POST /companion/pair — exchange a pairing ticket (QR / URI scheme) for a device token. Contract §2.</summary>
    Task<PairResult> PairWithTicketAsync(string ticket, string deviceName, string? version = null, string? os = null, string? printerName = null, CancellationToken ct = default);

    /// <summary>
    /// Paste-token path (contract §15c): adopt a token minted by the shopkeeper
    /// on the web, then validate it live via <c>GET /agents/me</c>. Returns the
    /// resolved identity; throws <see cref="DeviceTokenRejectedException"/> for a
    /// mistyped/rotated/revoked token (401 answers identically by design).
    /// </summary>
    Task<PairResult> PairWithDeviceTokenAsync(string deviceToken, string deviceName, string? version = null, string? os = null, CancellationToken ct = default);

    /// <summary>POST /companion/token/rotate — mint a fresh device token. The NEW token is DPAPI-persisted before this method returns. Contract §15.</summary>
    Task<TokenRotationResult> RotateDeviceTokenAsync(CancellationToken ct = default);

    /// <summary>Revoke the local credential (clear memory + DPAPI store). Purely local — the server side is revoked by the shopkeeper.</summary>
    Task RevokeDeviceAsync(CancellationToken ct = default);

    /// <summary>GET /agents/me — resolve the current device's identity + presence. The reliable revocation/disabled self-discovery path when Socket.IO is down.</summary>
    Task<AgentStatus> GetAgentStatusAsync(CancellationToken ct = default);

    // ─── Liveness & realtime credentials ──────────────────────────────────

    /// <summary>POST /agents/heartbeat {printerName, version, os} — 15 s cadence. Contract §4.</summary>
    Task<HeartbeatResult> HeartbeatAsync(CancellationToken ct = default, string? printerName = null);

    /// <summary>POST /agents/token → {accessToken} — the 15-minute JWT used for the Socket.IO <c>auth</c> event. Contract §11.</summary>
    Task<string> ExchangeDeviceTokenForJwtAsync(CancellationToken ct = default);

    /// <summary>Cheap liveness probe (GET /agents/me with a short timeout). Used by the link state machine at startup and on outage recovery.</summary>
    Task<bool> IsReachableAsync(CancellationToken ct = default);

    // ─── Print jobs ───────────────────────────────────────────────────────

    /// <summary>
    /// GET /agents/jobs/pending (contract §9). Returns up to 10 oldest-first
    /// queued jobs mapped to local records; <c>failedJobs</c> entries are
    /// logged and NEVER enqueued. The mapping prefers the v1.2 task-aware
    /// fields (task/taskDownloadUrl/taskPdfSha256) and falls back to the
    /// file-level fields, exactly like the dispatch-event path.
    /// </summary>
    Task<IReadOnlyList<PrintJobRecord>> FetchPendingJobsAsync(CancellationToken ct = default);

    /// <summary>POST /agents/jobs/{id}/status — the atomic claim when status is "printing". Contract §10.</summary>
    Task<JobStatusReport> ReportJobStatusAsync(string jobId, string status, string? printerName = null, string? errorMessage = null, int? attempt = null, CancellationToken ct = default);

    /// <summary>POST /agents/jobs/{id}/received — durable receipt ack after the PDF is on disk, SHA-256 verified. Gates cloud deletion.</summary>
    Task<ReceiptAcknowledgement> MarkJobReceivedAsync(string jobId, string checksum, long sizeBytes, DateTimeOffset receivedAt, CancellationToken ct = default);

    /// <summary>
    /// Download a presigned PDF to the local cache, streaming through SHA-256.
    /// Refuses (throws) on a checksum mismatch against <paramref name="expectedSha256"/>
    /// — a mismatched document is never printed. Honours the 100 MB cap.
    /// </summary>
    Task<DownloadedPdf> DownloadPdfAsync(string jobId, Uri pdfUrl, string? expectedSha256, CancellationToken ct = default);

    /// <summary>POST /agents/jobs/{id}/lease/renew — extend the 60 s claim lease while a print is physically in flight. <c>Stale</c> is a benign no-op.</summary>
    Task<LeaseRenewalResult> RenewJobLeaseAsync(string jobId, CancellationToken ct = default);

    // ─── Remote commands ──────────────────────────────────────────────────

    /// <summary>GET /companion/commands (contract §6). The GET flips each returned command requested → delivered server-side.</summary>
    Task<IReadOnlyList<PendingCommand>> FetchPendingCommandsAsync(CancellationToken ct = default);

    /// <summary>POST /companion/commands — report a command outcome. <c>outcome_unknown</c> is terminal and never auto re-executed. Contract §7.</summary>
    Task<CommandReportResult> ReportCommandStatusAsync(string commandId, string status, string? result = null, CancellationToken ct = default);

    /// <summary>POST /agents/config/ack — the desired/reported printer-config loop. Contract §8b.</summary>
    Task<ConfigAckResult> ReportConfigAckAsync(string printerId, int ackRev, bool applied, string? error = null, CancellationToken ct = default);

    // ─── Printers ─────────────────────────────────────────────────────────

    /// <summary>POST /shop/printers/sync — push the Windows inventory to the dispatcher-gate feed. Non-fatal by contract (response is undocumented).</summary>
    Task SyncPrintersAsync(IReadOnlyList<PrinterInventoryEntry> printers, CancellationToken ct = default);

    // ─── Identity mirror (diagnostics + executor; backed by the shared auth state) ──

    /// <summary>A live device token is in memory (paired).</summary>
    bool IsAuthenticated { get; }

    /// <summary>The device identity as last resolved (null until paired/validated).</summary>
    DeviceRegistration? CurrentDevice { get; }

    /// <summary>The shop identity as last resolved (null until paired/validated).</summary>
    ShopInfo? CurrentShop { get; }

    /// <summary>App version text for diagnostics and the test-print/diagnostics payloads.</summary>
    string AppVersionText { get; }
}

/// <summary>GET /agents/me resolved identity (contract v1.3, non-secret only).</summary>
public sealed record AgentStatus(
    string? AgentId,
    string? Name,
    string? ShopId,
    string? ShopName,
    bool IsEnabled,
    string? Presence,
    DateTimeOffset? LastSeenAt,
    string? MachineId,
    string? AppVersion);

/// <summary>POST /agents/jobs/{id}/status result. <see cref="Skipped"/> means the transition was not applied (another agent claimed it, already completed, crash leftover from a previous session — see <see cref="Reason"/>).</summary>
public sealed record JobStatusReport(
    string? JobId,
    string? Status,
    bool Applied,
    bool Skipped,
    string? Reason);

/// <summary>POST /agents/jobs/{id}/received result. <see cref="CloudDeleteAfter"/> schedules the cloud-side cleanup.</summary>
public sealed record ReceiptAcknowledgement(
    string? JobId,
    bool Received,
    DateTimeOffset? CloudDeleteAfter,
    bool Skipped,
    string? Reason);

/// <summary>A downloaded, SHA-256-verified PDF on local disk.</summary>
public sealed record DownloadedPdf(
    string LocalPath,
    string Sha256,
    long SizeBytes);

/// <summary>POST /agents/jobs/{id}/lease/renew result. <see cref="Stale"/> is a benign no-op — stop renewing, nothing failed.</summary>
public sealed record LeaseRenewalResult(
    DateTimeOffset? LeaseExpiresAt,
    bool Stale,
    string? Reason);

/// <summary>POST /agents/heartbeat result.</summary>
public sealed record HeartbeatResult(
    DateTimeOffset ServerTime,
    bool TokenStillValid,
    string? RecommendedBackendVersion);

/// <summary>POST /companion/token/rotate result. The new token is returned once and DPAPI-persisted before anything else.</summary>
public sealed record TokenRotationResult(
    string DeviceToken,
    DateTimeOffset RotatedAt,
    DateTimeOffset? OverlapExpiresAt,
    string? Warning);

/// <summary>
/// A pairing endpoint failure with its contract error code (contract §14).
/// <see cref="IsExpired"/> distinguishes an expired ticket (401 whose message
/// says so) from an unrecognized one — both are 401 UNAUTHORIZED on the wire
/// by design; the server's message carries the distinction.
/// </summary>
public sealed class PairingTicketException(string code, bool isExpired, string message)
    : Exception(message)
{
    public string Code { get; } = code;
    public bool IsExpired { get; } = isExpired;
}

/// <summary>401 on a device-token-authed call: the token was revoked, rotated away, or never valid. Never retried; clear the credential.</summary>
public sealed class DeviceTokenRejectedException(string message, string? errorCode = null)
    : Exception(message)
{
    /// <summary>The contract error code from the envelope (e.g. DEVICE_TOKEN_INVALID), when the backend sent one.</summary>
    public string? ErrorCode { get; } = errorCode;
}

/// <summary>403 DEVICE_DISABLED: the device exists but isEnabled=false. Never retried; surface to the shopkeeper.</summary>
public sealed class DeviceDisabledException(string message) : Exception(message);

/// <summary>The backend answered, but not with the contract (e.g. an HTML error page on a misconfigured gateway). Never retried blindly.</summary>
public sealed class BackendMisconfiguredException(string message) : Exception(message);

/// <summary>The physical outcome of a print submission is UNKNOWABLE — the spooler may already have accepted the job (process started, then failed/was killed). NEVER retried and NEVER followed by a renderer fallback: a retry or fallback could print the same document twice on paper. Park the job (needs_review) for operator resolution.</summary>
public sealed class SpoolerOutcomeUncertainException : Exception
{
    public SpoolerOutcomeUncertainException(string message) : base(message) { }
}
