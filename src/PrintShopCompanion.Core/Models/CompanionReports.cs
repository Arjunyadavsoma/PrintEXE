namespace PrintShopCompanion.Core.Models;

/// <summary>
/// Unified-shopkeeper M5: the daily reconciliation report from
/// <c>GET /api/v1/companion/reports/daily</c> — the same aggregate the web
/// dashboard's Reports page renders. Never counts a customer-submitted UTR
/// as verified revenue (only paidAt + paymentTxnId).
/// </summary>
public sealed record DailyReport
{
    public required string Date { get; init; }             // yyyy-MM-dd
    public required string Timezone { get; init; }
    public required DailyReportSummary Summary { get; init; }
    public required DailyReportTotals Totals { get; init; }
    public required IReadOnlyList<DailyReportOrder> Orders { get; init; }
}

public sealed record DailyReportSummary(
    int TotalOrders,
    int VerifiedPayments,
    int PendingPayments,
    int CancelledOrders,
    IReadOnlyDictionary<string, int> ByStatus);

public sealed record DailyReportTotals(
    string TotalOrderValue,
    string VerifiedCollections,
    string Outstanding,
    string CancelledValue,
    long TotalOrderValuePaise,
    long VerifiedCollectionsPaise,
    long OutstandingPaise,
    long CancelledValuePaise);

public sealed record DailyReportOrder(
    string Id,
    string TokenNumber,
    string Status,
    string TotalAmount,
    long TotalAmountPaise,
    bool PaymentVerified,
    string? PaymentUtr,
    DateTimeOffset? PaidAt,
    DateTimeOffset CreatedAt);

/// <summary>
/// M5: a plan-gated response — a shop without the 'reports' entitlement
/// gets a null report (never an error; the device keeps syncing everything
/// else). The UI renders the plan-gated state instead of a broken screen.
/// </summary>
public sealed record DailyReportResult(DailyReport? Report, string? Reason);

/// <summary>
/// Unified-shopkeeper M5: the ACTIVE pricing snapshot from
/// <c>GET /api/v1/companion/pricing</c> — what customers are charged right
/// now. Read-only by contract: editing pricing is a shopkeeper action on
/// the web dashboard (versioned, authorized).
/// </summary>
public sealed record CompanionPricing(
    IReadOnlyList<PriceRuleEntry> Rules,
    IReadOnlyList<AddonEntry> Addons);

public sealed record PriceRuleEntry(
    string Id,
    string PaperSize,
    string PaperType,
    string ColorMode,      // BW | COLOR
    string Sides,          // SINGLE | DOUBLE
    IReadOnlyList<PriceSlab> Slabs,
    DateTimeOffset EffectiveFrom)
{
    /// <summary>First-slab summary for the pricing table, e.g. "from 1 page".</summary>
    public string SlabLine => Slabs.Count == 0
        ? "—"
        : Slabs.Count == 1
            ? $"from {Slabs[0].MinPages} page{(Slabs[0].MinPages == 1 ? "" : "s")}"
            : $"{Slabs.Count} slabs from {Slabs[0].MinPages} pg";

    /// <summary>First-slab price line, e.g. "₹2.00/page" (multi-slab: "+").</summary>
    public string SlabPriceLine => Slabs.Count == 0
        ? "—"
        : $"{Presentation.Rupees.Format(Slabs[0].PerPagePaise)}/page{(Slabs.Count > 1 ? "+" : "")}";
}

public sealed record PriceSlab(int MinPages, long PerPagePaise);

public sealed record AddonEntry(
    string Id,
    string Kind,
    string Label,
    long PricePaise,
    string PricingUnit)   // PER_ORDER | PER_COPY | PER_SHEET
{
    public string PriceFormatted => Presentation.Rupees.Format(PricePaise);
}
