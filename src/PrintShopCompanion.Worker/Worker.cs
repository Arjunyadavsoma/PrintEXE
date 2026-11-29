namespace PrintShopCompanion.Worker;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Infrastructure.Commands;
using PrintShopCompanion.Infrastructure.Diagnostics;
using PrintShopCompanion.Infrastructure.Queue;
using PrintShopCompanion.Infrastructure.Storage;
using PrintShopCompanion.Infrastructure.Sync;
using Serilog;
using Serilog.Events;

/// <summary>
/// Headless worker. Same engine as the WPF app, minus the UI. Designed to be
/// installed as a Windows Service so the companion can keep processing print
/// jobs even when no one is logged in (kiosk / unattended-shop deployments).
///
/// <para>Service install (admin one-time):</para>
/// <code>
/// sc.exe create PrintShopCompanionWorker binPath= "C:\Program Files\PrintShop\Companion\PrintShopCompanion.Worker.exe" start= auto
/// sc.exe description PrintShopCompanionWorker "Background print-job processor for PrintShop Companion"
/// sc.exe start PrintShopCompanionWorker
/// </code>
/// </summary>
public static class Program
{
    public static async Task Main(string[] args)
    {
        var logDir = SystemDiagnostics.CompanionLogDir();
        System.IO.Directory.CreateDirectory(logDir);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.FromLogContext()
            // Decision D-06: redact token/secret properties (same rule as the App).
            .Enrich.With(new PrintShopCompanion.Infrastructure.Logging.DeviceTokenRedactor())
            .WriteTo.File(
                System.IO.Path.Combine(logDir, "worker-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14)
            .WriteTo.EventLog("PrintShop Companion Worker")
            .CreateLogger();

        try
        {
            Log.Information("PrintShop Companion Worker starting");
            await Host.CreateDefaultBuilder(args)
                .UseWindowsService(o => o.ServiceName = "PrintShopCompanionWorker")
                .UseSerilog()
                .ConfigureAppConfiguration((ctx, cfg) =>
                {
                    cfg.SetBasePath(AppContext.BaseDirectory);
                    cfg.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
                    cfg.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);
                    // Phase 1: also load the per-user AppData overrides written
                    // by LocalSettingsStore, with a RELATIVE file name —
                    // AddJsonFile silently ignores absolute paths
                    // (PhysicalFileProvider rejects rooted paths).
                    cfg.SetBasePath(System.IO.Path.GetDirectoryName(
                        PrintShopCompanion.Infrastructure.Storage.LocalSettingsStore.SettingsPath)!);
                    cfg.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);
                    cfg.SetBasePath(AppContext.BaseDirectory);
                })
                .ConfigureServices((ctx, services) =>
                {
                    services.Configure<BackendOptions>(ctx.Configuration.GetSection(BackendOptions.SectionName));
                    services.Configure<PrinterOptions>(ctx.Configuration.GetSection(PrinterOptions.SectionName));
                    services.Configure<StorageOptions>(ctx.Configuration.GetSection(StorageOptions.SectionName));

                    services.AddPrintShopCompanionInfrastructure();
                    services.AddHostedService<Worker>();
                })
                .Build()
                .RunAsync();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Worker startup failed");
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }
}

/// <summary>
/// Background worker. Restores the device token, replays in-flight jobs,
/// starts the Socket.IO realtime client (with HTTP poll fallback), and
/// runs the durable job processor loop. All are stopped cleanly on shutdown.
/// </summary>
public sealed class Worker : IHostedService
{
    private readonly IServiceProvider _services;
    private readonly HttpPrintShopBackend? _backend;
    private readonly IJobQueue _queue;
    private readonly SocketIoRealtimeClient _realtime;
    private readonly JobProcessor _processor;
    private readonly IOptions<StorageOptions> _storage;
    private System.Threading.Timer? _heartbeatTimer;
    private System.Threading.Timer? _commandPollTimer;

    public Worker(IServiceProvider services, IJobQueue queue, SocketIoRealtimeClient realtime, JobProcessor processor, IOptions<StorageOptions> storage)
    {
        _services = services;
        // HttpPrintShopBackend is registered as a singleton via HttpClientFactory, but we
        // reach for it through IPrintShopBackend to call RestoreAsync.
        _backend = services.GetService<IPrintShopBackend>() as HttpPrintShopBackend;
        _queue = queue;
        _realtime = realtime;
        _processor = processor;
        _storage = storage;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_backend is not null && await _backend.RestoreAsync(cancellationToken))
            Log.Information("Worker restored device token");
        else
            Log.Warning("Worker has no device token; will not process jobs until paired");

        await _queue.ReplayInFlightAsync(cancellationToken);
        await _queue.PurgeTerminalAsync(_storage.Value.TerminalJobTtl, cancellationToken);

        // Phase 11: full service parity with the WPF app. The worker used to
        // start only realtime+processing, so remote commands were never
        // polled, PDFs accumulated forever (no retention), shop sync never
        // ran and the backend marked the device offline after 30s (no
        // heartbeat).
        var backendOpts = _services.GetRequiredService<IOptions<BackendOptions>>().Value;
        _services.GetRequiredService<SyncEngine>().Start(cancellationToken);
        _services.GetRequiredService<FileRetentionManager>().Start(cancellationToken);
        Log.Information("Worker sync + retention started");

        // Phase 12 (guide §4.4): dispatcher-gate inventory feed, same as the app.
        var spoolerWatcher = _services.GetRequiredService<PrintShopCompanion.Infrastructure.Printers.SpoolerChangeWatcher>();
        spoolerWatcher.Start();
        _services.GetRequiredService<PrintShopCompanion.Infrastructure.Printers.PrinterSyncService>()
            .Start(spoolerWatcher, cancellationToken);
        Log.Information("Worker printer inventory sync started");

        if (_backend is not null)
        {
            StartHeartbeatAndPolling(backendOpts, cancellationToken);
        }
        else
        {
            Log.Warning("Worker has no device token; heartbeat/command polling stay stopped until pairing");
        }

        await _realtime.StartAsync(cancellationToken);
        await _processor.StartAsync(cancellationToken);
    }

    /// <summary>Heartbeat (15s default) + command-poll fallback timers - same
    /// cadence and circuit-breaker classes as the WPF app's cloud connection.</summary>
    private void StartHeartbeatAndPolling(BackendOptions backendOpts, CancellationToken ct)
    {
        if (_backend is null) return;
        var heartbeatInterval = backendOpts.HeartbeatInterval;
        if (heartbeatInterval <= TimeSpan.Zero) heartbeatInterval = TimeSpan.FromSeconds(15);
        _heartbeatTimer = new System.Threading.Timer(
            async _ =>
            {
                try { await _backend.HeartbeatAsync(ct); }
                catch (OperationCanceledException) { }
                catch (Exception ex) when (ex is DeviceTokenRejectedException or DeviceDisabledException)
                {
                    // Permanent authorization failure: stop firing (no UI here
                    // to re-pair); local queue processing continues.
                    StopTimers();
                    Log.Error("Worker heartbeat authorization failed - timers stopped: {Message}", ex.Message);
                }
                catch (Exception ex) { Log.Debug(ex, "Worker heartbeat tick failed (will retry)"); }
            },
            null, dueTime: TimeSpan.Zero, period: heartbeatInterval);

        var pollInterval = backendOpts.PollFallbackInterval;
        if (pollInterval <= TimeSpan.Zero) pollInterval = TimeSpan.FromSeconds(3);
        var poller = _services.GetRequiredService<CommandPoller>();
        _commandPollTimer = new System.Threading.Timer(
            async _ =>
            {
                try { await poller.TickOnceAsync(ct); }
                catch (OperationCanceledException) { }
                catch (Exception ex) when (ex is DeviceTokenRejectedException or DeviceDisabledException)
                {
                    StopTimers();
                    Log.Error("Worker command-poll authorization failed - timers stopped: {Message}", ex.Message);
                }
                catch (Exception ex) { Log.Debug(ex, "Worker command poll tick failed (will retry)"); }
            },
            null, dueTime: TimeSpan.FromSeconds(1), period: pollInterval);
        Log.Information("Worker heartbeat + command polling started (interval={HeartbeatS}s/{PollS}s)",
            (int)heartbeatInterval.TotalSeconds, (int)pollInterval.TotalSeconds);
    }

    private void StopTimers()
    {
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;
        _commandPollTimer?.Dispose();
        _commandPollTimer = null;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        StopTimers();
        await _processor.StopAsync(cancellationToken);
        await _realtime.StopAsync();
    }
}
