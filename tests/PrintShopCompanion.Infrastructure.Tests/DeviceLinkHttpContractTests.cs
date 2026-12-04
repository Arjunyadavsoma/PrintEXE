namespace PrintShopCompanion.Infrastructure.Tests;

using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Infrastructure.Storage;
using PrintShopCompanion.Core.Services;
using Xunit;

/// <summary>
/// Phase 6 wire-contract tests for the three client methods the device-linking
/// journey added (Phase 3 step 1): RegisterDeviceForLinkAsync, RevokeDeviceAsync
/// and GetAgentStatusAsync — against the REAL FakeLinkServer implementing the
/// production SaaS contract (envelope, error codes, status mapping). These
/// complement LinkingServiceTests (which exercise them through the
/// orchestration) by asserting each method's own request/response behavior.
/// </summary>
public sealed class DeviceLinkHttpContractTests : IDisposable
{
    /// <summary>Per-test shared auth state (2026-12-04 fix): all backend
    /// instances constructed in this test share one state, mirroring DI.</summary>
    private readonly AuthSessionState _authState = new();

    private readonly FakeLinkServer _server = new();
    private readonly string _root;
    private readonly HttpShopBackend _shop;
    private readonly HttpPrintShopBackend _print;

    public DeviceLinkHttpContractTests()
    {
        _server.StartAsync().GetAwaiter().GetResult();
        _root = Path.Combine(Path.GetTempPath(), "psh-link-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        _shop = new HttpShopBackend(
            new HttpClient(),
            new StubOptionsMonitor<BackendOptions>(new BackendOptions { BaseUrl = _server.BaseUrl }),
            NullLogger<HttpShopBackend>.Instance,
            _authState);
        _print = new HttpPrintShopBackend(
            new HttpClient(),
            new StubOptionsMonitor<BackendOptions>(new BackendOptions { BaseUrl = _server.BaseUrl }),
            NullLogger<HttpPrintShopBackend>.Instance,
            _authState,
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

    private async Task<ShopSession> SignInAsync() =>
        await _shop.LoginAsync(FakeLinkServer.TestEmail, FakeLinkServer.TestPassword);

    // ── RegisterDeviceForLinkAsync ───────────────────────────────────

    [Fact]
    public async Task RegisterDeviceForLinkAsync_returns_the_token_once_with_shop_identity()
    {
        await SignInAsync();

        var token = await _shop.RegisterDeviceForLinkAsync(
            "Front PC", os: "win32", version: "1.0.3", printerName: null,
            machineId: "machine-contract-001", platform: "windows", appVersion: "1.0.3");

        Assert.NotEmpty(token.Token);
        Assert.NotEmpty(token.AgentId);
        Assert.Equal(FakeLinkServer.TestShopId, token.ShopId);
        Assert.Equal(FakeLinkServer.TestShopName, token.ShopName);

        var body = Assert.Single(_server.RegisterBodies);
        Assert.Equal("machine-contract-001", body.MachineId);
        Assert.Equal("windows", body.Platform);
        Assert.Equal("1.0.3", body.AppVersion);
        Assert.Equal("PC", body.Kind);
        Assert.Equal("win32", body.Os);
    }

    [Fact]
    public async Task RegisterDeviceForLinkAsync_surfaces_409_as_DEVICE_ALREADY_LINKED()
    {
        await SignInAsync();
        await _shop.RegisterDeviceForLinkAsync(
            "Front PC", machineId: "machine-dup-001", platform: "windows", appVersion: "1.0.3");

        var ex = await Assert.ThrowsAsync<PrintShopApiException>(() =>
            _shop.RegisterDeviceForLinkAsync(
                "Front PC", machineId: "machine-dup-001", platform: "windows", appVersion: "1.0.3"));
        Assert.Equal(HttpStatusCode.Conflict, ex.StatusCode);
        Assert.Equal("DEVICE_ALREADY_LINKED", ex.ErrorCode);
    }

    [Fact]
    public async Task RegisterDeviceForLinkAsync_surfaces_entitlement_as_ENTITLEMENT_REQUIRED()
    {
        await SignInAsync();
        await _shop.RegisterDeviceForLinkAsync(
            "PC one", machineId: "machine-ent-001", platform: "windows", appVersion: "1.0.3");

        var ex = await Assert.ThrowsAsync<PrintShopApiException>(() =>
            _shop.RegisterDeviceForLinkAsync(
                "PC two", machineId: "machine-ent-002", platform: "windows", appVersion: "1.0.3"));
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
        Assert.Equal("ENTITLEMENT_REQUIRED", ex.ErrorCode);
    }

    [Fact]
    public async Task RegisterDeviceForLinkAsync_requires_authentication()
    {
        // No login: EnsureAuthenticated must throw before any wire call.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _shop.RegisterDeviceForLinkAsync(
                "Front PC", machineId: "machine-noauth-001", platform: "windows", appVersion: "1.0.3"));
    }

    [Fact]
    public async Task The_legacy_RegisterDeviceAsync_delegates_without_a_machineId()
    {
        await SignInAsync();
        var token = await _shop.RegisterDeviceAsync("Legacy PC", os: "win32", version: "1.0.3");

        Assert.NotEmpty(token.Token);
        var body = Assert.Single(_server.RegisterBodies);
        Assert.Null(body.MachineId); // dedupe skipped for legacy callers
    }

    // ── RevokeDeviceAsync ────────────────────────────────────────────

    [Fact]
    public async Task RevokeDeviceAsync_returns_true_on_success_and_on_already_gone_404()
    {
        await SignInAsync();
        var token = await _shop.RegisterDeviceForLinkAsync(
            "Front PC", machineId: "machine-rev-c-1", platform: "windows", appVersion: "1.0.3");

        Assert.True(await _shop.RevokeDeviceAsync(token.AgentId));
        Assert.Contains(token.AgentId, _server.RevokedAgentIds);

        // Revoking an already-absent row: 404 → true (the end state holds).
        Assert.True(await _shop.RevokeDeviceAsync(token.AgentId));
    }

    [Fact]
    public async Task RevokeDeviceAsync_returns_false_on_network_failure_never_a_verdict()
    {
        var session = await SignInAsync();
        using var dead = new HttpShopBackend(
            new HttpClient(),
            new StubOptionsMonitor<BackendOptions>(new BackendOptions { BaseUrl = "http://127.0.0.1:9" }),
            NullLogger<HttpShopBackend>.Instance,
            _authState);
        dead.RestoreSession(session);

        // Connection refused → false (retryable), NOT a revocation claim.
        Assert.False(await dead.RevokeDeviceAsync("agent-any"));
    }

    [Fact]
    public async Task RevokeDeviceAsync_surfaces_PrintShopApiException_when_the_session_is_dead()
    {
        await SignInAsync();
        var token = await _shop.RegisterDeviceForLinkAsync(
            "Front PC", machineId: "machine-rev-c-2", platform: "windows", appVersion: "1.0.3");

        _server.KillAllAccountSessions();
        // The auto-refresh also fails → the 401 surfaces as a typed API
        // exception (the caller — LinkingService.UnlinkAsync/RelinkAsync —
        // classifies it); a dead session is NEVER silently a revocation.
        var ex = await Assert.ThrowsAsync<PrintShopApiException>(() =>
            _shop.RevokeDeviceAsync(token.AgentId));
        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        // The server row was NOT deleted.
        Assert.Single(_server.Agents);
    }

    // ── GetAgentStatusAsync (GET /agents/me) ─────────────────────────

    [Fact]
    public async Task GetAgentStatusAsync_maps_the_full_non_secret_status_shape()
    {
        await SignInAsync();
        var token = await _shop.RegisterDeviceForLinkAsync(
            "Front PC", machineId: "machine-me-001", platform: "windows", appVersion: "1.0.3");

        // Prime the device backend with the fresh token (the LinkingService
        // path does this via PairWithDeviceTokenAsync; the contract test
        // calls it directly for the same effect).
        await _print.PairWithDeviceTokenAsync(token.Token);

        var status = await _print.GetAgentStatusAsync();

        Assert.Equal(token.AgentId, status.AgentId);
        Assert.Equal("Front PC", status.Name);
        Assert.Equal("machine-me-001", status.MachineId);
        Assert.Equal(FakeLinkServer.TestShopId, status.ShopId);
        Assert.Equal(FakeLinkServer.TestShopName, status.ShopName);
        Assert.True(status.IsEnabled);
        Assert.NotNull(status.RegisteredAt);
        Assert.NotNull(status.LastSeenAt); // the pairing heartbeat recorded presence
    }

    [Fact]
    public async Task GetAgentStatusAsync_throws_DeviceTokenRejected_after_a_server_side_revocation()
    {
        await SignInAsync();
        var token = await _shop.RegisterDeviceForLinkAsync(
            "Front PC", machineId: "machine-me-003", platform: "windows", appVersion: "1.0.3");
        await _print.PairWithDeviceTokenAsync(token.Token);

        // The dashboard revokes the row while the app still holds a valid
        // (validated) credential — the real "revoked while offline" path.
        _server.MultiDeviceEntitled = true;
        using (var http = new HttpClient())
        {
            var session = await _server.SignInAccountAsync(http);
            using var req = new HttpRequestMessage(HttpMethod.Delete, $"{_server.BaseUrl}/api/v1/agents/{token.AgentId}");
            req.Headers.Authorization = new("Bearer", session.AccessToken);
            using var resp = await http.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode);
        }

        await Assert.ThrowsAsync<DeviceTokenRejectedException>(() => _print.GetAgentStatusAsync());
    }

    [Fact]
    public async Task GetAgentStatusAsync_throws_DeviceDisabled_for_a_disabled_device()
    {
        await SignInAsync();
        var token = await _shop.RegisterDeviceForLinkAsync(
            "Front PC", machineId: "machine-me-002", platform: "windows", appVersion: "1.0.3");
        await _print.PairWithDeviceTokenAsync(token.Token);

        _server.DisableAgent(token.AgentId);

        await Assert.ThrowsAsync<DeviceDisabledException>(() => _print.GetAgentStatusAsync());
    }
}
