namespace PrintShopCompanion.Core.Contracts;

using PrintShopCompanion.Core.Models;

/// <summary>
/// The shopkeeper-facing backend. Authenticated via the shopkeeper's JWT
/// access token (issued by <c>POST /api/v1/auth/login</c>). This is the
/// primary interface for the Dashboard, Orders, Order Details, Payments,
/// Reports, Settings, the Cloud Print Console (cloud queue + job resolution)
/// and the device fleet screens.
/// </summary>
public interface IShopBackend
{
    /// <summary>True if we have a non-expired access token (or a refreshable one).</summary>
    bool IsAuthenticated { get; }

    /// <summary>The shopkeeper's user record (id, email, role, shopId). Null if not signed in.</summary>
    ShopkeeperUser? CurrentUser { get; }

    /// <summary>The shop profile (from GET /shops/me). Null if not yet fetched.</summary>
    ShopInfo? CurrentShop { get; }

    // ── Authentication ──────────────────────────────────────────────

    /// <summary>Sign in with email + password. Throws on 401 / rate-limit.</summary>
    Task<ShopSession> LoginAsync(string email, string password, CancellationToken ct = default);

    /// <summary>Refresh the access token using the refresh token.</summary>
    Task<ShopSession> RefreshAsync(string refreshToken, CancellationToken ct = default);

    /// <summary>Re-fetch the current user from GET /me — validates the access token.</summary>
    Task<ShopkeeperUser> GetCurrentUserAsync(CancellationToken ct = default);

    // ── Shop profile ───────────────────────────────────────────────

    /// <summary>GET /api/v1/shops/me</summary>
    Task<ShopInfo> GetShopAsync(CancellationToken ct = default);

    /// <summary>PATCH /api/v1/shops/me</summary>
    Task<ShopInfo> UpdateShopAsync(IDictionary<string, object?> patch, CancellationToken ct = default);

    // ── Orders ──────────────────────────────────────────────────────

    /// <summary>GET /api/v1/shops/me/orders?status=&amp;limit=&amp;offset=</summary>
    Task<(IReadOnlyList<OrderRecord> Orders, int Total)> ListOrdersAsync(
        OrderStatus? status = null, int limit = 50, int offset = 0, CancellationToken ct = default);

    /// <summary>GET /api/v1/shops/me/orders/{id}</summary>
    Task<OrderRecord> GetOrderAsync(string orderId, CancellationToken ct = default);

    /// <summary>PATCH /api/v1/shops/me/orders/{id} (currently only notes).</summary>
    Task<OrderRecord> UpdateOrderNotesAsync(string orderId, string? notes, CancellationToken ct = default);

    /// <summary>POST /api/v1/shops/me/orders/{id}/start — paid → printing.</summary>
    Task<OrderRecord> StartOrderAsync(string orderId, CancellationToken ct = default);

    /// <summary>POST /api/v1/shops/me/orders/{id}/complete — ready → collected (deletes files).</summary>
    Task<OrderRecord> CompleteOrderAsync(string orderId, CancellationToken ct = default);

    /// <summary>POST /api/v1/shops/me/orders/{id}/cancel — * → cancelled.</summary>
    Task<OrderRecord> CancelOrderAsync(string orderId, CancellationToken ct = default);

    /// <summary>GET /api/v1/shops/me/orders/{id}/files/{fileId}/download — returns the raw PDF bytes.</summary>
    Task<Stream> DownloadFileAsync(string orderId, string fileId, CancellationToken ct = default);

    // ── Analytics + reports ────────────────────────────────────────

    /// <summary>GET /api/v1/shops/me/analytics</summary>
    Task<ShopAnalytics> GetAnalyticsAsync(CancellationToken ct = default);

    /// <summary>GET /api/v1/shops/me/reports/daily?from=&amp;to=</summary>
    Task<IReadOnlyList<DailyReportRow>> GetDailyReportsAsync(DateOnly from, DateOnly to, CancellationToken ct = default);

    // ── Devices (print agents) ────────────────────────────────────

    /// <summary>POST /api/v1/agents/register — mints a new device token for this shop.</summary>
    Task<DeviceToken> RegisterDeviceAsync(string name, string? os = null, string? version = null, string? printerName = null, CancellationToken ct = default);

    /// <summary>GET /api/v1/shops/me/agents — lists all devices for this shop.</summary>
    Task<IReadOnlyList<DeviceRegistration>> ListDevicesAsync(CancellationToken ct = default);

    /// <summary>
    /// PATCH /api/v1/shops/me/devices/{deviceId} — enable or disable a device.
    /// v0.7.18 self-heal: free-tier shops are limited to ONE enabled device;
    /// when the stored token is dead-but-enabled, the stale row would block
    /// re-registration with ENTITLEMENT_REQUIRED. Disabling it (shopkeeper
    /// session = owner authority) frees the slot. The backend also accepts a
    /// rename via the same route — not needed here.
    /// </summary>
    Task SetDeviceEnabledAsync(string deviceId, bool isEnabled, CancellationToken ct = default);

    // ── Cloud queue (operator console) ────────────────────────────
    // The methods below carry DEFAULT interface bodies (the pattern used by
    // IPrintShopBackend.ServerAgentId) so the in-memory IShopBackend fakes in
    // the test suite stay source-compatible: only HttpShopBackend implements
    // the operator routes; fakes that never touch the cloud queue/fleet keep
    // compiling and throw a loud NotSupportedException if ever called.

    /// <summary>
    /// GET /api/v1/shop/queue — the live cloud queue for the operator
    /// console: every task with its status (one of the 12 queue statuses),
    /// priority, position, hold flag, executor mode and task-aware print
    /// settings. Ordered by the server (isHeld, priority, position, createdAt).
    /// </summary>
    Task<CloudQueueSnapshot> GetCloudQueueAsync(CancellationToken ct = default)
        => throw new NotSupportedException("Not supported by this IShopBackend implementation (the operator cloud-queue/fleet routes are HttpShopBackend-only).");

    /// <summary>
    /// POST /api/v1/shop/queue/{taskId}/action — hold, release, change
    /// priority, reprint or move a task to the top of the queue.
    /// <paramref name="priority"/> (0 or 10) is REQUIRED when (and only sent
    /// when) <paramref name="action"/> is <see cref="QueueAction.Priority"/>.
    /// </summary>
    Task<QueueActionResult> QueueActionAsync(string taskId, QueueAction action, int? priority = null, CancellationToken ct = default)
        => throw new NotSupportedException("Not supported by this IShopBackend implementation (the operator cloud-queue/fleet routes are HttpShopBackend-only).");

    /// <summary>
    /// POST /api/v1/shop/queue/reorder — move a task before/after another
    /// task, or to the top of the queue. At least one of
    /// <paramref name="beforeId"/>, <paramref name="afterId"/> or
    /// <paramref name="toTop"/> must be specified (server zod refine).
    /// </summary>
    Task ReorderQueueAsync(string taskId, string? beforeId = null, string? afterId = null, bool toTop = false, CancellationToken ct = default)
        => throw new NotSupportedException("Not supported by this IShopBackend implementation (the operator cloud-queue/fleet routes are HttpShopBackend-only).");

    /// <summary>
    /// POST /api/v1/shops/me/jobs/{jobId}/resolve — the operator's verdict
    /// for a job parked in <c>needs_review</c>/<c>uncertain</c>:
    /// <paramref name="outcome"/> "completed" or "failed", optional
    /// <paramref name="note"/> (≤300 chars). Server rate limit: 10/60s.
    /// <para>Throws <see cref="JobNotInReviewException"/> on 409
    /// JOB_NOT_IN_NEEDS_REVIEW (the job left review between the console
    /// refresh and the resolve tap) so the UI can say "This job is no longer
    /// waiting for review" instead of a generic failure.</para>
    /// </summary>
    Task<JobResolution> ResolveJobAsync(string jobId, string outcome, string? note = null, CancellationToken ct = default)
        => throw new NotSupportedException("Not supported by this IShopBackend implementation (the operator cloud-queue/fleet routes are HttpShopBackend-only).");

    /// <summary>
    /// GET /api/v1/shops/me/jobs?status= — the shop's print jobs with the
    /// device that handled each. <paramref name="status"/> optionally filters
    /// by one of the 12 queue statuses; null lists all jobs.
    /// </summary>
    Task<ShopJobsSnapshot> ListJobsAsync(string? status = null, CancellationToken ct = default)
        => throw new NotSupportedException("Not supported by this IShopBackend implementation (the operator cloud-queue/fleet routes are HttpShopBackend-only).");

    // ── Device fleet (shops/me/devices routes) ────────────────────

    /// <summary>
    /// GET /api/v1/shops/me/devices — the full device fleet with
    /// online/enabled flags. Richer than <see cref="ListDevicesAsync"/>
    /// (the agents route); both are kept — different screens, different shapes.
    /// </summary>
    Task<DeviceFleet> ListDevicesDetailedAsync(CancellationToken ct = default)
        => throw new NotSupportedException("Not supported by this IShopBackend implementation (the operator cloud-queue/fleet routes are HttpShopBackend-only).");

    /// <summary>
    /// GET /api/v1/shops/me/devices/{deviceId} — one device's dossier:
    /// health, kind/platform/appVersion/capabilities, its printers, the tasks
    /// it has claimed and the last 20 commands issued to it.
    /// </summary>
    Task<DeviceDetail> GetDeviceDetailAsync(string deviceId, CancellationToken ct = default)
        => throw new NotSupportedException("Not supported by this IShopBackend implementation (the operator cloud-queue/fleet routes are HttpShopBackend-only).");

    /// <summary>
    /// PATCH /api/v1/shops/me/devices/{deviceId} — rename a device
    /// (name, 2–120 chars, owner only). Sends ONLY <c>{ name }</c>;
    /// <see cref="SetDeviceEnabledAsync"/> covers the isEnabled half of the
    /// same route.
    /// </summary>
    Task<FleetDevice> RenameDeviceAsync(string deviceId, string name, CancellationToken ct = default)
        => throw new NotSupportedException("Not supported by this IShopBackend implementation (the operator cloud-queue/fleet routes are HttpShopBackend-only).");

    /// <summary>
    /// DELETE /api/v1/shops/me/devices/{deviceId} — revoke (unlink) a device
    /// through the devices route. The server requeues that device's queued
    /// jobs and reports how many were cancelled. Complements the agents-path
    /// revocation on HttpShopBackend (DELETE /agents/{agentId}), which stays
    /// unchanged for the local unlink flow.
    /// </summary>
    Task<DeviceRevocation> RevokeDeviceByIdAsync(string deviceId, CancellationToken ct = default)
        => throw new NotSupportedException("Not supported by this IShopBackend implementation (the operator cloud-queue/fleet routes are HttpShopBackend-only).");

    /// <summary>
    /// POST /api/v1/shops/me/devices/{deviceId}/rotate-token — mint a NEW
    /// device token (64-char hex) for a device. Shown ONCE — the server
    /// stores only a verifier; the old token keeps working for a short
    /// server-side overlap window.
    /// </summary>
    Task<DeviceTokenRotation> RotateDeviceTokenAsync(string deviceId, CancellationToken ct = default)
        => throw new NotSupportedException("Not supported by this IShopBackend implementation (the operator cloud-queue/fleet routes are HttpShopBackend-only).");

    /// <summary>Sign out — clears the in-memory session. The persisted credentials file is NOT deleted (the shopkeeper may re-login).</summary>
    Task SignOutAsync(CancellationToken ct = default);
}

// ───────────────────── Cloud queue (operator console) ─────────────────────

/// <summary>
/// The action verb for POST /api/v1/shop/queue/{taskId}/action. Serialized as
/// the lowercase wire names ("hold", "release", "priority", "reprint", "toTop")
/// via <see cref="QueueActionExtensions.ToWire"/>.
/// </summary>
public enum QueueAction
{
    Hold,
    Release,
    Priority,
    Reprint,
    ToTop,
}

/// <summary>Wire strings for <see cref="QueueAction"/> (mirrors OrderStatusExtensions.ToWire).</summary>
public static class QueueActionExtensions
{
    /// <summary>The lowercase wire name the SaaS zod union expects.</summary>
    public static string ToWire(this QueueAction action) => action switch
    {
        QueueAction.Hold     => "hold",
        QueueAction.Release  => "release",
        QueueAction.Priority => "priority",
        QueueAction.Reprint  => "reprint",
        QueueAction.ToTop    => "toTop",
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };
}

/// <summary>GET /api/v1/shop/queue response: the task list and the server's count.</summary>
public sealed record CloudQueueSnapshot(IReadOnlyList<CloudQueueTask> Tasks, int Count);

/// <summary>
/// One task in the shop's cloud queue (GET /api/v1/shop/queue). Statuses:
/// queued, assigned, dispatched, received, printing, spooled, completed,
/// printed, uncertain, failed, cancelled, needs_review.
/// </summary>
public sealed record CloudQueueTask
{
    /// <summary>The queue-task id (uuid).</summary>
    public required string Id { get; init; }

    /// <summary>The originating order id — null for walk-in/manual tasks.</summary>
    public string? OrderId { get; init; }

    public required string FileId { get; init; }

    /// <summary>One of the 12 queue statuses (kept as the wire string — forward-compatible with statuses added server-side).</summary>
    public required string Status { get; init; }

    /// <summary>0 (normal) or 10 (high).</summary>
    public int Priority { get; init; }

    /// <summary>Server-assigned ordering position within the queue.</summary>
    public required string Position { get; init; }

    /// <summary>True while an operator is holding this task.</summary>
    public bool IsHeld { get; init; }

    /// <summary>"AUTO" | "MANUAL_ONLY".</summary>
    public required string ExecutorMode { get; init; }

    /// <summary>The agent that claimed the task — null while unclaimed.</summary>
    public string? ClaimedByAgentId { get; init; }

    /// <summary>Task kind: "full" | "color_set" | "bw_set" — null when not a set task.</summary>
    public string? Kind { get; init; }

    public int? Copies { get; init; }

    /// <summary>"bw" | "color" — null when not part of the task settings.</summary>
    public string? ColorMode { get; init; }

    /// <summary>Set label for multi-set tasks ("A", "B", …) — null for single-set.</summary>
    public string? SetLabel { get; init; }

    /// <summary>Target printer id — null for the default printer.</summary>
    public string? PrinterId { get; init; }

    /// <summary>Optimistic-concurrency version (server increments on every transition).</summary>
    public int Version { get; init; }

    /// <summary>"PC" | "MOBILE" — the executor kind that last touched the task, or null.</summary>
    public string? LastExecutorKind { get; init; }

    /// <summary>Display label of the last executor ("Auto" or the agent name).</summary>
    public required string ExecutorLabel { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>POST /api/v1/shop/queue/{taskId}/action response: { action, taskId, done }.</summary>
public sealed record QueueActionResult(string Action, string TaskId, bool Done);

/// <summary>POST /api/v1/shops/me/jobs/{jobId}/resolve response.</summary>
public sealed record JobResolution(string JobId, string Status, string? ResolvedBy, DateTimeOffset? ResolvedAt, string? Message);

/// <summary>GET /api/v1/shops/me/jobs response: the job list and the server's count.</summary>
public sealed record ShopJobsSnapshot(IReadOnlyList<ShopJobSummary> Jobs, int Count);

/// <summary>One print-job row from GET /api/v1/shops/me/jobs.</summary>
public sealed record ShopJobSummary
{
    public required string JobId { get; init; }
    public required string FileId { get; init; }
    public string? FileName { get; init; }

    /// <summary>One of the 12 queue statuses (see <see cref="CloudQueueTask"/>).</summary>
    public required string Status { get; init; }

    public int Attempts { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? QueuedAt { get; init; }
    public string? DeviceId { get; init; }
    public string? DeviceName { get; init; }
    public string? DevicePrinterName { get; init; }
}

// ───────────────────── Device fleet (shops/me/devices) ─────────────────────

/// <summary>GET /api/v1/shops/me/devices response: the fleet rows.</summary>
public sealed record DeviceFleet(IReadOnlyList<FleetDevice> Devices);

/// <summary>
/// One device row from GET /api/v1/shops/me/devices — also the updated row a
/// PATCH on the same route returns.
/// </summary>
public sealed record FleetDevice
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public bool IsOnline { get; init; }
    public bool IsEnabled { get; init; }
    public DateTimeOffset? LastSeenAt { get; init; }
    public string? PrinterName { get; init; }
    public string? Version { get; init; }
    public string? Os { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>GET /api/v1/shops/me/devices/{deviceId} — the full device dossier.</summary>
public sealed record DeviceDetail
{
    // ── the fleet-row fields (same as FleetDevice) ──
    public required string Id { get; init; }
    public required string Name { get; init; }
    public bool IsOnline { get; init; }
    public bool IsEnabled { get; init; }
    public DateTimeOffset? LastSeenAt { get; init; }
    public string? PrinterName { get; init; }
    public string? Version { get; init; }
    public string? Os { get; init; }
    public DateTimeOffset CreatedAt { get; init; }

    // ── detail-only fields ──
    /// <summary>"online" | "stale" | "offline" | "disabled".</summary>
    public required string Health { get; init; }

    /// <summary>"PC" | "MOBILE".</summary>
    public required string Kind { get; init; }

    public string? Platform { get; init; }
    public string? AppVersion { get; init; }
    public IReadOnlyList<string> Capabilities { get; init; } = Array.Empty<string>();
    public string? AgentName { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }

    // ── related collections ──
    public IReadOnlyList<DevicePrinter> Printers { get; init; } = Array.Empty<DevicePrinter>();
    public IReadOnlyList<DeviceActiveTask> ActiveTasks { get; init; } = Array.Empty<DeviceActiveTask>();

    /// <summary>The last 20 commands issued to this device.</summary>
    public IReadOnlyList<DeviceCommand> Commands { get; init; } = Array.Empty<DeviceCommand>();
}

/// <summary>A printer reported by a device (GET /shops/me/devices/{id} printers[]).</summary>
public sealed record DevicePrinter
{
    public required string Id { get; init; }
    public required string SystemName { get; init; }
    public string? DisplayName { get; init; }
    public bool SupportsColor { get; init; }
    public bool SupportsDuplex { get; init; }
    public IReadOnlyList<string> PaperSizes { get; init; } = Array.Empty<string>();
    public required string Status { get; init; }
    public bool Enabled { get; init; }
    public DateTimeOffset? LastSeenAt { get; init; }
}

/// <summary>A queue task a device has claimed (GET /shops/me/devices/{id} activeTasks[]).</summary>
public sealed record DeviceActiveTask
{
    public required string Id { get; init; }
    public required string Status { get; init; }
    public DateTimeOffset? ClaimLeaseExpiresAt { get; init; }
    public int Version { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
}

/// <summary>A recent remote command (GET /shops/me/devices/{id} commands[] — last 20).</summary>
public sealed record DeviceCommand
{
    public required string Id { get; init; }
    public required string CommandType { get; init; }
    public required string Status { get; init; }

    /// <summary>The command payload as a raw JSON object (kept verbatim for display/diagnostics).</summary>
    public System.Text.Json.JsonElement? Payload { get; init; }

    /// <summary>The execution result as a raw JSON object, when the command finished.</summary>
    public System.Text.Json.JsonElement? Result { get; init; }

    public string? InitiatedBy { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public DateTimeOffset? DeliveredAt { get; init; }
    public DateTimeOffset? ExecutedAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>DELETE /api/v1/shops/me/devices/{deviceId} response.</summary>
public sealed record DeviceRevocation(string Id, string Name, bool Revoked, int CancelledJobs, string? Message);

/// <summary>
/// POST /api/v1/shops/me/devices/{deviceId}/rotate-token response.
/// <c>DeviceToken</c> is the NEW credential (64-char hex) — shown ONCE.
/// </summary>
public sealed record DeviceTokenRotation(string Id, string Name, string DeviceToken, string? Warning, DateTimeOffset? RotatedAt);

// ───────────────────────── Cloud-queue exceptions ─────────────────────────

/// <summary>
/// Thrown by <see cref="IShopBackend.ResolveJobAsync"/> when the backend
/// answers 409 <c>JOB_NOT_IN_NEEDS_REVIEW</c>: the job left
/// needs_review/uncertain between the console refresh and the resolve tap
/// (another operator resolved it, the agent reported a terminal status, or
/// the server's stale-recovery worker moved it on). Distinct from a generic
/// failure so the UI can show "This job is no longer waiting for review" and
/// refresh the queue instead of surfacing an error banner.
/// </summary>
public sealed class JobNotInReviewException : Exception
{
    /// <summary>The backend's stable error code for this rejection.</summary>
    public const string Code = "JOB_NOT_IN_NEEDS_REVIEW";

    public JobNotInReviewException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
