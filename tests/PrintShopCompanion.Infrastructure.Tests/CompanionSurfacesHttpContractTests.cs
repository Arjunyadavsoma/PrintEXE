namespace PrintShopCompanion.Infrastructure.Tests;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Infrastructure.Storage;
using Xunit;

/// <summary>
/// Unified-shopkeeper M2/M4 wire-contract tests: the two companion read
/// surfaces the Windows Notifications + Devices screens consume —
/// <see cref="IPrintShopBackend.GetNotificationsAsync"/> and
/// <see cref="IPrintShopBackend.GetShopDevicesAsync"/> — against the REAL
/// FakeLinkServer implementing the production SaaS contract (envelope,
/// error codes, 401/403 classification). Complements the SaaS-side route
/// tests (printshop-saas notifications-surface / companion-devices) by
/// asserting the CLIENT's parsing and error mapping.
/// <para>Also covers <see cref="DeviceNotification.Describe"/> — the
/// plain-language description builder shared by the Windows list rows.</para>
/// </summary>
public sealed class CompanionSurfacesHttpContractTests : IDisposable
{
    private readonly FakeLinkServer _server = new();
    private readonly string _root;
    private readonly HttpShopBackend _shop;
    private readonly HttpPrintShopBackend _print;

    public CompanionSurfacesHttpContractTests()
    {
        _server.StartAsync().GetAwaiter().GetResult();
        _root = Path.Combine(Path.GetTempPath(), "psh-comp-surfaces-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        _shop = new HttpShopBackend(
            new HttpClient(),
            new StubOptionsMonitor<BackendOptions>(new BackendOptions { BaseUrl = _server.BaseUrl }),
            NullLogger<HttpShopBackend>.Instance);
        _print = new HttpPrintShopBackend(
            new HttpClient(),
            new StubOptionsMonitor<BackendOptions>(new BackendOptions { BaseUrl = _server.BaseUrl }),
            NullLogger<HttpPrintShopBackend>.Instance,
            layout: new LocalStorageLayout(
                Options.Create(new StorageOptions
                {
                    DeviceTokenPath = Path.Combine(_root, "Security", "device.dat"),
                }),
                legacyRootOverride: Path.Combine(_root, "legacy"),
                rootOverride: _root),
            printerOpts: null);
    }

    public void Dispose()
    {
        _shop.Dispose();
        _print.Dispose();
        _server.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>Sign in + register + pair the print backend. Returns the agent row.</summary>
    private async Task<FakeLinkServer.AgentRow> PairDeviceAsync(string name, string machineId)
    {
        await _shop.LoginAsync(FakeLinkServer.TestEmail, FakeLinkServer.TestPassword);
        var token = await _shop.RegisterDeviceForLinkAsync(
            name, machineId: machineId, platform: "windows", appVersion: "1.0.3");
        await _print.PairWithDeviceTokenAsync(token.Token);
        return new FakeLinkServer.AgentRow(
            token.AgentId, token.Token, machineId, name, true,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    }

    // ── GetNotificationsAsync ────────────────────────────────────────

    [Fact]
    public async Task GetNotificationsAsync_maps_the_wire_rows_and_unread_count()
    {
        var agent = await PairDeviceAsync("Front PC", "machine-notif-001");
        _server.AddNotification(
            "n-1", "new_order", "order-42",
            new { totalPaise = 12500, files = 2, orderNumber = "1042", urgent = true },
            readAt: null, createdAt: DateTimeOffset.UtcNow.AddMinutes(-1));
        _server.AddNotification(
            "n-2", "payment_submitted", "order-42",
            new { amountPaise = 12500, method = "counter_upi", utr = "UTR123" },
            readAt: DateTimeOffset.UtcNow.AddMinutes(-2), createdAt: DateTimeOffset.UtcNow.AddMinutes(-5));

        var result = await _print.GetNotificationsAsync();

        Assert.Equal(2, result.Notifications.Count);
        Assert.Equal(1, result.UnreadCount);

        var newest = result.Notifications[0]; // newest first
        Assert.Equal("n-1", newest.Id);
        Assert.Equal("new_order", newest.Kind);
        Assert.Equal("order-42", newest.OrderId);
        Assert.True(newest.IsUnread);
        Assert.Contains("1042", newest.Description);
        Assert.Contains("₹125.00", newest.Description);
        Assert.Contains("urgent", newest.Description);

        var read = result.Notifications[1];
        Assert.Equal("n-2", read.Id);
        Assert.False(read.IsUnread);
        Assert.Contains("UTR123", read.Description);
        Assert.Contains("needs verification", read.Description);

        // The server-assigned agent id is captured (the Devices screen keys
        // "this PC" off it).
        Assert.Equal(agent.AgentId, _print.ServerAgentId);
    }

    [Fact]
    public async Task GetNotificationsAsync_throws_DeviceTokenRejected_after_revocation()
    {
        await PairDeviceAsync("Front PC", "machine-notif-002");
        await _print.GetNotificationsAsync(); // works while paired

        // The shopkeeper revokes the device on the web (account-authed
        // DELETE /agents/{id}) while the app still holds its credential.
        using (var http = new HttpClient())
        {
            var session = await _server.SignInAccountAsync(http);
            using var req = new HttpRequestMessage(HttpMethod.Delete, $"{_server.BaseUrl}/api/v1/agents/{_print.ServerAgentId}");
            req.Headers.Authorization = new("Bearer", session.AccessToken);
            using var resp = await http.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode);
        }

        var ex = await Assert.ThrowsAsync<DeviceTokenRejectedException>(
            () => _print.GetNotificationsAsync());
        Assert.Equal("DEVICE_TOKEN_INVALID", ex.ErrorCode);
    }

    // ── GetShopDevicesAsync ──────────────────────────────────────────

    [Fact]
    public async Task GetShopDevicesAsync_lists_the_fleet_with_presence()
    {
        var agent = await PairDeviceAsync("Front PC", "machine-dev-001");

        var result = await _print.GetShopDevicesAsync();

        var row = Assert.Single(result.Devices);
        Assert.Equal(agent.AgentId, row.DeviceId);
        Assert.Equal("Front PC", row.Name);
        Assert.True(row.IsEnabled);
        Assert.True(row.IsOnline); // registered just now — inside the 45s grace
        Assert.Equal("1.0.3", row.Version);
    }

    [Fact]
    public async Task GetShopDevicesAsync_throws_DeviceTokenRejected_after_revocation()
    {
        await PairDeviceAsync("Front PC", "machine-dev-002");
        await _print.GetShopDevicesAsync(); // works while paired

        using (var http = new HttpClient())
        {
            var session = await _server.SignInAccountAsync(http);
            using var req = new HttpRequestMessage(HttpMethod.Delete, $"{_server.BaseUrl}/api/v1/agents/{_print.ServerAgentId}");
            req.Headers.Authorization = new("Bearer", session.AccessToken);
            using var resp = await http.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode);
        }

        await Assert.ThrowsAsync<DeviceTokenRejectedException>(
            () => _print.GetShopDevicesAsync());
    }

    [Fact]
    public async Task GetShopDevicesAsync_throws_DeviceDisabled_for_a_disabled_device()
    {
        var agent = await PairDeviceAsync("Front PC", "machine-dev-003");
        _server.DisableAgent(agent.AgentId);

        await Assert.ThrowsAsync<DeviceDisabledException>(
            () => _print.GetShopDevicesAsync());
    }

    // ── DeviceNotification.Describe (pure mapping — no server) ───────

    [Fact]
    public void Describe_handles_every_known_kind_and_stays_safe_on_garbage()
    {
        var newOrder = new DeviceNotification(
            "1", "new_order", "o1",
            """{"totalPaise":50000,"files":1,"orderNumber":"77"}""",
            ReadAt: null, CreatedAt: DateTimeOffset.UtcNow);
        Assert.Equal("#77 · ₹500.00 · 1 file", newOrder.Describe());

        var confirmed = new DeviceNotification(
            "2", "payment_confirmed", "o1",
            """{"amountPaise":50000,"method":"counter_cash"}""",
            ReadAt: DateTimeOffset.UtcNow, CreatedAt: DateTimeOffset.UtcNow);
        Assert.Equal("₹500.00 via counter cash confirmed — queue cleared", confirmed.Describe());

        var ready = new DeviceNotification(
            "3", "order_ready", "o1", null,
            ReadAt: null, CreatedAt: DateTimeOffset.UtcNow);
        Assert.Equal("Order is ready for pickup", ready.Describe());

        var unknown = new DeviceNotification(
            "4", "future_kind", null, null,
            ReadAt: null, CreatedAt: DateTimeOffset.UtcNow);
        Assert.Equal("Notification", unknown.KindLabel);
        Assert.Equal("Shop notification", unknown.Describe());

        var malformed = new DeviceNotification(
            "5", "new_order", "o1", "{not json",
            ReadAt: null, CreatedAt: DateTimeOffset.UtcNow);
        Assert.Equal("New order", malformed.Describe()); // falls back to the label, never throws
    }
}

// ── M5: reports + pricing surfaces ─────────────────────────────────

public sealed class CompanionM5SurfacesHttpContractTests : IDisposable
{
    private readonly FakeLinkServer _server = new();
    private readonly string _root;
    private readonly HttpShopBackend _shop;
    private readonly HttpPrintShopBackend _print;

    public CompanionM5SurfacesHttpContractTests()
    {
        _server.StartAsync().GetAwaiter().GetResult();
        _root = Path.Combine(Path.GetTempPath(), "psh-m5-surfaces-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        _shop = new HttpShopBackend(
            new HttpClient(),
            new StubOptionsMonitor<BackendOptions>(new BackendOptions { BaseUrl = _server.BaseUrl }),
            NullLogger<HttpShopBackend>.Instance);
        _print = new HttpPrintShopBackend(
            new HttpClient(),
            new StubOptionsMonitor<BackendOptions>(new BackendOptions { BaseUrl = _server.BaseUrl }),
            NullLogger<HttpPrintShopBackend>.Instance,
            layout: new LocalStorageLayout(
                Options.Create(new StorageOptions
                {
                    DeviceTokenPath = Path.Combine(_root, "Security", "device.dat"),
                }),
                legacyRootOverride: Path.Combine(_root, "legacy"),
                rootOverride: _root),
            printerOpts: null);
    }

    public void Dispose()
    {
        _shop.Dispose();
        _print.Dispose();
        _server.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    private async Task PairDeviceAsync(string machineId)
    {
        await _shop.LoginAsync(FakeLinkServer.TestEmail, FakeLinkServer.TestPassword);
        var token = await _shop.RegisterDeviceForLinkAsync(
            "Front PC", machineId: machineId, platform: "windows", appVersion: "1.0.3");
        await _print.PairWithDeviceTokenAsync(token.Token);
    }

    [Fact]
    public async Task GetDailyReportAsync_maps_the_aggregate_and_orders()
    {
        await PairDeviceAsync("machine-m5-report-001");

        var result = await _print.GetDailyReportAsync();

        Assert.NotNull(result.Report);
        Assert.Null(result.Reason);
        Assert.Equal(FakeLinkServer.SampleReportDate, result.Report.Date);
        Assert.Equal("Asia/Kolkata", result.Report.Timezone);
        Assert.Equal(3, result.Report.Summary.TotalOrders);
        Assert.Equal(1, result.Report.Summary.VerifiedPayments);
        Assert.Equal(10000, result.Report.Totals.VerifiedCollectionsPaise);
        Assert.Equal(5000, result.Report.Totals.OutstandingPaise);

        Assert.Equal(3, result.Report.Orders.Count);
        var verified = result.Report.Orders.Single(o => o.Id == "o-1");
        Assert.True(verified.PaymentVerified);
        var utrRow = result.Report.Orders.Single(o => o.Id == "o-2");
        Assert.False(utrRow.PaymentVerified); // a UTR is never verified revenue
        Assert.Equal("UTR777", utrRow.PaymentUtr);
    }

    [Fact]
    public async Task GetDailyReportAsync_maps_entitlement_gating_to_a_null_report_not_an_error()
    {
        await PairDeviceAsync("machine-m5-report-002");
        _server.ReportsEntitled = false;

        var result = await _print.GetDailyReportAsync();

        Assert.Null(result.Report);
        Assert.Equal("ENTITLEMENT_REQUIRED", result.Reason);
    }

    [Fact]
    public async Task GetDailyReportAsync_throws_DeviceTokenRejected_after_revocation()
    {
        await PairDeviceAsync("machine-m5-report-003");
        await _print.GetDailyReportAsync(); // works while paired

        using (var http = new HttpClient())
        {
            var session = await _server.SignInAccountAsync(http);
            using var req = new HttpRequestMessage(HttpMethod.Delete, $"{_server.BaseUrl}/api/v1/agents/{_print.ServerAgentId}");
            req.Headers.Authorization = new("Bearer", session.AccessToken);
            using var resp = await http.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode);
        }

        await Assert.ThrowsAsync<DeviceTokenRejectedException>(() => _print.GetDailyReportAsync());
    }

    [Fact]
    public async Task GetPricingAsync_maps_active_rules_and_addons()
    {
        await PairDeviceAsync("machine-m5-pricing-001");

        var pricing = await _print.GetPricingAsync();

        var rule = Assert.Single(pricing.Rules);
        Assert.Equal("A4", rule.PaperSize);
        Assert.Equal("PLAIN", rule.PaperType);
        Assert.Equal("BW", rule.ColorMode);
        Assert.Equal("SINGLE", rule.Sides);
        var slab = Assert.Single(rule.Slabs);
        Assert.Equal(1, slab.MinPages);
        Assert.Equal(200, slab.PerPagePaise);

        var addon = Assert.Single(pricing.Addons);
        Assert.Equal("Staple", addon.Label);
        Assert.Equal(500, addon.PricePaise);
        Assert.Equal("PER_ORDER", addon.PricingUnit);

        // Display helpers the Pricing table binds.
        Assert.Contains("/page", rule.SlabPriceLine);
        Assert.Contains("₹", addon.PriceFormatted);
    }

    [Fact]
    public async Task GetPricingAsync_throws_DeviceTokenRejected_after_revocation()
    {
        await PairDeviceAsync("machine-m5-pricing-002");
        await _print.GetPricingAsync(); // works while paired

        using (var http = new HttpClient())
        {
            var session = await _server.SignInAccountAsync(http);
            using var req = new HttpRequestMessage(HttpMethod.Delete, $"{_server.BaseUrl}/api/v1/agents/{_print.ServerAgentId}");
            req.Headers.Authorization = new("Bearer", session.AccessToken);
            using var resp = await http.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode);
        }

        await Assert.ThrowsAsync<DeviceTokenRejectedException>(() => _print.GetPricingAsync());
    }
}
