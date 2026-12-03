namespace PrintShopCompanion.App;

using System.IO;
using System.Windows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PrintShopCompanion.App.Native;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.Infrastructure.Linking;
using PrintShopCompanion.App.Tray;
using PrintShopCompanion.App.ViewModels;
using PrintShopCompanion.App.Views;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Infrastructure.Commands;
using PrintShopCompanion.Infrastructure.Queue;
using PrintShopCompanion.Infrastructure.Storage;
using PrintShopCompanion.Infrastructure.Sync;
using PrintShopCompanion.Infrastructure.Update;
using Serilog;

public partial class App : Application
{
    private IHost? _host;
    private SingleInstance? _singleInstance;
    private TrayIconHost? _tray;

    // Single shared CancellationTokenSource for ALL background work. Cancelled
    // once on shutdown so every background task stops in a coordinated way
    // instead of each component owning its own CTS that fires at slightly
    // different times. The previous code had separate CTSes in SyncEngine,
    // JobProcessor, and the fire-and-forget startup Task.Run — leading to
    // 2s + 2s + 3s = 7s of shutdown latency in the worst case.
    private CancellationTokenSource? _appCts;

    // Background task references — needed so we can WaitAsync for them on
    // shutdown instead of letting them die mid-DB-write.
    private Task? _startupTask;
    private Task? _updateCheckTask;

    // v1 contract §3 + §6 — timers for the 15s heartbeat + the 2-3s command poll.
    // Disposed in OnExit. Null when the device is not paired (cloud connection deferred).
    private System.Threading.Timer? _heartbeatTimer;
    private System.Threading.Timer? _commandPollTimer;

    // Phase 7 (CI startup verification): set by the `--ci-smoke` argument.
    // The app then runs the REAL startup path (real DI host, real MainWindow,
    // real XAML resource resolution) but (a) logs structured markers the CI
    // gate asserts on, (b) writes ci-smoke-result.txt next to the Serilog
    // logs, (c) NEVER opens a modal dialog — the exact mechanism that let
    // v0.7.15-v0.7.17 pass the old liveness-only smoke test while dead — and
    // (d) shuts itself down gracefully once MainWindow completes Loaded —
    // or reports RENDER-UNVERIFIED if the session never completes a WPF
    // render pass (run 46117422005 evidence: GitHub's hosted Windows runner
    // may not), in which case the REQUIRED UIA probe step verifies real UI
    // interaction. Liveness alone can never pass the pipeline.
    private bool _ciSmoke;
    private bool _ciSmokeLoadedConfirmed;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // ── Global safety nets (professional crash handling) ──────────────
        // Previously NO handler existed, so any unhandled UI-thread exception
        // (a binding callback, a Loaded handler, a converter) killed the
        // process with the raw Windows crash dialog — "the app is crashing".
        // Now: log the full stack, show a readable dialog, and KEEP RUNNING.
        // A companion app that survives a bad interaction is better than one
        // that dies; genuinely fatal state still exits via the startup catch.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        // CLI args
        if (e.Args.Length > 0)
        {
            if (e.Args[0] == "--register-autostart") { RegisterAutoStart(); Shutdown(0); return; }
            if (e.Args[0] == "--unregister-autostart") { UnregisterAutoStart(); Shutdown(0); return; }
            if (e.Args[0] == "--version")
            {
                Console.WriteLine(AppVersion.Short);
                Shutdown(0);
                return;
            }
            // Phase 7: dedicated CI startup-verification mode. Detected before
            // the Serilog init so fatal pre-log failures still exit without a
            // modal dialog blocking the runner.
            if (Array.IndexOf(e.Args, "--ci-smoke") >= 0)
            {
                _ciSmoke = true;
            }
        }

        // Serilog
        var logDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PrintShop", "Companion", "logs");
        Directory.CreateDirectory(logDir);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            // Decision D-06: the token redactor is now actually wired (Phase 0
            // audit found the enricher existed but was never attached). Device
            // tokens / secrets must never reach any log file.
            .Enrich.With(new PrintShopCompanion.Infrastructure.Logging.DeviceTokenRedactor())
            .WriteTo.File(Path.Combine(logDir, "companion-.log"),
                rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14)
            .CreateLogger();

        Log.Information("=== PrintShop Companion v{Version} starting ===", AppVersion.Short);

        try
        {
            // Single instance — acquire mutex
            _singleInstance = new SingleInstance("PrintShop-Companion-Mutex-v4");
            if (!_singleInstance.AcquireOrForward(e.Args))
            {
                Log.Information("Another instance is already running — exiting");
                Shutdown(0);
                return;
            }
            Log.Information("Mutex acquired");

            // Create the shared CTS NOW so every subsequent background task
            // shares it. We pass its Token to SyncEngine.Start,
            // JobProcessor.StartAsync, and the fire-and-forget startup Task.
            _appCts = new CancellationTokenSource();

            // DI — build synchronously, no async calls here
            _host = Host.CreateDefaultBuilder()
                .UseSerilog()
                .ConfigureAppConfiguration((ctx, cfg) =>
                {
                    cfg.SetBasePath(AppContext.BaseDirectory);
                    cfg.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
                    // Per-user overrides. THREE sources, LAST one wins:
                    //  1. appsettings.Local.json next to the exe (legacy — kept
                    //     for existing installs).
                    //  2. %AppData%\PrintShop\Companion\appsettings.Local.json —
                    //     where LocalSettingsStore writes (Program Files is not
                    //     writable without elevation; Phase 0 audit fix).
                    //  3. The same AppData file is added LAST via a relative
                    //     path — Phase 1 verification: AddJsonFile with an
                    //     ABSOLUTE path is a silent no-op (PhysicalFileProvider
                    //     rejects rooted paths), so the Phase 0 override source
                    //     never actually loaded. SetBasePath is re-pointed at
                    //     the AppData directory and a RELATIVE file name is
                    //     used; the base path is restored afterwards.
                    cfg.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);
                    var appDataDir = System.IO.Path.GetDirectoryName(
                        PrintShopCompanion.Infrastructure.Storage.LocalSettingsStore.SettingsPath)!;
                    cfg.SetBasePath(appDataDir);
                    cfg.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);
                    cfg.SetBasePath(AppContext.BaseDirectory);
                })
                .ConfigureServices((ctx, services) =>
                {
                    services.Configure<BackendOptions>(ctx.Configuration.GetSection(BackendOptions.SectionName));
                    services.Configure<PrinterOptions>(ctx.Configuration.GetSection(PrinterOptions.SectionName));
                    services.Configure<StorageOptions>(ctx.Configuration.GetSection(StorageOptions.SectionName));
                    services.Configure<AppOptions>(ctx.Configuration.GetSection(AppOptions.SectionName));

                    services.AddPrintShopCompanionInfrastructure();

                    // Shared observable shop-data store: SyncEngine pulls and
                    // Socket.IO realtime events write into it; every page binds
                    // to it so the app matches the shopkeeper webpage live.
                    services.AddSingleton<PrintShopCompanion.Core.Services.ShopDataStore>(_ =>
                        new PrintShopCompanion.Core.Services.ShopDataStore(action =>
                        {
                            if (Dispatcher.CheckAccess()) action();
                            else Dispatcher.Invoke(action);
                        }));

                    // Auto-sign-in status shared between the startup restore task
                    // and the Login screen's status banner (login-first UX).
                    services.AddSingleton<PrintShopCompanion.App.Services.SessionRestoreState>();

                    // Device linking (Phase 3): the explicit auth/linking state
                    // machine owner + the single-flight link/unlink/relink
                    // orchestrator. Replaces the implicit devicePaired/
                    // sessionRestored booleans; backs the Device Link page.
                    services.AddSingleton<PrintShopCompanion.Infrastructure.Linking.DeviceLinkState>();
                    services.AddSingleton<PrintShopCompanion.Infrastructure.Linking.LinkingService>(sp =>
                        new PrintShopCompanion.Infrastructure.Linking.LinkingService(
                            sp.GetRequiredService<PrintShopCompanion.Core.Contracts.ICredentialStore>(),
                            shopBackend: () => sp.GetService<IShopBackend>() as HttpShopBackend,
                            printBackend: () => sp.GetService<IPrintShopBackend>() as HttpPrintShopBackend));

                    services.AddSingleton<INavigationService, NavigationService>();
                    services.AddSingleton<MainWindow>();
                    services.AddTransient<LoginViewModel>();
                    services.AddTransient<OverviewViewModel>();
                    services.AddTransient<OrdersViewModel>();
                    services.AddTransient<CustomersViewModel>();
                    services.AddTransient<ReportsViewModel>();
                    services.AddTransient<PricingViewModel>();
                    services.AddTransient<PrintersViewModel>();
                    services.AddTransient<DevicesViewModel>();
                    services.AddTransient<NotificationsViewModel>();
                    services.AddTransient<PrintQueueViewModel>();
                    services.AddTransient<SyncCenterViewModel>();
                    services.AddTransient<SettingsViewModel>();
                    services.AddTransient<DeviceLinkViewModel>();
                    services.AddTransient<OrderDetailsViewModel>();
                    services.AddTransient<DiagnosticsViewModel>();
                    services.AddTransient<LoginView>();
                    services.AddTransient<OverviewView>();
                    services.AddTransient<OrdersView>();
                    services.AddTransient<CustomersView>();
                    services.AddTransient<ReportsView>();
                    services.AddTransient<PricingView>();
                    services.AddTransient<PrintersView>();
                    services.AddTransient<DevicesView>();
                    services.AddTransient<NotificationsView>();
                    services.AddTransient<PrintQueueView>();
                    services.AddTransient<SyncCenterView>();
                    services.AddTransient<SettingsView>();
                    services.AddTransient<DeviceLinkView>();
                    services.AddTransient<OrderDetailsView>();
                    services.AddTransient<DiagnosticsView>();
                    services.AddSingleton<TrayIconHost>();
                })
                .Build();

            // StartAsync is synchronous-safe (it doesn't use the Dispatcher)
            _host.StartAsync().Wait();
            Log.Information("DI host started");

            // Unified device control (ADR-14.4): wire the host hook for
            // request_application_restart. SAFE RESTART ONLY — never
            // mid-print-job: the guard checks the JobProcessor's in-flight
            // flag; a busy processor defers honestly instead of killing a
            // live spooler submission. The relaunch goes through the normal
            // Shutdown path so OnExit stops the host cleanly.
            var remoteHooks = _host.Services.GetRequiredService<PrintShopCompanion.Core.Services.RemoteControlHooks>();
            remoteHooks.RequestApplicationRestart = ct =>
            {
                var processor = _host.Services.GetRequiredService<JobProcessor>();
                if (processor.IsProcessing)
                {
                    Log.Information("request_application_restart: deferred — a print job is in flight");
                    return Task.FromResult(
                        "deferred: a print job is in flight — restart NOT executed; re-issue the command after the current job completes");
                }
                Log.Information("request_application_restart: scheduling safe restart (no print in flight)");
                _ = Dispatcher.BeginInvoke(() => RestartApplicationSafely());
                return Task.FromResult(
                    "restart scheduled: no print job in flight; the app will exit and relaunch");
            };

            // Unified device control (target-state extensions): wire the
            // observers that drive the three NEW DeviceLinkState phases —
            // Offline (prolonged disconnection, distinct from Reconnecting),
            // RecoveryRequired (local queue DB quarantined/reset), and the
            // Updating transitions (wired in MainWindow's update banner).
            WireDeviceStateObservers();

            // v0.7.20 (FIX: session persistence): HttpShopBackend.RefreshAsync
            // rotates the single-use refresh token in memory only — the old
            // code never persisted it, so the next launch found an expired
            // access token + an already-used refresh token and skipped auto
            // re-pairing. Persist every refreshed session from now on.
            var sessionBackend = _host.Services.GetService<IShopBackend>() as HttpShopBackend;
            if (sessionBackend is not null)
            {
                sessionBackend.SessionChanged += session => _ = PersistSessionAsync(session);
                // v1.0.2 (production incident 2026-12-01): the backend CONFIRMED
                // the refresh token is dead (401 — invalid, expired, revoked, or
                // already used). Clear the persisted session so the next launch
                // does not retry a known-dead token; the device token (a
                // separate credential) is preserved. The shopkeeper signs in
                // again; auto re-pair then works with the fresh session.
                sessionBackend.SessionRevoked += () =>
                {
                    _ = ClearPersistedSessionAsync();
                    // Surface WHY sync is stale (the store drives the Sync
                    // Center / Overview banners) — a revoked session must
                    // never present stale data as current.
                    try
                    {
                        _host.Services.GetService<PrintShopCompanion.Core.Services.ShopDataStore>()?.SetSyncError("session-expired");
                    }
                    catch { /* store is UI-marshalled; never fatal here */ }
                };
            }
            // Phase 7: structured marker — the full DI graph was constructed
            // AND started. A failure anywhere in AddPrintShopCompanionInfrastructure
            // throws before this line and lands in the startup catch below.
            if (_ciSmoke) Log.Information("=== CI-SMOKE: DI HOST BUILT ===");

            // CHECK for saved credentials SYNCHRONOUSLY (no async, no .Result, no deadlock)
            // Check BOTH the current DeviceTokenStore path (%LocalAppData%\...\Security\device.dat)
            // and the legacy path (%AppData%\...\device.dat) that MigrateDeviceToken() handles.
            // The previous code checked only the legacy path, so a user with the new path landed
            // on Login even with a valid token — see docs/AUDIT.md §11 + §16 item #5.
            var layout = _host.Services.GetRequiredService<PrintShopCompanion.Infrastructure.Storage.LocalStorageLayout>();
            bool hasSavedCredentials = File.Exists(layout.DeviceTokenPath)
                || (layout.LegacyDeviceTokenPath is { } legacy && File.Exists(legacy));
            Log.Information("Saved credentials: {Has} (current={Current}, legacy={Legacy})",
                hasSavedCredentials ? "FOUND" : "NOT FOUND",
                File.Exists(layout.DeviceTokenPath),
                layout.LegacyDeviceTokenPath is { } lp && File.Exists(lp));

            // Navigate to the right view — ALWAYS Login first (login-first UX).
            // The previous code jumped straight to Overview when a saved
            // credential FILE existed, so the shopkeeper saw the orders page
            // before the app had verified anything with the server — with a
            // stale/revoked token it flashed Overview and then fell back to
            // Login, and after an unclean shutdown it showed stale data as if
            // signed in. Now the app opens on Login with a visible
            // "Signing you in automatically…" state; the background restore
            // below navigates to Overview ONLY after the credentials are
            // actually verified, and otherwise explains why it stayed here.
            var nav = _host.Services.GetRequiredService<INavigationService>();
            nav.NavigateTo("Login");
            var restoreState = _host.Services.GetRequiredService<PrintShopCompanion.App.Services.SessionRestoreState>();
            if (hasSavedCredentials)
                restoreState.Begin("Signing you in automatically…");
            Log.Information("Navigated to: {View} (auto-sign-in: {Auto})", nav.CurrentView,
                hasSavedCredentials ? "pending" : "none");

            // Deep-link pairing activation (integration spec §7.3): a
            // printshop://pair?ticket=… (or legacy printshopcompanion://) URI
            // from the website's Add Device dialog. Only route it when the
            // device is NOT already paired — a paired device silently
            // re-pairing itself from a URI click would be a security hole.
            // The Login screen consumes the URI once and PRE-FILLS the
            // pairing code; the user still confirms with an explicit click.
            if (UriActivator.GetActivationUri() is { } activationUri)
            {
                if (!hasSavedCredentials)
                {
                    Dispatcher.Invoke(() => nav.NavigateTo("Login"));
                    Log.Information("Protocol activation detected: {Scheme}://… — Login screen will offer the pairing code", activationUri.Scheme);
                }
                else
                {
                    Log.Warning(
                        "Protocol activation ignored: device already paired. To pair a different shop, unpair first (Settings) or use the pairing code manually.");
                }
            }

            // SHOW THE WINDOW IMMEDIATELY — before any async work
            var main = _host.Services.GetRequiredService<MainWindow>();
            main.Show();
            Log.Information("Main window shown");
            if (_ciSmoke)
            {
                // Phase 7: assert the REAL MainWindow completes the WPF Loaded
                // lifecycle (visual tree built, merged dictionaries applied,
                // bindings evaluated) — the layer markup compilation cannot
                // validate and where both field crashes (v0.7.15 NavItem,
                // v0.7.19 InputField) died. On success the handler shuts the
                // app down gracefully; CI never has to kill a healthy app.
                main.Loaded += OnCiSmokeMainWindowLoaded;
                // Phase 8: Loaded may be UNREACHABLE on a non-interactive CI
                // session (no render pass) — the watchdog reports that
                // honestly instead of hanging the runner for 90s.
                StartCiSmokeRenderWatchdog();
            }

            // Phase 9 (Stage 2): expose queue/database recovery status in the
            // UI — the window title (and therefore the tray tooltip) carries a
            // degraded-state suffix while the queue is not healthy. Refreshed
            // every 30s; recovery flips the suffix away automatically.
            StartQueueHealthTitleWatch(main);

            // ALL ASYNC WORK happens AFTER the window is shown.
            // We capture the Task so OnExit can WaitAsync for it before disposing.
            _startupTask = Task.Run(async () =>
            {
                try
                {
                    // Restore credentials — try BOTH paths:
                    //   1. The v0.4.7+ device-token flow (HttpPrintShopBackend.RestoreAsync)
                    //   2. The legacy shopkeeper session flow (HttpShopBackend.RestoreSession)
                    //
                    // Device-linking program (Phase 4): the silent self-heal
                    // auto-re-pair (old Path 3 — TryAutoRepairPairingAsync) is
                    // RETIRED. It minted replacement devices and disabled other
                    // rows without an explicit user decision — exactly the
                    // "unsafe automatic re-pair behavior" the new architecture
                    // forbids. The same primitives now live behind the explicit
                    // "Link this device" / "Re-link" buttons in the Device Link
                    // page (LinkingService). Startup instead drives the
                    // DeviceLinkState coordinator from the restore verdict:
                    //   devicePaired (verified via RestoreAsync heartbeat)
                    //     → Linked (validated further via GET /agents/me)
                    //   sessionRestored + auth rejection → DeviceRejected
                    //     (keep session + queue; Device Link page offers Re-link)
                    //   sessionRestored + no device token → AuthenticatedUnlinked
                    //     (Device Link page offers Link)
                    //   no session → SessionExpired/SignedOut → Login
                    // Network failures never mint credentials and never change
                    // the device state — the endless-401 lesson.
                    bool devicePaired = false;
                    bool sessionRestored = false;
                    var printShopBackend = _host.Services.GetRequiredService<IPrintShopBackend>() as HttpPrintShopBackend;
                    var shopBackendForRestore = _host.Services.GetRequiredService<IShopBackend>() as HttpShopBackend;
                    var linkState = _host.Services.GetRequiredService<PrintShopCompanion.Infrastructure.Linking.DeviceLinkState>();

                    // Path 1: device-token restore (the recommended v0.4.7+ flow).
                    if (hasSavedCredentials)
                    {
                        try
                        {
                            if (printShopBackend != null)
                            {
                                devicePaired = await printShopBackend.RestoreAsync();
                                if (devicePaired)
                                {
                                    Log.Information("Device token restored in background");
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Warning(ex, "Device token restore failed; trying legacy shopkeeper session");
                        }
                    }

                    // Path 2: legacy shopkeeper session (kept for backward compat with shops
                    // that haven't set up a print agent yet — they used email+password login).
                    if (!devicePaired && hasSavedCredentials)
                    {
                        try
                        {
                            var store = _host.Services.GetRequiredService<ICredentialStore>();
                            var creds = await store.LoadAsync();
                            if (creds?.Session != null)
                            {
                                if (shopBackendForRestore != null)
                                {
                                    shopBackendForRestore.RestoreSession(creds.Session);
                                    sessionRestored = true;
                                    Log.Information("Legacy shopkeeper session restored in background");
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Warning(ex, "Legacy shopkeeper session restore failed");
                        }
                    }

                    // Device-linking Phase 4: drive DeviceLinkState from the verdict
                    // and navigate. The old implicit devicePaired/sessionRestored
                    // booleans are now projected through the explicit state machine
                    // (DEVICE-STATE-MACHINE.md §1.3). No silent auto-repair.
                    string navTarget = "Login";
                    if (devicePaired && printShopBackend != null)
                    {
                        // Verified via RestoreAsync's heartbeat. Confirm + populate
                        // status via GET /agents/me (the reliable status path). A
                        // network failure here doesn't un-pair the device — the
                        // heartbeat already proved the token; fall back to a
                        // best-effort Linked status.
                        PrintShopCompanion.Core.Models.DeviceLinkStatus? status = null;
                        try
                        {
                            status = await printShopBackend.GetAgentStatusAsync();
                        }
                        catch (DeviceTokenRejectedException)
                        {
                            // Rare race: heartbeat validated but /agents/me rejected.
                            // Treat as DeviceRejected — the user re-links from the
                            // Device Link page. Session + queue preserved.
                            linkState.Transition(PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.DeviceRejected,
                                message: "This device was rejected by the server. Use Re-link to recover.");
                            navTarget = "DeviceLink";
                        }
                        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                        {
                            // Network failure on the status call — the device IS
                            // paired (heartbeat proved it); enter Linked with a
                            // best-effort status. Cloud services will retry.
                            Log.Warning(ex, "Linked, but /agents/me status check failed (non-fatal)");
                            linkState.Transition(PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.Linked,
                                status: null, message: "Linked (status unavailable — reconnecting).");
                            navTarget = "Overview";
                        }
                        if (status is { IsEnabled: true })
                        {
                            linkState.Transition(PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.Linked, status: status);
                            navTarget = "Overview";
                        }
                        else if (status is { IsEnabled: false })
                        {
                            // Heartbeat succeeded but the row is disabled — the
                            // withDeviceAuth guard allows heartbeat for disabled
                            // devices (presence update) but /agents/me reflects the
                            // disabled state. Surface it honestly.
                            linkState.Transition(PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.DeviceDisabled,
                                status: status, message: "This device was disabled by the shopkeeper. Ask them to re-enable it.");
                            navTarget = "DeviceLink";
                        }
                    }
                    else if (sessionRestored)
                    {
                        // Session valid, device NOT paired. Distinguish rejection
                        // (explicit re-link needed) from "never linked / couldn't
                        // verify" (Link / Retry). LastRestoreWasAuthRejection is
                        // set by RestoreAsync ONLY on a confirmed 401 — a network
                        // failure or a missing token file both leave it false,
                        // which is correct: neither is a credential verdict.
                        if (printShopBackend is { LastRestoreWasAuthRejection: true })
                        {
                            linkState.Transition(PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.DeviceRejected,
                                message: "This device was rejected by the server. Use Re-link to recover.");
                        }
                        else
                        {
                            // No device token stored, OR a non-auth failure (network)
                            // while a token file exists. Both land on AuthenticatedUnlinked
                            // — the Device Link page offers Link (first time) or Retry.
                            linkState.Transition(PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.AuthenticatedUnlinked,
                                message: "This PC is not linked to a shop yet, or its link could not be verified. Use the Device Link page to link or retry.");
                        }
                        navTarget = "DeviceLink";
                        Log.Warning(
                            "Auto sign-in succeeded, but the device is NOT linked — heartbeat/command-poll/Socket.IO stay stopped until the shopkeeper links from the Device Link page.");
                    }
                    else
                    {
                        // Both restore paths failed — stay on Login and say why.
                        string reason = hasSavedCredentials
                            ? "Couldn't sign in automatically — the saved session is no longer valid. Sign in again below."
                            : "Sign in with your print shop account to begin.";
                        linkState.Transition(PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.SignedOut, message: reason);
                        Dispatcher.Invoke(() => restoreState.Fail(reason));
                        Log.Information("Auto sign-in failed — staying on Login");
                        return; // no credentials → do NOT start background services
                    }

                    // Credentials verified (or session-only) — enter the app.
                    Dispatcher.Invoke(() =>
                    {
                        restoreState.Succeeded();
                        restoreState.Reset();
                        nav.NavigateTo(navTarget);
                    });
                    Log.Information("Auto sign-in resolved — navigated to {Target} (state={State})", navTarget, linkState.State);

                    // Start LOCAL background services — pass the shared token so
                    // they all stop together on shutdown. The local print queue
                    // runs regardless of the device-link state (it is the local
                    // authority); device-token cloud services start only when Linked.
                    await StartLocalPipelineAsync();

                    if (linkState.State != PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.Linked)
                    {
                        // Not Linked → do NOT start the device-token cloud connection
                        // (heartbeat/command-poll/Socket.IO). Starting it with a dead
                        // or absent token is the endless-401 bug. The user links from
                        // the Device Link page; OnPairingSucceededAsync then starts
                        // the cloud connection.
                        return;
                    }

                    // v1 contract §3 + §6 — start the realtime client (Socket.IO), the
                    // command poller (REST fallback + immediate on device.command.issued),
                    // and a 15s heartbeat timer. These only run when Linked.
                    await StartCloudConnectionAsync();
                    await TryRotateStaleCredentialAsync();
                }
                catch (OperationCanceledException) when (_appCts.IsCancellationRequested)
                {
                    Log.Information("Background startup cancelled by shutdown");
                }
                catch (PrintShopCompanion.Infrastructure.Storage.SecureKeyAccessException ex)
                {
                    // Phase 11 (P1): FATAL - without the DPAPI key the encrypted
                    // queue cannot run. Previously this fail-closed condition was
                    // laundered as "non-fatal" with a generic sign-in message,
                    // hiding a data-integrity stop from the operator.
                    Log.Fatal(ex, "Background startup failed FATAL: secure key load");
                    try
                    {
                        Dispatcher.Invoke(() => restoreState.Fail(
                            "The print queue cannot start: the encryption key could not be unlocked. " +
                            ex.Message));
                    }
                    catch { /* shutting down */ }
                }
                catch (Microsoft.Data.Sqlite.SqliteException ex)
                {
                    Log.Fatal(ex, "Background startup failed FATAL: database initialization");
                    try
                    {
                        Dispatcher.Invoke(() => restoreState.Fail(
                            "The print queue cannot start: the local database failed to initialize. " +
                            ex.Message));
                    }
                    catch { /* shutting down */ }
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Background startup failed (non-fatal)");
                    try
                    {
                        Dispatcher.Invoke(() => restoreState.Fail(
                            "Something went wrong while signing in automatically. Sign in manually below."));
                    }
                    catch { /* shutting down */ }
                }
            }, _appCts.Token);

            // Tray (synchronous — safe)
            try
            {
                _tray = _host.Services.GetRequiredService<TrayIconHost>();
                _tray.Show();
                Log.Information("Tray shown");
            }
            catch (Exception ex) { Log.Warning(ex, "Tray setup failed"); }

            // Auto-start (synchronous — safe)
            try { _host.Services.GetRequiredService<AutoStartService>().SyncFromOptions(); } catch { }

            // Phase 3 (integration program): after Windows sleep/wake, sockets
            // are often half-dead and the OS has stalled timers — force a clean
            // reconnect instead of waiting for the reconnect backoff. The REST
            // poll loop self-heals (its Task.Delay simply resumes).
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;

            // Update check (fire-and-forget but tracked for shutdown)
            _updateCheckTask = Task.Run(async () =>
            {
                try
                {
                    // First, check for a sentinel file from a previously failed
                    // .bat updater. If present, warn the user that the previous
                    // update failed.
                    var update = _host.Services.GetRequiredService<IUpdateService>();
                    if (update is GitHubUpdateService ghUpdate)
                    {
                        var failureReason = ghUpdate.CheckForFailedUpdateSentinel();
                        if (failureReason is not null)
                        {
                            Log.Warning("Previous update failed: {Reason}", failureReason);
                            if (!_ciSmoke)
                            {
                                Dispatcher.Invoke(() =>
                                {
                                    MessageBox.Show(
                                        $"A previous auto-update failed ({failureReason}).\n\n" +
                                        "The app rolled back to the previous version. " +
                                        "You can retry from the in-app banner, or download manually from\n" +
                                        "https://github.com/Arjunyadavsoma/PrintEXE/releases/latest",
                                        "Previous update failed",
                                        MessageBoxButton.OK,
                                        MessageBoxImage.Warning);
                                });
                            }
                        }
                    }

                    if (await update.CheckForUpdatesAsync())
                    {
                        Log.Information("Update available: {Current} -> {Latest}", update.CurrentVersion, update.LatestVersion);
                        Dispatcher.Invoke(() => main.ShowUpdateBanner(update));
                    }
                }
                catch (OperationCanceledException) when (_appCts.IsCancellationRequested) { }
                catch (Exception ex) { Log.Warning(ex, "Update check failed"); }
            }, _appCts.Token);

            Log.Information("=== Startup complete ===");
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Startup failed");
            if (_ciSmoke)
            {
                // Phase 7: in CI mode a fatal startup must NEVER open a modal
                // MessageBox — the dialog blocks the unattended runner forever
                // and a liveness-only smoke test reads it as "pass" (the exact
                // v0.7.15-v0.7.17 release incident). Log + result file + hard
                // exit instead; the CI gate treats exit 1 as failure.
                WriteCiSmokeResult("FAIL", "Startup failed: " + ex);
                Environment.Exit(1);
            }
            MessageBox.Show($"PrintShop Companion could not start.\n\n{ex.Message}\n\nLogs: {logDir}",
                "Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    // ── Global exception handlers (see OnStartup) ────────────────────────

    private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unhandled UI-thread exception");
        if (_ciSmoke)
        {
            // Phase 7: an unhandled UI-thread exception during a CI smoke run
            // is fatal by definition (a Loaded-handler or binding crash killed
            // v0.7.15 in the field). Exit hard — no dialog, e.Handled stays
            // false — so the gate cannot confuse "survived with dialog" with
            // "healthy startup".
            Log.Fatal(e.Exception, "=== CI-SMOKE: FATAL (unhandled UI-thread exception) ===");
            WriteCiSmokeResult("FAIL", "Unhandled UI-thread exception: " + e.Exception);
            Environment.Exit(2);
        }
        try
        {
            MessageBox.Show(
                "Something went wrong, but the app kept running.\n\n" +
                e.Exception.Message + "\n\n" +
                "Technical details were written to the log:\n" +
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "PrintShop", "Companion", "logs"),
                "Unexpected error",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch { /* never let the handler itself crash the app */ }
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            Log.Fatal(ex, "Unhandled non-UI-thread exception (CLR terminating={IsTerminating})", e.IsTerminating);
        else
            Log.Fatal("Unhandled non-UI-thread exception object: {ExceptionObject}", e.ExceptionObject);
        // Phase 7: record the failure for the CI gate even if the process is
        // already terminating — the marker file is the runner-independent
        // diagnostic the workflow uploads on every run.
        if (_ciSmoke && e.ExceptionObject is Exception ciEx)
            WriteCiSmokeResult("FAIL", "Unhandled non-UI-thread exception: " + ciEx);
        // Domain-level exceptions on terminating paths cannot be converted to
        // survivable state — but they are now at least captured with a full
        // stack trace in the rolling log for diagnosis.
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unobserved task exception ({Count} inner exception(s))",
            e.Exception.InnerExceptions.Count);
        e.SetObserved(); // observed → the CLR will not tear the process down for it
    }

    // ── Phase 7: CI startup verification (--ci-smoke) ────────────────────

    private void OnCiSmokeMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        // The REAL MainWindow has completed the WPF Loaded lifecycle: the
        // visual tree is built, the merged dictionaries applied, bindings
        // evaluated. This is the strongest startup signal an unattended
        // runner can get — the v0.7.15 (NavItem) and v0.7.19 (InputField)
        // defect classes both died before this point, inside XAML resource
        // resolution that markup compilation cannot validate.
        _ciSmokeLoadedConfirmed = true;
        Log.Information("=== CI-SMOKE: MAINWINDOW LOADED ===");
        WriteCiSmokeResult("PASS", "MainWindow Loaded lifecycle completed; DI host started");
        // Auto-shutdown after a successful smoke run — the graceful OnExit
        // path (host dispose, timers, tray) is exercised as part of the test,
        // and CI never has to kill a healthy process.
        Dispatcher.BeginInvoke(new Action(() => Shutdown(0)));
    }

    private void StartCiSmokeRenderWatchdog()
    {
        // Phase 8 (run 46117422005 evidence): the DI host, tray, dispatcher,
        // network and startup-complete markers were all healthy, but Loaded
        // never fired in 90s — the hosted-runner session does not complete a
        // WPF render pass. Fail-closed redesign: the app reports RENDER-
        // UNVERIFIED after a 10s grace period and shuts down gracefully;
        // the REQUIRED UIA probe step then proves real UI interaction on the
        // real window, or the job goes red. Liveness alone can never pass.
        var watchdog = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle)
        { Interval = TimeSpan.FromSeconds(10) };
        watchdog.Tick += (s, args) =>
        {
            watchdog.Stop();
            if (_ciSmokeLoadedConfirmed) return;
            Log.Warning("=== CI-SMOKE: RENDER NOT CONFIRMED — MainWindow.Loaded did not fire within 10s (non-interactive CI session suspected); UI verification delegated to the UIA probe step ===");
            WriteCiSmokeResult("RENDER-UNVERIFIED",
                "Startup completed (DI host built, startup-complete marker logged) but the WPF Loaded lifecycle did not fire within 10s; UI verification delegated to the UIA probe");
            Dispatcher.BeginInvoke(new Action(() => Shutdown(0)));
        };
        watchdog.Start();
    }

    private void StartQueueHealthTitleWatch(Window main)
    {
        // Phase 9 (Stage 2 requirement: "Expose recovery status to the
        // application UI"): the window title — and therefore the tray tooltip
        // — carries a degraded-state suffix while the queue database is not
        // healthy. A 30s DispatcherTimer refreshes it; when recovery or the
        // circuit breaker closes, the suffix disappears automatically. This is
        // diagnostics-only: every failure path is swallowed so the watcher can
        // never crash the app or block startup.
        DatabaseRecoveryState? recovery = null;
        try { recovery = _host?.Services.GetService<DatabaseRecoveryState>(); }
        catch { /* never block startup on a diagnostics surface */ }
        if (recovery is null) return;

        const string baseTitle = "PrintShop Companion";
        var timer = new System.Windows.Threading.DispatcherTimer
        { Interval = TimeSpan.FromSeconds(30) };
        timer.Tick += (s, e) =>
        {
            try
            {
                var health = recovery.QueueHealth;
                main.Title = health == "healthy"
                    ? baseTitle
                    : $"{baseTitle} — queue {health} (see diagnostics)";
            }
            catch { /* window may be closing */ }
        };
        timer.Start();
    }

    private void WriteCiSmokeResult(string status, string detail)
    {
        // Semantics (Phase 7.1 review, L1): single result file, LAST WRITER
        // WINS, deliberately fail-closed — a startup that logged PASS but
        // crashed later (e.g. during OnExit) gets overwritten with FAIL by
        // OnDomainUnhandledException, and the CI gate requires status=PASS
        // plus exit 0, so no late failure can ever be reported as success.
        try
        {
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "PrintShop", "Companion", "logs");
            Directory.CreateDirectory(logDir);
            File.WriteAllText(
                Path.Combine(logDir, "ci-smoke-result.txt"),
                $"status={status}\nutc={DateTime.UtcNow:O}\nversion={AppVersion.Short}\n{detail}\n");
        }
        catch { /* diagnostics only — never crash the smoke path itself */ }
    }

    /// <summary>
    /// v1 contract §3 + §6 — start the cloud connection: the Socket.IO realtime
    /// client, the 15s heartbeat timer, and the 2-3s command-poll timer. Wire
    /// the realtime client's <c>CommandIssued</c> + <c>Revoked</c> events to
    /// the poller + the UI. Called from the startup Task only when the device
    /// is paired (<c>restored == true</c>); re-pairing through the Login screen
    /// should call this again.
    /// </summary>
    // Phase 11 (P0 fix): the ONLY previous pipeline-start site was the
    // startup-restore task - a fresh pairing navigated to Overview without
    // starting JobProcessor/SyncEngine/FileRetentionManager, leaving a
    // live-looking UI that processed no jobs until the next restart.
    private int _pipelineStarted;
    private int _cloudConnectionStarted;

    /// <summary>Idempotently start the local pipeline (replay + JobProcessor +
    /// SyncEngine + FileRetentionManager). Safe to call from both the startup
    /// task and pairing/sign-in success.</summary>
    internal async Task StartLocalPipelineAsync()
    {
        if (Interlocked.CompareExchange(ref _pipelineStarted, 1, 0) == 1)
        {
            Log.Debug("Local pipeline already started - skipping duplicate start");
            return;
        }
        var queue = _host.Services.GetRequiredService<IJobQueue>();
        await queue.ReplayInFlightAsync();
        _host.Services.GetRequiredService<JobProcessor>().StartAsync(_appCts.Token);
        Log.Information("JobProcessor started");

        // Phase 12 (guide §4.4/§11.4): report the printer inventory to the SaaS
        // (dispatcher-gate feed) at startup and whenever the local printer set
        // changes. Without this the device pairs fine but never receives jobs.
        var printerSync = _host.Services.GetRequiredService<PrintShopCompanion.Infrastructure.Printers.PrinterSyncService>();
        var spoolerWatcher = _host.Services.GetRequiredService<PrintShopCompanion.Infrastructure.Printers.SpoolerChangeWatcher>();
        spoolerWatcher.Start();
        printerSync.Start(spoolerWatcher, _appCts.Token);
        Log.Information("PrinterSyncService started");

        var sync = _host.Services.GetRequiredService<SyncEngine>();
        sync.Start(_appCts.Token);
        Log.Information("SyncEngine started");

        // v0.5: Start the FileRetentionManager — deletes completed/failed
        // PDFs after 60 min (configurable). Runs on startup (catch-up from
        // crash) then every 60 seconds. Stopped via shared _appCts.Token.
        var retention = _host.Services.GetRequiredService<FileRetentionManager>();
        retention.Start(_appCts.Token);
        Log.Information("FileRetentionManager started");
    }

    /// <summary>Called by LoginViewModel after successful DEVICE pairing:
    /// starts the local pipeline AND the device-token cloud connection.</summary>
    internal async Task OnPairingSucceededAsync()
    {
        await StartLocalPipelineAsync();
        await StartCloudConnectionAsync();
        await TryRotateStaleCredentialAsync();
    }

    private async Task StartCloudConnectionAsync()
    {
        if (Interlocked.CompareExchange(ref _cloudConnectionStarted, 1, 0) == 1)
        {
            Log.Debug("Cloud connection already started - skipping duplicate start");
            return;
        }
        try
        {
            var realtime = _host.Services.GetRequiredService<SocketIoRealtimeClient>();
            _realtimeClient = realtime;
            var poller = _host.Services.GetRequiredService<CommandPoller>();

            // Phase F (brief §A) — restart recovery. BEFORE the first tick,
            // recover any commands interrupted by the previous process crash:
            // 'executing' rows → 'outcome_unknown' (re-reported to SaaS; NEVER
            // re-executed); 'claimed' rows → 'received' (re-claimed + re-executed
            // by the next tick, safe because the handler never started). This is
            // the brief's acceptance criterion #1: "Interrupted non-idempotent
            // commands cannot be silently re-executed." A failure here is logged
            // at Error but does NOT abort startup (the poller still runs; the
            // durable rows are intact; a manual recovery is possible).
            try
            {
                var recovered = await poller.RecoverInterruptedAsync(_appCts.Token);
                if (recovered.Count > 0)
                {
                    Log.Warning("Startup recovery: {Count} command(s) transitioned to outcome_unknown (interrupted by previous crash). The shopkeeper must resolve these on the web dashboard.", recovered.Count);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Restart recovery failed — interrupted commands may be in an uncertain state. The poller will continue; investigate manually.");
            }

            // Wire the realtime client's events:
            //  - CommandIssued → immediate poll (don't wait for the next tick).
            //  - Revoked → clear credential + navigate to Login (the device token
            //    is no longer valid; the shopkeeper must re-pair or contact admin).
            //  - ConnectionChanged → could surface on the dashboard (Phase 5 follow-up).
            realtime.CommandIssued += commandType =>
            {
                _ = Task.Run(async () =>
                {
                    try { await poller.TickOnceAsync(_appCts.Token); }
                    catch (Exception ex) { Log.Debug(ex, "Immediate command poll after device.command.issued failed (will retry on next tick)"); }
                });
            };

            // Realtime → shared store: connection state feeds the "Live" pill
            // on Overview/Sync Center; a job.dispatch means the local print
            // queue changed → bump the revision so the Print Queue page
            // refreshes immediately instead of waiting for its poll tick.
            realtime.ConnectionChanged += connected =>
            {
                var store = _host.Services.GetRequiredService<PrintShopCompanion.Core.Services.ShopDataStore>();
                store.SetRealtimeConnected(connected);
            };
            realtime.JobDelivered += job =>
            {
                var store = _host.Services.GetRequiredService<PrintShopCompanion.Core.Services.ShopDataStore>();
                store.BumpQueueRevision();
            };
            realtime.Revoked += () =>
            {
                Log.Warning("Device revoked by the shopkeeper — clearing device credential, transitioning to DeviceRejected");
                // Device-linking program (Phase 5): the account session is
                // STILL VALID — only the device token was revoked. Navigate to
                // the Device Link page (State E — DeviceRejected) so the user
                // can Re-link without re-entering their password. The local
                // device credential is cleared (revocation invalidates it
                // server-side immediately; keeping a dead token locally is
                // pointless). The account session + local queue are preserved.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var backend = _host.Services.GetRequiredService<IPrintShopBackend>();
                        await backend.RevokeDeviceAsync();
                        Log.Information("Revoked device credential cleared from local storage");
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Failed to clear credential after revoke (non-fatal — re-linking still works)");
                    }
                });
                Dispatcher.Invoke(() =>
                {
                    try
                    {
                        var linkState = _host.Services.GetRequiredService<PrintShopCompanion.Infrastructure.Linking.DeviceLinkState>();
                        linkState.Transition(PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.DeviceRejected,
                            message: "This device was revoked by the shopkeeper. Use Re-link to recover.");
                        var nav = _host.Services.GetRequiredService<INavigationService>();
                        nav.NavigateTo("DeviceLink");
                    }
                    catch (Exception ex) { Log.Warning(ex, "Navigation to DeviceLink after revoke failed"); }
                });
            };

            // Phase 2 (integration program): the socket client + REST poller
            // surface 401/403 rejections themselves (auth refresh after a
            // server-side kick, poll loop) — route them to the same breakers
            // so a revoked/disabled device stops ALL cloud activity, not just
            // the two timers.
            realtime.CredentialRejected += () => HandleDeviceCredentialRejected(
                new DeviceTokenRejectedException("Device token rejected by the backend (Socket.IO auth refresh / REST poll)"), "socket");
            realtime.DeviceDisabled += () => HandleDeviceDisabled(
                new DeviceDisabledException("Device disabled by the shop administrator (Socket.IO auth refresh / REST poll)"), "socket");

            await StartCloudRuntimeAsync();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "StartCloudConnectionAsync failed (non-fatal — local queue still operates)");
        }
    }

    /// <summary>
    /// Phase 2 (integration program): (re)start the runtime cloud activities —
    /// realtime client, heartbeat timer, command-poll timer. Called once at
    /// startup and AGAIN after a disabled device is re-enabled (the recovery
    /// watch detected a successful heartbeat). Idempotent: leftover timers
    /// are disposed first; event wiring happens exactly once in
    /// StartCloudConnectionAsync.
    /// </summary>
    private async Task StartCloudRuntimeAsync()
    {
        var realtime = _realtimeClient ?? _host!.Services.GetRequiredService<SocketIoRealtimeClient>();
        var poller = _host!.Services.GetRequiredService<CommandPoller>();
        var backendOpts = _host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<BackendOptions>>();

        // Idempotent restart: dispose any leftover timers from a previous run
        // (e.g. the disabled-recovery pause) before recreating them.
        DisposeCloudTimers();

        // Start the realtime client (connects + emits `auth {token}`).
        try
        {
            await realtime.StartAsync(_appCts.Token);
            Log.Information("Socket.IO realtime client started");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Realtime client start failed (non-fatal — REST polling fallback will keep the device online)");
        }

        // v1 contract §4: heartbeat every 15s. The server marks the device
        // offline after 30s without a heartbeat. Use a periodic timer (not
        // Task.Delay) so shutdown cancels it promptly.
        var heartbeatInterval = backendOpts.CurrentValue.HeartbeatInterval;
        if (heartbeatInterval <= TimeSpan.Zero) heartbeatInterval = TimeSpan.FromSeconds(15);
        var backend = _host.Services.GetRequiredService<IPrintShopBackend>();
        _heartbeatTimer = new System.Threading.Timer(
            async _ =>
            {
                try { await backend.HeartbeatAsync(_appCts.Token); }
                catch (OperationCanceledException) { }
                // v0.7.18 circuit breaker: a 401 mid-session (token revoked /
                // DB reset) can NEVER succeed on retry. Previously this was a
                // generic catch-and-debug-log, so the timer kept firing every
                // 15s forever — the field log showed 401 spam every few
                // seconds. Trip the breaker: stop timers, clear credential,
                // return to the pairing state.
                catch (DeviceTokenRejectedException ex) { HandleDeviceCredentialRejected(ex, "heartbeat"); }
                catch (DeviceDisabledException ex) { HandleDeviceDisabled(ex, "heartbeat"); }
                catch (Exception ex) { Log.Debug(ex, "Heartbeat tick failed (will retry)"); }
            },
            null,
            dueTime: TimeSpan.Zero,                       // send one immediately on connect
            period: heartbeatInterval);
        Log.Information("Heartbeat timer started (interval={Interval}s)", (int)heartbeatInterval.TotalSeconds);

        // v1 contract §6 + §13: poll commands every PollFallbackInterval (2-3s).
        // The poller's TickOnceAsync is serialized so the realtime CommandIssued
        // event + this timer don't overlap.
        var pollInterval = backendOpts.CurrentValue.PollFallbackInterval;
        if (pollInterval <= TimeSpan.Zero) pollInterval = TimeSpan.FromSeconds(3);
        _commandPollTimer = new System.Threading.Timer(
            async _ =>
            {
                try { await poller.TickOnceAsync(_appCts.Token); }
                catch (OperationCanceledException) { }
                catch (DeviceTokenRejectedException ex) { HandleDeviceCredentialRejected(ex, "command poll"); }
                catch (DeviceDisabledException ex) { HandleDeviceDisabled(ex, "command poll"); }
                catch (Exception ex) { Log.Debug(ex, "Command poll tick failed (will retry)"); }
            },
            null,
            dueTime: TimeSpan.FromSeconds(1),           // first poll 1s after connect
            period: pollInterval);
        Log.Information("Command poll timer started (interval={Interval}s)", (int)pollInterval.TotalSeconds);
    }

    /// <summary>
    /// Token-rotation policy (integration spec §8.3 — "do not rotate on every
    /// heartbeat"). A credential whose file was last written more than 30 days
    /// ago is rotated once at startup, AFTER the cloud connection is up so the
    /// overlap window never matters for the first heartbeat. Failures are
    /// logged and retried on the next launch — a failed rotation must not
    /// lock out a healthy device, and the old token stays valid for the
    /// server-side 10-minute overlap regardless.
    /// </summary>
    private static readonly TimeSpan CredentialRotationAge = TimeSpan.FromDays(30);

    private async Task TryRotateStaleCredentialAsync()
    {
        try
        {
            var layout = _host!.Services.GetRequiredService<PrintShopCompanion.Infrastructure.Storage.LocalStorageLayout>();
            var credPath = layout.DeviceTokenPath;
            if (!File.Exists(credPath)) return;

            var age = DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(credPath);
            if (age < CredentialRotationAge) return;

            Log.Information("Device credential is {Days:F0} days old — rotating it (POST /api/v1/companion/token/rotate)", age.TotalDays);
            var backend = _host.Services.GetRequiredService<IPrintShopBackend>();
            var result = await backend.RotateDeviceTokenAsync();
            Log.Information("Device token rotated successfully (old token accepted until {OverlapExpiresAt})",
                result.OverlapExpiresAt?.ToString("u") ?? "(server did not specify)");
        }
        catch (OperationCanceledException) when (_appCts!.IsCancellationRequested)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Credential rotation failed (non-fatal — the previous token remains valid; rotation retries on next launch)");
        }
    }

    // ── v0.7.18: device-credential self-heal + circuit breaker ───────────

    /// <summary>
    /// Idempotency guard for the rejection handlers — the heartbeat (15s) and
    /// command-poll (3s) timers can both trip in the same second; the breaker
    /// must fire once, not once per tick.
    /// </summary>
    private int _credentialRejectionHandled;

    /// <summary>Phase 2 (integration program): the app-level realtime client —
    /// stopped by the circuit breakers, restarted on device re-enable.</summary>
    private SocketIoRealtimeClient? _realtimeClient;

    /// <summary>Phase 2: slow 60s probe while the device is disabled — resumes
    /// the full cloud connection on the first successful heartbeat.</summary>
    private System.Threading.Timer? _disabledRecoveryTimer;

    /// <summary>
    /// v0.7.18 self-heal ("sync always"): the saved device token was rejected
    /// by the backend (confirmed 401 — <see cref="HttpPrintShopBackend.LastRestoreWasAuthRejection"/>),
    /// but the shopkeeper session is valid. Re-pair automatically instead of
    /// leaving the device dead and spamming 401s:
    ///   1. Disable this machine's stale device row(s) via the shopkeeper
    ///      session — free-tier shops are limited to ONE enabled device, and
    ///      a dead-but-enabled row makes agents/register fail with
    ///      ENTITLEMENT_REQUIRED. Only offline rows are touched: a row that
    ///      is actively heartbeating belongs to a healthy device (possibly a
    ///      different PC with the same hostname) and is left alone.
    ///   2. Register a fresh device token (POST /api/v1/agents/register,
    ///      shopkeeper JWT).
    ///   3. Validate + persist it through the production pairing path
    ///      (<see cref="HttpPrintShopBackend.PairWithDeviceTokenAsync"/> —
    ///      heartbeat validation + DPAPI atomic persist).
    /// Any failure leaves the device cleanly UNPAIRED (the caller then skips
    /// the cloud services) — never a half-paired state.
    /// </summary>
    /// <summary>
    /// v0.7.20: merge a (possibly rotated) shopkeeper session into the durable
    /// credential store. Fire-and-forget by design — a persist failure must
    /// never break the request that triggered the refresh; the next refresh
    /// retries. Merges rather than replaces so a paired device token in the
    /// same bundle is never wiped (the LoginViewModel lesson).
    /// </summary>
    private async Task PersistSessionAsync(PrintShopCompanion.Core.Models.ShopSession session)
    {
        try
        {
            var store = _host?.Services.GetService<ICredentialStore>();
            if (store is null) return;
            var existing = await store.LoadAsync();
            await store.SaveAsync((existing ?? new PrintShopCompanion.Core.Models.StoredCredentials()) with { Session = session });
            Log.Debug("Refreshed shopkeeper session persisted to the credential store");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to persist the refreshed shopkeeper session (will retry on next refresh)");
        }
    }

    /// <summary>
    /// v1.0.2 (production incident 2026-12-01): the backend confirmed the
    /// refresh token is dead. Remove the session from the persisted
    /// credential bundle while PRESERVING the paired device token (a separate
    /// credential — the device keeps printing/syncing through it). Next
    /// launch: no session restore, no dead-token retry; the shopkeeper signs
    /// in again and auto re-pair (which needs a live session) can recover a
    /// rejected device credential.
    /// </summary>
    private async Task ClearPersistedSessionAsync()
    {
        try
        {
            var store = _host?.Services.GetService<ICredentialStore>();
            if (store is null) return;
            var existing = await store.LoadAsync();
            if (existing?.Session is null) return; // nothing to clear
            await store.SaveAsync(existing with { Session = null });
            Log.Warning(
                "Shopkeeper session cleared (refresh token rejected by the backend) — sign in again; the device token is preserved");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to clear the revoked shopkeeper session from the credential store");
        }
    }

    /// <summary>
    /// RETIRED (device-linking program Phase 4). The silent self-heal auto
    /// re-pair that minted replacement devices and disabled other rows without
    /// an explicit user decision. No call sites remain — the same primitives
    /// (slot-free + register + validate + persist) now live behind the explicit
    /// "Link this device" / "Re-link" buttons in <see cref="Services.LinkingService"/>,
    /// driven by <see cref="Services.DeviceLinkState"/>. Kept only so the
    /// diff is reviewable and any stray reflection/test reference doesn't break
    /// the build; delete in a later cleanup once confirmed unused.
    /// </summary>
    [Obsolete("Retired by the device-linking program (Phase 4). Use LinkingService.LinkAsync/RelinkAsync instead.")]
    private async Task<bool> TryAutoRepairPairingAsync()
    {
        if (_appCts is { IsCancellationRequested: true }) return false;
        try
        {
            var shopBackend = _host?.Services.GetService<IShopBackend>() as HttpShopBackend;
            if (shopBackend is null) return false;
            if (!shopBackend.IsAuthenticated)
            {
                // v0.7.20 (FIX: the 'nothing syncs' report): the stored ACCESS
                // token expires after 15 minutes — an app that sat closed
                // overnight ALWAYS has an expired one. The old code bailed
                // here ("no valid shopkeeper session") even though a live
                // single-use REFRESH token sat on disk, so the device stayed
                // unpaired forever. Restore the session + refresh it first;
                // only a genuinely dead refresh token skips re-pairing.
                try
                {
                    var creds = await _host!.Services.GetRequiredService<ICredentialStore>().LoadAsync();
                    if (creds?.Session?.RefreshToken is { Length: > 0 } refresh)
                    {
                        shopBackend.RestoreSession(creds.Session);
                        var refreshed = await shopBackend.RefreshAsync(refresh);
                        await PersistSessionAsync(refreshed);
                        Log.Information("Auto re-pair: refreshed the expired shopkeeper session — proceeding");
                    }
                    else
                    {
                        Log.Information("Auto re-pair skipped: no session and no refresh token on disk");
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    Log.Information("Auto re-pair skipped: the shopkeeper session and its refresh token are no longer valid ({Reason})", ex.Message);
                    return false;
                }
            }
            if (_host?.Services.GetService<IPrintShopBackend>() is not HttpPrintShopBackend printBackend)
            {
                return false;
            }

            Log.Warning("Device token was rejected by the backend — attempting automatic re-pairing with the shopkeeper session");

            // 1. Free the device slot: disable THIS machine's stale rows
            // (conservative pass — offline rows named like this PC only).
            try
            {
                var disabled = await PrintShopCompanion.Infrastructure.Backend.DeviceSlotRecovery.DisableOfflineRowsAsync(
                    shopBackend, Environment.MachineName);
                if (disabled > 0)
                    Log.Information("Auto re-pair: disabled {Count} stale offline row(s) named like this machine", disabled);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Auto re-pair: device list fetch failed (continuing — registration may still succeed)");
            }

            // 2. Mint a fresh device token with the shopkeeper session.
            // v0.7.21 (verified live 2026-11-29): the one-device plan blocks
            // registration with 403 ENTITLEMENT_REQUIRED while ANY enabled row
            // exists, and the stale row usually carries the name the shopkeeper
            // typed on the website — not this machine's name — so the pass-1
            // sweep often frees nothing. On entitlement failure, widen the sweep
            // to every OFFLINE row (online rows are never touched — they belong
            // to a live device) and retry once.
            PrintShopCompanion.Core.Models.DeviceToken token;
            try
            {
                token = await shopBackend.RegisterDeviceAsync(
                    Environment.MachineName,
                    os: "win32",
                    version: AppVersion.Short);
            }
            catch (PrintShopCompanion.Infrastructure.Backend.PrintShopApiException ex)
                when (ex.ErrorCode == "ENTITLEMENT_REQUIRED")
            {
                Log.Warning("Auto re-pair: the one-device plan still blocks registration (a differently-named row holds the slot) — disabling every OFFLINE device row and retrying once");
                var widened = await PrintShopCompanion.Infrastructure.Backend.DeviceSlotRecovery.DisableOfflineRowsAsync(
                    shopBackend, machineName: null);
                Log.Information("Auto re-pair: widened sweep disabled {Count} offline row(s)", widened);
                token = await shopBackend.RegisterDeviceAsync(
                    Environment.MachineName,
                    os: "win32",
                    version: AppVersion.Short);
                // A second ENTITLEMENT here means the blocking row is ONLINE —
                // another PC is actively paired. The generic failure log below
                // then carries the manual instructions (disable it on the
                // website's Printer Setup page, or upgrade the plan).
            }
            Log.Information("Auto re-pair: new device token minted (agent={AgentId})", token.AgentId);

            // 3. Validate against the backend + DPAPI-persist (production path).
            await printBackend.PairWithDeviceTokenAsync(token.Token);
            Log.Information("Auto re-pair succeeded — device re-paired and validated");
            return true;
        }
        catch (PrintShopCompanion.Infrastructure.Backend.PrintShopApiException ex)
            when (ex.ErrorCode == "ENTITLEMENT_REQUIRED")
        {
            Log.Warning(ex,
                "Auto re-pair failed — the device holding the slot is ONLINE (another PC is actively paired). Disable it on the website's Printer Setup page, or upgrade the plan, then restart PrintEXE.");
            return false;
        }
        catch (Exception ex)
        {
            Log.Warning(ex,
                "Auto re-pair failed — the device stays unpaired. Pair this PC again from the web dashboard's Printer Setup page (generate a pairing code or paste a new device token).");
            return false;
        }
    }

    /// <summary>
    /// v0.7.18 circuit breaker for 401 rejections DURING a running session
    /// (revoked token, backend DB reset, rotated-away credential). The old
    /// behavior — debug-log and retry forever — produced the endless 401
    /// loop. Now: stop the timers, clear the dead credential (which also
    /// silences the Socket.IO HTTP fallback poller via its IsAuthenticated
    /// guard and SyncEngine's device-token paths), and transition to
    /// DeviceRejected on the Device Link page (Phase 5: the account session
    /// is STILL VALID — the user Re-links from State E without re-entering
    /// their password; the session + local queue are preserved).
    /// </summary>
    private void HandleDeviceCredentialRejected(Exception ex, string source)
    {
        // Unified device control (Incident C closure): stop ALL non-essential
        // cloud work — PrinterSyncService/SyncEngine consult this gate.
        try
        {
            _host?.Services.GetRequiredService<PrintShopCompanion.Core.Services.CloudWorkGate>()
                .Trip("device-credential-rejected");
        }
        catch { /* the gate is best-effort; the breaker itself already ran */ }

        if (System.Threading.Interlocked.Exchange(ref _credentialRejectionHandled, 1) == 1) return;
        Log.Warning(ex,
            "Device credential REJECTED by backend ({Source}) — circuit breaker: stopping heartbeat + command poll, clearing device credential, transitioning to DeviceRejected",
            source);

        _ = StopCloudActivityAsync();

        _ = Task.Run(async () =>
        {
            try
            {
                var backend = _host?.Services.GetService<IPrintShopBackend>();
                if (backend is not null) await backend.RevokeDeviceAsync();
                Log.Information("Rejected device credential cleared from local storage");
            }
            catch (Exception e) { Log.Warning(e, "Failed to clear rejected credential (non-fatal)"); }

            try
            {
                Dispatcher.Invoke(() =>
                {
                    try
                    {
                        var linkState = _host?.Services.GetService<PrintShopCompanion.Infrastructure.Linking.DeviceLinkState>();
                        linkState?.Transition(PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.DeviceRejected,
                            message: "This device was rejected by the server. Use Re-link to recover.");
                        var nav = _host?.Services.GetService<INavigationService>();
                        nav?.NavigateTo("DeviceLink");
                    }
                    catch (Exception e) { Log.Warning(e, "Navigation to DeviceLink after credential rejection failed"); }
                });
            }
            catch { /* shutting down */ }
        });
    }

    /// <summary>
    /// v0.7.18 circuit breaker for 403 DEVICE_DISABLED mid-session: the
    /// shopkeeper (or admin) suspended this PC from the dashboard. Per the
    /// v1 contract the credential is KEPT (re-enabling restores the device)
    /// but all polling stops — no 403 spam. The Login screen explains why.
    /// </summary>
    private void HandleDeviceDisabled(DeviceDisabledException ex, string source)
    {
        // Unified device control (Incident C closure): same gate for the
        // disabled verdict (403 DEVICE_DISABLED) — cloud work stops until
        // the device is re-enabled (the 60s watch clears the gate on success).
        try
        {
            _host?.Services.GetRequiredService<PrintShopCompanion.Core.Services.CloudWorkGate>()
                .Trip("device-disabled");
        }
        catch { /* best-effort */ }

        if (System.Threading.Interlocked.Exchange(ref _credentialRejectionHandled, 1) == 1) return;
        Log.Warning(ex,
            "Device DISABLED by the shop administrator ({Source}) — stopping heartbeat + command poll. The credential is kept; ask the shopkeeper to re-enable this device from /shop/devices.",
            source);

        _ = StopCloudActivityAsync();

        // Phase 2 (integration program): probe once a minute until the
        // shopkeeper re-enables the device, then resume the full cloud
        // connection automatically (no restart / re-login needed).
        StartDisabledRecoveryWatch();

        try
        {
            Dispatcher.Invoke(() =>
            {
                try
                {
                    // Device-linking program (Phase 5): the account session is
                    // STILL VALID — transition to DeviceDisabled on the Device
                    // Link page (State E) so the user sees the disabled message
                    // + admin recovery instructions without re-entering their
                    // password. The disabled-recovery watch will transition back
                    // to Linked + Overview when the admin re-enables the device.
                    var linkState = _host?.Services.GetService<PrintShopCompanion.Infrastructure.Linking.DeviceLinkState>();
                    linkState?.Transition(PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.DeviceDisabled,
                        message: "This device was disabled by the shopkeeper. Ask them to re-enable it from /shop/devices.");
                    var nav = _host?.Services.GetService<INavigationService>();
                    nav?.NavigateTo("DeviceLink");
                }
                catch (Exception e) { Log.Warning(e, "Navigation to DeviceLink after device-disable failed"); }
            });
        }
        catch { /* shutting down */ }
    }

    /// <summary>v0.7.18 / Phase 2: dispose the cloud timers (heartbeat,
    /// command poll) and the disabled-recovery watch. Does NOT touch the
    /// realtime client — call <see cref="StopCloudActivityAsync"/> for the
    /// full stop (breakers + OnExit) or <see cref="StartCloudRuntimeAsync"/>
    /// for a timers-only reset before a restart.</summary>
    private void DisposeCloudTimers()
    {
        try { _heartbeatTimer?.Dispose(); } catch { }
        _heartbeatTimer = null;
        try { _commandPollTimer?.Dispose(); } catch { }
        _commandPollTimer = null;
        try { _disabledRecoveryTimer?.Dispose(); } catch { }
        _disabledRecoveryTimer = null;
    }

    /// <summary>Phase 3 (integration program): on system RESUME from sleep,
    /// force a clean socket reconnect — a post-sleep socket is often half-dead
    /// and the engine's backoff can take up to 30s to notice.</summary>
    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode != Microsoft.Win32.PowerModes.Resume) return;
        Log.Information("System resumed from sleep — forcing immediate realtime reconnect");
        _ = Task.Run(async () =>
        {
            try
            {
                if (_realtimeClient is not null) await _realtimeClient.ForceReconnectAsync();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Post-resume reconnect failed (the reconnect backoff will retry)");
            }
        });
    }

    /// <summary>Phase 2 (integration program): stop ALL cloud activity — the
    /// timers AND the realtime client (socket + REST job poller). Used by both
    /// circuit breakers. A revoked/disabled device must stop LISTENING too, or
    /// the socket's infinite reconnect + the 2s poller keep hammering the
    /// backend with 401/403s forever.</summary>
    private async Task StopCloudActivityAsync()
    {
        DisposeCloudTimers();
        await StopRealtimeClientSafeAsync();
    }

    private async Task StopRealtimeClientSafeAsync()
    {
        try
        {
            if (_realtimeClient is not null)
            {
                await _realtimeClient.StopAsync();
                Log.Information("Realtime client stopped (socket + REST job poller)");
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Realtime client stop failed (non-fatal)");
        }
    }

    /// <summary>
    /// Phase 2 (integration program): while disabled, probe the backend with
    /// a heartbeat once a minute. The moment it succeeds, the shopkeeper has
    /// re-enabled the device — resume the full cloud connection (realtime +
    /// timers). A 401 during the watch escalates to the full
    /// credential-rejected breaker (revoked while paused).
    /// </summary>
    private void StartDisabledRecoveryWatch()
    {
        try { _disabledRecoveryTimer?.Dispose(); } catch { }
        _disabledRecoveryTimer = new System.Threading.Timer(
            async _ =>
            {
                try
                {
                    if (_host is null) return;
                    var backend = _host.Services.GetRequiredService<IPrintShopBackend>();
                    await backend.HeartbeatAsync(_appCts.Token);
                    Log.Information("Device re-enabled by the shopkeeper — resuming cloud connection");
                    try { _disabledRecoveryTimer?.Dispose(); } catch { }
                    _disabledRecoveryTimer = null;
                    // Re-arm the breaker for the resumed session, then restart
                    // realtime + timers. (HandleDeviceDisabled can trip again.)
                    _credentialRejectionHandled = 0;
                    // Device-linking program (Phase 5): transition back to Linked
                    // + navigate to Overview so the user sees the restored
                    // connection. Best-effort status fetch (non-fatal on network).
                    try
                    {
                        var linkState = _host.Services.GetRequiredService<PrintShopCompanion.Infrastructure.Linking.DeviceLinkState>();
                        PrintShopCompanion.Core.Models.DeviceLinkStatus? status = null;
                        try { status = await (_host.Services.GetRequiredService<IPrintShopBackend>() as HttpPrintShopBackend)?.GetAgentStatusAsync(); }
                        catch (Exception sEx) when (sEx is HttpRequestException or TaskCanceledException) { /* non-fatal */ }
                        linkState.Transition(PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.Linked, status: status, message: null);
                        Dispatcher.Invoke(() =>
                        {
                            try { _host.Services.GetRequiredService<INavigationService>().NavigateTo("Overview"); }
                            catch (Exception nEx) { Log.Warning(nEx, "Navigation to Overview after re-enable failed"); }
                        });
                    }
                    catch (Exception lEx) { Log.Warning(lEx, "DeviceLinkState transition on re-enable failed (non-fatal)"); }
                    await StartCloudRuntimeAsync();
                }
                catch (OperationCanceledException) { }
                catch (DeviceDisabledException)
                {
                    // Still disabled — keep waiting (one probe/min, no 403 spam).
                }
                catch (DeviceTokenRejectedException ex)
                {
                    HandleDeviceCredentialRejected(ex, "disabled-recovery heartbeat");
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "Disabled-recovery heartbeat failed (will retry in 60s)");
                }
            },
            null,
            dueTime: TimeSpan.FromSeconds(60),
            period: TimeSpan.FromSeconds(60));
        Log.Information("Disabled-recovery watch started (heartbeat probe every 60s until the device is re-enabled)");
    }

    /// <summary>
    /// Unified device control (target-state extensions): the observers that
    /// drive the three NEW <see cref="DeviceLinkPhase"/> states.
    /// <list type="bullet">
    /// <item><b>Offline</b> — SyncEngine.OnlineStatusChanged feeds
    ///   DeviceLinkState.NoteCloudConnectivity; a 60s evaluation timer
    ///   promotes an outage that outlasts the offline window (2 minutes,
    ///   well past the server's own 90s presence cutoff) from
    ///   Reconnecting/NetworkUnavailable to Offline (local-only operation).
    ///   A restored connection returns Offline → Linked.</item>
    /// <item><b>RecoveryRequired</b> — DatabaseRecoveryState.StatusChanged
    ///   (Degraded/StorageFailing/Recovered) transitions the link state so
    ///   the shopkeeper sees the local queue DB was quarantined/reset.
    ///   Auth/rejection verdicts are never overridden.</item>
    /// </list>
    /// (Updating is wired in MainWindow's update-banner state handler.)
    /// </summary>
    private void WireDeviceStateObservers()
    {
        try
        {
            var linkState = _host.Services.GetRequiredService<PrintShopCompanion.Infrastructure.Linking.DeviceLinkState>();

            // ── Offline vs Reconnecting ──
            var sync = _host.Services.GetRequiredService<SyncEngine>();
            sync.OnlineStatusChanged += online =>
                linkState.NoteCloudConnectivity(online);
            _offlineEvalTimer = new System.Threading.Timer(
                _ => linkState.EvaluateOfflineTransition(TimeSpan.FromMinutes(2)),
                null, dueTime: TimeSpan.FromSeconds(60), period: TimeSpan.FromSeconds(60));
            Log.Information("Device-state observers wired (offline evaluation every 60s)");

            // ── RecoveryRequired ──
            var recovery = _host.Services.GetRequiredService<PrintShopCompanion.Infrastructure.Queue.DatabaseRecoveryState>();
            recovery.StatusChanged += status =>
            {
                if (status is PrintShopCompanion.Infrastructure.Queue.RecoveryStatus.Degraded
                    or PrintShopCompanion.Infrastructure.Queue.RecoveryStatus.StorageFailing
                    or PrintShopCompanion.Infrastructure.Queue.RecoveryStatus.Recovered)
                {
                    // Never override an auth verdict (T-series invariant).
                    if (linkState.State is PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.DeviceRejected
                        or PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.DeviceDisabled) return;
                    linkState.Transition(
                        PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.RecoveryRequired,
                        message: status == PrintShopCompanion.Infrastructure.Queue.RecoveryStatus.Recovered
                            ? "Local queue database recovered after corruption (a fresh queue was created; the quarantined copy is in the logs)"
                            : $"Local queue database is {status.ToString().ToLowerInvariant()} — diagnostics shows details; printing continues");
                    Log.Warning("DeviceLinkState → RecoveryRequired (queue DB status: {Status}, quarantine: {Path})",
                        status, recovery.LastQuarantinedPath ?? "(none)");
                }
                else if (status == PrintShopCompanion.Infrastructure.Queue.RecoveryStatus.Healthy
                         && linkState.IsRecoveryRequired)
                {
                    linkState.Transition(
                        PrintShopCompanion.Infrastructure.Linking.DeviceLinkPhase.Linked,
                        message: "Local queue database healthy again");
                }
            };
        }
        catch (Exception ex)
        {
            // Observers are best-effort UX surfacing — never block startup.
            Log.Warning(ex, "Device-state observers failed to wire (non-fatal)");
        }
    }

    private System.Threading.Timer? _offlineEvalTimer;

    /// <summary>
    /// Unified device control (request_application_restart, ADR-14.4): exit
    /// this instance and relaunch it via a DETACHED helper process that first
    /// waits for OUR pid to exit — the single-instance mutex and file locks
    /// only release on process exit, so the relaunch must not race the
    /// shutdown. Runs through the normal <see cref="Shutdown"/> path so
    /// <see cref="OnExit"/> stops the host, cancels background work, and
    /// flushes logs exactly like a manual close. Callers must have verified
    /// <see cref="JobProcessor.IsProcessing"/> is false (no print in flight).
    /// </summary>
    private void RestartApplicationSafely()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is not null)
            {
                var pid = Environment.ProcessId;
                // Wait-Process is deterministic (unlike a fixed sleep): the
                // helper blocks until our pid is gone, THEN starts the new
                // instance. -ErrorAction SilentlyContinue covers the race
                // where we exit before the helper attaches.
                var script =
                    "Wait-Process -Id " + pid + " -ErrorAction SilentlyContinue; " +
                    "Start-Process -FilePath '" + exe.Replace("'", "''") + "'";
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -Command \"" + script + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                Log.Information("Safe restart: relaunch helper spawned (waits for pid {Pid}); shutting down", pid);
            }
            else
            {
                Log.Warning("Safe restart: Environment.ProcessPath unavailable — exiting without relaunch");
            }
        }
        catch (Exception ex)
        {
            // NEVER a fake success: if the helper could not be spawned we
            // still exit (the command's result was already reported as
            // scheduled), and the log records the relaunch failure honestly.
            Log.Error(ex, "Safe restart: failed to spawn the relaunch helper — exiting anyway");
        }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Information("=== Shutdown starting ===");

        // 1. Release mutex FIRST so another instance can launch immediately
        //    while we clean up in the background.
        try { _singleInstance?.Dispose(); Log.Information("Mutex released"); } catch { }

        // 1b. Detach the system power-mode hook (SystemEvents would otherwise
        //     keep the process referenced).
        try { Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }

        // 2. Signal ALL background work to stop
        try { _appCts?.Cancel(); Log.Information("Cancellation requested"); } catch { }

        // 2b. Dispose the v1 cloud-connection timers (heartbeat + command
        //     poll) and stop the realtime client (socket + REST job poller).
        // Disposing after Cancel so an in-flight tick doesn't fire after dispose.
        try { _heartbeatTimer?.Dispose(); _heartbeatTimer = null; } catch { }
        try { _commandPollTimer?.Dispose(); _commandPollTimer = null; } catch { }
        try { _disabledRecoveryTimer?.Dispose(); _disabledRecoveryTimer = null; } catch { }
        try { _realtimeClient?.StopAsync().Wait(TimeSpan.FromSeconds(2)); } catch { }

        // 3. Wait for the background startup task + update check task with a
        //    BOUNDED total shutdown of 5 seconds. We don't want a hung task
        //    to keep the process alive forever, but we also don't want to
        //    cut off a SQLite write mid-flight.
        var shutdownDeadline = TimeSpan.FromSeconds(5);
        try
        {
            var tasks = new List<Task>();
            if (_startupTask is not null) tasks.Add(_startupTask);
            if (_updateCheckTask is not null) tasks.Add(_updateCheckTask);

            if (tasks.Count > 0)
            {
                var allTask = Task.WhenAll(tasks);
                var winner = Task.WhenAny(allTask, Task.Delay(shutdownDeadline)).Result;
                if (winner != allTask)
                    Log.Warning("Background tasks did not finish within {Seconds}s — proceeding with shutdown",
                        shutdownDeadline.TotalSeconds);
                else
                    Log.Information("Background tasks finished cleanly");
            }
        }
        catch (Exception ex) { Log.Warning(ex, "Background task wait failed (non-fatal)"); }

        // 4. Stop the JobProcessor and SyncEngine (now they should already
        //    be cancelled via the shared token; this call disposes their CTSes).
        if (_host != null)
        {
            try
            {
                var proc = _host.Services.GetRequiredService<JobProcessor>();
                proc.StopAsync().Wait(TimeSpan.FromSeconds(2));
            }
            catch { }

            try
            {
                var sync = _host.Services.GetRequiredService<SyncEngine>();
                sync.StopAsync().Wait(TimeSpan.FromSeconds(2));
            }
            catch { }

            // v0.5: Stop the FileRetentionManager (dispose its timer).
            try
            {
                var retention = _host.Services.GetRequiredService<FileRetentionManager>();
                retention.StopAsync().Wait(TimeSpan.FromSeconds(2));
            }
            catch { }

            // 5. Stop and dispose the DI host.
            try { _host.StopAsync(TimeSpan.FromSeconds(2)).Wait(); _host.Dispose(); }
            catch { }
        }

        // 6. Dispose the shared CTS.
        try { _appCts?.Dispose(); } catch { }

        // 7. Hide the tray icon.
        try { _tray?.Hide(); } catch { }

        Log.Information("=== Shutdown complete ===");
        Log.CloseAndFlush();
        base.OnExit(e);

        // 8. Final safety net: if the process is still alive 3 seconds after
        //    OnExit returns (because some background thread is hung), force
        //    the process to exit. This is the LAST line of defense against
        //    the "cannot reopen after closing" bug — if the process is still
        //    alive, the single-instance mutex stays held and the user can't
        //    reopen. A forced Environment.Exit() releases all OS resources
        //    including the mutex.
        //
        //    We schedule the kill on a background thread so the current
        //    thread can finish flushing the log file before the process dies.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            // If we're still alive, something is hung. Force exit.
            try
            {
                System.Diagnostics.Process.GetCurrentProcess().Kill();
            }
            catch { }
        });
    }

    private static void RegisterAutoStart()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Windows", "Start Menu", "Programs", StartupDirSuffix);
            Directory.CreateDirectory(dir);
            var exe = Environment.ProcessPath;
            if (exe == null) return;
            var lnk = Path.Combine(dir, "PrintShop Companion.lnk");
            CreateShortcutInProcess(lnk, exe);
            if (File.Exists(lnk)) return;
            // Phase 10.2 (run 46153782748 evidence): the powershell child
            // previously got only a 3 s wait - under a cold standard-user
            // logon token it needs longer, so autostart SILENTLY failed
            // (lnk created after the caller checked). In-process COM above
            // is deterministic; the spawned powershell remains as a
            // fallback with a bounded verification wait.
            var script = $"$s=(New-Object -ComObject WScript.Shell).CreateShortcut(\"{lnk}\");$s.TargetPath=\"{exe}\";$s.Save()";
            System.Diagnostics.Process.Start("powershell.exe", $"-NoProfile -Command \"{script}\"")?.WaitForExit(15000);
        }
        catch { }
    }

    private const string StartupDirSuffix = "Startup";

    private static void CreateShortcutInProcess(string lnkPath, string targetExe)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) return;
        object shell = Activator.CreateInstance(shellType);
        try
        {
            var shortcut = shellType.InvokeMember("CreateShortcut",
                System.Reflection.BindingFlags.InvokeMethod, null, shell, new[] { lnkPath });
            try
            {
                shortcut.GetType().InvokeMember("TargetPath",
                    System.Reflection.BindingFlags.SetProperty, null, shortcut, new[] { targetExe });
                shortcut.GetType().InvokeMember("Save",
                    System.Reflection.BindingFlags.InvokeMethod, null, shortcut, null);
            }
            finally { System.Runtime.InteropServices.Marshal.ReleaseComObject(shortcut); }
        }
        finally { System.Runtime.InteropServices.Marshal.ReleaseComObject(shell); }
    }

    private static void UnregisterAutoStart()
    {
        try
        {
            var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Windows", "Start Menu", "Programs", "Startup", "PrintShop Companion.lnk");
            if (File.Exists(p)) File.Delete(p);
        }
        catch { }
    }
}
