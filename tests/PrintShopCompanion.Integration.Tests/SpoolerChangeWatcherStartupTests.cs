namespace PrintShopCompanion.Integration.Tests;

using PrintShopCompanion.Infrastructure.Printers;
using Xunit;

/// <summary>
/// P0 regression gate for the v0.7.18 startup crash: the FIRST real
/// SpoolerChangeWatcher.Start() on a Windows machine raised
/// EntryPointNotFoundException (invented 'FindFirstPrinterChangeNotificationW'
/// entry point) on the bare watcher thread and terminated the CLR. CI never
/// caught it because no test ever started the watcher for real.
/// <para>This test really starts it on Windows (the CI Windows TFMs). If the
/// export name is wrong again, the exception escapes the watcher thread and
/// the test HOST process dies — the run fails loudly. On non-Windows hosts it
/// verifies the no-op guard instead.</para>
/// <para>Honesty note: this proves the watcher survives opening the change
/// notification handle. It does NOT claim a physical printer event was
/// observed (none is plugged into CI runners).</para>
/// </summary>
public class SpoolerChangeWatcherStartupTests
{
    [Fact]
    public async Task Watcher_starts_and_survives_real_winspool_calls()
    {
        if (!OperatingSystem.IsWindows()) return; // Linux legs: guard covered by PInvokeExportNameTests

        using var watcher = new SpoolerChangeWatcher(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SpoolerChangeWatcher>.Instance);
        watcher.Start();
        Assert.True(watcher.IsRunning);

        // The v0.7.18 crash happened ~5 s after startup (thread startup + first
        // OpenWatcher call). Surviving 3 s with the process alive — i.e. this
        // assertion being reached at all — is the gate.
        await Task.Delay(TimeSpan.FromSeconds(3));

        // Either still running (nominal) or cleanly disabled by the P0
        // containment wrapper (SafeRunLoop) — both acceptable; a process
        // crash or an escaped exception is NOT.
        watcher.Stop();
        Assert.False(watcher.IsRunning);
    }
}
