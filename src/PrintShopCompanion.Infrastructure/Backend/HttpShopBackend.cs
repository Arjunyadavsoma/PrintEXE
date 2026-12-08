namespace PrintShopCompanion.Infrastructure.Backend;

using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Shared.Dto;

/// <summary>
/// HTTP client for the shopkeeper-facing API (auth, orders, analytics, shop profile).
/// Authenticated via the shopkeeper's JWT access token. Auto-refreshes when the
/// access token expires (one retry per call).
///
/// <para>This is the <em>shopkeeper</em> backend. The print-agent backend
/// (<see cref="HttpPrintShopBackend"/>) is a separate client authenticated via
/// the device token. The two clients coexist in the same process — the
/// shopkeeper signs in once, then registers a device, then the background
/// engine uses the device token for job-related calls.</para>
/// </summary>
public sealed class HttpShopBackend : IShopBackend, IDisposable
{
    private readonly HttpClient _http;
    private readonly IOptionsMonitor<BackendOptions> _opts;
    private readonly ILogger<HttpShopBackend> _logger;
    /// <summary>
    /// SHARED authentication state (2026-12-04 crash fix). This typed client
    /// is TRANSIENT — every DI resolution used to get its own `_session`
    /// field, so the instance that performed login/restore held the session
    /// while every other resolution threw "Not signed in"
    /// (DeviceLinkViewModel → LinkingService → RegisterDeviceForLinkAsync
    /// → SendAuthedAsync → EnsureAuthenticated). The session now lives in this
    /// process-wide singleton: login, refresh, restore and revocation are
    /// visible to EVERY instance (and every other consumer) immediately.
    /// HTTP transport stays transient; only the STATE is shared.
    /// </summary>
    private readonly AuthSessionState _auth;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Write-side serializer for routes whose zod schema declares fields as
    /// <c>.optional()</c> but NOT <c>.nullable()</c> — a literal JSON null
    /// fails validation with 400 VALIDATION_ERROR (the exact defect class
    /// that broke <c>agents/jobs/[id]/status</c> reporting once; see
    /// HttpPrintShopBackend.JsonWrite for the sibling fix). The
    /// <c>agents/register</c> payload has nullable <c>os/version/printerName/
    /// machineId</c> — those nulls must be OMITTED, not serialized.
    /// Internal so tests can assert the omission.
    /// </summary>
    internal static readonly JsonSerializerOptions JsonOmitNulls = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public HttpShopBackend(HttpClient http, IOptionsMonitor<BackendOptions> opts, ILogger<HttpShopBackend> logger, AuthSessionState auth)
    {
        _http = http;
        _opts = opts;
        _logger = logger;
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
    }

    public bool IsAuthenticated => _auth.IsAuthenticated;

    /// <summary>
    /// v0.7.20 (FIX: session persistence): fired whenever the session is
    /// REFRESHED. The refresh token is single-use — RefreshAsync rotates it in
    /// memory, and the old code never wrote the rotated token back to the
    /// credential file. On the next launch the stored refresh token was
    /// already-used ("Refresh token is invalid, expired, or already used"),
    /// the session was dead and auto re-pairing was skipped. The App persists
    /// the refreshed session through this event, so the NEXT launch always has
    /// a live token pair.
    /// </summary>
    public event Action<ShopSession>? SessionChanged
    {
        add => _auth.SessionChanged += value;
        remove => _auth.SessionChanged -= value;
    }

    /// <summary>
    /// v1.0.2 (production incident 2026-12-01): fired when the backend
    /// CONFIRMS the refresh token is dead — /auth/refresh answered 401
    /// (invalid, expired, revoked, or already used; the server-side replay
    /// guard is authoritative). The in-memory session is cleared BEFORE this
    /// fires; the App clears the persisted session so the next launch does not
    /// retry a known-dead token, and surfaces sign-in instead of looping in a
    /// misleading "authenticated but nothing syncs" state. Network failures
    /// and 5xx NEVER fire this — only a confirmed credential rejection does.
    /// </summary>
    public event Action? SessionRevoked
    {
        add => _auth.SessionRevoked += value;
        remove => _auth.SessionRevoked -= value;
    }

    /// <summary>Single-flight refresh state: concurrent 401s must share ONE rotation.</summary>
    private readonly object _refreshFlightLock = new();
    private volatile Task<ShopSession>? _refreshFlight;
    private string? _refreshFlightToken;
    public ShopkeeperUser? CurrentUser => _auth.CurrentSession?.User;
    public ShopInfo? CurrentShop => _auth.CurrentShop;

    /// <summary>Restore a saved session (startup). Writes the SHARED state — every
    /// transient instance (and every other consumer) sees it immediately.</summary>
    public void RestoreSession(ShopSession session) => _auth.SetSession(session);

    /// <summary>Restore the cached shop profile (after RestoreSession succeeds).</summary>
    public void RestoreShop(ShopInfo shop) => _auth.SetShop(shop);

    // ── Authentication ──────────────────────────────────────────────

    public async Task<ShopSession> LoginAsync(string email, string password, CancellationToken ct = default)
    {
        var url = ApiUrl("auth/login");
        var resp = await _http.PostAsJsonAsync(url, new { email, password }, ct);
        var session = await ReadEnvelopeAsync<LoginResponseDto>(resp, ct);
        var now = DateTimeOffset.UtcNow;
        var newSession = new ShopSession
        {
            AccessToken   = session.AccessToken,
            RefreshToken  = session.RefreshToken,
            ExpiresIn     = session.ExpiresIn,
            AccessExpiresAt = now.AddSeconds(session.ExpiresIn),
            User = new ShopkeeperUser
            {
                Id     = session.User.Id,
                Email  = session.User.Email,
                Role   = session.User.Role,
                ShopId = session.User.ShopId
            },
            IssuedAt = now
        };
        _logger.LogInformation("Shopkeeper {Email} signed in (shop={ShopId})", email, session.User.ShopId);
        _auth.SetSession(newSession);
        return newSession;
    }

    public async Task<ShopSession> RefreshAsync(string refreshToken, CancellationToken ct = default)
    {
        // v1.0.2 SINGLE-FLIGHT (production incident 2026-12-01): the refresh
        // token is single-use; two concurrent 401s (sync tick + UI request)
        // both calling /auth/refresh with the SAME token made the loser's
        // request a genuine replay — the server 401'd it ('already used') and
        // the session died even though the winner had just rotated it
        // successfully. All concurrent refreshes for the same token now share
        // ONE in-flight request; each caller resumes with the SAME rotated
        // session. A refresh for a DIFFERENT token (stale caller after a
        // completed rotation) runs separately.
        Task<ShopSession> flight;
        lock (_refreshFlightLock)
        {
            if (_refreshFlight is { IsCompleted: false } running && _refreshFlightToken == refreshToken)
            {
                flight = running;
            }
            else
            {
                _refreshFlightToken = refreshToken;
                // Start the flight on the thread pool: invoking the async
                // method inline would run its synchronous prefix (and, with a
                // synchronously-completing HTTP path, its ENTIRE body) INSIDE
                // this lock — a second caller arriving in that window would
                // see a completed flight and issue a duplicate rotation (the
                // exact replay the single-flight exists to prevent; caught by
                // the Windows CI gate). Task.Run makes the flight in-progress
                // the instant it is registered and releases the lock before
                // any handler code runs. The first caller's cancellation
                // token governs the shared flight (app-internal callers;
                // cancellation is shutdown-level).
                flight = Task.Run(() => RefreshCoreAsync(refreshToken, ct));
                _refreshFlight = flight;
            }
        }
        return await flight;
    }

    private async Task<ShopSession> RefreshCoreAsync(string refreshToken, CancellationToken ct)
    {
        var url = ApiUrl("auth/refresh");
        using var resp = await _http.PostAsJsonAsync(url, new { refreshToken }, ct);

        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            // CONFIRMED dead credential (the server's replay/expiry guard is
            // authoritative: invalid, expired, revoked, or already used).
            // Clear the session and tell the App — never loop retrying a
            // known-invalid token, never keep a misleading authenticated
            // state. Network failures and 5xx never reach this branch.
            _auth.RevokeSession();  // clears shared state; raises SessionChanged(null)+SessionRevoked once
            _logger.LogWarning(
                "Refresh token rejected by the backend (401) — session revoked; sign-in required");
            throw new PrintShopApiException(HttpStatusCode.Unauthorized, "UNAUTHORIZED",
                "Refresh token is invalid, expired, or already used. Sign in again.");
        }

        var dto = await ReadEnvelopeAsync<RefreshResponseDto>(resp, ct);
        var now = DateTimeOffset.UtcNow;
        // Read the SHARED session — under the transient-client fix another
        // instance may have logged in / restored while this one was idle.
        var existing = _auth.CurrentSession
            ?? throw new InvalidOperationException("Cannot refresh — no existing session");
        var rotated = existing with
        {
            AccessToken   = dto.AccessToken,
            RefreshToken  = dto.RefreshToken,
            AccessExpiresAt = now.AddSeconds(900),  // backend doesn't return expiresIn on refresh; assume 15 min
            IssuedAt = now
        };
        // v0.7.20: surface the rotated (single-use) refresh token so the App
        // persists it — otherwise the next launch retries an already-used
        // token and the session dies. With single-flight there is exactly ONE
        // rotation per token; every waiter receives this same session.
        // SetSession publishes SessionChanged to EVERY consumer (all
        // transient instances + App subscribers) exactly once.
        _auth.SetSession(rotated);
        return rotated;
    }

    public async Task<ShopkeeperUser> GetCurrentUserAsync(CancellationToken ct = default)
    {
        var resp = await SendAuthedAsync(HttpMethod.Get, "me", ct);
        var user = await ReadEnvelopeAsync<UserDto>(resp, ct);
        return new ShopkeeperUser
        {
            Id = user.Id, Email = user.Email, Role = user.Role, ShopId = user.ShopId
        };
    }

    // ── Shop profile ────────────────────────────────────────────────

    public async Task<ShopInfo> GetShopAsync(CancellationToken ct = default)
    {
        var resp = await SendAuthedAsync(HttpMethod.Get, "shops/me", ct);
        var dto = await ReadEnvelopeAsync<ShopDto>(resp, ct);
        var shop = MapShop(dto);
        _auth.SetShop(shop);
        return shop;
    }

    public async Task<ShopInfo> UpdateShopAsync(IDictionary<string, object?> patch, CancellationToken ct = default)
    {
        var resp = await SendAuthedAsync(HttpMethod.Patch, "shops/me", ct, patch);
        var dto = await ReadEnvelopeAsync<ShopDto>(resp, ct);
        var shop = MapShop(dto);
        _auth.SetShop(shop);
        return shop;
    }

    // ── Orders ──────────────────────────────────────────────────────

    public async Task<(IReadOnlyList<OrderRecord> Orders, int Total)> ListOrdersAsync(
        OrderStatus? status = null, int limit = 50, int offset = 0, CancellationToken ct = default)
    {
        var q = $"?limit={limit}&offset={offset}";
        if (status is { } s) q += $"&status={s.ToWire()}";
        var resp = await SendAuthedAsync(HttpMethod.Get, $"shops/me/orders{q}", ct);
        var envelope = await ReadEnvelopeWithPaginationAsync<List<OrderDto>>(resp, ct);
        var orders = (envelope.Data ?? new List<OrderDto>()).Select(d => MapOrder(d)).ToList();
        return (orders, envelope.Pagination?.Total ?? orders.Count);
    }

    public async Task<OrderRecord> GetOrderAsync(string orderId, CancellationToken ct = default)
    {
        var resp = await SendAuthedAsync(HttpMethod.Get, $"shops/me/orders/{orderId}", ct);
        var dto = await ReadEnvelopeAsync<OrderDto>(resp, ct);
        return MapOrder(dto);
    }

    public async Task<OrderRecord> UpdateOrderNotesAsync(string orderId, string? notes, CancellationToken ct = default)
    {
        var resp = await SendAuthedAsync(HttpMethod.Patch, $"shops/me/orders/{orderId}", ct, new { notes });
        var dto = await ReadEnvelopeAsync<OrderDto>(resp, ct);
        return MapOrder(dto);
    }

    public async Task<OrderRecord> StartOrderAsync(string orderId, CancellationToken ct = default)
    {
        var resp = await SendAuthedAsync(HttpMethod.Post, $"shops/me/orders/{orderId}/start", ct);
        // The /start endpoint returns { orderId, status, dispatched:[...] }, not the full OrderDto.
        // Re-fetch the order to get the full record.
        await ReadEnvelopeAsync<JsonElement>(resp, ct);
        return await GetOrderAsync(orderId, ct);
    }

    public async Task<OrderRecord> CompleteOrderAsync(string orderId, CancellationToken ct = default)
    {
        var resp = await SendAuthedAsync(HttpMethod.Post, $"shops/me/orders/{orderId}/complete", ct);
        await ReadEnvelopeAsync<JsonElement>(resp, ct);
        return await GetOrderAsync(orderId, ct);
    }

    public async Task<OrderRecord> CancelOrderAsync(string orderId, CancellationToken ct = default)
    {
        var resp = await SendAuthedAsync(HttpMethod.Post, $"shops/me/orders/{orderId}/cancel", ct);
        await ReadEnvelopeAsync<JsonElement>(resp, ct);
        return await GetOrderAsync(orderId, ct);
    }

    public async Task<Stream> DownloadFileAsync(string orderId, string fileId, CancellationToken ct = default)
    {
        var resp = await SendAuthedAsync(HttpMethod.Get, $"shops/me/orders/{orderId}/files/{fileId}/download", ct);
        if (resp.StatusCode == HttpStatusCode.Redirect)
        {
            // Follow the redirect to the presigned S3/R2 URL manually.
            var location = resp.Headers.Location;
            if (location is null) throw new InvalidOperationException("Redirect has no Location header");
            var redirectResp = await _http.GetAsync(location, ct);
            redirectResp.EnsureSuccessStatusCode();
            return await redirectResp.Content.ReadAsStreamAsync(ct);
        }
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStreamAsync(ct);
    }

    // ── Analytics + reports ────────────────────────────────────────

    public async Task<ShopAnalytics> GetAnalyticsAsync(CancellationToken ct = default)
    {
        var resp = await SendAuthedAsync(HttpMethod.Get, "shops/me/analytics", ct);
        var dto = await ReadEnvelopeAsync<AnalyticsDto>(resp, ct);
        return MapAnalytics(dto);
    }

    public async Task<IReadOnlyList<DailyReportRow>> GetDailyReportsAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var q = $"?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}";
        var resp = await SendAuthedAsync(HttpMethod.Get, $"shops/me/reports/daily{q}", ct);
        var dto = await ReadEnvelopeAsync<List<DailyReportRowDto>>(resp, ct);
        return dto.Select(MapDaily).ToList();
    }

    // ── Devices ─────────────────────────────────────────────────────

    public async Task<DeviceToken> RegisterDeviceAsync(string name, string? os = null, string? version = null, string? printerName = null, CancellationToken ct = default)
    {
        // Device-linking Phase 3: the no-arg overload delegates to the
        // machineId-aware overload (legacy callers keep working — null
        // machineId makes the server skip dedupe).
        return await RegisterDeviceForLinkAsync(name, os, version, printerName, machineId: null, platform: null, appVersion: version, ct: ct);
    }

    /// <summary>
    /// Device linking (Phase 3): account-authed device registration behind
    /// PrintEXE's explicit "Link this device" action. Sends the stable
    /// <paramref name="machineId"/> (a client-generated GUID, DPAPI-persisted)
    /// so the server can answer 409 DEVICE_ALREADY_LINKED for a re-link
    /// attempt instead of minting a duplicate row. The shop is resolved
    /// SERVER-SIDE from the account session — no client-supplied shop
    /// identity is trusted. The device token is returned ONCE over TLS and
    /// pipes straight to DPAPI; it is never displayed or copy-pasted.
    /// <para>Distinct name from <see cref="RegisterDeviceAsync(string, string?, string?, string?, CancellationToken)"/>
    /// to avoid C# overload ambiguity (both would be applicable when the extra
    /// args default). The legacy 4-arg overload delegates here with a null
    /// machineId (server skips dedupe).</para>
    /// </summary>
    /// <param name="machineId">Stable client GUID (non-secret dedupe hint). Null = skip dedupe.</param>
    /// <param name="platform">e.g. "windows". Optional.</param>
    /// <param name="appVersion">App version reported to the dashboard. Optional (defaults to <paramref name="version"/> when omitted).</param>
    public async Task<DeviceToken> RegisterDeviceForLinkAsync(
        string name,
        string? os = null,
        string? version = null,
        string? printerName = null,
        string? machineId = null,
        string? platform = null,
        string? appVersion = null,
        CancellationToken ct = default)
    {
        var resp = await SendAuthedAsync(HttpMethod.Post, "agents/register", ct, new
        {
            name,
            os,
            version,
            printerName,
            kind = "PC",
            platform = platform ?? "windows",
            appVersion = appVersion ?? version,
            machineId,
        }, JsonOmitNulls);
        var dto = await ReadEnvelopeAsync<RegisterAgentResponseDto>(resp, ct);
        return new DeviceToken
        {
            AgentId = dto.AgentId,
            ShopId  = dto.ShopId,
            ShopName = dto.ShopName,
            Token   = dto.DeviceToken,
            IssuedAt = DateTimeOffset.UtcNow
        };
    }

    public async Task<IReadOnlyList<DeviceRegistration>> ListDevicesAsync(CancellationToken ct = default)
    {
        var resp = await SendAuthedAsync(HttpMethod.Get, "shops/me/agents", ct);
        var dto = await ReadEnvelopeAsync<List<AgentDto>>(resp, ct);
        return dto.Select(a => new DeviceRegistration
        {
            DeviceId = a.Id,
            ShopId = "",
            Hostname = "",
            OperatingSystem = a.Os ?? "",
            AppVersion = a.Version ?? "",
            RegisteredAt = DateTimeOffset.UtcNow,
            LastSeenAt = a.LastSeenAt ?? DateTimeOffset.UtcNow,
            Revoked = false,
            Name = a.Name,
            IsOnline = a.IsOnline,
            PrinterName = a.PrinterName,
            Version = a.Version,
            Os = a.Os
        }).ToList();
    }

    public async Task SetDeviceEnabledAsync(string deviceId, bool isEnabled, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("Device id cannot be empty", nameof(deviceId));
        // PATCH /api/v1/shops/me/devices/{deviceId} — body schema on the SaaS
        // is z.object({ name?, isEnabled? }).refine(at-least-one). We only
        // ever flip the enabled flag (rename stays a dashboard action).
        var resp = await SendAuthedAsync(HttpMethod.Patch, $"shops/me/devices/{Uri.EscapeDataString(deviceId)}", ct, new { isEnabled });
        await ReadEnvelopeAsync<System.Text.Json.JsonElement>(resp, ct);
    }

    /// <summary>
    /// Device linking (Phase 3): DELETE /api/v1/agents/{agentId} — revoke
    /// (unlink) this device from the shop. Account-authed (owner authority).
    /// The server requeues queued jobs, deletes the agent row (token hash
    /// gone = revoked), emits a Socket.IO <c>device:revoked</c> event, and
    /// audit-logs the revocation. PrintEXE clears the LOCAL device credential
    /// ONLY after this returns true (or via the documented safe-recovery path
    /// when the server is unreachable and revocation is provably queued).
    /// Never throws on network failure — returns false so the caller can
    /// surface "unlink failed; the server may be unreachable; try again".
    /// </summary>
    public async Task<bool> RevokeDeviceAsync(string agentId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(agentId))
            throw new ArgumentException("Agent id cannot be empty", nameof(agentId));
        try
        {
            var resp = await SendAuthedAsync(HttpMethod.Delete, $"agents/{Uri.EscapeDataString(agentId)}", ct);
            // 200/204 = revoked. 404 = already gone (treat as success — the
            // end state the caller wants is "no server-side row", which holds).
            if (resp.IsSuccessStatusCode || (int)resp.StatusCode == 404)
            {
                resp.Dispose();
                return true;
            }
            // 403/401 = not owner / dead session — caller surfaces as auth error.
            await ReadEnvelopeAsync<System.Text.Json.JsonElement>(resp, ct);
            return false;
        }
        catch (HttpRequestException)
        {
            // Network/TLS/DNS — NEVER a revocation verdict. Caller retries.
            return false;
        }
        catch (TaskCanceledException)
        {
            return false;
        }
    }

    public Task SignOutAsync(CancellationToken ct = default)
    {
        _auth.ClearSession();
        _auth.ClearShop();
        return Task.CompletedTask;
    }

    // ── Cloud queue (operator console) ─────────────────────────────

    public async Task<CloudQueueSnapshot> GetCloudQueueAsync(CancellationToken ct = default)
    {
        var resp = await SendAuthedAsync(HttpMethod.Get, "shop/queue", ct);
        var dto = await ReadEnvelopeAsync<CloudQueueEnvelopeDto>(resp, ct);
        var tasks = dto.Tasks ?? new List<CloudQueueTaskDto>();
        return new CloudQueueSnapshot(tasks.Select(MapCloudQueueTask).ToList(), dto.Count);
    }

    public async Task<QueueActionResult> QueueActionAsync(string taskId, QueueAction action, int? priority = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            throw new ArgumentException("Task id cannot be empty", nameof(taskId));
        // The route's zod schema is a discriminated union: `priority` is
        // REQUIRED for action=="priority" (0 or 10) and NOT accepted for the
        // other verbs — the body omits it unless action==Priority, and a
        // Priority action without a value is rejected locally (the server
        // would 400 VALIDATION_ERROR).
        if (action == QueueAction.Priority && priority is null)
            throw new ArgumentException("priority (0 or 10) is required when the action is Priority", nameof(priority));
        object body = action == QueueAction.Priority
            ? new { action = action.ToWire(), priority }
            : new { action = action.ToWire() };
        var resp = await SendAuthedAsync(HttpMethod.Post, $"shop/queue/{Uri.EscapeDataString(taskId)}/action", ct, body);
        var dto = await ReadEnvelopeAsync<QueueActionResponseDto>(resp, ct);
        return new QueueActionResult(dto.Action, dto.TaskId, dto.Done);
    }

    public async Task ReorderQueueAsync(string taskId, string? beforeId = null, string? afterId = null, bool toTop = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            throw new ArgumentException("Task id cannot be empty", nameof(taskId));
        // The zod refine requires at least one anchor (beforeId/afterId/toTop);
        // a body with none fails 400 server-side — reject locally instead of
        // paying a round-trip for a guaranteed validation error.
        if (beforeId is null && afterId is null && !toTop)
            throw new ArgumentException("Specify at least one of beforeId, afterId or toTop", nameof(beforeId));
        // beforeId/afterId are .optional() but NOT .nullable() — literal nulls
        // fail validation, so OMIT them (JsonOmitNulls; see agents/register).
        var resp = await SendAuthedAsync(HttpMethod.Post, "shop/queue/reorder", ct, new { taskId, beforeId, afterId, toTop }, JsonOmitNulls);
        await ReadEnvelopeAsync<QueueReorderResponseDto>(resp, ct);
    }

    public async Task<JobResolution> ResolveJobAsync(string jobId, string outcome, string? note = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            throw new ArgumentException("Job id cannot be empty", nameof(jobId));
        if (outcome is not ("completed" or "failed"))
            throw new ArgumentException("outcome must be \"completed\" or \"failed\"", nameof(outcome));
        // note is .max(300).optional() — omit rather than send null (the zod
        // field is optional-not-nullable; a literal null is a 400).
        var resp = await SendAuthedAsync(HttpMethod.Post, $"shops/me/jobs/{Uri.EscapeDataString(jobId)}/resolve", ct, new { outcome, note }, JsonOmitNulls);
        try
        {
            var dto = await ReadEnvelopeAsync<JobResolutionResponseDto>(resp, ct);
            return new JobResolution(dto.JobId, dto.Status, dto.ResolvedBy, dto.ResolvedAt, dto.Message);
        }
        catch (PrintShopApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict
            && ex.ErrorCode == JobNotInReviewException.Code)
        {
            // 409 JOB_NOT_IN_NEEDS_REVIEW: the job left needs_review/uncertain
            // between the console refresh and the resolve tap (another
            // operator, a terminal agent report, or the stale-recovery
            // worker). Typed so the UI shows "This job is no longer waiting
            // for review" + refreshes instead of a generic failure banner.
            throw new JobNotInReviewException(ex.Message, ex);
        }
    }

    public async Task<ShopJobsSnapshot> ListJobsAsync(string? status = null, CancellationToken ct = default)
    {
        var q = status is { } s ? $"?status={Uri.EscapeDataString(s)}" : "";
        var resp = await SendAuthedAsync(HttpMethod.Get, $"shops/me/jobs{q}", ct);
        var dto = await ReadEnvelopeAsync<ShopJobsEnvelopeDto>(resp, ct);
        var jobs = dto.Jobs ?? new List<ShopJobDto>();
        return new ShopJobsSnapshot(jobs.Select(MapShopJob).ToList(), dto.Count);
    }

    // ── Device fleet (shops/me/devices routes) ─────────────────────

    public async Task<DeviceFleet> ListDevicesDetailedAsync(CancellationToken ct = default)
    {
        var resp = await SendAuthedAsync(HttpMethod.Get, "shops/me/devices", ct);
        var dto = await ReadEnvelopeAsync<DeviceFleetEnvelopeDto>(resp, ct);
        var devices = dto.Devices ?? new List<DeviceDto>();
        return new DeviceFleet(devices.Select(MapFleetDevice).ToList());
    }

    public async Task<DeviceDetail> GetDeviceDetailAsync(string deviceId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("Device id cannot be empty", nameof(deviceId));
        var resp = await SendAuthedAsync(HttpMethod.Get, $"shops/me/devices/{Uri.EscapeDataString(deviceId)}", ct);
        var dto = await ReadEnvelopeAsync<DeviceDetailEnvelopeDto>(resp, ct);
        return MapDeviceDetail(dto);
    }

    public async Task<FleetDevice> RenameDeviceAsync(string deviceId, string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("Device id cannot be empty", nameof(deviceId));
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Device name cannot be empty", nameof(name));
        // The PATCH zod schema is { name?, isEnabled? }.refine(at-least-one):
        // rename sends ONLY the name — the isEnabled half of the same route
        // is SetDeviceEnabledAsync (the two never mix on this client).
        var resp = await SendAuthedAsync(HttpMethod.Patch, $"shops/me/devices/{Uri.EscapeDataString(deviceId)}", ct, new { name });
        var dto = await ReadEnvelopeAsync<DeviceDto>(resp, ct);
        return MapFleetDevice(dto);
    }

    public async Task<DeviceRevocation> RevokeDeviceByIdAsync(string deviceId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("Device id cannot be empty", nameof(deviceId));
        var resp = await SendAuthedAsync(HttpMethod.Delete, $"shops/me/devices/{Uri.EscapeDataString(deviceId)}", ct);
        var dto = await ReadEnvelopeAsync<DeviceRevokeResponseDto>(resp, ct);
        return new DeviceRevocation(dto.Id, dto.Name, dto.Revoked, dto.CancelledJobs, dto.Message);
    }

    public async Task<DeviceTokenRotation> RotateDeviceTokenAsync(string deviceId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("Device id cannot be empty", nameof(deviceId));
        var resp = await SendAuthedAsync(HttpMethod.Post, $"shops/me/devices/{Uri.EscapeDataString(deviceId)}/rotate-token", ct);
        var dto = await ReadEnvelopeAsync<DeviceRotateTokenResponseDto>(resp, ct);
        return new DeviceTokenRotation(dto.Id, dto.Name, dto.DeviceToken, dto.Warning, dto.RotatedAt);
    }

    // ── Helpers ─────────────────────────────────────────────────────

    private async Task<HttpResponseMessage> SendAuthedAsync(HttpMethod method, string relative, CancellationToken ct, object? body = null, JsonSerializerOptions? serializerOptions = null)
    {
        EnsureAuthenticated();

        var attempt = 0;
        while (true)
        {
            attempt++;
            using var req = new HttpRequestMessage(method, ApiUrl(relative));
            AddAuth(req);
            if (body is not null) req.Content = JsonContent.Create(body, body.GetType(), options: serializerOptions ?? Json);
            var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

            // Auto-refresh on 401 (only one retry — avoid infinite loop).
            if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt == 1 && _auth.CurrentSession is { RefreshToken: { } refresh })
            {
                _logger.LogInformation("Access token expired; refreshing");
                try { await RefreshAsync(refresh, ct); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Token refresh failed — surfacing 401");
                    return resp;
                }
                resp.Dispose();
                continue;  // retry with the new access token
            }
            return resp;
        }
    }

    private void EnsureAuthenticated()
    {
        // 2026-12-04 crash fix: the session is read from the SHARED
        // AuthSessionState — a transient instance resolved by LinkingService,
        // JobProcessor or any other consumer now sees the session the
        // login/restore instance established, instead of throwing
        // "Not signed in".
        if (_auth.CurrentSession is null) throw new InvalidOperationException("Not signed in");
    }

    private void AddAuth(HttpRequestMessage req)
    {
        var session = _auth.CurrentSession;
        if (session is null) return;
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("PrintShopCompanion", "0.2.0"));
    }

    private Uri ApiUrl(string relative)
    {
        var o = _opts.CurrentValue;
        var baseUri = !string.IsNullOrWhiteSpace(o.BaseUrl) ? new Uri(o.BaseUrl) : throw new InvalidOperationException("Backend BaseUrl not set");
        var path = $"{o.ApiBasePath.TrimStart('/')}/{relative.TrimStart('/')}";
        return new Uri(baseUri, path);
    }

    private static async Task<T> ReadEnvelopeAsync<T>(HttpResponseMessage resp, CancellationToken ct)
    {
        if (!resp.IsSuccessStatusCode)
        {
            var err = await TryReadErrorAsync(resp, ct);
            throw new PrintShopApiException(resp.StatusCode, err.Code, err.Message);
        }
        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<T>>(Json, ct)
            ?? throw new PrintShopApiException(resp.StatusCode, "PARSE_ERROR", "Empty envelope");
        if (!envelope.Success || envelope.Data is null)
        {
            throw new PrintShopApiException(resp.StatusCode,
                envelope.Error?.Code ?? "UNKNOWN",
                envelope.Error?.Message ?? "Unknown error");
        }
        return envelope.Data;
    }

    private static async Task<ApiEnvelope<T>> ReadEnvelopeWithPaginationAsync<T>(HttpResponseMessage resp, CancellationToken ct)
    {
        if (!resp.IsSuccessStatusCode)
        {
            var err = await TryReadErrorAsync(resp, ct);
            throw new PrintShopApiException(resp.StatusCode, err.Code, err.Message);
        }
        return await resp.Content.ReadFromJsonAsync<ApiEnvelope<T>>(Json, ct)
            ?? throw new PrintShopApiException(resp.StatusCode, "PARSE_ERROR", "Empty envelope");
    }

    private static async Task<(string? Code, string? Message)> TryReadErrorAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var env = await resp.Content.ReadFromJsonAsync<ApiEnvelope<JsonElement>>(Json, ct);
            return (env?.Error?.Code, env?.Error?.Message);
        }
        catch { return (null, null); }
    }

    // ── DTO → domain model mappers ─────────────────────────────────

    private static ShopInfo MapShop(ShopDto d) => new()
    {
        Id = d.Id, Name = d.Name, Slug = d.Slug,
        UpiId = d.UpiId, PaymentProvider = d.PaymentProvider,
        PricingConfig = d.PricingConfig, Address = d.Address, Phone = d.Phone,
        Timezone = d.Timezone ?? "Asia/Kolkata",
        IsActive = d.IsActive,
        SubscriptionTier = d.SubscriptionTier ?? "free",
        SubscriptionExpiresAt = d.SubscriptionExpiresAt,
        Description = d.Description, BusinessHours = d.BusinessHours,
        LogoUrl = d.LogoUrl, ServicesJson = d.ServicesJson,
        PaymentPhone = d.PaymentPhone, PaymentInstructions = d.PaymentInstructions,
        CashOnPickup = d.CashOnPickup
    };

    // internal (not private): HttpPrintShopBackend reuses these mappers for the
    // device-token shop snapshot — the wire shapes are identical by contract.
    internal static OrderRecord MapOrder(OrderDto d)
    {
        var status = OrderStatusExtensions.ParseWire(d.Status);
        return new OrderRecord
        {
            Id = d.Id, ShopId = d.ShopId, CustomerToken = d.CustomerToken,
            Status = status,
            TotalAmountPaise = d.TotalAmountPaise, Currency = d.Currency,
            PaymentProvider = d.PaymentProvider,
            PaymentTxnId = d.PaymentTxnId, PaymentUtr = d.PaymentUtr,
            PaidAt = d.PaidAt, CustomerPhone = d.CustomerPhone,
            Notes = d.Notes, TokenNumber = d.TokenNumber,
            CreatedAt = d.CreatedAt, UpdatedAt = d.UpdatedAt,
            Files = d.Files?.Select(MapFile).ToList()
        };
    }

    private static OrderFile MapFile(OrderFileDto f) => new()
    {
        Id = f.Id, OrderId = f.OrderId, OriginalFilename = f.OriginalFilename,
        StorageKey = f.StorageKey, MimeType = f.MimeType, SizeBytes = f.SizeBytes,
        PageCount = f.PageCount, Copies = f.Copies,
        ColorMode = f.ColorMode, PageRange = f.PageRange,
        PaperSize = f.PaperSize, Duplex = f.Duplex,
        PricePaise = f.PricePaise, Status = f.Status,
        PrintedAt = f.PrintedAt, CreatedAt = f.CreatedAt, UpdatedAt = f.UpdatedAt
    };

    internal static ShopAnalytics MapAnalytics(AnalyticsDto d) => new()
    {
        Revenue = new RevenueSummary(d.Revenue.TotalPaise, d.Revenue.Formatted),
        OrderCount = new OrderCountSummary(d.OrderCount.Total, d.OrderCount.Paid),
        ByStatus = d.ByStatus.ToDictionary(
            kv => OrderStatusExtensions.ParseWire(kv.Key),
            kv => kv.Value),
        Popular = new PopularSettings(
            d.Popular.Color, d.Popular.Bw, d.Popular.Duplex,
            d.Popular.Simplex, d.Popular.A4, d.Popular.A3, d.Popular.Other),
        PeakHourUtc = d.PeakHourUtc,
        Hours = d.Hours
    };

    private static DailyReportRow MapDaily(DailyReportRowDto d) => new()
    {
        Date = d.Date,
        Orders = d.Orders,
        RevenuePaise = d.RevenuePaise,
        Files = d.Files,
        ByStatus = d.ByStatus.ToDictionary(
            kv => OrderStatusExtensions.ParseWire(kv.Key),
            kv => kv.Value)
    };

    private static CloudQueueTask MapCloudQueueTask(CloudQueueTaskDto d) => new()
    {
        Id = d.Id,
        OrderId = d.OrderId,
        FileId = d.FileId,
        Status = d.Status,
        Priority = d.Priority,
        Position = d.Position,
        IsHeld = d.IsHeld,
        ExecutorMode = d.ExecutorMode,
        ClaimedByAgentId = d.ClaimedByAgentId,
        Kind = d.Kind,
        Copies = d.Copies,
        ColorMode = d.ColorMode,
        SetLabel = d.SetLabel,
        PrinterId = d.PrinterId,
        Version = d.Version,
        LastExecutorKind = d.LastExecutorKind,
        ExecutorLabel = d.ExecutorLabel,
        CreatedAt = d.CreatedAt,
    };

    private static ShopJobSummary MapShopJob(ShopJobDto d) => new()
    {
        JobId = d.JobId,
        FileId = d.FileId,
        FileName = d.FileName,
        Status = d.Status,
        Attempts = d.Attempts,
        LastError = d.LastError,
        StartedAt = d.StartedAt,
        CompletedAt = d.CompletedAt,
        CreatedAt = d.CreatedAt,
        QueuedAt = d.QueuedAt,
        DeviceId = d.DeviceId,
        DeviceName = d.DeviceName,
        DevicePrinterName = d.DevicePrinterName,
    };

    private static FleetDevice MapFleetDevice(DeviceDto d) => new()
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
    };

    private static DeviceDetail MapDeviceDetail(DeviceDetailEnvelopeDto e) => new()
    {
        Id = e.Device.Id,
        Name = e.Device.Name,
        IsOnline = e.Device.IsOnline,
        IsEnabled = e.Device.IsEnabled,
        LastSeenAt = e.Device.LastSeenAt,
        PrinterName = e.Device.PrinterName,
        Version = e.Device.Version,
        Os = e.Device.Os,
        CreatedAt = e.Device.CreatedAt,
        Health = e.Device.Health,
        Kind = e.Device.Kind,
        Platform = e.Device.Platform,
        AppVersion = e.Device.AppVersion,
        Capabilities = e.Device.Capabilities,
        AgentName = e.Device.AgentName,
        UpdatedAt = e.Device.UpdatedAt,
        Printers = e.Printers.Select(MapDevicePrinter).ToList(),
        ActiveTasks = e.ActiveTasks.Select(MapDeviceActiveTask).ToList(),
        Commands = e.Commands.Select(MapDeviceCommand).ToList(),
    };

    private static DevicePrinter MapDevicePrinter(DevicePrinterDto d) => new()
    {
        Id = d.Id,
        SystemName = d.SystemName,
        DisplayName = d.DisplayName,
        SupportsColor = d.SupportsColor,
        SupportsDuplex = d.SupportsDuplex,
        PaperSizes = d.PaperSizes,
        Status = d.Status,
        Enabled = d.Enabled,
        LastSeenAt = d.LastSeenAt,
    };

    private static DeviceActiveTask MapDeviceActiveTask(DeviceActiveTaskDto d) => new()
    {
        Id = d.Id,
        Status = d.Status,
        ClaimLeaseExpiresAt = d.ClaimLeaseExpiresAt,
        Version = d.Version,
        UpdatedAt = d.UpdatedAt,
    };

    private static DeviceCommand MapDeviceCommand(DeviceCommandDto d) => new()
    {
        Id = d.Id,
        CommandType = d.CommandType,
        Status = d.Status,
        Payload = d.Payload,
        Result = d.Result,
        InitiatedBy = d.InitiatedBy,
        ExpiresAt = d.ExpiresAt,
        DeliveredAt = d.DeliveredAt,
        ExecutedAt = d.ExecutedAt,
        CreatedAt = d.CreatedAt,
    };

    public void Dispose() => _http.Dispose();
}

/// <summary>Thrown when a PrintShop API call fails (non-2xx response).</summary>
public sealed class PrintShopApiException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public string? ErrorCode { get; }

    public PrintShopApiException(HttpStatusCode status, string? code, string? message)
        : base($"[{(int)status}] {code}: {message}")
    {
        StatusCode = status;
        ErrorCode = code;
    }
}
