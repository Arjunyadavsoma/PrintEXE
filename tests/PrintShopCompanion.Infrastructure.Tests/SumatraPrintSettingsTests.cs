namespace PrintShopCompanion.Infrastructure.Tests;

using FluentAssertions;
using PrintShopCompanion.Infrastructure.Printers;
using Xunit;

/// <summary>
/// Tests for the SumatraPDF -print-settings composition (pure string logic —
/// no Windows print APIs). Regression coverage for the page-range bug: the
/// range used to be emitted as "r1-3,5-6" — SumatraPDF has no "r" prefix,
/// so the invalid token was silently ignored and the WHOLE document printed
/// even when the customer selected only a subset of pages.
/// </summary>
public class SumatraPrintSettingsTests
{
    // ── Page range (the regression) ──

    [Fact]
    public void BuildPrintSettings_range_is_emitted_as_plain_token()
    {
        var s = SumatraPdfPrinter.BuildPrintSettings(1, "1-3,5-6", null, null, null);
        s.Should().Contain("1-3,5-6");
        s.Should().NotContain("r1-3"); // the old, silently-ignored token form
    }

    [Fact]
    public void BuildPrintSettings_copies_come_first_then_range()
    {
        var s = SumatraPdfPrinter.BuildPrintSettings(2, "4-6", null, null, null);
        s.Should().Be("2x,4-6");
    }

    [Fact]
    public void BuildPrintSettings_null_range_is_omitted()
    {
        var s = SumatraPdfPrinter.BuildPrintSettings(1, null, null, null, null);
        s.Should().Be("1x");
    }

    [Fact]
    public void BuildPrintSettings_empty_range_is_omitted()
    {
        var s = SumatraPdfPrinter.BuildPrintSettings(1, "  ", null, null, null);
        s.Should().Be("1x");
    }

    // ── Normalisation ──

    [Theory]
    [InlineData("1-3,5-6", "1-3,5-6")]     // already clean
    [InlineData(" 1 - 3 , 5 ", "1-3,5")]   // whitespace stripped
    [InlineData("1-3,abc,5", "1-3,5")]     // junk segment dropped
    [InlineData(",,1,,", "1")]             // empty segments dropped
    [InlineData("abc,def", null)]          // nothing valid → null (no token)
    [InlineData(null, null)]
    [InlineData("", null)]
    public void NormalizePageRange_handles_messy_input(string? input, string? expected)
    {
        SumatraPdfPrinter.NormalizePageRange(input).Should().Be(expected);
    }

    // ── Other settings tokens ──

    [Theory]
    [InlineData(1, "1x")]
    [InlineData(3, "3x")]
    [InlineData(0, "1x")]      // floored — Sumatra rejects 0x
    [InlineData(-5, "1x")]
    public void BuildPrintSettings_copies_is_floored_at_one(int copies, string expected)
    {
        var s = SumatraPdfPrinter.BuildPrintSettings(copies, null, null, null, null);
        s.Should().StartWith(expected);
    }

    [Fact]
    public void BuildPrintSettings_color_modes()
    {
        SumatraPdfPrinter.BuildPrintSettings(1, null, true, null, null).Should().Be("1x,color");
        SumatraPdfPrinter.BuildPrintSettings(1, null, false, null, null).Should().Be("1x,monochrome");
        SumatraPdfPrinter.BuildPrintSettings(1, null, null, null, null).Should().Be("1x");
    }

    [Fact]
    public void BuildPrintSettings_paper_size()
    {
        SumatraPdfPrinter.BuildPrintSettings(1, null, null, "a4", null).Should().Be("1x,paper=A4");
        SumatraPdfPrinter.BuildPrintSettings(1, null, null, "letter", null).Should().Be("1x,paper=Letter");
    }

    [Theory]
    [InlineData("simplex", "1x,simplex")]
    [InlineData("vertical", "1x,duplexshort")]
    [InlineData("horizontal", "1x,duplexlong")]
    [InlineData("duplex", "1x,duplex")]   // unknown values pass through
    public void BuildPrintSettings_duplex_mapping(string duplex, string expected)
    {
        SumatraPdfPrinter.BuildPrintSettings(1, null, null, null, duplex).Should().Be(expected);
    }

    [Fact]
    public void BuildPrintSettings_full_combo_order_is_stable()
    {
        var s = SumatraPdfPrinter.BuildPrintSettings(2, "1,4-6", false, "a4", "horizontal");
        s.Should().Be("2x,1,4-6,monochrome,paper=A4,duplexlong");
    }

    // ── Phase 11: server-controlled token injection hardening ──
    // paperSize / duplex ride in the job dispatch payload and land inside
    // the UNQUOTED -print-settings argument. Crafted values must be
    // dropped, never emitted.

    [Theory]
    [InlineData("A4,x")]                       // comma → settings injection
    [InlineData("A4 -exit")]                   // space → new flag injection
    [InlineData("A4\"-print-to=x")]          // quote break-out
    [InlineData("../A4")]                      // traversal-looking
    [InlineData("A4;start")]                   // shell-looking (defense in depth)
    public void BuildPrintSettings_drops_unsafe_paper_sizes(string paper)
    {
        var s = SumatraPdfPrinter.BuildPrintSettings(1, null, null, paper, null);
        s.Should().Be("1x", "unsafe paper tokens must be dropped entirely");
    }

    [Theory]
    [InlineData("simplex,2x")]
    [InlineData("duplex -silent")]
    [InlineData("duplex\"x")]
    public void BuildPrintSettings_drops_unsafe_duplex_tokens(string duplex)
    {
        var s = SumatraPdfPrinter.BuildPrintSettings(1, null, null, null, duplex);
        s.Should().Be("1x", "unsafe duplex tokens must be dropped entirely");
    }

    [Fact]
    public void BuildPrintSettings_keeps_alphanumeric_paper_and_duplex()
    {
        // Legitimate custom values (unknown to us, known to SumatraPDF) still pass.
        SumatraPdfPrinter.BuildPrintSettings(1, null, null, "CustomForm", null).Should().Be("1x,paper=CustomForm");
        SumatraPdfPrinter.BuildPrintSettings(1, null, null, null, "duplex").Should().Be("1x,duplex");
    }

    [Fact]
    public void BuildPrintSettings_page_range_can_never_inject()
    {
        // NormalizePageRange strips everything except digits, dash and comma —
        // verify the composed settings cannot smuggle a flag via the range.
        var s = SumatraPdfPrinter.BuildPrintSettings(1, "1-3,-print-to=x,5", null, null, null);
        s.Should().NotContain("-print-to");
        s.Should().NotContain("=");
    }

    // ── Phase 11: PrintAsync quote/control-character rejection ──
    // The printer name may come from the SERVER (job payload PrinterName);
    // a '"' breaks the manual quoting in Arguments and would inject
    // arbitrary SumatraPDF flags. Must throw before any process starts —
    // on any OS (no SumatraPDF.exe needed).

    [Fact]
    public async Task PrintAsync_rejects_printer_name_with_quote()
    {
        var printer = new SumatraPdfPrinter(
            new StubMonitor(new PrintShopCompanion.Core.Options.PrinterOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SumatraPdfPrinter>.Instance);
        var act = async () => await printer.PrintAsync("C:/store/job.pdf", "Bad \" HP LaserJet", ct: CancellationToken.None);
        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*quote/control*");
    }

    [Fact]
    public async Task PrintAsync_rejects_printer_name_with_control_character()
    {
        var printer = new SumatraPdfPrinter(
            new StubMonitor(new PrintShopCompanion.Core.Options.PrinterOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SumatraPdfPrinter>.Instance);
        var act = async () => await printer.PrintAsync("C:/store/job.pdf", "Bad\tHP LaserJet", ct: CancellationToken.None);
        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*quote/control*");
    }

    [Fact]
    public async Task PrintAsync_rejects_pdf_path_with_quote()
    {
        var printer = new SumatraPdfPrinter(
            new StubMonitor(new PrintShopCompanion.Core.Options.PrinterOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SumatraPdfPrinter>.Instance);
        var act = async () => await printer.PrintAsync("\"C:/evil\"", "HP LaserJet", ct: CancellationToken.None);
        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*quote/control*");
    }

    private sealed class StubMonitor(PrintShopCompanion.Core.Options.PrinterOptions value)
        : Microsoft.Extensions.Options.IOptionsMonitor<PrintShopCompanion.Core.Options.PrinterOptions>
    {
        public PrintShopCompanion.Core.Options.PrinterOptions CurrentValue => value;
        public PrintShopCompanion.Core.Options.PrinterOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<PrintShopCompanion.Core.Options.PrinterOptions, string?> listener) => null;
    }
}
