namespace PrintShopCompanion.Infrastructure.Tests;

using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Infrastructure.Backend;
using Xunit;

/// <summary>
/// v0.7.21 regression gates for the "pairing and device token not working"
/// field report (2026-11-29). Live verification against the production API
/// proved: pairing/begin → companion/pair → heartbeat all work, but BOTH
/// registration paths return 403 ENTITLEMENT_REQUIRED while any enabled
/// device row exists on the one-device plan — the stale old row blocks every
/// new pairing. These tests lock the two app-side repairs:
/// <para>1. Pasted-secrets routing — a 64-hex pairing CODE pasted into the
/// device-token field was sent as a Bearer credential (guaranteed 401);
/// the classifier now routes it to the ticket flow.</para>
/// <para>2. Device-slot recovery — the auto-repair's sweep must free the
/// slot on the entitlement retry (all OFFLINE rows) while never touching
/// ONLINE rows, whichever pass runs.</para>
/// </summary>
public class PairingRecoveryTests
{
    // ────────────────── 1. classifier ──────────────────

    [Theory]
    [InlineData("401fa9eae11e31e78f43bf2f71c2384f83772c84520f11bc0ff8511e17337b01", PairingInputKind.PairingTicket)]
    [InlineData("  401fa9eae11e31e78f43bf2f71c2384f83772c84520f11bc0ff8511e17337b01\r\n", PairingInputKind.PairingTicket)]
    [InlineData("401FA9EAE11E31E78F43BF2F71C2384F83772C84520F11BC0FF8511E17337B01", PairingInputKind.PairingTicket)]
    [InlineData("2e56616c-eccf-cf9e-00d2-48d40e785969a9ab697551bb48ae0482128d95f74f27", PairingInputKind.DeviceToken)]
    [InlineData("00000000-0000-0000-0000-000000000000-00000000-0000-0000-0000-000000000000", PairingInputKind.DeviceToken)]
    [InlineData("not a token", PairingInputKind.DeviceToken)]
    [InlineData("", PairingInputKind.DeviceToken)]
    public void Classifier_routes_pasted_secrets_to_the_right_flow(string input, PairingInputKind expected)
    {
        Assert.Equal(expected, PairingInputClassifier.Classify(input));
    }

    [Fact]
    public void Classifier_never_confuses_a_73_char_uuid_uuid_token_with_a_ticket()
    {
        // The legacy paste-token format: 36 + 1 + 36 = 73 chars, 5 dashes.
        var token = "11111111-2222-3333-4444-555555555555-66666666-7777-8888-9999-aaaaaaaaaaaa";
        Assert.Equal(73, token.Length);
        Assert.Equal(PairingInputKind.DeviceToken, PairingInputClassifier.Classify(token));
    }

    // ────────────────── 2. device-slot recovery ──────────────────

    private sealed class FakeShopBackend : IShopBackend
    {
        public List<DeviceRegistration> Rows { get; } = new();
        public List<string> Disabled { get; } = new();
        public List<string> Registered { get; } = new();
        public int RegisterCalls;
        public int EntitlementRejectionsLeft;

        public bool IsAuthenticated => true;
        public ShopkeeperUser? CurrentUser => null;
        public ShopInfo? CurrentShop => null;
        public Task<ShopSession> LoginAsync(string email, string password, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ShopSession> RefreshAsync(string refreshToken, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ShopkeeperUser> GetCurrentUserAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ShopInfo> GetShopAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ShopInfo> UpdateShopAsync(IDictionary<string, object?> patch, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<(IReadOnlyList<OrderRecord> Orders, int Total)> ListOrdersAsync(OrderStatus? status = null, int limit = 50, int offset = 0, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<OrderRecord> GetOrderAsync(string orderId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<OrderRecord> UpdateOrderNotesAsync(string orderId, string? notes, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<OrderRecord> StartOrderAsync(string orderId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<OrderRecord> CompleteOrderAsync(string orderId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<OrderRecord> CancelOrderAsync(string orderId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Stream> DownloadFileAsync(string orderId, string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ShopAnalytics> GetAnalyticsAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<DailyReportRow>> GetDailyReportsAsync(DateOnly from, DateOnly to, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<DeviceToken> RegisterDeviceAsync(string name, string? os = null, string? version = null, string? printerName = null, CancellationToken ct = default)
        {
            RegisterCalls++;
            Registered.Add(name);
            if (EntitlementRejectionsLeft-- > 0)
                throw new PrintShopApiException(System.Net.HttpStatusCode.Forbidden, "ENTITLEMENT_REQUIRED",
                    "ENTITLEMENT_REQUIRED: multi_device — your current plan supports one paired Windows device.");
            return Task.FromResult(new DeviceToken
            {
                AgentId = "agent-new", ShopId = "shop", Token = "t".PadLeft(64, 't'),
                IssuedAt = DateTimeOffset.UtcNow
            });
        }
        public Task<IReadOnlyList<DeviceRegistration>> ListDevicesAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<DeviceRegistration>>(Rows);
        public Task SetDeviceEnabledAsync(string deviceId, bool isEnabled, CancellationToken ct = default)
        {
            if (!isEnabled) Disabled.Add(deviceId);
            return Task.CompletedTask;
        }
        public Task SignOutAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private static DeviceRegistration Row(string id, string name, bool online) => new()
    {
        DeviceId = id, ShopId = "shop", Name = name, Hostname = name,
        OperatingSystem = "win32", AppVersion = "0", RegisteredAt = DateTimeOffset.UtcNow,
        LastSeenAt = DateTimeOffset.UtcNow, Revoked = false, IsOnline = online
    };

    [Fact]
    public async Task Pass1_disables_only_offline_rows_named_like_this_machine()
    {
        var shop = new FakeShopBackend();
        // The field state: a stale row with the name typed on the WEBSITE
        // ("Front Desk PC"), a dead row with this machine's name, and a live
        // row with this machine's name (a healthy same-named device elsewhere).
        shop.Rows.Add(Row("row-website-name", "Front Desk PC", online: false));
        shop.Rows.Add(Row("row-mine-dead", "LAPTOP-ABC", online: false));
        shop.Rows.Add(Row("row-mine-live", "LAPTOP-ABC", online: true));

        var disabled = await DeviceSlotRecovery.DisableOfflineRowsAsync(shop, "laptop-abc");

        Assert.Equal(1, disabled);
        Assert.Contains("row-mine-dead", shop.Disabled);
        Assert.DoesNotContain("row-website-name", shop.Disabled); // pass 1 skips it — different name
        Assert.DoesNotContain("row-mine-live", shop.Disabled);    // online rows are NEVER touched
    }

    [Fact]
    public async Task Pass2_entitlement_retry_disables_every_offline_row_regardless_of_name()
    {
        // v0.7.21 core scenario: the stale row's name never matches the
        // machine (typed on the website), so pass 1 frees nothing and
        // registration 403s. Pass 2 must disable the differently-named
        // OFFLINE row so the retry succeeds.
        var shop = new FakeShopBackend
        {
            EntitlementRejectionsLeft = 1 // first register 403s, retry succeeds
        };
        shop.Rows.Add(Row("row-website-name", "Front Desk PC", online: false));
        shop.Rows.Add(Row("row-live", "Any Other PC", online: true));

        // Pass 1 (machine-only): frees nothing.
        Assert.Equal(0, await DeviceSlotRecovery.DisableOfflineRowsAsync(shop, "LAPTOP-ABC"));
        // First registration attempt -> ENTITLEMENT_REQUIRED (throws).
        await Assert.ThrowsAsync<PrintShopApiException>(() => shop.RegisterDeviceAsync("LAPTOP-ABC"));
        // Pass 2 (widen): every OFFLINE row.
        Assert.Equal(1, await DeviceSlotRecovery.DisableOfflineRowsAsync(shop, machineName: null));
        Assert.Contains("row-website-name", shop.Disabled);
        Assert.DoesNotContain("row-live", shop.Disabled); // online row still untouched
        // Retry now succeeds.
        await shop.RegisterDeviceAsync("LAPTOP-ABC");
        Assert.Equal(2, shop.RegisterCalls);
    }

    [Fact]
    public async Task Rows_with_empty_ids_are_skipped()
    {
        var shop = new FakeShopBackend();
        shop.Rows.Add(Row("", "Front Desk PC", online: false));

        var disabled = await DeviceSlotRecovery.DisableOfflineRowsAsync(shop, machineName: null);

        Assert.Equal(0, disabled);
        Assert.Empty(shop.Disabled);
    }

    // ────────────────── 3. user-facing message ──────────────────

    [Fact]
    public void Entitlement_error_maps_to_actionable_guidance()
    {
        var ex = new PairingTicketException("ENTITLEMENT_REQUIRED",
            "ENTITLEMENT_REQUIRED: multi_device — your current plan supports one paired Windows device.");
        var msg = PairingTicketErrorMessages.Map(ex);
        Assert.NotNull(msg);
        Assert.Contains("one Windows device", msg);
        Assert.Contains("Printer Setup", msg);
    }
}
