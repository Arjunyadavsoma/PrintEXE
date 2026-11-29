namespace PrintShopCompanion.Core.Models;

/// <summary>
/// One printer report for <c>POST /api/v1/shop/printers/sync</c> (integration
/// guide §4.4). This data drives the SaaS dispatcher gate: a job whose printer
/// has no <c>WINDOWS_QUEUE</c> path from an online+enabled PC agent is NOT
/// dispatched to <c>/agents/jobs/pending</c> — so a companion that never syncs
/// its inventory never receives jobs.
/// </summary>
public sealed record PrinterInventoryEntry
{
    /// <summary>Windows queue name (<c>PrintQueue.FullName</c>). Required, 1..200 chars.</summary>
    public required string SystemName { get; init; }

    /// <summary>Optional friendly/display name.</summary>
    public string? DisplayName { get; init; }

    /// <summary>IPP/mDNS uuid used by the SaaS to merge duplicates (optional).</summary>
    public string? PrinterUuid { get; init; }

    /// <summary>True when the driver advertises color output.</summary>
    public bool SupportsColor { get; init; }

    /// <summary>True when the driver advertises any two-sided duplex mode.</summary>
    public bool SupportsDuplex { get; init; }

    /// <summary>Normalized paper size ids (e.g. <c>a4</c>, <c>letter</c>).</summary>
    public IReadOnlyList<string> PaperSizes { get; init; } = Array.Empty<string>();

    /// <summary>Delivery paths the companion can reach this printer by.</summary>
    public IReadOnlyList<PrinterPathReport> Paths { get; init; } = Array.Empty<PrinterPathReport>();
}

/// <summary>
/// One delivery path inside a <see cref="PrinterInventoryEntry"/>. The SaaS
/// upserts by <c>(printerId, agentId, kind)</c> and marks the printer ONLINE
/// when any path is online.
/// </summary>
public sealed record PrinterPathReport
{
    /// <summary>Path kind: <c>WINDOWS_QUEUE</c> | <c>LAN_IPP</c> | <c>RAW9100</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>Path uri, e.g. <c>windows:HP_LaserJet_Pro_M404</c>.</summary>
    public required string Uri { get; init; }

    /// <summary>Path health: <c>online</c> | <c>offline</c> | <c>error</c> | <c>unknown</c>.</summary>
    public required string Status { get; init; }
}
