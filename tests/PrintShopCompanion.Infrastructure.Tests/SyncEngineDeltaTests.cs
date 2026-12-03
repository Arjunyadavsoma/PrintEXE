namespace PrintShopCompanion.Infrastructure.Tests;

using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Infrastructure.Sync;
using Xunit;

/// <summary>
/// Unified device control (ADR-15.5 client delta sync) — the paired-agent
/// device path rides the server's rev-cursor outbox:
///  - first pull (no cursor) = FULL snapshot → establishes the cursor
///  - subsequent pulls = DELTA (upserts/deletes keyed by order id)
///  - the SERVER decides full-vs-delta (gap detection) — a full response
///    replaces local state wholesale
///  - any delta failure RESETS the cursor → next tick self-heals with full
///  - hasMore batches page within one tick (bounded)
///  - device-token rejection preserves last-known orders + error category
/// </summary>
public class SyncEngineDeltaTests
{
    private static OrderRecord Order(string id, int amount = 100) => new()
    {
        Id = id,
        ShopId = "shop",
        CustomerToken = "tok-" + id,
        Status = OrderStatus.Paid,
        TotalAmountPaise = amount,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private sealed class NoSessionShopBackend : IShopBackend
    {
        public bool IsAuthenticated => false; // drives SyncEngine into the device-delta path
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

    /// <summary>Scripted delta backend: pops one ShopSyncDelta (or throw) per call,
    /// recording the cursors the engine sent.</summary>
    private sealed class ScriptedDeltaBackend : IPrintShopBackend
    {
        private readonly Queue<object> _script = new();
        public readonly List<long?> ReceivedCursors = new();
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
        public Task<ShopSnapshot> GetShopSnapshotAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<TokenRotationResult> RotateDeviceTokenAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<PrintJobRecord>> FetchPendingJobsAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<JobStatusReport> ReportJobStatusAsync(string jobId, string status, string? printerName, string? errorMessage, int? attempt = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task SyncPrintersAsync(IReadOnlyList<PrinterInventoryEntry> printers, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ReceiptAcknowledgement> MarkJobReceivedAsync(string jobId, string checksum, long fileSize, DateTimeOffset receivedAt, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<DownloadedPdf> DownloadPdfAsync(string jobId, Uri pdfUrl, string? expectedSha256, CancellationToken ct = default) => throw new NotImplementedException();
        public Task RevokeDeviceAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<SyncPullResult> SyncPullAsync(string? cursor, int limit, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<SyncPushResult> SyncPushAsync(object changes, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<SyncStatusResult> SyncStatusAsync(CancellationToken ct = default) => throw new NotImplementedException();

        public void EnqueueFull(IReadOnlyList<OrderRecord> orders, long cursor, bool hasMore = false) =>
            _script.Enqueue(new ShopSyncDelta { IsFull = true, Cursor = cursor, HasMore = hasMore, ShopName = "Shop", Analytics = null, Orders = orders });
        public void EnqueueDelta(IReadOnlyList<SyncChangeEvent> changes, long cursor, bool hasMore = false) =>
            _script.Enqueue(new ShopSyncDelta { IsFull = false, Cursor = cursor, HasMore = hasMore, Changes = changes });
        public void EnqueueThrow(Exception ex) => _script.Enqueue(ex);

        public Task<ShopSyncDelta> GetShopSnapshotDeltaAsync(long? cursor, CancellationToken ct = default)
        {
            ReceivedCursors.Add(cursor);
            if (_script.Count == 0) throw new InvalidOperationException("script exhausted");
            var next = _script.Dequeue();
            if (next is Exception ex) return Task.FromException<ShopSyncDelta>(ex);
            return Task.FromResult((ShopSyncDelta)next);
        }
    }

    private static (SyncEngine Engine, ShopDataStore Store, ScriptedDeltaBackend Backend) Make()
    {
        var store = new ShopDataStore(a => a());
        var backend = new ScriptedDeltaBackend();
        var engine = new SyncEngine(
            new NoSessionShopBackend(), backend, new NoOpsQueue(), store,
            new CloudWorkGate(), NullLogger<SyncEngine>.Instance);
        return (engine, store, backend);
    }

    [Fact]
    public async Task First_pull_is_FULL_and_establishes_the_cursor()
    {
        var (engine, store, backend) = Make();
        backend.EnqueueFull(new[] { Order("o-1"), Order("o-2") }, cursor: 5);

        await engine.SyncNowAsync();

        backend.ReceivedCursors.Should().Equal((long?)null); // no cursor yet
        // Full mode applies the order list AS RETURNED by the snapshot (the
        // server sorts newest-first; the store does not re-sort a full pull).
        store.Orders.Select(o => o.Id).Should().Equal("o-1", "o-2");
        store.LastSyncError.Should().BeNull();
    }

    [Fact]
    public async Task Second_pull_is_DELTA_and_applies_upserts_and_deletes()
    {
        var (engine, store, backend) = Make();
        backend.EnqueueFull(new[] { Order("o-1"), Order("o-2") }, cursor: 5);
        await engine.SyncNowAsync();

        backend.EnqueueDelta(new SyncChangeEvent[]
        {
            new() { Rev = 6, Kind = "order.updated", EntityId = "o-2", Order = Order("o-2", amount: 999) },
            new() { Rev = 7, Kind = "order.deleted", EntityId = "o-1" },
            new() { Rev = 8, Kind = "job.updated", EntityId = "j-1", Order = null }, // ignored kind
        }, cursor: 8);
        await engine.SyncNowAsync();

        backend.ReceivedCursors.Should().Equal(null, 5L); // delta carried the established cursor
        store.Orders.Should().ContainSingle().Which.Id.Should().Be("o-2");
        store.Orders[0].TotalAmountPaise.Should().Be(999); // the upsert WON
    }

    [Fact]
    public async Task Delta_failure_resets_the_cursor_and_the_next_pull_self_heals_with_FULL()
    {
        var (engine, store, backend) = Make();
        backend.EnqueueFull(new[] { Order("o-1") }, cursor: 5);
        await engine.SyncNowAsync();

        backend.EnqueueThrow(new HttpRequestException("network cut"));
        await engine.SyncNowAsync();
        store.Orders.Should().ContainSingle(); // preserved on failure
        store.LastSyncError.Should().Be("snapshot-failed");

        // Self-heal: the engine dropped its cursor → the next pull is FULL.
        backend.EnqueueFull(new[] { Order("o-9") }, cursor: 12);
        await engine.SyncNowAsync();
        backend.ReceivedCursors.Should().Equal(null, 5L, null);
        store.Orders.Select(o => o.Id).Should().Equal("o-9");
        store.LastSyncError.Should().BeNull();
    }

    [Fact]
    public async Task Server_directed_FULL_replaces_state_wholesale()
    {
        var (engine, store, backend) = Make();
        backend.EnqueueFull(new[] { Order("o-1"), Order("o-2") }, cursor: 5);
        await engine.SyncNowAsync();

        // The server decided delta-unsafe (pruned window) → full response.
        backend.EnqueueFull(Array.Empty<OrderRecord>(), cursor: 9);
        await engine.SyncNowAsync();

        store.Orders.Should().BeEmpty(); // replaced wholesale — the honest empty
    }

    [Fact]
    public async Task HasMore_batches_page_within_one_tick()
    {
        var (engine, store, backend) = Make();
        backend.EnqueueFull(new[] { Order("o-1") }, cursor: 5, hasMore: true);
        backend.EnqueueDelta(new[] { new SyncChangeEvent { Rev = 6, Kind = "order.updated", EntityId = "o-1", Order = Order("o-1", 111) } }, cursor: 6, hasMore: true);
        backend.EnqueueDelta(new[] { new SyncChangeEvent { Rev = 7, Kind = "order.updated", EntityId = "o-1", Order = Order("o-1", 222) } }, cursor: 7);

        await engine.SyncNowAsync();

        // All three batches consumed in ONE tick (catch-up, not one per 15s).
        backend.ReceivedCursors.Should().HaveCount(3);
        store.Orders.Should().ContainSingle().Which.TotalAmountPaise.Should().Be(222);
    }

    [Fact]
    public async Task Device_token_rejection_preserves_orders_and_sets_the_category()
    {
        var (engine, store, backend) = Make();
        backend.EnqueueFull(new[] { Order("o-1") }, cursor: 5);
        await engine.SyncNowAsync();

        backend.EnqueueThrow(new DeviceTokenRejectedException("401 DEVICE_TOKEN_INVALID"));
        await engine.SyncNowAsync();

        store.Orders.Should().ContainSingle(); // preserved
        store.LastSyncError.Should().Be("device-token-rejected");
    }
}
