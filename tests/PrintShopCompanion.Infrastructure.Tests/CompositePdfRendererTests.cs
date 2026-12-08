namespace PrintShopCompanion.Infrastructure.Tests;

using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Printers;
using Xunit;

/// <summary>
/// Fallback-chain semantics of the composite renderer — pure logic with fake
/// renderers (no Windows print APIs, no SumatraPDF.exe). The double-print
/// guard: an UNCERTAIN submission must never fall through to the next
/// renderer, while a definite pre-submission failure may.
/// </summary>
public class CompositePdfRendererTests
{
    private sealed class StubMonitor(PrinterOptions value) : IOptionsMonitor<PrinterOptions>
    {
        public PrinterOptions CurrentValue => value;
        public PrinterOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<PrinterOptions, string?> listener) => null;
    }

    /// <summary>Always fails with the supplied exception (a renderer that
    /// never reaches a recoverable state — used as the primary).</summary>
    private sealed class ThrowingRenderer : IPdfRenderer
    {
        private readonly Exception _exception;
        public ThrowingRenderer(Exception exception) => _exception = exception;

        public Task<int> PrintAsync(
            string pdfPath, string printerFullName,
            string? pageRange = null, int copies = 1, bool? color = null,
            string? paperSize = null, string? duplex = null,
            CancellationToken cancellationToken = default)
            => throw _exception;
    }

    /// <summary>Counts calls — proves whether the fallback was reached.</summary>
    private sealed class CountingRenderer : IPdfRenderer
    {
        public int Calls { get; private set; }

        public Task<int> PrintAsync(
            string pdfPath, string printerFullName,
            string? pageRange = null, int copies = 1, bool? color = null,
            string? paperSize = null, string? duplex = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(42);
        }
    }

    private static CompositePdfRenderer Create(IPdfRenderer primary, IPdfRenderer fallback)
    {
        var byName = new Dictionary<string, IPdfRenderer>(StringComparer.OrdinalIgnoreCase)
        {
            ["sumatra"] = primary,
            ["gdi"] = fallback,
        };
        var options = new PrinterOptions { Renderer = "sumatra", FallbackRenderers = new[] { "gdi" } };
        return new CompositePdfRenderer(byName, new StubMonitor(options), NullLogger<CompositePdfRenderer>.Instance);
    }

    [Fact]
    public async Task Uncertain_submission_does_not_fall_back_to_the_next_renderer()
    {
        // The primary was STARTED and died mid-submission: the spooler may
        // already hold the job. Falling back would print the SAME document a
        // second time on paper — the renderer must surface the uncertainty.
        var fallback = new CountingRenderer();
        var composite = Create(
            new ThrowingRenderer(new SpoolerOutcomeUncertainException("SumatraPDF was killed mid-submission")),
            fallback);

        var act = async () => await composite.PrintAsync("C:/store/job.pdf", "HP LaserJet");

        await act.Should().ThrowAsync<SpoolerOutcomeUncertainException>();
        fallback.Calls.Should().Be(0, "an uncertain submission must never be retried by another renderer (double-print risk)");
    }

    [Fact]
    public async Task Ordinary_pre_submission_failure_falls_back_to_the_next_renderer()
    {
        // A failure BEFORE any submission (e.g. SumatraPDF.exe missing) is
        // definite: nothing reached the spooler, so the GDI fallback is safe.
        var fallback = new CountingRenderer();
        var composite = Create(
            new ThrowingRenderer(new InvalidOperationException("SumatraPDF.exe not found")),
            fallback);

        var result = await composite.PrintAsync("C:/store/job.pdf", "HP LaserJet");

        result.Should().Be(42);
        fallback.Calls.Should().Be(1, "a definite pre-submission failure should be retried on the next renderer in the chain");
    }

    [Fact]
    public async Task Cancellation_does_not_fall_back_to_the_next_renderer()
    {
        // Shutdown cancellation is not a renderer failure: the fallback would
        // receive the SAME document with a dead token and could spool it
        // before noticing — a duplicate once the job is replayed on restart.
        var fallback = new CountingRenderer();
        var composite = Create(
            new ThrowingRenderer(new OperationCanceledException()),
            fallback);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = async () => await composite.PrintAsync("C:/store/job.pdf", "HP LaserJet", ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        fallback.Calls.Should().Be(0, "cancellation must propagate — never hand the document to another renderer");
    }

    [Fact]
    public async Task All_renderers_failing_surfaces_a_composite_error()
    {
        var composite = Create(
            new ThrowingRenderer(new InvalidOperationException("primary failed")),
            new ThrowingRenderer(new InvalidOperationException("fallback failed")));

        var act = async () => await composite.PrintAsync("C:/store/job.pdf", "HP LaserJet");

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("All renderers in the fallback chain failed");
    }
}
