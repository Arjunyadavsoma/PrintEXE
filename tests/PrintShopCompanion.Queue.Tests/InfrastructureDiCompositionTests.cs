namespace PrintShopCompanion.Queue.Tests;

using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure;
using PrintShopCompanion.Infrastructure.Commands;
using PrintShopCompanion.Infrastructure.Connection;
using PrintShopCompanion.Infrastructure.Diagnostics;
using PrintShopCompanion.Infrastructure.Printers;
using PrintShopCompanion.Infrastructure.Queue;
using PrintShopCompanion.Infrastructure.Storage;
using Xunit;

/// <summary>
/// DI composition smoke tests of the v2.0 module.
///
/// <para>Lineage: the v0.7.3 incident — a refactor registered SqliteJobQueue
/// only as IJobQueue while consumers took the CONCRETE type; the resolution
/// failure was swallowed as a non-fatal warning, so the app looked healthy
/// while the connection stack NEVER started and the backend marked the
/// device offline 30 s after every launch. These tests build the REAL
/// service collection (storage redirected into a temp directory) and
/// resolve the exact services the v2.0 connection stack needs.</para>
///
/// <para>Compile-time WINDOWS gate (kept from the previous generation): the
/// FULL composition — SqliteJobQueue (SQLCipher key generation needs DPAPI),
/// CommandExecutor (needs IPrinterService → WindowsPrinterService) — exists
/// only in the net10.0-windows TFM. The neutral TFM keeps the always-green
/// subset; a runtime OS guard was proven wrong in v0.7.5 CI (it evaluates
/// the host, not the TFM).</para>
/// </summary>
public class InfrastructureDiCompositionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "printexe-di-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private StorageOptions HermeticStorage() => new()
    {
        QueueDbPath = Path.Combine(_root, "Queue", "printqueue.db"),
        DeviceTokenPath = Path.Combine(_root, "Security", "device.dat"),
        LogDir = Path.Combine(_root, "logs"),
    };

    private ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        // BindConfiguration inside the module needs an IConfiguration.
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddOptions();
        services.AddOptions<StorageOptions>().Configure(o =>
        {
            var hermetic = HermeticStorage();
            o.QueueDbPath = hermetic.QueueDbPath;
            o.DeviceTokenPath = hermetic.DeviceTokenPath;
            o.LogDir = hermetic.LogDir;
        });
        services.AddOptions<BackendOptions>().Configure(o => o.BaseUrl = "https://printelyx.cc.cd");
        services.AddOptions<PrinterOptions>().Configure(o => o.SelectedPrinter = null);
        services.AddPrintShopCompanionInfrastructure();
        var provider = services.BuildServiceProvider();
        // Force the layout to the hermetic root BEFORE anything touches disk.
        provider.GetRequiredService<LocalStorageLayout>();
        return provider;
    }

    [Fact]
    public void Cloud_client_and_journal_resolve_on_every_tfm()
    {
        // Neutral-TFM-safe subset: no SqliteJobQueue (DPAPI key), no
        // CommandExecutor (needs IPrinterService).
        using var provider = BuildProvider();
        provider.GetRequiredService<ICloudClient>().Should().NotBeNull();
        provider.GetRequiredService<CloudRealtime>().Should().NotBeNull();
        provider.GetRequiredService<CommandJournal>().Should().NotBeNull();
    }

#if WINDOWS
    [Fact]
    public void Concrete_queue_type_resolves_alongside_the_interface()
    {
        using var provider = BuildProvider();
        var concrete = provider.GetRequiredService<SqliteJobQueue>();
        var viaInterface = provider.GetRequiredService<IJobQueue>();
        viaInterface.Should().BeSameAs(concrete, "the interface maps to the SAME singleton (the v0.7.3 incident)");
    }

    [Fact]
    public void Full_connection_stack_resolves()
    {
        using var provider = BuildProvider();
        provider.GetRequiredService<CommandExecutor>().Should().NotBeNull();
        provider.GetRequiredService<CloudLink>().Should().NotBeNull();
        provider.GetRequiredService<PairingService>().Should().NotBeNull();
        provider.GetRequiredService<DiagnosticsService>().Should().NotBeNull();
    }

    [Fact]
    public void JobProcessor_resolves_as_both_classes()
    {
        using var provider = BuildProvider();
        var processor = provider.GetRequiredService<JobProcessor>();
        provider.GetRequiredService<IQueueController>().Should().BeSameAs(processor);
    }
#endif
}
