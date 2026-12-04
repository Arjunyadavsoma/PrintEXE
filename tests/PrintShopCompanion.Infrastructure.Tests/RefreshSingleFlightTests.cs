namespace PrintShopCompanion.Infrastructure.Tests;

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Infrastructure.Sync;
using Xunit;

/// <summary>
/// v1.0.2 regression gates for the production device-auth + sync incident
/// (companion-20261201.log): shopkeeper login succeeded but
/// POST /api/v1/auth/refresh 401'd ("invalid, expired, or already used"),
/// the device stayed NOT-paired, and order sync was dead. The server-side
/// root cause (per-instance cache replay guard on serverless) is fixed in
/// the SaaS; these gates lock the CLIENT half:
///
///  1. Single-flight refresh: concurrent refreshes with the same single-use
///     token send exactly ONE HTTP request (the loser used to replay the
///     token and trigger a genuine 'already used' 401).
///  2. A CONFIRMED 401 clears the session and raises SessionRevoked (fresh
///     login required — never a loop, never a misleading authenticated state).
///  3. A network failure PRESERVES the session (only a server-confirmed
///     rejection revokes).
///  4. Snapshot empty-vs-failure semantics: an authoritative EMPTY snapshot
///     clears stale orders; a rejected/failed snapshot preserves them and
///     surfaces the last-sync-error category.
/// </summary>
public class RefreshSingleFlightTests
{
    /// <summary>Per-test shared auth state (2026-12-04 fix): all backend
    /// instances constructed in this test share one state, mirroring DI.</summary>
    private readonly AuthSessionState _authState = new();

    private sealed class FakeOptionsMonitor : IOptionsMonitor<BackendOptions>
    {
        public FakeOptionsMonitor(BackendOptions value) => CurrentValue = value;
        public BackendOptions CurrentValue { get; }
        public BackendOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<BackendOptions, string?> listener) => null;
    }

    /// <summary>Scriptable handler: records requests; answers per-route.</summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Respond =
            _ => Json(HttpStatusCode.OK, """{"success":true,"data":{"accessToken":"a2","refreshToken":"r2"}}""");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            _ = await (request.Content?.ReadAsStringAsync(ct) ?? Task.FromResult(string.Empty));
            return Respond(request);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private static HttpShopBackend MakeBackend(ScriptedHandler handler) =>
        new(new HttpClient(handler),
            new FakeOptionsMonitor(new BackendOptions { BaseUrl = "https://printelyx.invalid" }),
            NullLogger<HttpShopBackend>.Instance,
            // 2026-12-04 fix: shared state is a ctor dependency now. A fresh
            // per-backend state preserves this suite's per-test isolation.
            new AuthSessionState());

    private static ShopSession LiveSession(string refresh = "r1") => new()
    {
        AccessToken = "a1",
        RefreshToken = refresh,
        ExpiresIn = 900,
        AccessExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1),
        User = new ShopkeeperUser { Id = "u", Email = "e", Role = "owner", ShopId = "shop" },
    };

    // ── 1. Single-flight ──────────────────────────────────────────────

    [Fact]
    public async Task Concurrent_refreshes_with_the_same_token_share_ONE_http_request()
    {
        // The server 401s any SECOND use of the same single-use refresh token;
        // before single-flight, two concurrent 401-driven refreshes made the
        // loser a genuine replay. DETERMINISTIC sequencing (no timing races):
        //   1. t1 starts; its (single) HTTP request PARKS in the handler.
        //   2. once that request is visibly parked, t2 starts — the flight is
        //      guaranteed in-progress (the gate blocks it), so t2 MUST share.
        //   3. release the gate; both callers resume with the same session.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRequestParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int refreshCalls = 0;
        var handler = new ScriptedHandler
        {
            Respond = req =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("/auth/refresh"))
                {
                    Interlocked.Increment(ref refreshCalls);
                    firstRequestParked.TrySetResult();
                    gate.Task.Wait(10_000); // park the (single) request until both callers are in
                    return Json(HttpStatusCode.OK, """{"success":true,"data":{"accessToken":"a2","refreshToken":"r2"}}""");
                }
                return Json(HttpStatusCode.OK, """{"success":true,"data":{}}""");
            },
        };
        var backend = MakeBackend(handler);
        backend.RestoreSession(LiveSession("r1"));

        var t1 = Task.Run(() => backend.RefreshAsync("r1"));
        await firstRequestParked.Task.WaitAsync(TimeSpan.FromSeconds(30)); // t1's request is parked
        var t2 = Task.Run(() => backend.RefreshAsync("r1"));               // must SHARE t1's flight
        await Task.Delay(150);                                             // t2 has joined the flight
        gate.SetResult();                                                  // release the single request
        var s1 = await t1;
        var s2 = await t2;

        Assert.Equal(1, refreshCalls);            // exactly ONE rotation request
        Assert.Equal("a2", s1.AccessToken);       // both callers get the SAME rotated session
        Assert.Equal("a2", s2.AccessToken);
        Assert.Equal("r2", s2.RefreshToken);
    }

    [Fact]
    public async Task A_refresh_for_a_different_token_runs_separately()
    {
        var handler = new ScriptedHandler
        {
            Respond = _ => Json(HttpStatusCode.OK, """{"success":true,"data":{"accessToken":"a2","refreshToken":"r2"}}"""),
        };
        var backend = MakeBackend(handler);
        backend.RestoreSession(LiveSession("r1"));

        var s1 = await backend.RefreshAsync("r1");
        var s2 = await backend.RefreshAsync("stale-token-from-an-old-flight");
        Assert.Equal(2, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/auth/refresh")));
        Assert.Equal("r2", s2.RefreshToken);
    }

    // ── 2. Confirmed 401 → revoke ─────────────────────────────────────

    [Fact]
    public async Task Confirmed_401_clears_the_session_and_fires_SessionRevoked()
    {
        var handler = new ScriptedHandler
        {
            Respond = _ => Json(HttpStatusCode.Unauthorized,
                """{"success":false,"error":{"code":"UNAUTHORIZED","message":"Refresh token is invalid, expired, or already used"}}"""),
        };
        var backend = MakeBackend(handler);
        backend.RestoreSession(LiveSession("dead"));
        int revoked = 0;
        backend.SessionRevoked += () => Interlocked.Increment(ref revoked);

        var ex = await Assert.ThrowsAsync<PrintShopApiException>(() => backend.RefreshAsync("dead"));
        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.Equal(1, revoked);                       // the App clears the persisted session
        Assert.False(backend.IsAuthenticated);          // no misleading authenticated state
        Assert.Null(backend.CurrentUser);
    }

    // ── 3. Network failure → session preserved ────────────────────────

    [Fact]
    public async Task Network_failure_preserves_the_session_and_does_not_revoke()
    {
        var handler = new ScriptedHandler
        {
            Respond = _ => throw new HttpRequestException("connection refused (offline)"),
        };
        var backend = MakeBackend(handler);
        backend.RestoreSession(LiveSession("still-valid"));
        int revoked = 0;
        backend.SessionRevoked += () => Interlocked.Increment(ref revoked);

        await Assert.ThrowsAsync<HttpRequestException>(() => backend.RefreshAsync("still-valid"));
        Assert.Equal(0, revoked);                       // NOT a confirmed rejection
        Assert.True(backend.IsAuthenticated);           // retry on the next tick
    }

    [Fact]
    public async Task Server_500_preserves_the_session_and_does_not_revoke()
    {
        var handler = new ScriptedHandler
        {
            Respond = _ => Json(HttpStatusCode.InternalServerError,
                """{"success":false,"error":{"code":"INTERNAL_ERROR","message":"upstream"}}"""),
        };
        var backend = MakeBackend(handler);
        backend.RestoreSession(LiveSession("still-valid"));
        int revoked = 0;
        backend.SessionRevoked += () => Interlocked.Increment(ref revoked);

        await Assert.ThrowsAsync<PrintShopApiException>(() => backend.RefreshAsync("still-valid"));
        Assert.Equal(0, revoked);
        Assert.True(backend.IsAuthenticated);
    }
}

/// <summary>
/// Snapshot empty-vs-failure semantics (v1.0.2): an authoritative empty
/// snapshot clears stale orders; a rejected or failed snapshot preserves
/// them and surfaces the category for the UI.
/// </summary>
public class SnapshotSemanticsTests
{
    private sealed class NoSessionShopBackend : IShopBackend
    {
        public bool IsAuthenticated => false; // drives SyncEngine into the device-snapshot path
        public ShopkeeperUser? CurrentUser => null;
        public ShopInfo? CurrentShop => null;
        public Task<ShopSession> LoginAsync(string email, string password, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ShopSession> RefreshAsync(string refreshToken, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ShopkeeperUser> GetCurrentUserAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ShopInfo> GetShopAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ShopInfo> UpdateShopAsync(IDictionary<string, object?> patch, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<(IReadOnlyList<OrderRecord> Orders, int Total)> ListOrdersAsync(OrderStatus? status = null, int limit = 50, int offset = 0, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<OrderRecord> GetOrderAsync(string orderId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<OrderRecord> UpdateOrderNotesAsync(string orderId, string? notes, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<OrderRecord> StartOrderAsync(string orderId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<OrderRecord> CompleteOrderAsync(string orderId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<OrderRecord> CancelOrderAsync(string orderId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Stream> DownloadFileAsync(string orderId, string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ShopAnalytics> GetAnalyticsAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<DailyReportRow>> GetDailyReportsAsync(DateOnly from, DateOnly to, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<DeviceToken> RegisterDeviceAsync(string name, string? os = null, string? version = null, string? printerName = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<DeviceRegistration>> ListDevicesAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task SetDeviceEnabledAsync(string deviceId, bool isEnabled, CancellationToken ct = default) => throw new NotImplementedException();
        public Task SignOutAsync(CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class SnapshotPrintBackend : IPrintShopBackend
    {
        private readonly Func<Task<ShopSnapshot>> _snapshot;
        public SnapshotPrintBackend(Func<Task<ShopSnapshot>> snapshot) => _snapshot = snapshot;
        public bool IsAuthenticated => true;
        public ShopInfo? CurrentShop => null;
        public DeviceRegistration? CurrentDevice => null;
        public Task PairWithDeviceTokenAsync(string deviceToken, CancellationToken ct = default) => Task.CompletedTask;
        public Task<PairResult> PairWithTicketAsync(string ticket, string deviceName, string? version, string? os, string? printerName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<PendingCommand>> FetchPendingCommandsAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommandReportResult> ReportCommandStatusAsync(string commandId, string status, string? resultJson, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<string> ExchangeDeviceTokenForJwtAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> IsReachableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<HeartbeatResult> HeartbeatAsync(CancellationToken ct = default, string? printerName = null) => throw new NotImplementedException();
        public Task<ShopSnapshot> GetShopSnapshotAsync(CancellationToken ct = default) => _snapshot();
        public Task<IReadOnlyList<PrintJobRecord>> FetchPendingJobsAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<TokenRotationResult> RotateDeviceTokenAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<JobStatusReport> ReportJobStatusAsync(string jobId, string status, string? printerName, string? errorMessage, int? attempt = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<DownloadedPdf> DownloadPdfAsync(string jobId, Uri pdfUrl, string? expectedSha256, CancellationToken ct = default) => throw new NotImplementedException();
        public Task RevokeDeviceAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<SyncPullResult> SyncPullAsync(string? cursor, int limit, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<SyncPushResult> SyncPushAsync(object changes, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<SyncStatusResult> SyncStatusAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ReceiptAcknowledgement> MarkJobReceivedAsync(string jobId, string checksum, long fileSize, DateTimeOffset receivedAt, CancellationToken ct = default) => throw new NotImplementedException();
        public Task SyncPrintersAsync(IReadOnlyList<PrinterInventoryEntry> printers, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class NoOpsQueue : IPendingOpsQueue
    {
        public int GetPendingCount() => 0;
        public IReadOnlyList<PendingOp> GetPendingOps(int limit = 10) => new List<PendingOp>();
        public IReadOnlyList<PendingOp> GetAllOps(int limit = 100) => new List<PendingOp>();
        public void Enqueue(string operationType, string targetId, object? payload = null) { }
        public void MarkInFlight(string opId) { }
        public void MarkCompleted(string opId) { }
        public void MarkFailed(string opId, string error) { }
        public void MarkRetry(string opId, string error) { }
    }

    private static OrderRecord StaleOrder(string id = "o-1") => new()
    {
        Id = id,
        ShopId = "shop",
        CustomerToken = "tok",
        Status = OrderStatus.Paid,
        TotalAmountPaise = 100_00,
        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
    };

    private static ShopDataStore StoreWithOrder()
    {
        var store = new ShopDataStore(a => a());
        store.ApplyShopSnapshot("Shop", null, new[] { StaleOrder() }, devices: null, authenticated: false);
        Assert.Single(store.Orders); // precondition: one stale order
        return store;
    }

    private static SyncEngine MakeEngine(IPrintShopBackend print, ShopDataStore store) =>
        new(new NoSessionShopBackend(), print, new NoOpsQueue(), store,
            NullLogger<SyncEngine>.Instance);

    [Fact]
    public async Task Authoritative_EMPTY_snapshot_clears_stale_orders()
    {
        var store = StoreWithOrder();
        var print = new SnapshotPrintBackend(() => Task.FromResult(new ShopSnapshot
        {
            ShopName = "Shop", Analytics = null, Orders = new List<OrderRecord>(),
        }));
        await MakeEngine(print, store).SyncNowAsync();
        Assert.Empty(store.Orders);                 // stale order CLEARED
        Assert.Null(store.LastSyncError);           // clean sync
    }

    [Fact]
    public async Task Rejected_device_token_preserves_orders_and_sets_the_category()
    {
        var store = StoreWithOrder();
        var print = new SnapshotPrintBackend(() =>
            throw new DeviceTokenRejectedException("rejected"));
        await MakeEngine(print, store).SyncNowAsync();
        Assert.Single(store.Orders);                // preserved
        Assert.Equal("device-token-rejected", store.LastSyncError);
        Assert.Contains("not paired", store.LastSyncErrorText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Failed_snapshot_preserves_orders_and_sets_the_category()
    {
        var store = StoreWithOrder();
        var print = new SnapshotPrintBackend(() =>
            throw new HttpRequestException("503 from gateway"));
        await MakeEngine(print, store).SyncNowAsync();
        Assert.Single(store.Orders);                // preserved
        Assert.Equal("snapshot-failed", store.LastSyncError);
    }

    [Fact]
    public async Task Successful_snapshot_clears_the_error_category()
    {
        var store = StoreWithOrder();
        var rejectedFirst = true;
        var print = new SnapshotPrintBackend(() =>
        {
            if (rejectedFirst)
            {
                rejectedFirst = false;
                throw new DeviceTokenRejectedException("first tick rejected");
            }
            return Task.FromResult(new ShopSnapshot { ShopName = "Shop", Analytics = null, Orders = new List<OrderRecord>() });
        });
        var engine = MakeEngine(print, store);
        await engine.SyncNowAsync();                // rejected → error set
        Assert.Equal("device-token-rejected", store.LastSyncError);
        await engine.SyncNowAsync();                // success → error cleared, orders cleared
        Assert.Null(store.LastSyncError);
        Assert.Empty(store.Orders);
    }

    [Fact]
    public void ApplyShopSnapshot_null_orders_preserves_and_empty_clears()
    {
        var store = new ShopDataStore(a => a());
        store.ApplyShopSnapshot("S", null, new[] { StaleOrder() });
        store.ApplyShopSnapshot("S", null, orders: null);     // failure path: preserve
        Assert.Single(store.Orders);
        store.ApplyShopSnapshot("S", null, Array.Empty<OrderRecord>()); // authoritative: clear
        Assert.Empty(store.Orders);
    }
}
