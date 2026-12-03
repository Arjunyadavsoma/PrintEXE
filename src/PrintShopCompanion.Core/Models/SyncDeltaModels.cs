namespace PrintShopCompanion.Core.Models;

/// <summary>
/// Unified device control (ADR-15.5 client delta sync): the cursor-aware
/// result of <c>GET /companion/shop-snapshot?cursor=R</c>. The SERVER decides
/// delta-vs-full (deltaSafe gap detection on the outbox retention window):
/// <para>
/// <b>Full mode</b> (<see cref="IsFull"/> = true): carry the complete
/// shop name / analytics / order list + the current cursor. The client
/// REPLACES its local state wholesale and stores <see cref="Cursor"/>.
/// </para>
/// <para>
/// <b>Delta mode</b> (<see cref="IsFull"/> = false): only
/// <see cref="Changes"/> since the client's cursor + the advanced cursor.
/// The client applies upserts/deletes keyed by entity id. On ANY delta
/// failure the client resets its cursor and takes a full snapshot next
/// tick — the self-healing fallback (research §4.8: Syncthing IndexID
/// resume analog; never trust a gap — re-request the index).
/// </para>
/// </summary>
public sealed class ShopSyncDelta
{
    /// <summary>True = full snapshot (replace state). False = incremental changes.</summary>
    public bool IsFull { get; init; }

    /// <summary>The shop's monotonic sync revision to send as the next cursor.</summary>
    public long Cursor { get; init; }

    /// <summary>True when more events exist beyond this batch (page through immediately).</summary>
    public bool HasMore { get; init; }

    // ── Full mode only ──
    public string? ShopName { get; init; }
    public ShopAnalytics? Analytics { get; init; }
    public IReadOnlyList<OrderRecord>? Orders { get; init; }

    // ── Delta mode only ──
    public IReadOnlyList<SyncChangeEvent> Changes { get; init; } = Array.Empty<SyncChangeEvent>();
}

/// <summary>One outbox event from the delta batch. The payload is parsed per kind.</summary>
public sealed class SyncChangeEvent
{
    public long Rev { get; init; }
    /// <summary>order.updated | order.deleted | job.updated | job.deleted | shop.updated</summary>
    public string Kind { get; init; } = "";
    public string EntityId { get; init; } = "";
    /// <summary>For order.updated: the full OrderRecord. Other kinds leave it null (ignored by the client).</summary>
    public OrderRecord? Order { get; init; }
    public DateTimeOffset? At { get; init; }
}
