namespace PrintShopCompanion.Infrastructure.Printers;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Options;

/// <summary>
/// Composite renderer. Picks the primary based on <see cref="PrinterOptions.Renderer"/>
/// and walks <see cref="PrinterOptions.FallbackRenderers"/> on failure.
///
/// <para>The renderer registry is injected by DI as a name → renderer map, so the
/// composite itself stays platform-neutral: on the neutral net10.0 build only the
/// SumatraPDF entry exists; the windows TFM additionally registers the raw-GDI
/// fallback (see InfrastructureModule).</para>
///
/// <para>As of v0.1 the default chain is:</para>
/// <list type="number">
///   <item><b>SumatraPDF</b> — primary. Bundled <c>SumatraPDF.exe</c> invoked with
///     <c>-silent -print-to &lt;printer&gt; -print-stat &lt;pdf&gt;</c>. SumatraPDF
///     renders the PDF internally and submits to the Windows spooler. It reports
///     the spooler job ID via stdout as <c>SPOOLER_JOB_ID=&lt;int&gt;</c>. This is
///     the same binary that ships in <c>installer\redist\SumatraPDF.exe</c> and is
///     bundled into the MSI by <c>PrintShopCompanion.Installer.wxs</c>.</item>
///   <item><b>Raw GDI</b> (Windows only) — fallback for ESC/POS / label / dot-matrix
///     printers that don't accept PDFs directly.</item>
/// </list>
///
/// <para>The previous PDFium-based in-process renderer was removed because:</para>
/// <list type="bullet">
///   <item>The PdfiumViewer NuGet package targets .NET Framework (NU1701) and
///     pulls vulnerable transitive dependencies including Microsoft.NETCore.App
///     1.1.0 and Newtonsoft.Json 9.0.1 (NU1903).</item>
///   <item>The native binary package PdfiumViewer.Native.x86_64.v8-xfa 2018.4.12.1858
///     is not available on NuGet (NU1102); only 2018.4.8.256 exists, and that
///     build is also unmaintained.</item>
///   <item>SumatraPDF already provides the same PDF printing capability more
///     robustly: it renders the PDF internally and submits to the spooler, so
///     we don't need to load a native renderer into the companion process.</item>
/// </list>
/// </summary>
public sealed class CompositePdfRenderer : IPdfRenderer
{
    private readonly IReadOnlyDictionary<string, IPdfRenderer> _byName;
    private readonly IOptionsMonitor<PrinterOptions> _options;
    private readonly ILogger<CompositePdfRenderer> _logger;

    public CompositePdfRenderer(
        IReadOnlyDictionary<string, IPdfRenderer> renderersByName,
        IOptionsMonitor<PrinterOptions> options,
        ILogger<CompositePdfRenderer> logger)
    {
        _byName = renderersByName;
        _options = options;
        _logger = logger;
    }

    public async Task<int> PrintAsync(
        string pdfPath, string printerFullName,
        string? pageRange = null, int copies = 1,
        bool? color = null, string? paperSize = null, string? duplex = null,
        CancellationToken ct = default)
    {
        var chain = BuildChain();
        Exception? lastError = null;
        foreach (var (name, renderer) in chain)
        {
            try
            {
                _logger.LogInformation("Attempting print via {Renderer}", name);
                return await renderer.PrintAsync(pdfPath, printerFullName, pageRange, copies, color, paperSize, duplex, ct);
            }
            catch (SpoolerOutcomeUncertainException)
            {
                // P0 fix (release audit A-1): a renderer that died mid-submission
                // leaves the physical outcome UNKNOWN — the document may already
                // be in the Windows spooler. Falling through to the next renderer
                // would print the SAME document a second time on paper (the
                // default chain is sumatra → gdi, so a Sumatra timeout was
                // followed by a GDI reprint of a possibly-already-spooled job).
                // Surface the uncertainty: the JobProcessor parks the job as
                // UncertainSpooled/needs_review for operator resolution instead
                // of reprinting. Never fall back past an uncertain submission.
                _logger.LogWarning(
                    "Renderer {Renderer} left the spooler outcome UNCERTAIN (may have partially submitted) — NOT falling back to another renderer (double-print risk); surfacing for operator review",
                    name);
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Cancellation (shutdown) is NOT a renderer failure to fall
                // back from: the next renderer would receive the SAME document
                // with a dead token, and one that starts spooling before it
                // checks the token (the raw GDI path creates the spooler job
                // before its first per-page ct check) would print a job the
                // caller just aborted — a duplicate once the job is replayed
                // after restart. Propagate the cancellation unchanged.
                _logger.LogInformation(
                    "Renderer {Renderer} aborted by caller cancellation — NOT falling back (the job is being shut down, not failed)",
                    name);
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Renderer {Renderer} failed; trying next", name);
                lastError = ex;
            }
        }
        throw new InvalidOperationException("All renderers in the fallback chain failed", lastError);
    }

    private IEnumerable<(string Name, IPdfRenderer Renderer)> BuildChain()
    {
        var o = _options.CurrentValue;
        yield return (o.Renderer, _byName.TryGetValue(o.Renderer, out var primary) ? primary : _byName["sumatra"]);
        foreach (var fb in o.FallbackRenderers)
        {
            if (string.Equals(fb, o.Renderer, StringComparison.OrdinalIgnoreCase)) continue;
            if (_byName.TryGetValue(fb, out var r)) yield return (fb, r);
        }
    }
}
