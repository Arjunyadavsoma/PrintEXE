namespace PrintShopCompanion.Infrastructure.Printers;

using Microsoft.Extensions.Logging;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;

/// <summary>
/// Reports the local printer inventory to the SaaS via
/// <c>POST /api/v1/shop/printers/sync</c> (guide §4.4). Without this call the
/// dispatcher gate has no <c>WINDOWS_QUEUE</c> path for this agent and will not
/// dispatch any job to <c>/agents/jobs/pending</c> — the companion would look
/// paired and online while never receiving work.
/// <para>Triggers (guide §11.4): pipeline startup, the <c>refresh_printers</c>
/// command, and local printer-set changes (via <see cref="SpoolerChangeWatcher"/>).
/// The sync is idempotent server-side (merge by uuid then (shopId, systemName)),
/// so re-running it is always safe. Failures are logged and retried on the next
/// trigger — a failed sync never blocks the print pipeline.</para>
/// </summary>
public sealed class PrinterSyncService
{
    private readonly IPrinterService _printers;
    private readonly IPrintShopBackend _backend;
    private readonly Core.Services.CloudWorkGate _cloudGate;
    private readonly ILogger<PrinterSyncService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenRegistration _registration;
    private readonly SemaphoreSlim _startOnce = new(1, 1);
    private System.Threading.Timer? _periodicTimer;

    /// <summary>
    /// P0 hardening: the spooler change watcher is the fast trigger, but it can
    /// be unavailable (disabled after an error, or missing on stripped Windows
    /// SKUs). The dispatcher gate feeds on this inventory, so a slow 5-minute
    /// re-sync (12 requests/hour — negligible vs the 150/min budget) keeps the
    /// gate fresh even with no watcher. Idempotent server-side, always safe.
    /// </summary>
    private static readonly TimeSpan PeriodicSyncInterval = TimeSpan.FromMinutes(5);

    public PrinterSyncService(
        IPrinterService printers,
        IPrintShopBackend backend,
        Core.Services.CloudWorkGate cloudGate,
        ILogger<PrinterSyncService> logger)
    {
        _printers = printers;
        _backend = backend;
        _cloudGate = cloudGate;
        _logger = logger;
    }

    /// <summary>
    /// Discover + map + push the inventory now. Re-entrant guard: a sync already
    /// in flight makes this call a no-op (the next trigger re-reports).
    /// </summary>
    public async Task SyncNowAsync(CancellationToken ct = default)
    {
        // Incident C closure: a tripped auth-verdict gate means cloud pushes
        // would 401/403 — stop hammering until a successful call clears it.
        if (_cloudGate.IsBlocked)
        {
            _logger.LogDebug("Printer sync skipped — cloud work gated ({Reason})", _cloudGate.Reason);
            return;
        }
        if (!_backend.IsAuthenticated)
        {
            _logger.LogDebug("Printer sync skipped — device not authenticated yet");
            return;
        }
        if (!await _gate.WaitAsync(0, ct))
        {
            _logger.LogDebug("Printer sync already in flight — skipping");
            return;
        }
        try
        {
            var discovered = _printers.DiscoverPrinters();
            var entries = PrinterInventoryMapper.Map(discovered);
            await _backend.SyncPrintersAsync(entries, ct);
            _cloudGate.Clear(); // a successful authenticated call proves the credential
            _logger.LogInformation(
                "Printer inventory synced to backend: {Count} printers ({Duplex} duplex-capable)",
                entries.Count, entries.Count(e => e.SupportsDuplex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Non-fatal by design: dispatch stays degraded until the next trigger
            // retries the sync (startup / refresh command / printer-set change).
            _logger.LogWarning(ex, "Printer inventory sync failed (will retry on next trigger)");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Start the recurring wiring: one immediate sync plus a re-sync whenever the
    /// local printer set changes. The watcher is optional (null on hosts that do
    /// not run one — startup + command triggers still apply).
    /// </summary>
    public void Start(SpoolerChangeWatcher? watcher, CancellationToken ct)
    {
        if (!_startOnce.Wait(0))
        {
            _logger.LogDebug("Printer sync already started — skipping duplicate start");
            return;
        }
        _ = SyncNowAsync(ct);
        _periodicTimer = new System.Threading.Timer(
            _ => _ = SyncNowAsync(CancellationToken.None),
            null, PeriodicSyncInterval, PeriodicSyncInterval);
        if (watcher is null) return;
        _registration = ct.Register(() => watcher.PrintersChanged -= OnPrintersChanged);
        watcher.PrintersChanged += OnPrintersChanged;
        _logger.LogDebug("Printer sync wired to spooler change events (watcher + 5-min periodic)");
    }

    private void OnPrintersChanged(IReadOnlyList<string> names)
    {
        // Debounce: Windows can fire several change events for one plug/unplug.
        // A 5 s delay coalesces them; the sync itself is idempotent anyway.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                await SyncNowAsync(CancellationToken.None);
            }
            catch { /* SyncNowAsync already handles its own failures */ }
        });
    }
}
