namespace PrintShopCompanion.Infrastructure.Tests;

using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Infrastructure.Printers;
using Xunit;

/// <summary>
/// Guide §4.4 conformance for the pure inventory mapper: exact field mapping,
/// bounds (≤50 printers, 1..200 names), paper-size normalization, WINDOWS_QUEUE
/// path shape, and honest status values (never "online" for an offline queue).
/// </summary>
public class PrinterInventoryMapperTests
{
    private static PrinterInfo Make(
        string name,
        PrinterStatus status = PrinterStatus.Ready,
        string[]? sizes = null,
        string[]? duplex = null,
        bool color = false,
        bool offline = false,
        string? display = null) => new()
    {
        FullName = name,
        DisplayName = display ?? name,
        Status = status,
        IsOffline = offline,
        SupportedPaperSizes = sizes ?? ["ISOA4"],
        SupportedDuplexModes = duplex ?? ["OneSided"],
        SupportsColor = color,
    };

    [Fact]
    public void Maps_a_ready_printer_with_windows_queue_path()
    {
        var entries = PrinterInventoryMapper.Map([Make("HP LaserJet Pro M404",
            sizes: ["ISOA4", "ISOA5"], duplex: ["OneSided", "TwoSidedLongEdge"], color: true)]);

        var e = Assert.Single(entries);
        Assert.Equal("HP LaserJet Pro M404", e.SystemName);
        Assert.True(e.SupportsColor);
        Assert.True(e.SupportsDuplex);
        Assert.Equal(["a4", "a5"], e.PaperSizes);
        var path = Assert.Single(e.Paths);
        Assert.Equal("WINDOWS_QUEUE", path.Kind);
        Assert.Equal("windows:HP_LaserJet_Pro_M404", path.Uri);
        Assert.Equal("online", path.Status);
    }

    [Fact]
    public void Status_mapping_is_honest_not_green_for_everyone()
    {
        // Ready/Busy → online; Error → error; Offline bit → offline; Unknown → unknown.
        var online = Assert.Single(PrinterInventoryMapper.Map([Make("p1", PrinterStatus.Busy)])).Paths.Single().Status;
        var error = Assert.Single(PrinterInventoryMapper.Map([Make("p2", PrinterStatus.Error)])).Paths.Single().Status;
        var offline = Assert.Single(PrinterInventoryMapper.Map([Make("p3", PrinterStatus.Ready, offline: true)])).Paths.Single().Status;
        var unknown = Assert.Single(PrinterInventoryMapper.Map([Make("p4", PrinterStatus.Unknown)])).Paths.Single().Status;
        Assert.Equal("online", online);
        Assert.Equal("error", error);
        Assert.Equal("offline", offline);
        Assert.Equal("unknown", unknown);
    }

    [Fact]
    public void Caps_at_50_printers_and_skips_empty_names()
    {
        var many = Enumerable.Range(1, 60).Select(i => Make(i == 1 ? "  " : $"printer-{i}")).ToList();
        var entries = PrinterInventoryMapper.Map(many);
        Assert.Equal(PrinterInventoryMapper.MaxPrinters, entries.Count);
        Assert.DoesNotContain(entries, e => string.IsNullOrWhiteSpace(e.SystemName));
    }

    [Fact]
    public void Long_queue_names_are_truncated_to_200()
    {
        var longName = new string('X', 500);
        var e = Assert.Single(PrinterInventoryMapper.Map([Make(longName)]));
        Assert.Equal(200, e.SystemName.Length);
    }

    [Fact]
    public void Duplex_requires_a_two_sided_capability()
    {
        var simplexOnly = Assert.Single(PrinterInventoryMapper.Map([Make("p", duplex: ["OneSided"])]));
        var shortEdge = Assert.Single(PrinterInventoryMapper.Map([Make("p", duplex: ["TwoSidedShortEdge"])]));
        Assert.False(simplexOnly.SupportsDuplex);
        Assert.True(shortEdge.SupportsDuplex);
    }

    [Fact]
    public void Empty_paper_size_list_defaults_to_a4()
    {
        var e = Assert.Single(PrinterInventoryMapper.Map([Make("p", sizes: [])]));
        Assert.Equal(["a4"], e.PaperSizes);
    }

    [Fact]
    public void Windows_capability_names_normalize_to_saas_ids()
    {
        var e = Assert.Single(PrinterInventoryMapper.Map([Make("p",
            sizes: ["ISOA4", "NorthAmericaLetter", "ISOA3", "custom"])]));
        Assert.Equal(["a4", "letter", "a3", "custom"], e.PaperSizes);
    }

    [Fact]
    public void Whitespace_display_name_is_omitted()
    {
        var e = Assert.Single(PrinterInventoryMapper.Map([Make("p", display: "   ")]));
        Assert.Null(e.DisplayName);
    }
}
