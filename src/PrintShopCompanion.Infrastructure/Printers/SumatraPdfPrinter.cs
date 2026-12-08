namespace PrintShopCompanion.Infrastructure.Printers;

using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Options;

/// <summary>
/// SumatraPDF command-line renderer — the **primary** PDF printing path as of v0.1.1.
/// Invokes the bundled <c>SumatraPDF.exe</c> with
/// <c>-silent -print-to &lt;printer&gt; -print-settings &lt;...&gt; -print-stat &lt;pdf&gt;</c>
/// to print a PDF without UI. SumatraPDF renders the PDF internally and submits to the
/// Windows print spooler; we don't need to load any native renderer into our process.
///
/// <para>SumatraPDF reports its spooler job ID via stdout in the form
/// <c>SPOOLER_JOB_ID=&lt;int&gt;</c> when invoked with <c>-print-stat</c>. We capture this
/// and return it so <c>WindowsPrinterService.HasPrintedAsync</c> can poll the spooler
/// for physical-print confirmation. If the line is absent (older SumatraPDF versions,
/// or stdout swallowed by a shell), we fall back to a synthetic spooler ID and the
/// companion will surface the job as <c>UncertainSpooled</c> after the print-confirm
/// timeout (see <c>JobProcessor.ProcessOneAsync</c>).</para>
///
/// <para>Replaces the previous <c>PdfiumPdfRenderer</c> in-process renderer, which was
/// removed because PdfiumViewer targets .NET Framework (NU1701) and pulled vulnerable
/// transitive deps (NU1903).</para>
/// </summary>
public sealed class SumatraPdfPrinter : IPdfRenderer
{
    private readonly IOptionsMonitor<PrinterOptions> _options;
    private readonly ILogger<SumatraPdfPrinter> _logger;

    public SumatraPdfPrinter(IOptionsMonitor<PrinterOptions> options, ILogger<SumatraPdfPrinter> logger)
    {
        _options = options;
        _logger = logger;
    }

    public async Task<int> PrintAsync(
        string pdfPath, string printerFullName,
        string? pageRange = null, int copies = 1,
        bool? color = null, string? paperSize = null, string? duplex = null,
        CancellationToken ct = default)
    {
        // Phase 11 hardening: printerFullName may originate from the SERVER
        // (the job payload's PrinterName field). It is embedded in a
        // manually-quoted Arguments string — a '"' would break out of the
        // quoting and inject arbitrary SumatraPDF flags. Printer names with
        // quotes or control characters are refused outright (fail-closed);
        // real Windows printer names never contain them. Validated BEFORE
        // the exe check so hostile input is rejected even on machines
        // without SumatraPDF (and in unit tests).
        if (printerFullName.Contains('"') || printerFullName.Any(char.IsControl))
            throw new InvalidOperationException(
                $"Printer name contains quote/control characters and cannot be passed to SumatraPDF safely: '{printerFullName}'");

        // The local PDF path is built by LocalStorageLayout (traversal-safe
        // charset) — but defend in depth here too: a path with a quote would
        // break the argument quoting exactly like a printer name.
        if (pdfPath.Contains('"') || pdfPath.Any(char.IsControl))
            throw new InvalidOperationException(
                $"PDF path contains quote/control characters and cannot be passed to SumatraPDF safely: '{pdfPath}'");

        var exePath = ResolveExePath();
        if (!File.Exists(exePath))
            throw new FileNotFoundException("SumatraPDF.exe not found at: " + exePath);

        // Phase 5 fix: ALL settings go into ONE comma-separated
        // -print-settings argument. Emitting several separate
        // -print-settings flags made SumatraPDF honor only the last one
        // (e.g. copies silently discarded when color/paper followed) —
        // silent wrong physical output.
        var printSettings = BuildPrintSettings(copies, pageRange, color, paperSize, duplex);

        var args = new List<string>
        {
            "-silent",
            "-print-to", $"\"{printerFullName}\"",
            "-print-settings", printSettings,
            "-print-stat",
            $"\"{pdfPath}\""
        };

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = string.Join(" ", args),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start SumatraPDF");

        // Item B (print reliability): the CALLER's cancellation must also kill
        // the whole SumatraPDF tree. The timeout handler below only fires when
        // the token was NOT caller-cancelled; without this registration a
        // shutdown could return from PrintAsync while SumatraPDF kept running
        // detached and kept submitting the job to the spooler.
        using var killOnCancel = ct.Register(() => TryKill(p));
        // Phase 6 (integration program): a bounded PROCESS deadline. A hung
        // SumatraPDF previously blocked the single-concurrency JobProcessor
        // forever (the 5-min PrintConfirmTimeout only starts AFTER submission
        // returns). Cap the process at PrintConfirmTimeout; on expiry kill it
        // and raise SpoolerOutcomeUncertainException — the spooler may have
        // accepted the job before the hang, so a retry could DOUBLE-PRINT.
        // The JobProcessor parks such jobs as UncertainSpooled → needs_review.
        var processTimeout = _options.CurrentValue.PrintConfirmTimeout;
        if (processTimeout <= TimeSpan.Zero) processTimeout = TimeSpan.FromMinutes(5);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(processTimeout);

        var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = p.StandardError.ReadToEndAsync(ct);
        try
        {
            await p.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            // BOTH expiry paths are ambiguous: the process was STARTED, so the
            // spooler may already have accepted the job before the kill — a
            // retry could DOUBLE-PRINT. Kill the entire tree (the ct.Register
            // above already fires on caller cancellation; this kill covers the
            // internal timeout, and both are idempotent) and raise the
            // uncertainty signal. A plain OperationCanceledException would be
            // caught by JobProcessor's generic handler and mark the job
            // retryably failed (auto-retry → duplicate paper).
            TryKill(p);
            var cause = ct.IsCancellationRequested
                ? "was cancelled (shutdown) mid-print and was killed"
                : $"did not exit within {processTimeout.TotalSeconds:0}s and was killed";
            throw new SpoolerOutcomeUncertainException(
                $"SumatraPDF {cause} — physical outcome is unknown (job needs operator review)");
        }
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (p.ExitCode != 0)
            // Item C: a nonzero exit code does NOT prove the spooler never saw
            // the job — the process WAS started, so spooler acceptance is
            // unknowable (SumatraPDF may have submitted before failing). Raise
            // the uncertainty signal so CompositePdfRenderer does NOT fall
            // back to the GDI renderer (which would print the document a
            // second time) and JobProcessor parks the job for operator review.
            throw new SpoolerOutcomeUncertainException(
                $"SumatraPDF started but exited with code {p.ExitCode} — the spooler may already have accepted the job; physical outcome is unknown. stderr: {stderr}");

        // Try to parse a SPOOLER_JOB_ID line.
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            const string Tag = "SPOOLER_JOB_ID=";
            if (line.StartsWith(Tag, StringComparison.OrdinalIgnoreCase) && int.TryParse(line[Tag.Length..], out var id) && id > 0)
            {
                _logger.LogInformation("SumatraPDF spooled job #{Id}", id);
                return id;
            }
        }
        // Phase 5 fix: NO synthetic spooler id. A random id would make the
        // confirmation poll find no such spooler job and conclude "completed
        // and purged" — reporting success with zero physical confirmation.
        // Return 0 (= no id, per IPdfRenderer contract); WindowsPrinterService
        // maps this to a null SpoolSubmission.SpoolerJobId and the job
        // processor parks the job as outcome-uncertain instead of printed.
        _logger.LogInformation("SumatraPDF completed but did not report a spooler job ID — physical outcome cannot be confirmed");
        return 0;
    }

    private static void TryKill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch { /* best-effort — the exception we raise afterwards is the point */ }
    }

    private string ResolveExePath()
    {
        var configured = _options.CurrentValue.SumatraExePath;
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        var appDir = AppContext.BaseDirectory;
        var bundled = Path.Combine(appDir, "runtimes", "win-x64", "native", "SumatraPDF.exe");
        return File.Exists(bundled) ? bundled : Path.Combine(appDir, "SumatraPDF.exe");
    }

    /// <summary>
    /// Builds the single comma-separated <c>-print-settings</c> argument:
    /// copies ("2x"), page range ("1-3,5-6"), color/monochrome, paper, duplex.
    /// All tokens go into ONE argument — SumatraPDF honours only the last of
    /// several separate -print-settings flags.
    /// </summary>
    public static string BuildPrintSettings(
        int copies, string? pageRange,
        bool? color, string? paperSize, string? duplex)
    {
        var settings = new List<string> { $"{Math.Max(1, copies)}x" };

        var range = NormalizePageRange(pageRange);
        if (!string.IsNullOrEmpty(range))
            settings.Add(range);

        // Color: SumatraPDF uses `-print-settings color` to force color and
        // `-print-settings monochrome` to force grayscale. The caller may set
        // either legacy `bool? Color` or `string? ColorMode`; bool wins when set.
        if (color == true)
            settings.Add("color");
        else if (color == false)
            settings.Add("monochrome");

        if (!string.IsNullOrEmpty(paperSize))
        {
            var paper = NormalizePaperSize(paperSize);
            // Phase 11: paperSize is SERVER-CONTROLLED and lands inside the
            // unquoted -print-settings token. A crafted value ("A4,x" or
            // "A4 -some-flag") could alter other print settings or inject
            // flags. Only plain alphanumerics are safe; anything else is
            // dropped (SumatraPDF would silently ignore an unknown paper
            // anyway).
            if (!string.IsNullOrEmpty(paper) && paper.All(char.IsLetterOrDigit))
                settings.Add($"paper={paper}");
        }

        if (!string.IsNullOrEmpty(duplex))
        {
            var token = duplex.ToLowerInvariant() switch
            {
                "simplex"    => "simplex",
                "vertical"   => "duplexshort",
                "horizontal" => "duplexlong",
                _            => duplex
            };
            // Phase 11: same injection surface as paperSize — accept only
            // the known tokens or plain alphanumeric values.
            if (token.All(char.IsLetterOrDigit))
                settings.Add(token);
        }

        return string.Join(",", settings);
    }

    /// <summary>
    /// Phase 6 (integration program): the SaaS sends lowercase paper ids
    /// ("a4"); SumatraPDF matches its own paper NAMES ("A4", "Letter",
    /// "Legal", …). An unrecognized <c>paper=</c> token is SILENTLY IGNORED by
    /// SumatraPDF — the printer default paper is used and the job completes
    /// with a success report but wrong physical output. Map the common ids to
    /// the canonical names and pass unknown values through unchanged (a name
    /// Sumatra happens to know still works; an unknown one is at least
    /// visible in the settings string for support).
    /// </summary>
    public static string? NormalizePaperSize(string? paperSize)
    {
        if (string.IsNullOrWhiteSpace(paperSize)) return null;
        var p = paperSize.Trim();
        return p.ToLowerInvariant() switch
        {
            "a1" or "a2" or "a3" or "a4" or "a5" or "a6" => p.ToUpperInvariant(),
            "b4" or "b5" => p.ToUpperInvariant(),
            "letter" => "Letter",
            "legal" => "Legal",
            "executive" => "Executive",
            "tabloid" => "Tabloid",
            "statement" => "Statement",
            _ => p,
        };
    }

    /// <summary>
    /// Normalises a page-range string to SumatraPDF's plain token form
    /// ("1-3,5-6"). SumatraPDF has NO "r" prefix for ranges — the previous
    /// "r1-3,5-6" token was invalid and silently IGNORED, so the whole
    /// document printed even when the customer selected a subset of pages.
    /// ALL whitespace is stripped (segment edges AND inside ranges — CI caught
    /// " 1 - 3 , 5 " being rejected because inner spaces survived the trim) and
    /// empty/non-numeric segments are dropped.
    /// </summary>
    public static string? NormalizePageRange(string? pageRange)
    {
        if (string.IsNullOrWhiteSpace(pageRange)) return null;
        var parts = pageRange.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var valid = parts
            .Select(p => new string(p.Where(c => !char.IsWhiteSpace(c)).ToArray()))
            .Where(p => p.Length > 0 && p.All(c => char.IsAsciiDigit(c) || c == '-'))
            .ToArray();
        return valid.Length > 0 ? string.Join(",", valid) : null;
    }
}
