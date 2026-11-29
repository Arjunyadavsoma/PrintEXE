namespace PrintShopCompanion.Infrastructure.Printers;

using PrintShopCompanion.Core.Models;

/// <summary>
/// Pure mapper: local <see cref="PrinterInfo"/> discovery → guide §4.4
/// <see cref="PrinterInventoryEntry"/> wire model. No IO, fully unit-testable.
/// Bounds enforced per the SaaS route validation: ≤50 printers, systemName
/// 1..200 chars. Paper-size capability names are normalized to the lowercase
/// ids the SaaS stores (ISOA4 → a4, NorthAmericaLetter → letter, …).
/// </summary>
public static class PrinterInventoryMapper
{
    /// <summary>§4.4: at most 50 printers per sync request.</summary>
    public const int MaxPrinters = 50;

    /// <summary>Keep the paper-size list bounded — drivers can report dozens.</summary>
    private const int MaxPaperSizes = 16;

    public static IReadOnlyList<PrinterInventoryEntry> Map(IEnumerable<PrinterInfo> printers)
    {
        var result = new List<PrinterInventoryEntry>();
        foreach (var p in printers.Where(p => !string.IsNullOrWhiteSpace(p.FullName)).Take(MaxPrinters))
        {
            var status = p.IsOffline ? "offline" : p.Status switch
            {
                PrinterStatus.Ready => "online",
                PrinterStatus.Busy => "online",
                PrinterStatus.Error => "error",
                PrinterStatus.Offline => "offline",
                _ => "unknown",
            };

            result.Add(new PrinterInventoryEntry
            {
                SystemName = Truncate(p.FullName.Trim(), 200),
                DisplayName = string.IsNullOrWhiteSpace(p.DisplayName)
                    ? null
                    : Truncate(p.DisplayName.Trim(), 200),
                SupportsColor = p.SupportsColor,
                // Duplexing capability strings: "OneSided", "TwoSidedLongEdge",
                // "TwoSidedShortEdge" — any TwoSided* counts.
                SupportsDuplex = p.SupportedDuplexModes.Any(m =>
                    m.Contains("TwoSided", StringComparison.OrdinalIgnoreCase)),
                PaperSizes = NormalizePaperSizes(p.SupportedPaperSizes),
                Paths =
                [
                    new PrinterPathReport
                    {
                        Kind = "WINDOWS_QUEUE",
                        // §4.4 example: "windows:HP_LaserJet_Pro_M404" — sanitize
                        // queue names to a stable uri-safe form.
                        Uri = "windows:" + Sanitize(p.FullName),
                        Status = status,
                    },
                ],
            });
        }
        return result;
    }

    /// <summary>PageMediaSize capability names → SaaS paper-size ids.</summary>
    internal static IReadOnlyList<string> NormalizePaperSizes(IEnumerable<string> sizes)
    {
        var mapped = sizes
            .Select(NormalizePaperSize)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxPaperSizes)
            .ToList();
        return mapped.Count == 0 ? ["a4"] : mapped;
    }

    private static string? NormalizePaperSize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        return s switch
        {
            "ISOA3" => "a3",
            "ISOA4" => "a4",
            "ISOA5" => "a5",
            "ISOA6" => "a6",
            "NorthAmericaLetter" => "letter",
            "NorthAmericaLegal" => "legal",
            "NorthAmericaExecutive" => "executive",
            "NorthAmericaTabloid" => "tabloid",
            _ => s.Length <= 16 ? s.ToLowerInvariant() : null,
        };
    }

    private static string Sanitize(string queueName)
    {
        var sb = new System.Text.StringBuilder(queueName.Length);
        foreach (var ch in queueName.Trim())
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' ? ch : '_');
        }
        var s = sb.ToString();
        return string.IsNullOrEmpty(s) ? "printer" : s;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];
}
