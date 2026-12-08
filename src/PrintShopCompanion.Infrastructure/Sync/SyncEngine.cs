namespace PrintShopCompanion.Infrastructure.Sync;

using System.Net.Http;
using System.Text.Json;
using PrintShopCompanion.Infrastructure.Backend;
using Microsoft.Extensions.Logging;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Services;

/// <summary>
/// The sync engine. Runs in the background, pushes pending operations to the
/// backend when connectivity is available, and pulls updates on a periodic schedule.
/// </summary>
public sealed class SyncEngine
{
    private readonly IShopBackend _backend;
    private readonly IPrintShopBackend _printBackend;
    private readonly IPendingOpsQueue _pendingOps;
    private readonly ShopDataStore _store;
    private readonly ILogger<SyncEngine> _logger;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _isOnline = true;
    private DateTimeOffset _lastSyncTime = DateTimeOffset.MinValue;

    public event Action<bool>? OnlineStatusChanged;
    public event Action? SyncCompleted;

    public bool IsOnline => _isOnline;
    public DateTimeOffset LastSyncTime => _lastSyncTime;
    public int PendingOpCount => _pendingOps.GetPendingCount();

    public SyncEngine(
        IShopBackend backend,
        IPrintShopBackend printBackend,
        IPendingOpsQueue pendingOps,
        ShopDataStore store,
        ILogger<SyncEngine> logger)
    {
        _backend = backend;
        _printBackend = printBackend;
        _pendingOps = pendingOps;
        _store = store;
        _logger = logger;
    }

    public void Start(CancellationToken ct = default)
    {
        // Create a linked CTS so the caller can cancel the loop externally
        // (e.g. via App.OnExit's shared token). We keep our own CTS so
        // StopAsync can also cancel from here.
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loopTask = Task.Run(() => RunAsync(_cts.Token), _cts.Token);
    }

    public async Task StopAsync()
    {
        // Cancel and WAIT for the loop task to actually exit before returning.
        // The previous implementation just cancelled + disposed the CTS without
        // waiting, which meant a background SQLite write could be cut off
        // mid-flight when the App proceeded to dispose the host.
        try { _cts?.Cancel(); } catch { }

        if (_loopTask is not null)
        {
            // Bounded wait — if the loop is stuck in an uncancelable
            // SQLite write, give up after 3 seconds.
            // Item E (shutdown safety): when completion cannot be ESTABLISHED
            // (timeout), KEEP the task + CTS references instead of nulling
            // them and disposing the CTS under a still-running loop — the
            // references are the only handle to observe completion later, and
            // the caller must not dispose the services the loop still uses.
            var completed = false;
            try { completed = await Task.WhenAny(_loopTask, Task.Delay(TimeSpan.FromSeconds(3))) == _loopTask; }
            catch { /* swallow — completion NOT established */ }
            if (!completed)
            {
                _logger.LogError(
                    "SyncEngine loop did NOT exit within the 3s shutdown window — task/CTS references KEPT (loop still running); do not dispose the services it uses until it exits");
                return;
            }
        }

        _cts?.Dispose();
        _cts = null;
        _loopTask = null;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        await SyncNowAsync(ct);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                await SyncNowAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Sync iteration failed");
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
        }
    }

    public async Task SyncNowAsync(CancellationToken ct = default)
    {
        bool wasOnline = _isOnline;
        try
        {
            if (_backend.IsAuthenticated)
                _ = await _backend.GetCurrentUserAsync(ct);
            _isOnline = true;
        }
        catch
        {
            _isOnline = false;
        }

        // Publish connectivity + freshness into the shared store so every
        // bound page (Overview header "Live" pill, Sync Center) updates.
        _store.SetSyncState(_isOnline, _isOnline ? DateTimeOffset.UtcNow : _lastSyncTime);

        if (wasOnline != _isOnline)
        {
            OnlineStatusChanged?.Invoke(_isOnline);
            _logger.LogInformation("Connectivity changed: {Online}", _isOnline ? "ONLINE" : "OFFLINE");
        }

        if (!_isOnline)
        {
            _logger.LogDebug("Offline — skipping sync");
            _store.SetSyncError("offline");
            return;
        }

        // Paired-agent mode: the shopkeeper paired this PC (pairing ticket /
        // device token) but never signed in with email+password, so there is
        // no shopkeeper SESSION and the session-scoped shops/me/* pulls would
        // all 401. Instead, pull the read-only shop snapshot through the
        // DEVICE credential (Universal Print model) so Orders/Overview still
        // show the live queue. Order-management actions stay session-gated —
        // they queue as pending ops and push once the shopkeeper signs in.
        if (!_backend.IsAuthenticated)
        {
            if (!_printBackend.IsAuthenticated)
            {
                _logger.LogDebug("Not authenticated (no session, no device token) — skipping sync");
                return;
            }

            try
            {
                var snapshot = await _printBackend.GetShopSnapshotAsync(ct);
                _store.ApplyShopSnapshot(snapshot.ShopName, snapshot.Analytics, snapshot.Orders,
                    devices: null, authenticated: false);
                _lastSyncTime = DateTimeOffset.UtcNow;
                _store.SetSyncState(true, _lastSyncTime);
                _store.SetSyncError(null);
                _logger.LogInformation(
                    "Device shop-snapshot synced: {OrderCount} order(s) applied",
                    snapshot.Orders.Count);
                SyncCompleted?.Invoke();
            }
            catch (DeviceTokenRejectedException)
            {
                // CONFIRMED 401: the backend no longer accepts this device
                // token (device row deleted / pepper changed / rotation past
                // its grace window). Preserve the last good orders and say
                // WHY the data is stale — the old code silently did nothing,
                // presenting stale data as current (production incident
                // 2026-12-01). Never hammer the backend: the next tick
                // retries, and the App's rejection circuit breaker will stop
                // the device services and demand re-pairing.
                _logger.LogWarning(
                    "Device shop-snapshot rejected (device token not accepted by the backend) — preserving {OrderCount} last-known order(s); re-pair the device",
                    _store.Orders.Count);
                _store.SetSyncError("device-token-rejected");
            }
            catch (Exception ex)
            {
                // v1.0.2: was Debug-only — a failing snapshot was invisible in
                // production logs. Warning with SANITIZED details (the
                // exception message; tokens never appear in exception text —
                // they travel in headers, which are never logged). Existing
                // orders are preserved; the last-sync error surfaces in the UI.
                _logger.LogWarning(ex,
                    "Device shop-snapshot pull failed (will retry next tick; last-known data preserved)");
                _store.SetSyncError("snapshot-failed");
            }
            return;
        }

        try { await PushPendingOpsAsync(ct); } catch (Exception ex) { _logger.LogWarning(ex, "Failed to push pending ops"); }
        try { await PullUpdatesAsync(ct); _lastSyncTime = DateTimeOffset.UtcNow; SyncCompleted?.Invoke(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to pull updates"); }
    }

    private async Task PushPendingOpsAsync(CancellationToken ct)
    {
        var ops = _pendingOps.GetPendingOps(limit: 10);
        if (ops.Count == 0) return;

        _logger.LogInformation("Pushing {Count} pending operations", ops.Count);

        foreach (var op in ops)
        {
            if (op.Attempts >= 5)
            {
                _pendingOps.MarkFailed(op.OpId, "Max attempts reached");
                _logger.LogWarning("Pending op {OpId} exceeded max attempts", op.OpId);
                continue;
            }
            if (op.NextAttemptAt is not null && op.NextAttemptAt > DateTimeOffset.UtcNow)
                continue;

            _pendingOps.MarkInFlight(op.OpId);
            try
            {
                switch (op.OperationType)
                {
                    case "start_order": await _backend.StartOrderAsync(op.TargetId, ct); break;
                    case "complete_order": await _backend.CompleteOrderAsync(op.TargetId, ct); break;
                    case "cancel_order": await _backend.CancelOrderAsync(op.TargetId, ct); break;
                    case "update_notes":
                        var notes = op.GetPayloadField("notes");
                        await _backend.UpdateOrderNotesAsync(op.TargetId, notes, ct);
                        break;
                }
                _pendingOps.MarkCompleted(op.OpId);
                _logger.LogInformation("Pending op {OpId} ({Type}) completed", op.OpId, op.OperationType);
            }
            catch (PrintShopApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                _pendingOps.MarkFailed(op.OpId, $"Conflict: {ex.Message}");
                _logger.LogWarning("Pending op {OpId} conflicted: {Msg}", op.OpId, ex.Message);
            }
            catch (Exception ex)
            {
                _pendingOps.MarkRetry(op.OpId, ex.Message);
                _logger.LogWarning(ex, "Pending op {OpId} failed — will retry", op.OpId);
            }
        }
    }

    private async Task PullUpdatesAsync(CancellationToken ct)
    {
        if (!_backend.IsAuthenticated) return;

        // Each pull result is WRITTEN INTO the shared ShopDataStore (not
        // discarded): the Overview/Orders/Sync pages bind to the store, so
        // one 15s tick refreshes every open page — the app shows the same
        // numbers the shopkeeper webpage does. Each section is independent;
        // a failure in one section must not clear the others.
        // v1.0.2: a FAILED section now passes null ("don't touch what we
        // have") instead of an empty list ("authoritatively nothing") —
        // the empty-vs-null distinction is what lets ApplyShopSnapshot clear
        // stale orders on a genuine empty result while preserving them on a
        // transient failure.
        string? shopName = null;
        ShopAnalytics? analytics = null;
        IReadOnlyList<OrderRecord>? orders = null;
        IReadOnlyList<DeviceRegistration>? devices = null;

        try { shopName = (await _backend.GetShopAsync(ct)).Name; } catch (Exception ex) { _logger.LogDebug(ex, "Shop pull failed"); }
        try { orders = (await _backend.ListOrdersAsync(limit: 50, ct: ct)).Orders; } catch (Exception ex) { _logger.LogDebug(ex, "Orders pull failed"); }
        try { analytics = await _backend.GetAnalyticsAsync(ct); } catch (Exception ex) { _logger.LogDebug(ex, "Analytics pull failed"); }
        try { devices = await _backend.ListDevicesAsync(ct); } catch (Exception ex) { _logger.LogDebug(ex, "Devices pull failed"); }

        _store.ApplyShopSnapshot(shopName, analytics, orders, devices, authenticated: _backend.IsAuthenticated);
        _lastSyncTime = DateTimeOffset.UtcNow;
        _store.SetSyncState(true, _lastSyncTime);
        // A partial failure (some section null) keeps the previous data —
        // surface it honestly rather than claiming a clean sync.
        var partialFailure = shopName is null || orders is null || analytics is null || devices is null;
        _store.SetSyncError(partialFailure ? "snapshot-failed" : null);
    }
}

/// <summary>Persistent queue of operations that need to be pushed to the backend.</summary>
public interface IPendingOpsQueue
{
    int GetPendingCount();
    IReadOnlyList<PendingOp> GetPendingOps(int limit = 10);
    /// <summary>All non-completed ops (pending/retry/in_flight/failed) for UI display.</summary>
    IReadOnlyList<PendingOp> GetAllOps(int limit = 100);
    void Enqueue(string operationType, string targetId, object? payload = null);
    void MarkInFlight(string opId);
    void MarkCompleted(string opId);
    void MarkFailed(string opId, string error);
    void MarkRetry(string opId, string error);
}

public sealed class PendingOp
{
    public required string OpId { get; init; }
    public required string OperationType { get; init; }
    public required string TargetId { get; init; }
    public required string PayloadJson { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public int Attempts { get; init; }
    public DateTimeOffset? NextAttemptAt { get; init; }
    public string? LastError { get; init; }
    public string Status { get; init; }

    public string? GetPayloadField(string fieldName)
    {
        try
        {
            using var doc = JsonDocument.Parse(PayloadJson);
            return doc.RootElement.TryGetProperty(fieldName, out var val) ? val.ToString() : null;
        }
        catch { return null; }
    }
}
