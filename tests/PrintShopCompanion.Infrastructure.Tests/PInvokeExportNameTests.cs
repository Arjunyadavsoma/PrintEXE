namespace PrintShopCompanion.Infrastructure.Tests;

using System.Reflection;
using System.Runtime.InteropServices;
using PrintShopCompanion.Infrastructure.Printers;
using Xunit;

/// <summary>
/// P0 regression gate for the v0.7.18 startup crash: the watcher asked
/// winspool.drv for the entry point 'FindFirstPrinterChangeNotificationW',
/// which does not exist — the Find*PrinterChangeNotification APIs take NO
/// string parameters, so Windows exports NO A/W variants, only the
/// undecorated names. EntryPointNotFoundException on the bare watcher thread
/// terminated the CLR on a real shopkeeper machine (~5 s after login).
/// <para>Reflection-based, so this gate runs on every OS and every TFM —
/// it fails the build even where the P/Invoke itself never executes.</para>
/// </summary>
public class PInvokeExportNameTests
{
    /// <summary>Real winspool.drv exports (per Microsoft Learn) for the
    /// change-notification trio — none has an A/W variant.</summary>
    private static readonly string[] AllowedChangeNotificationExports =
    [
        "FindFirstPrinterChangeNotification",
        "FindNextPrinterChangeNotification",
        "FindClosePrinterChangeNotification",
    ];

    private static IEnumerable<(string Method, DllImportAttribute Attr)> AllDllImports()
    {
        var asm = typeof(SpoolerChangeWatcher).Assembly;
        foreach (var type in asm.GetTypes())
        foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
        {
            var attr = (DllImportAttribute?)m.GetCustomAttribute(typeof(DllImportAttribute));
            if (attr is null) continue;
            yield return ($"{type.Name}.{m.Name}", attr);
        }
    }

    [Fact]
    public void Winspool_change_notification_imports_use_only_real_export_names()
    {
        var offenders = AllDllImports()
            .Where(x => x.Attr.Value.Equals("winspool.drv", StringComparison.OrdinalIgnoreCase))
            .Where(x => ResolvedEntryPoint(x.Method, x.Attr).EndsWith("PrinterChangeNotification", StringComparison.Ordinal))
            .Where(x => !AllowedChangeNotificationExports.Contains(ResolvedEntryPoint(x.Method, x.Attr)))
            .Select(x => $"{x.Method} -> '{ResolvedEntryPoint(x.Method, x.Attr)}'")
            .ToList();
        Assert.True(offenders.Count == 0,
            "winspool.drv imports must use the undecorated export names (no A/W variants exist " +
            "for the string-less change-notification APIs). Offenders: " + string.Join(", ", offenders));
    }

    [Fact]
    public void No_import_anywhere_requests_the_invented_W_variant()
    {
        // The exact string of the v0.7.18 crash, as a tripwire across the whole assembly.
        var offenders = AllDllImports()
            .Where(x => ResolvedEntryPoint(x.Method, x.Attr)
                .Equals("FindFirstPrinterChangeNotificationW", StringComparison.Ordinal))
            .Select(x => x.Method).ToList();
        Assert.True(offenders.Count == 0, "Invented entry point still referenced: " + string.Join(", ", offenders));
    }

    // ── v1.0.2 regression gate (production 2026-12-01:
    // EntryPointNotFoundException 'WinspoolClosePrinter') ──────────────────
    // The v0.7.18 gate above only validated the *ChangeNotification* family,
    // so the equally-invented 'WinspoolClosePrinter' name slipped through and
    // threw on every watcher shutdown in production. This gate validates
    // EVERY winspool.drv import in the assembly against the COMPLETE list of
    // real exports this app uses — a name that is not a documented winspool
    // export fails the build on every OS/TFM (reflection-based; the import
    // never has to execute to be caught).

    /// <summary>
    /// Real winspool.drv exports used by this assembly (per Microsoft Learn:
    /// spooler functions — winspool.drv / print spooler API). Undecorated
    /// names only; the string-less APIs have no A/W variants, and for the
    /// string-taking ones we deliberately import the undecorated names
    /// (CharSet.Ansi resolves them). The set covers BOTH consumers in this
    /// assembly: SpoolerChangeWatcher (Open/ClosePrinter + the
    /// change-notification trio) and RawGdiPrinter (the classic raw-print
    /// spooler sequence OpenPrinter → StartDocPrinter → StartPagePrinter →
    /// WritePrinter → EndPagePrinter → EndDocPrinter → ClosePrinter).
    /// </summary>
    private static readonly HashSet<string> RealWinspoolExports =
    [
        "OpenPrinter",
        "ClosePrinter",
        "StartDocPrinter",
        "StartPagePrinter",
        "WritePrinter",
        "EndPagePrinter",
        "EndDocPrinter",
        "FindFirstPrinterChangeNotification",
        "FindNextPrinterChangeNotification",
        "FindClosePrinterChangeNotification",
    ];

    [Fact]
    public void Every_winspool_import_resolves_to_a_real_documented_export()
    {
        var offenders = AllDllImports()
            .Where(x => x.Attr.Value.Equals("winspool.drv", StringComparison.OrdinalIgnoreCase))
            .Where(x => !RealWinspoolExports.Contains(ResolvedEntryPoint(x.Method, x.Attr)))
            .Select(x => $"{x.Method} -> '{ResolvedEntryPoint(x.Method, x.Attr)}'")
            .ToList();
        Assert.True(offenders.Count == 0,
            "winspool.drv imports must resolve to real documented exports (the production " +
            "EntryPointNotFoundException class). Offenders: " + string.Join(", ", offenders));
    }

    [Fact]
    public void The_server_handle_release_import_maps_to_ClosePrinter()
    {
        // The exact production crash: a method NAMED WinspoolClosePrinter must
        // carry EntryPoint = "ClosePrinter" (no such export exists undecorated).
        var offenders = AllDllImports()
            .Where(x => x.Method.EndsWith("WinspoolClosePrinter", StringComparison.Ordinal))
            .Where(x => !string.Equals(ResolvedEntryPoint(x.Method, x.Attr), "ClosePrinter", StringComparison.Ordinal))
            .Select(x => $"{x.Method} -> '{ResolvedEntryPoint(x.Method, x.Attr)}'")
            .ToList();
        Assert.True(offenders.Count == 0,
            "WinspoolClosePrinter must declare EntryPoint = 'ClosePrinter'. Offenders: " + string.Join(", ", offenders));
    }

    [Fact]
    public void SpoolerChangeWatcher_start_does_not_throw_off_windows()
    {
        // On Linux (and any non-Windows host) Start must remain a no-op —
        // v0.7.18's crash was Windows-only, but the guard must hold everywhere.
        // Windows behavior is covered by SpoolerChangeWatcherStartupTests
        // (Integration), where Start genuinely runs the watcher.
        if (OperatingSystem.IsWindows()) return;

        var watcher = new SpoolerChangeWatcher();
        watcher.Start(); // must not throw, must not spawn a thread
        Assert.False(watcher.IsRunning);
        watcher.Dispose();
    }

    private static string ResolvedEntryPoint(string method, DllImportAttribute attr) =>
        string.IsNullOrEmpty(attr.EntryPoint) ? method[(method.LastIndexOf('.') + 1)..] : attr.EntryPoint;
}
