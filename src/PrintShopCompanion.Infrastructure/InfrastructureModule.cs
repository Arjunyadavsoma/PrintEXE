namespace PrintShopCompanion.Infrastructure;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Commands;
using PrintShopCompanion.Infrastructure.Connection;
using PrintShopCompanion.Infrastructure.Diagnostics;
using PrintShopCompanion.Infrastructure.Pdf;
using PrintShopCompanion.Infrastructure.Printers;
using PrintShopCompanion.Infrastructure.Queue;
using PrintShopCompanion.Infrastructure.Storage;
using PrintShopCompanion.Infrastructure.Update;

/// <summary>
/// DI registration entry point of the v2.0 rebuild.
/// Call <c>services.AddPrintShopCompanionInfrastructure()</c> from the App to
/// wire up the cloud connection, queue, printers, and pairing services.
///
/// <para>v2.0 connection stack (one client, one realtime channel, one link):</para>
/// <list type="bullet">
///  <item><see cref="CloudClient"/> — the single agent-protocol client (typed
///  HTTP client, §14 retry policy, DPAPI-backed credentials).</item>
///  <item><see cref="CloudRealtime"/> — the authenticated Socket.IO channel.</item>
///  <item><see cref="CommandJournal"/> — durable in-flight command record
///  (outcome_unknown on crash, restart-marker evidence for restart_application).</item>
///  <item><see cref="CommandExecutor"/> — the ported per-type command engine
///  (v1.3 allowlist, honest result semantics).</item>
///  <item><see cref="CloudLink"/> — the supervision loop (heartbeat, ingest,
///  reconciliation) and the single link state machine.</item>
///  <item><see cref="PairingService"/> — ticket / pasted-token pairing.</item>
/// </list>
/// </summary>
public static class InfrastructureModule
{
    public static IServiceCollection AddPrintShopCompanionInfrastructure(this IServiceCollection services)
    {
        // The SINGLE authoritative, thread-safe authentication-state store.
        // Every DI resolution — CloudClient, CloudRealtime, CloudLink, the
        // engine, the UI — observes the same credential at the same moment.
        services.AddSingleton<AuthSessionState>();

        // v1 contract Appendix C: bind the PrintShop:* section; where PrintShop
        // fields are set they override the historical Backend:* section.
        services.AddOptions<PrintShopOptions>().BindConfiguration(PrintShopOptions.SectionName);
        services.AddSingleton<IPostConfigureOptions<BackendOptions>, BackendOptionsPostConfigure>();

        // ─── Storage (must precede the queue: SqliteJobQueue needs QueueKeyStore) ───
        services.AddSingleton<LocalStorageLayout>();
        services.AddSingleton<DeviceTokenStore>();
        services.AddSingleton<Core.Contracts.ICredentialStore>(sp => sp.GetRequiredService<DeviceTokenStore>());
        services.AddSingleton<QueueKeyStore>();
        services.AddSingleton<FileRetentionManager>();

        // ─── Durable queue (SQLCipher) ─────────────────────────────────────
        // Concrete type first, then the interface mapping to the SAME
        // singleton; the recovery state is ONE process-wide instance shared
        // by the queue, the processor, diagnostics and the UI.
        services.AddSingleton<DatabaseRecoveryState>();
        services.AddSingleton<SqliteJobQueue>();
        services.AddSingleton<IJobQueue>(sp => sp.GetRequiredService<SqliteJobQueue>());

        // ─── Cloud connection (v2.0) ───────────────────────────────────────
        services.AddHttpClient<ICloudClient, CloudClient>((sp, client) =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<BackendOptions>>().CurrentValue;
            if (opts.BypassTlsVerification)
            {
                Console.Error.WriteLine(
                    "[WARNING] TLS verification is BYPASSED. This is for local testing only. " +
                    "NEVER enable Backend:BypassTlsVerification in production.");
            }
            client.Timeout = opts.DownloadTimeout;
        }).ConfigurePrimaryHttpMessageHandler(sp =>
        {
            var opts = sp.GetRequiredService<IOptionsMonitor<BackendOptions>>().CurrentValue;
            if (!opts.BypassTlsVerification) return new HttpClientHandler();
#pragma warning disable S4830 // controlled by an explicit, loud configuration flag
            return new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            };
#pragma warning restore S4830
        });

        services.AddSingleton<CloudRealtime>();
        services.AddSingleton<CommandJournal>();
        services.AddSingleton<CommandExecutor>();
        services.AddSingleton<CloudLink>();
        services.AddSingleton<PairingService>();

        // ─── Printers ──────────────────────────────────────────────────────
        // SumatraPDF primary; raw GDI fallback (ESC/POS / label printers) on
        // the windows TFM only — the neutral net10.0 build has no GDI.
        services.AddSingleton<SumatraPdfPrinter>();
#if WINDOWS
        services.AddSingleton<RawGdiPrinter>();
        services.AddSingleton<IPrinterService, WindowsPrinterService>();
        // The inventory feed for the SaaS dispatcher gate + the spooler
        // watcher that re-triggers it.
        services.AddSingleton<SpoolerChangeWatcher>();
        services.AddSingleton<PrinterSyncService>();
#endif
        services.AddSingleton<IPdfRenderer>(sp =>
        {
            var byName = new Dictionary<string, IPdfRenderer>(StringComparer.OrdinalIgnoreCase)
            {
                ["sumatra"] = sp.GetRequiredService<SumatraPdfPrinter>(),
#if WINDOWS
                ["gdi"] = sp.GetRequiredService<RawGdiPrinter>(),
#endif
            };
            return new CompositePdfRenderer(
                byName,
                sp.GetRequiredService<IOptionsMonitor<PrinterOptions>>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CompositePdfRenderer>>());
        });

        // Managed PDF inspection (decision D-04) — a document is never claimed
        // or spooled before it passes structural inspection.
        services.AddSingleton<Core.Contracts.IPdfInspector, PdfDocumentInspector>();

        // ─── Job processor ─────────────────────────────────────────────────
        // Started by the App; also exposed as IQueueController so the
        // CommandExecutor can drive pause/resume without a DI cycle.
        services.AddSingleton<JobProcessor>();
        services.AddSingleton<Core.Contracts.IQueueController>(sp => sp.GetRequiredService<JobProcessor>());

        // ─── Diagnostics + auto-update ─────────────────────────────────────
        services.AddSingleton<DiagnosticsService>();
        services.AddHttpClient<IUpdateService, GitHubUpdateService>();

        return services;
    }
}

/// <summary>
/// v1 contract Appendix C — applies the <c>PrintShop:*</c> section's values
/// onto <see cref="BackendOptions"/> so the rest of the app (which reads
/// <c>IOptionsMonitor&lt;BackendOptions&gt;</c>) sees the contract values.
/// <c>PrintShop</c> wins where a field is set; <c>Backend</c> is the fallback.
/// </summary>
internal sealed class BackendOptionsPostConfigure : IPostConfigureOptions<BackendOptions>
{
    private readonly IOptions<PrintShopOptions> _printShop;

    public BackendOptionsPostConfigure(IOptions<PrintShopOptions> printShop)
    {
        _printShop = printShop;
    }

    public void PostConfigure(string? name, BackendOptions backend)
    {
        var ps = _printShop.Value;
        if (!string.IsNullOrWhiteSpace(ps.BaseUrl))
            backend.BaseUrl = ps.BaseUrl;
        if (!string.IsNullOrWhiteSpace(ps.SocketIoUrl))
            backend.SocketIoUrl = ps.SocketIoUrl;
        if (ps.HeartbeatInterval is { } hb && hb > TimeSpan.Zero)
        {
            backend.HeartbeatInterval = hb;
            backend.HeartbeatIntervalSeconds = (int)hb.TotalSeconds;
        }
        if (ps.PollingInterval is { } poll && poll > TimeSpan.Zero)
        {
            backend.PollFallbackInterval = poll;
            backend.PollIntervalSeconds = (int)poll.TotalSeconds;
        }
    }
}
