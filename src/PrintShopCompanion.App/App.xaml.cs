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

        // 2. Configuration.
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
            .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true)
            .Build();

        // 3. Logging (redacted; the layout needs the options, so bind Storage first).
        var storageOptions = configuration.GetSection(StorageOptions.SectionName).Get<StorageOptions>() ?? new StorageOptions();
        var logDir = string.IsNullOrWhiteSpace(storageOptions.LogDir)
            ? Path.Combine(AppContext.BaseDirectory, "logs")
            : storageOptions.LogDir!;
        Directory.CreateDirectory(logDir);
        var logConfig = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.FromLogContext()
            .Enrich.With(new Infrastructure.Logging.DeviceTokenRedactor())
            .WriteTo.File(
                Path.Combine(logDir, "printexe-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14);
        if (OperatingSystem.IsWindows())
            logConfig.WriteTo.EventLog("PrintEXE", restrictedToMinimumLevel: LogEventLevel.Warning);
        Log.Logger = logConfig.CreateLogger();
        Log.Information("PrintEXE v{Version} starting ({Os})", AppVersion.Short, Environment.OSVersion.ToString());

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

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error(args.Exception, "Unhandled UI exception");
            args.Handled = true; // degraded, never dead
        };

        try
        {
            StartAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "PrintEXE failed to start");
            MessageBox.Show(
                "PrintEXE could not start. The logs are in the logs folder next to the app.",
                "PrintEXE", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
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
        window.Show();

        // A pairing URI that launched (or was forwarded to) this instance.
        ConsumePendingPairingUri();

        // The forwarded-activation path: when a second launch hands us its
        // args, this event fires on the already-running instance.
        Activated += (_, _) => ConsumePendingPairingUri();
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

        // Reverse order of start; each stop is bounded (3 s) and KEEPS its
        // references if the work is still running (PR #6 shutdown safety).
        try { _link?.StopAsync(CancellationToken.None).GetAwaiter().GetResult(); } catch (Exception ex) { Log.Warning(ex, "CloudLink stop failed"); }
        try { _processor?.StopAsync(CancellationToken.None).GetAwaiter().GetResult(); } catch (Exception ex) { Log.Warning(ex, "JobProcessor stop failed"); }
        try { _spoolerWatcher?.Dispose(); } catch { /* best effort */ }
        try { _tray?.Dispose(); } catch { /* best effort */ }

        _lifetime.Dispose();
        _provider.Dispose();
        _singleInstance.Dispose();
        Log.CloseAndFlush();
        base.OnExit(e);
    }
}

/// <summary>Small static facade over UriActivator for App.xaml.cs readability.</summary>
internal static class AppServicesExtensions
{
    public static bool UriActivator_TryConsume(this IServiceProvider _, out Services.UriActivator.PendingPairingRequest request)
        => Services.UriActivator.TryConsumePendingPairingRequest(out request!);
}
