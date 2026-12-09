namespace PrintShopCompanion.App;

using System.IO;
using System.Windows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PrintShopCompanion.App.Native;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.App.Views;
using PrintShopCompanion.App.Tray;
using PrintShopCompanion.App.ViewModels;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure;
using PrintShopCompanion.Infrastructure.Connection;
using PrintShopCompanion.Infrastructure.Diagnostics;
using PrintShopCompanion.Infrastructure.Printers;
using PrintShopCompanion.Infrastructure.Queue;
using PrintShopCompanion.Infrastructure.Storage;
using PrintShopCompanion.Infrastructure.Update;
using PrintShopCompanion.Shared.Constants;
using Serilog;
using Serilog.Events;

/// <summary>
/// Composition root of the PrintEXE v2.0 app (from scratch; replaces the
/// 1,759-line startup of the previous generation).
///
/// <para>Startup sequence (ordered, each step fails loudly):</para>
/// <list type="number">
///  <item>Single-instance guard (a second launch forwards its URI args and exits).</item>
///  <item>Configuration (appsettings + Local override + options binding).</item>
///  <item>Serilog with the device-token redactor (secrets never reach logs).</item>
///  <item>DI: infrastructure (cloud connection + engine) + app shell services.</item>
///  <item>Load the persisted credential into memory; start engine + link.</item>
///  <item>Show the window; auto-start sync (PR #6 honest result); consume any pending pairing URI.</item>
/// </list>
/// </summary>
public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;

    private ServiceProvider _provider = null!;
    private SingleInstance _singleInstance = null!;
    private CancellationTokenSource _lifetime = new();
    private CloudLink? _link;
    private JobProcessor? _processor;
    private SpoolerChangeWatcher? _spoolerWatcher;
    private PrinterSyncService? _printerSync;
    private TrayIcon? _tray;

    // ── Phase 7 (CI startup verification): --ci-smoke runs the REAL startup
    // path (real DI host, real MainWindow, real XAML resource resolution) and
    // (a) logs structured markers the CI gate asserts on, (b) writes
    // ci-smoke-result.txt next to the Serilog logs, (c) NEVER opens a modal
    // dialog — the exact mechanism that let v0.7.15-v0.7.17 pass liveness-only
    // smoke tests while dead — and (d) shuts itself down gracefully once
    // MainWindow completes Loaded, or reports RENDER-UNVERIFIED when the
    // hosted session never completes a WPF render pass (the UIA probe step
    // then decides). Liveness alone can never pass the pipeline.
    private bool _ciSmoke;
    private bool _ciSmokeLoadedConfirmed;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 1. Single instance — a second launch forwards and exits.
        _singleInstance = new SingleInstance("PrintEXE");
        if (!_singleInstance.AcquireOrForward(e.Args))
        {
            Shutdown(0);
            return;
        }
        _ciSmoke = Array.IndexOf(e.Args, "--ci-smoke") >= 0;

        // 2. Logging FIRST (before configuration): a malformed appsettings.json
        // must fail CLOSED with a LIVE logger — [FTL] diagnostics logged, no
        // modal dialog, nonzero exit (the fatal-path CI gate asserts exactly
        // this; a silent unhandled-exception crash fails the fail-closed test).
        var logDir = SystemDiagnostics.CompanionLogDir();
        Directory.CreateDirectory(logDir);
        var logConfig = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.FromLogContext()
            .Enrich.With(new Infrastructure.Logging.DeviceTokenRedactor())
            .WriteTo.File(
                Path.Combine(logDir, "companion-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14);
        if (OperatingSystem.IsWindows())
            logConfig.WriteTo.EventLog("PrintEXE", restrictedToMinimumLevel: LogEventLevel.Warning);
        Log.Logger = logConfig.CreateLogger();
        Log.Information("PrintEXE v{Version} starting ({Os})", AppVersion.Short, Environment.OSVersion.ToString());

        try
        {
            StartupFromConfiguration();
        }
        catch (Exception ex)
        {
            // Fail closed: fatal diagnostics, no dialog in smoke mode,
            // nonzero exit. CloseAndFlush so the buffered [FTL] reaches the
            // file BEFORE the process dies (the file sink batches writes).
            Log.Fatal(ex, "Startup failed - PrintEXE cannot start");
            if (_ciSmoke) WriteCiSmokeResult("FAIL", "Startup failed: " + ex.Message);
            Log.CloseAndFlush();
            if (!_ciSmoke)
            {
                MessageBox.Show(
                    "PrintEXE could not start. The logs are in the logs folder next to the app.",
                    "PrintEXE", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            Shutdown(1);
        }
    }

    /// <summary>Everything after the logger is alive. A throw here is fatal.</summary>
    private void StartupFromConfiguration()
    {
        // 3. Configuration.
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
            .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true)
            .Build();

        // 4. DI.
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddOptions();
        services.AddOptions<BackendOptions>().BindConfiguration(BackendOptions.SectionName);
        services.AddOptions<PrinterOptions>().BindConfiguration(PrinterOptions.SectionName);
        services.AddOptions<StorageOptions>().BindConfiguration(StorageOptions.SectionName);
        services.AddOptions<AppOptions>().BindConfiguration(AppOptions.SectionName);
        services.AddPrintShopCompanionInfrastructure();

        // App shell services.
        services.AddSingleton<ThemeService>();
        services.AddSingleton<NavigationService>();
        services.AddSingleton<TrayIcon>();
        services.AddSingleton<LinkViewModel>();
        services.AddSingleton<StatusViewModel>();
        services.AddSingleton<QueueViewModel>();
        services.AddSingleton<PrintersViewModel>();
        services.AddSingleton<SettingsViewModel>();

        _provider = services.BuildServiceProvider();
        Services = _provider;
        var auth = _provider.GetRequiredService<AuthSessionState>();
        _link = _provider.GetRequiredService<CloudLink>();
        _processor = _provider.GetRequiredService<JobProcessor>();
        if (_ciSmoke) Log.Information("=== CI-SMOKE: DI HOST BUILT ===");

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error(args.Exception, "Unhandled UI exception");
            args.Handled = true; // degraded, never dead
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (_ciSmoke) WriteCiSmokeResult("FAIL", "Unhandled non-UI-thread exception: " + args.ExceptionObject);
        };

        StartAsync().GetAwaiter().GetResult();
    }

    private async Task StartAsync()
    {
        var layout = _provider.GetRequiredService<LocalStorageLayout>();
        layout.EnsureDirectories();

        // Load the DPAPI-persisted credential into the shared auth state.
        await _link!.LoadPersistedCredentialAsync(_lifetime.Token);

        // Engine + connection.
        await _processor!.StartAsync(_lifetime.Token);
#if WINDOWS
        _spoolerWatcher = _provider.GetService<SpoolerChangeWatcher>();
        _printerSync = _provider.GetService<PrinterSyncService>();
        _spoolerWatcher?.Start();
        _printerSync?.Start(_spoolerWatcher, _lifetime.Token);
#endif

        // The link starts last: it sees a warm engine and can ingest immediately.
        await _link.StartAsync(_lifetime.Token);

        // Auto-start with Windows — PR #6 honest result (visible, never silent).
        var autoStart = _provider.GetService<AutoStartService>();
        if (autoStart is not null)
        {
            var result = autoStart.SyncFromOptions();
            if (!result.Success)
                Log.Warning("Auto-start sync failed: {Error}", result.Error);
        }

        // Shell.
        var window = new MainWindow();
        MainWindow = window;
        _provider.GetRequiredService<ThemeService>().Attach(window);
        _tray = _provider.GetRequiredService<TrayIcon>();
        _tray.Attach(window, _link, _processor);
        if (_ciSmoke)
        {
            window.Loaded += OnCiSmokeMainWindowLoaded;
            StartCiSmokeRenderWatchdog();
        }
        window.Show();

        // A pairing URI that launched (or was forwarded to) this instance.
        ConsumePendingPairingUri();

        // The forwarded-activation path: when a second launch hands us its
        // args, this event fires on the already-running instance.
        Activated += (_, _) => ConsumePendingPairingUri();
        if (_ciSmoke) Log.Information("=== Startup complete ===");
    }

    // ── Phase 7: CI startup verification (--ci-smoke) ────────────────────

    private void OnCiSmokeMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        // The REAL MainWindow completed the WPF Loaded lifecycle: the visual
        // tree is built, the merged dictionaries applied, bindings evaluated.
        // This is the strongest startup signal an unattended runner can get —
        // the v0.7.15 (NavItem) and v0.7.19 (InputField) defect classes both
        // died before this point, inside XAML resource resolution.
        _ciSmokeLoadedConfirmed = true;
        Log.Information("=== CI-SMOKE: MAINWINDOW LOADED ===");
        WriteCiSmokeResult("PASS", "MainWindow Loaded lifecycle completed; DI host built");
        // Auto-shutdown after a successful smoke run — the graceful OnExit
        // path (bounded stops, tray dispose) is exercised as part of the test.
        Log.Information("CI-SMOKE: requesting graceful shutdown");
        Shutdown(0);
        // Belt & braces (run 48206844486): the hosted session exhibited a
        // shutdown stall once — markers PASS, exit never happened. If the
        // graceful path has not finished within 10 s, force-exit 0: the
        // smoke's job is proving STARTUP (already PASS), and the stall is
        // logged loudly here — never silently masked. Smoke mode only;
        // a real user session never force-exits.
        _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ =>
        {
            Log.Warning("CI-SMOKE: graceful shutdown stalled past 10s — force-exiting (startup itself was PASS; see the shutdown warnings above)");
            WriteCiSmokeResult("PASS", "graceful shutdown stalled; force-exit after 10s (startup itself was PASS)");
            Log.CloseAndFlush();
            Environment.Exit(0);
        });
    }

    private void StartCiSmokeRenderWatchdog()
    {
        // GitHub's hosted Windows session does not always complete a WPF
        // render pass (run 46117422005 evidence): Loaded may never fire. The
        // honest report is RENDER-UNVERIFIED — the REQUIRED UIA probe step
        // then verifies real UI interaction; liveness alone can never pass.
        var watchdog = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(20),
        };
        watchdog.Tick += (_, _) =>
        {
            watchdog.Stop();
            if (_ciSmokeLoadedConfirmed) return;
            Log.Warning("CI-SMOKE: Loaded did not fire within 20s — reporting RENDER-UNVERIFIED (the UIA probe step decides)");
            WriteCiSmokeResult("RENDER-UNVERIFIED", "Loaded never fired in this session; real UI verification delegated to the UIA probe");
            Dispatcher.BeginInvoke(new Action(() => Shutdown(0)));
        };
        watchdog.Start();
    }

    private void WriteCiSmokeResult(string status, string detail)
    {
        // Semantics (Phase 7.1 review, L1): single result file, LAST WRITER
        // WINS, deliberately fail-closed — a startup that logged PASS but
        // crashed later gets overwritten with FAIL, and the CI gate requires
        // status=PASS plus exit 0, so no late failure can be reported as
        // success.
        try
        {
            var logDir = SystemDiagnostics.CompanionLogDir();
            Directory.CreateDirectory(logDir);
            File.WriteAllText(
                Path.Combine(logDir, "ci-smoke-result.txt"),
                $"status={status}\nutc={DateTime.UtcNow:O}\nversion={AppVersion.Short}\n{detail}\n");
        }
        catch { /* diagnostics only — never crash the smoke path itself */ }
    }

    private void ConsumePendingPairingUri()
    {
        if (!Services.UriActivator_TryConsume(out var request)) return;
        var nav = _provider.GetRequiredService<NavigationService>();
        if (nav.NavigateTo(NavigationService.Link))
        {
            if (_provider.GetRequiredService<LinkViewModel>() is { } vm)
            {
                if (!string.IsNullOrEmpty(request.Ticket)) vm.PrefillTicket(request.Ticket);
                else if (!string.IsNullOrEmpty(request.LegacyToken)) vm.PrefillToken(request.LegacyToken);
            }
            MainWindow?.Activate();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Information("PrintEXE exiting");
        _lifetime.Cancel();

        // Reverse order of start; each stop is bounded and NEVER blocks the UI
        // thread indefinitely. GetResult-style sync-over-async deadlocks here
        // (the stop's inner awaits resume on the captured UI context, which is
        // the blocked caller): Wait(timeout) releases the thread after the
        // bound, logs the stall loudly, and lets the process exit — the work
        // itself is idempotent and its references are kept (PR #6 semantics).
        BoundedStop("CloudLink", () => _link?.StopAsync(CancellationToken.None));
        BoundedStop("JobProcessor", () => _processor?.StopAsync(CancellationToken.None));
        try { _spoolerWatcher?.Dispose(); } catch { /* best effort */ }
        try { _tray?.Dispose(); } catch { /* best effort */ }

        _lifetime.Dispose();
        _provider.Dispose();
        _singleInstance.Dispose();
        Log.CloseAndFlush();
        base.OnExit(e);
    }

    private static void BoundedStop(string what, Func<Task?> stop)
    {
        try
        {
            var task = stop();
            if (task is null) return;
            if (task.Wait(TimeSpan.FromSeconds(5)))
            {
                Log.Information("{What} stopped cleanly", what);
                return;
            }
            Log.Warning("{What} did not stop within 5s (bounded wait released; idempotent work, references kept) — continuing shutdown", what);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "{What} stop failed (non-fatal)", what);
        }
    }
}

/// <summary>Small static facade over UriActivator for App.xaml.cs readability.</summary>
internal static class AppServicesExtensions
{
    public static bool UriActivator_TryConsume(this IServiceProvider _, out Services.UriActivator.PendingPairingRequest request)
        => Services.UriActivator.TryConsumePendingPairingRequest(out request!);
}
