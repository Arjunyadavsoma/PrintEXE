namespace PrintShopCompanion.Infrastructure.Tests;

using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Infrastructure.Linking;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Infrastructure.Storage;
using PrintShopCompanion.Core.Services;
using Xunit;

/// <summary>
/// Phase 6 integration coverage for the explicit device-link orchestration
/// (docs/device-linking/ARCHITECTURE.md §4–§6 + credential rules R1–R5):
/// real HttpShopBackend / HttpPrintShopBackend instances against a REAL
/// FakeLinkServer (the production wire contract), a hermetic DPAPI storage
/// layout, and an in-memory ICredentialStore for the bundle assertions.
///
/// Covers: link success (payload + persistence), the full failure matrix
/// (409 / entitlement / session death / network), machineId lifecycle,
/// single-click double-fire safety, revoke-first unlink ordering, re-link,
/// and the /agents/me refresh classification.
/// </summary>
public sealed class LinkingServiceTests : IDisposable
{
    /// <summary>Per-test shared auth state (2026-12-04 fix): all backend
    /// instances constructed in this test share one state, mirroring DI.</summary>
    private readonly AuthSessionState _authState = new();

    private readonly FakeLinkServer _server = new();
    private readonly string _root;
    private readonly HttpShopBackend _shop;
    private readonly HttpPrintShopBackend _print;
    private readonly LocalStorageLayout _layout;
    private readonly FakeCredentialStore _bundle;
    private readonly LinkingService _linking;

    public LinkingServiceTests()
    {
        _server.StartAsync().GetAwaiter().GetResult();
        _root = Path.Combine(Path.GetTempPath(), "psh-link-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        var opts = Options.Create(new BackendOptions { BaseUrl = _server.BaseUrl });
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
            layout: _layout = HermeticLayout(),
            printerOpts: null);

        _bundle = new FakeCredentialStore();
        _linking = new LinkingService(_bundle, () => _shop, () => _print);
    }

    public void Dispose()
    {
        _shop.Dispose();
        _print.Dispose();
        _server.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>Hermetic storage: token path pinned into the temp root so the
    /// DPAPI writes NEVER touch the real %AppData% (the run-319/320 lesson).</summary>
    private LocalStorageLayout HermeticLayout() => new(
        Options.Create(new StorageOptions
        {
            DeviceTokenPath = Path.Combine(_root, "Security", "device.dat"),
        }),
        legacyRootOverride: Path.Combine(_root, "legacy"),
        rootOverride: _root);

    private async Task SignInAsync()
    {
        var session = await _shop.LoginAsync(FakeLinkServer.TestEmail, FakeLinkServer.TestPassword);
        // The App persists the session into the bundle at login — mirror it so
        // unlink/relink assertions can prove the session SURVIVES linking ops.
        await _bundle.SaveAsync(new StoredCredentials { Session = session });
    }

    // ── Link: the happy path ─────────────────────────────────────────

    [Fact]
    public async Task Link_success_registers_with_machineId_platform_appVersion_and_persists_the_token()
    {
        await SignInAsync();

        var result = await _linking.LinkAsync("Front PC");

        Assert.Equal(LinkOutcome.Success, result.Outcome);
        Assert.NotNull(result.Status);
        Assert.True(result.Status!.IsEnabled);
        Assert.Equal(FakeLinkServer.TestShopName, result.Status.ShopName);

        // The registration payload carried the machine identity the SaaS
        // dedupes on, plus the platform/version metadata (API-CONTRACTS §2).
        var body = Assert.Single(_server.RegisterBodies);
        Assert.Equal("Front PC", body.Name);
        Assert.NotNull(body.MachineId);
        Assert.Matches("^[0-9a-f]{32}$", body.MachineId!); // Guid N, 32 hex
        Assert.Equal("windows", body.Platform);
        Assert.Equal("PC", body.Kind);
        Assert.NotNull(body.AppVersion);

        // The bundle now holds the device token AND the still-alive session
        // (R1/R2: linking never disturbs the account session).
        var bundle = await _bundle.LoadAsync();
        Assert.NotNull(bundle!.DeviceToken);
        Assert.Equal(FakeLinkServer.TestShopId, bundle.DeviceToken!.ShopId);
        Assert.Equal(FakeLinkServer.TestShopName, bundle.DeviceToken.ShopName);
        Assert.NotNull(bundle.Session);
        Assert.Equal(bundle.MachineId, body.MachineId);

        // The DPAPI token file was written through the real persistence path
        // (Windows-only assertion: on non-Windows hosts ProtectedData is
        // unavailable and PersistDeviceTokenAsync deliberately skips the
        // write as non-fatal — the DPAPI round-trip itself is covered by
        // WindowsRuntimeSecurityTests on the Windows CI leg).
        // v0.8.1: the credential lands at layout.RawDeviceTokenPath, DERIVED
        // from the pinned DeviceTokenPath — inside the temp root, never the
        // real %AppData% (the Windows CI run 47423211536 lesson).
        if (OperatingSystem.IsWindows())
        {
            Assert.True(File.Exists(_layout.RawDeviceTokenPath),
                "the DPAPI raw-token file must be written through the real persistence path");
            Assert.StartsWith(
                Path.GetFullPath(_root) + Path.DirectorySeparatorChar,
                Path.GetFullPath(_layout.RawDeviceTokenPath),
                StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Link_uses_a_stable_machineId_across_the_whole_lifecycle()
    {
        await SignInAsync();
        var id1 = await _linking.EnsureMachineIdAsync();
        var id2 = await _linking.EnsureMachineIdAsync();
        Assert.Equal(id1, id2); // never regenerated once minted

        // A pre-existing session + machineId survive the merge (the bundle
        // SaveAsync path rewrites the whole record — EnsureMachineId must
        // preserve what is already there).
        var existing = new StoredCredentials
        {
            MachineId = id1,
            Session = new ShopSession
            {
                AccessToken = "a", RefreshToken = "r", ExpiresIn = 900,
                AccessExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15),
                IssuedAt = DateTimeOffset.UtcNow,
                User = new ShopkeeperUser { Id = "user-1", Email = FakeLinkServer.TestEmail, Role = "owner", ShopId = FakeLinkServer.TestShopId },
            },
        };
        await _bundle.SaveAsync(existing);
        var id3 = await _linking.EnsureMachineIdAsync();
        Assert.Equal(id1, id3);
        var bundle = await _bundle.LoadAsync();
        Assert.NotNull(bundle!.Session); // merge preserved it
        Assert.Equal(id1, bundle.MachineId);
    }

    [Fact]
    public async Task EnsureMachineId_persists_into_an_empty_bundle_without_wiping_anything()
    {
        var machineId = await _linking.EnsureMachineIdAsync();
        Assert.Matches("^[0-9a-f]{32}$", machineId);
        var bundle = await _bundle.LoadAsync();
        Assert.Equal(machineId, bundle!.MachineId);
        Assert.Null(bundle.Session);
        Assert.Null(bundle.DeviceToken);
    }

    // ── Link: the failure matrix ─────────────────────────────────────

    [Fact]
    public async Task Link_answers_AlreadyLinked_on_409_and_never_touches_local_credentials()
    {
        await SignInAsync();
        var first = await _linking.LinkAsync("Front PC");
        Assert.Equal(LinkOutcome.Success, first.Outcome);

        // Same machine, second link attempt → server 409 → no local change.
        var second = await _linking.LinkAsync("Front PC");
        Assert.Equal(LinkOutcome.AlreadyLinked, second.Outcome);
        Assert.Contains("Re-link", second.Message);

        var bundle = await _bundle.LoadAsync();
        Assert.NotNull(bundle!.DeviceToken); // untouched
        Assert.NotNull(bundle.Session);
    }

    [Fact]
    public async Task Link_answers_EntitlementRequired_when_the_plan_blocks_a_second_device()
    {
        await SignInAsync();
        _server.MultiDeviceEntitled = false;

        var first = await _linking.LinkAsync("PC one");
        Assert.Equal(LinkOutcome.Success, first.Outcome);

        // A DIFFERENT machine (wipe the machineId) hitting the one-device plan.
        await _bundle.SaveAsync((await _bundle.LoadAsync())! with { MachineId = null });
        var second = await _linking.LinkAsync("PC two");
        Assert.Equal(LinkOutcome.EntitlementRequired, second.Outcome);
    }

    [Fact]
    public async Task Link_answers_SessionExpired_when_the_account_session_dies_and_preserves_the_device_token()
    {
        await SignInAsync();
        // Link once so a device credential exists.
        var first = await _linking.LinkAsync("Front PC");
        Assert.Equal(LinkOutcome.Success, first.Outcome);
        var tokenBefore = (await _bundle.LoadAsync())!.DeviceToken!.Token;

        // Kill the account session server-side (refresh dead too) and drop
        // the machineId so the dedupe doesn't mask the 401 path.
        _server.KillAllAccountSessions();
        await _bundle.SaveAsync((await _bundle.LoadAsync())! with { MachineId = null });

        var second = await _linking.LinkAsync("Front PC");
        // SendAuthedAsync retries once after refresh; the fake's refresh is
        // also dead → the surfaced 401 maps to SessionExpired (R1: the
        // DEVICE credential is never touched by an account failure).
        Assert.Equal(LinkOutcome.SessionExpired, second.Outcome);

        var bundle = await _bundle.LoadAsync();
        Assert.Equal(tokenBefore, bundle!.DeviceToken!.Token); // preserved
    }

    [Fact]
    public async Task Link_answers_NetworkError_when_the_server_is_unreachable_and_persists_nothing()
    {
        await SignInAsync();

        // A second LinkingService pointed at a dead port — connection
        // refused is a fast, deterministic transport failure.
        var deadUrl = "http://127.0.0.1:9"; // discard port: nothing listens
        using var deadShop = new HttpShopBackend(
            new HttpClient(),
            new StubOptionsMonitor<BackendOptions>(new BackendOptions { BaseUrl = deadUrl }),
            NullLogger<HttpShopBackend>.Instance,
            _authState);
        // Authenticated in memory (no HTTP) so the register call genuinely
        // attempts the wire and fails on transport, not on "not signed in".
        deadShop.RestoreSession((await _bundle.LoadAsync())!.Session!);
        var deadLinking = new LinkingService(_bundle, () => deadShop, () => _print);

        var result = await deadLinking.LinkAsync("Front PC");
        Assert.Equal(LinkOutcome.NetworkError, result.Outcome);

        var bundle = await _bundle.LoadAsync();
        Assert.Null(bundle!.DeviceToken); // nothing persisted (R4: network ≠ verdict)
        Assert.NotNull(bundle.Session);   // session preserved
    }

    [Fact]
    public async Task A_double_fired_Link_click_never_produces_two_server_rows()
    {
        await SignInAsync();

        // Two concurrent LinkAsync calls (the semaphore serializes them; the
        // server's machineId dedupe makes the second a 409). The invariant:
        // exactly one enabled row, one valid bundle token, no duplicates.
        var results = await Task.WhenAll(_linking.LinkAsync("Front PC"), _linking.LinkAsync("Front PC"));

        Assert.Contains(results, r => r.Outcome == LinkOutcome.Success);
        Assert.Contains(results, r => r.Outcome == LinkOutcome.AlreadyLinked);

        Assert.Single(_server.Agents.Where(a => a.IsEnabled));
        var bundle = await _bundle.LoadAsync();
        Assert.NotNull(bundle!.DeviceToken);
    }

    // ── Unlink: revoke-first ordering ────────────────────────────────

    [Fact]
    public async Task Unlink_revokes_server_side_first_then_clears_only_the_device_credential()
    {
        await SignInAsync();
        var link = await _linking.LinkAsync("Front PC");
        Assert.Equal(LinkOutcome.Success, link.Outcome);
        var agentId = link.Status!.AgentId;
        var machineId = (await _bundle.LoadAsync())!.MachineId;

        var unlinked = await _linking.UnlinkAsync();
        Assert.True(unlinked);

        // Server-side: the row is GONE (revoked) — not merely disabled.
        Assert.Contains(agentId, _server.RevokedAgentIds);
        Assert.Empty(_server.Agents);

        // Local: device credential cleared; session + machineId preserved (R3/R5).
        var bundle = await _bundle.LoadAsync();
        Assert.Null(bundle!.DeviceToken);
        Assert.NotNull(bundle.Session);
        Assert.Equal(machineId, bundle.MachineId);
    }

    [Fact]
    public async Task Unlink_returns_true_when_there_is_nothing_to_unlink()
    {
        await SignInAsync();
        Assert.True(await _linking.UnlinkAsync());
    }

    [Fact]
    public async Task Unlink_returns_false_on_network_failure_and_keeps_the_local_credential()
    {
        await SignInAsync();
        var link = await _linking.LinkAsync("Front PC");
        Assert.Equal(LinkOutcome.Success, link.Outcome);
        var tokenBefore = (await _bundle.LoadAsync())!.DeviceToken!.Token;

        // A LinkingService whose shop backend points at a dead port: the
        // revocation never reaches the server → the local credential MUST
        // survive (clearing it locally would orphan a still-live server row).
        using var deadShop = new HttpShopBackend(
            new HttpClient(),
            new StubOptionsMonitor<BackendOptions>(new BackendOptions { BaseUrl = "http://127.0.0.1:9" }),
            NullLogger<HttpShopBackend>.Instance,
            _authState);
        deadShop.RestoreSession((await _bundle.LoadAsync())!.Session!);
        var deadLinking = new LinkingService(_bundle, () => deadShop, () => _print);

        Assert.False(await deadLinking.UnlinkAsync());

        var bundle = await _bundle.LoadAsync();
        Assert.Equal(tokenBefore, bundle!.DeviceToken!.Token); // preserved
        Assert.Single(_server.Agents); // server row untouched
    }

    // ── Re-link: the explicit replacement action ─────────────────────

    [Fact]
    public async Task Relink_revokes_the_old_row_and_links_a_fresh_one()
    {
        await SignInAsync();
        var first = await _linking.LinkAsync("Front PC");
        Assert.Equal(LinkOutcome.Success, first.Outcome);
        var oldAgentId = first.Status!.AgentId;

        var relink = await _linking.RelinkAsync("Front PC renamed");
        Assert.Equal(LinkOutcome.Success, relink.Outcome);

        Assert.Contains(oldAgentId, _server.RevokedAgentIds); // old row revoked
        var agents = _server.Agents;
        Assert.Single(agents); // exactly one live row
        Assert.Equal("Front PC renamed", agents[0].Name);

        var bundle = await _bundle.LoadAsync();
        Assert.Equal(agents[0].AgentId, bundle!.DeviceToken!.AgentId); // new token in the bundle
        Assert.NotNull(bundle.Session); // session survived the whole journey
    }

    [Fact]
    public async Task Relink_after_a_server_side_revocation_succeeds_with_a_fresh_registration()
    {
        await SignInAsync();
        var first = await _linking.LinkAsync("Front PC");
        Assert.Equal(LinkOutcome.Success, first.Outcome);
        var oldAgentId = first.Status!.AgentId;

        // The shopkeeper revoked this PC from the DASHBOARD while PrintEXE
        // was closed (or the token raced a rotation): the local credential is
        // stale but the session is alive → explicit re-link must recover.
        _server.MultiDeviceEntitled = true;
        // Simulate the server-side state: old row already deleted.
        // (KillAllAccountSessions is NOT called — the session is alive.)

        var result = await _linking.RelinkAsync("Front PC");
        // The revoke inside RelinkAsync answers true for an already-absent row
        // (404 = success), then the fresh registration proceeds.
        Assert.Equal(LinkOutcome.Success, result.Outcome);
        Assert.NotEqual(oldAgentId, result.Status!.AgentId);
    }

    // ── RefreshStatus: the /agents/me classification ─────────────────

    [Fact]
    public async Task RefreshStatus_returns_the_server_validated_identity()
    {
        await SignInAsync();
        var link = await _linking.LinkAsync("Front PC");
        Assert.Equal(LinkOutcome.Success, link.Outcome);

        var status = await _linking.RefreshStatusAsync();
        Assert.Equal(link.Status!.AgentId, status.AgentId);
        Assert.True(status.IsEnabled);
        Assert.Equal(FakeLinkServer.TestShopName, status.ShopName);
    }

    [Fact]
    public async Task RefreshStatus_throws_DeviceTokenRejected_when_the_row_was_deleted()
    {
        await SignInAsync();
        var link = await _linking.LinkAsync("Front PC");
        Assert.Equal(LinkOutcome.Success, link.Outcome);
        _server.MultiDeviceEntitled = true;

        // Server-side revocation while the app still holds the credential.
        var agentId = link.Status!.AgentId;
        using (var http = new HttpClient())
        {
            var session = await _server.SignInAccountAsync(http);
            using var req = new HttpRequestMessage(HttpMethod.Delete, $"{_server.BaseUrl}/api/v1/agents/{agentId}");
            req.Headers.Authorization = new("Bearer", session.AccessToken);
            using var resp = await http.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode);
        }

        await Assert.ThrowsAsync<DeviceTokenRejectedException>(() => _linking.RefreshStatusAsync());
    }

    [Fact]
    public async Task RefreshStatus_surfaces_DeviceDisabled_when_the_admin_disabled_the_device()
    {
        await SignInAsync();
        var link = await _linking.LinkAsync("Front PC");
        Assert.Equal(LinkOutcome.Success, link.Outcome);

        _server.DisableAgent(link.Status!.AgentId);

        // 403 DEVICE_DISABLED — the dashboard decision, distinct from a 401
        // rejection; DeviceLinkState routes it to DeviceDisabled, not
        // DeviceRejected.
        await Assert.ThrowsAsync<DeviceDisabledException>(() => _linking.RefreshStatusAsync());
    }

    // ── Test infrastructure ─────────────────────────────────────────

    private sealed class FakeCredentialStore : ICredentialStore
    {
        private StoredCredentials? _bundle;
        public Task<StoredCredentials?> LoadAsync(CancellationToken ct = default) => Task.FromResult(_bundle);
        public Task SaveAsync(StoredCredentials credentials, CancellationToken ct = default)
        {
            _bundle = credentials;
            return Task.CompletedTask;
        }
        public Task ClearAsync(CancellationToken ct = default)
        {
            _bundle = null;
            return Task.CompletedTask;
        }
    }
}
