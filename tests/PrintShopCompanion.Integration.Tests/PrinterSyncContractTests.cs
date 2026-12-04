namespace PrintShopCompanion.Integration.Tests;

using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Infrastructure.Storage;
using PrintShopCompanion.Core.Services;
using Xunit;

/// <summary>
/// Wire-level contract tests for the two Phase-12 integrations, against the
/// HTTP fake that mirrors the SaaS routes:
/// <list type="number">
/// <item>POST /shop/printers/sync sends the exact §4.4 JSON field names and is
/// authenticated with the device token (this feed is what unlocks dispatch).</item>
/// <item>POST /agents/jobs/{id}/status carries the §6.5 <c>attempt</c>
/// idempotency key.</item>
/// </list>
/// </summary>
public class PrinterSyncContractTests : IDisposable
{
    /// <summary>Per-test shared auth state (2026-12-04 fix): all backend
    /// instances constructed in this test share one state, mirroring DI.</summary>
    private readonly AuthSessionState _authState = new();

    private readonly string _root;
    private readonly FakePrintelyxBackend _backend = new();
    private readonly HttpPrintShopBackend _client;

    public PrinterSyncContractTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "printex-psync-" + Guid.NewGuid().ToString("N")[..8]);
        var layout = new LocalStorageLayout(
            Options.Create(new StorageOptions
            {
                DeviceTokenPath = Path.Combine(_root, "Security", "device-token.dat")
            }),
            rootOverride: _root);
        _client = new HttpPrintShopBackend(
            new HttpClient { BaseAddress = new Uri(_backend.BaseUrl) },
            new StubMonitor(new BackendOptions { BaseUrl = _backend.BaseUrl }),
            NullLogger<HttpPrintShopBackend>.Instance,
            _authState,
            layout);
    }

    [Fact]
    public async Task Printer_sync_sends_the_guide_44_field_names()
    {
        await _client.PairWithDeviceTokenAsync(FakePrintelyxBackend.ValidDeviceToken);

        await _client.SyncPrintersAsync([
            new PrinterInventoryEntry
            {
                SystemName = "HP LaserJet Pro M404",
                DisplayName = "Front counter HP",
                SupportsColor = false,
                SupportsDuplex = true,
                PaperSizes = ["a4"],
                Paths = [new PrinterPathReport
                {
                    Kind = "WINDOWS_QUEUE",
                    Uri = "windows:HP_LaserJet_Pro_M404",
                    Status = "online",
                }],
            },
        ]);

        var raw = Assert.Single(_backend.PrinterSyncBodies);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("printers", out var printers));
        var printer = Assert.Single(printers.EnumerateArray());
        // §4.4 field names, exactly:
        Assert.Equal("HP LaserJet Pro M404", printer.GetProperty("systemName").GetString());
        Assert.Equal("Front counter HP", printer.GetProperty("displayName").GetString());
        Assert.Equal(false, printer.GetProperty("supportsColor").GetBoolean());
        Assert.Equal(true, printer.GetProperty("supportsDuplex").GetBoolean());
        Assert.Equal("a4", printer.GetProperty("paperSizes")[0].GetString());
        var path = Assert.Single(printer.GetProperty("paths").EnumerateArray());
        Assert.Equal("WINDOWS_QUEUE", path.GetProperty("kind").GetString());
        Assert.Equal("windows:HP_LaserJet_Pro_M404", path.GetProperty("uri").GetString());
        Assert.Equal("online", path.GetProperty("status").GetString());
        Assert.True(path.TryGetProperty("capabilities", out var caps));
        Assert.Equal(JsonValueKind.Object, caps.ValueKind);
    }

    [Fact]
    public async Task Printer_sync_requires_authentication()
    {
        // Not paired → local guard fires before any HTTP call is made.
        await Assert.ThrowsAnyAsync<Exception>(() => _client.SyncPrintersAsync(
            [new PrinterInventoryEntry { SystemName = "x", Paths = [] }]));
        Assert.Empty(_backend.PrinterSyncBodies);
    }

    [Fact]
    public async Task Status_reports_carry_the_attempt_idempotency_key()
    {
        await _client.PairWithDeviceTokenAsync(FakePrintelyxBackend.ValidDeviceToken);
        var jobs = await _client.FetchPendingJobsAsync();
        var job = Assert.Single(jobs);

        var claim = await _client.ReportJobStatusAsync(job.JobId, "printing", "HP Test", errorMessage: null, attempt: 1);
        Assert.True(claim.Applied);

        var captured = Assert.Single(_backend.StatusAttempts);
        Assert.Equal(job.JobId, captured.JobId);
        Assert.Equal(1, captured.Attempt);
    }

    [Fact]
    public async Task Status_reports_without_attempt_still_work()
    {
        await _client.PairWithDeviceTokenAsync(FakePrintelyxBackend.ValidDeviceToken);
        var jobs = await _client.FetchPendingJobsAsync();
        var job = Assert.Single(jobs);

        await _client.ReportJobStatusAsync(job.JobId, "printing", null, errorMessage: null);
        var captured = Assert.Single(_backend.StatusAttempts);
        Assert.Null(captured.Attempt);
    }

    public void Dispose()
    {
        _client.Dispose();
        _backend.Dispose();
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed class StubMonitor : IOptionsMonitor<BackendOptions>
    {
        private readonly BackendOptions _value;
        public StubMonitor(BackendOptions value) => _value = value;
        public BackendOptions CurrentValue => _value;
        public BackendOptions Get(string? name) => _value;
        public IDisposable? OnChange(Action<BackendOptions?, string?> listener) => null;
    }
}
