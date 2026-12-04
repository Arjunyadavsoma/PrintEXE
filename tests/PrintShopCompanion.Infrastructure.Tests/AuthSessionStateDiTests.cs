namespace PrintShopCompanion.Infrastructure.Tests;

using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using FluentAssertions;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Backend;
using Xunit;

/// <summary>
/// DI-level regression gates for the 2026-12-04 crash:
/// <code>
/// System.InvalidOperationException: Not signed in
///   at HttpShopBackend.EnsureAuthenticated()
///   at HttpShopBackend.SendAuthedAsync()
///   at HttpShopBackend.RegisterDeviceForLinkAsync()
///   at LinkingService.LinkAsync()
///   at DeviceLinkViewModel.LinkAsync()
/// </code>
///
/// ROOT CAUSE: HttpShopBackend/HttpPrintShopBackend are TRANSIENT typed HTTP
/// clients; the session/token lived in INSTANCE fields. The LinkingService
/// factory (<c>sp.GetService&lt;IShopBackend&gt;()</c>) resolved a FRESH
/// instance with <c>_session == null</c> — the user was signed in on a
/// DIFFERENT instance. Historic tests missed this by manually reusing one
/// instance.
///
/// These tests use the REAL DI container (ServiceCollection + typed-client
/// registrations mirroring InfrastructureModule) and assert the SHARED
/// AuthSessionState semantics:
///   1. Two resolutions are DIFFERENT instances (transient preserved)…
///   2. …but the session/token written by one is visible to the other.
///   3. The Dec-4 crash path (factory-resolved backend after restore) no
///      longer throws "Not signed in" and sends the RIGHT bearer token.
///   4. Refresh rotation on one instance is observed by the other.
///   5. Sign-out on one instance is observed by the other.
///   6. Device-token pairing on one print backend is observed by another.
/// </summary>
public class AuthSessionStateDiTests
{
    private sealed class FakeOptionsMonitor : IOptionsMonitor<BackendOptions>
    {
        public FakeOptionsMonitor(BackendOptions value) => CurrentValue = value;
        public BackendOptions CurrentValue { get; }
        public BackendOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<BackendOptions, string?> listener) => null;
    }

    /// <summary>Scriptable handler: records Authorization headers; answers per-path.</summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public List<string> AuthorizationHeaders { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Respond =
            _ => Json(HttpStatusCode.OK, """{"success":true,"data":{}}""");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            AuthorizationHeaders.Add(request.Headers.Authorization?.Parameter ?? "<none>");
            _ = await (request.Content?.ReadAsStringAsync(ct) ?? Task.FromResult(string.Empty));
            return Respond(request);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private static ShopSession Session(string access, string refresh, DateTimeOffset? expires = null) => new()
    {
        AccessToken = access,
        RefreshToken = refresh,
        ExpiresIn = 900,
        AccessExpiresAt = expires ?? DateTimeOffset.UtcNow.AddMinutes(10),
        User = new ShopkeeperUser { Id = "u1", Email = "owner@shop.test", Role = "owner", ShopId = "shop-1" },
        IssuedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>
    /// Build the REAL container the way InfrastructureModule does for the two
    /// backends: typed (transient) HTTP clients + the AuthSessionState
    /// singleton. The handler is scripted so no network is involved — these
    /// tests verify STATE PLUMBING, not HTTP semantics.
    /// </summary>
    private static (ServiceProvider Provider, ScriptedHandler Handler) BuildProvider()
    {
        var handler = new ScriptedHandler();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        // The backend resolves its URL from BackendOptions — configure one so
        // ApiUrl() never throws (the scripted handler intercepts all traffic;
        // the URL is never actually dialed).
        services.Configure<BackendOptions>(o => o.BaseUrl = "http://di-state-test.local");
        // The singleton the 2026-12-04 fix introduced.
        services.AddSingleton<AuthSessionState>();
        services.AddHttpClient<IShopBackend, HttpShopBackend>((sp, _) => { })
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddHttpClient<HttpPrintShopBackend>((sp, _) => { })
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        return (services.BuildServiceProvider(), handler);
    }

    // A representative SaaS "me" response the scripted handler returns.
    private const string MeOk =
        """{"success":true,"data":{"id":"u1","email":"owner@shop.test","role":"owner","shopId":"shop-1"}}""";

    [Fact]
    public void Typed_clients_remain_transient_after_the_fix()
    {
        // Transport lifetime must NOT change to singleton (socket hygiene).
        using var provider = BuildProvider().Provider;
        var a = provider.GetRequiredService<IShopBackend>();
        var b = provider.GetRequiredService<IShopBackend>();
        a.Should().NotBeSameAs(b);
        var printA = provider.GetRequiredService<HttpPrintShopBackend>();
        var printB = provider.GetRequiredService<HttpPrintShopBackend>();
        printA.Should().NotBeSameAs(printB);
    }

    [Fact]
    public void AuthSessionState_is_a_process_wide_singleton()
    {
        using var provider = BuildProvider().Provider;
        var s1 = provider.GetRequiredService<AuthSessionState>();
        var s2 = provider.GetRequiredService<AuthSessionState>();
        s1.Should().BeSameAs(s2);
    }

    [Fact]
    public void Session_restored_on_one_instance_is_visible_to_a_freshly_resolved_instance()
    {
        using var provider = BuildProvider().Provider;
        var loginInstance = (HttpShopBackend)provider.GetRequiredService<IShopBackend>();
        loginInstance.RestoreSession(Session("access-1", "refresh-1"));

        // The Dec-4 crash: a FRESH resolution (exactly what LinkingService's
        // factory does) used to see _session == null.
        var linkingInstance = (HttpShopBackend)provider.GetRequiredService<IShopBackend>();
        linkingInstance.IsAuthenticated.Should().BeTrue("the shared state must be visible to every transient instance");
        linkingInstance.CurrentUser!.Id.Should().Be("u1");
    }

    [Fact]
    public async Task The_dec4_crash_path_no_longer_throws_not_signed_in()
    {
        var (provider, handler) = BuildProvider();
        using var _ = provider;
        handler.Respond = r =>
            r.RequestUri!.AbsolutePath.EndsWith("/me")
                ? Json(HttpStatusCode.OK, MeOk)
                : Json(HttpStatusCode.OK, """{"success":true,"data":{}}""");

        // 1. The user signs in (or restores) on the LOGIN instance.
        var loginInstance = (HttpShopBackend)provider.GetRequiredService<IShopBackend>();
        loginInstance.RestoreSession(Session("access-token-A", "refresh-1"));

        // 2. The Link action resolves a DIFFERENT instance (the historical
        //    crash path: LinkingService → sp.GetService<IShopBackend>()).
        var linkingInstance = (HttpShopBackend)provider.GetRequiredService<IShopBackend>();
        linkingInstance.Should().NotBeSameAs(loginInstance);

        // 3. The authed call that used to throw InvalidOperationException
        //    "Not signed in" now succeeds and carries the RIGHT token.
        var user = await linkingInstance.GetCurrentUserAsync();
        user.Id.Should().Be("u1");
        handler.AuthorizationHeaders.Last().Should().Be("access-token-A",
            "the factory-resolved instance must send the SHARED session's token");
    }

    [Fact]
    public async Task Refresh_rotation_on_one_instance_is_observed_by_the_other()
    {
        var (provider, handler) = BuildProvider();
        using var _ = provider;
        var state = provider.GetRequiredService<AuthSessionState>();
        var refreshCount = 0;
        handler.Respond = r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/auth/refresh"))
            {
                refreshCount++;
                return Json(HttpStatusCode.OK,
                    """{"success":true,"data":{"accessToken":"access-ROTATED","refreshToken":"refresh-ROTATED"}}""");
            }
            return Json(HttpStatusCode.OK, MeOk);
        };

        var instanceA = (HttpShopBackend)provider.GetRequiredService<IShopBackend>();
        var instanceB = (HttpShopBackend)provider.GetRequiredService<IShopBackend>();
        instanceA.RestoreSession(Session("access-old", "refresh-old"));

        var rotated = await instanceA.RefreshAsync("refresh-old");
        rotated.AccessToken.Should().Be("access-ROTATED");
        refreshCount.Should().Be(1);

        // Instance B (resolved before the rotation) sees the NEW session.
        state.CurrentSession!.AccessToken.Should().Be("access-ROTATED");
        instanceB.IsAuthenticated.Should().BeTrue();
        // And its authed requests carry the rotated token.
        await instanceB.GetCurrentUserAsync();
        handler.AuthorizationHeaders.Last().Should().Be("access-ROTATED");
    }

    [Fact]
    public void Signout_on_one_instance_is_observed_by_the_other()
    {
        using var provider = BuildProvider().Provider;
        var a = (HttpShopBackend)provider.GetRequiredService<IShopBackend>();
        var b = (HttpShopBackend)provider.GetRequiredService<IShopBackend>();
        a.RestoreSession(Session("access-1", "refresh-1"));
        b.IsAuthenticated.Should().BeTrue();

        a.SignOutAsync().Wait();
        b.IsAuthenticated.Should().BeFalse("sign-out must clear the SHARED session");
        // .Wait() wraps in AggregateException — assert on the INNER exception.
        Action authed = () => ((IShopBackend)b).GetCurrentUserAsync().Wait();
        authed.Should().Throw<AggregateException>()
            .WithInnerException<InvalidOperationException>()
            .WithMessage("*Not signed in*", "after a real sign-out the exception is CORRECT — the bug was throwing while signed IN");
    }

    [Fact]
    public async Task Server_confirmed_revocation_clears_state_and_fires_once()
    {
        var (provider, handler) = BuildProvider();
        using var _ = provider;
        handler.Respond = r =>
            r.RequestUri!.AbsolutePath.EndsWith("/auth/refresh")
                ? Json(HttpStatusCode.Unauthorized, """{"success":false,"error":{"code":"UNAUTHORIZED","message":"already used"}}""")
                : Json(HttpStatusCode.OK, MeOk);

        var state = provider.GetRequiredService<AuthSessionState>();
        var revoked = 0;
        state.SessionRevoked += () => revoked++;

        var a = (HttpShopBackend)provider.GetRequiredService<IShopBackend>();
        a.RestoreSession(Session("access-1", "refresh-dead"));
        var b = (HttpShopBackend)provider.GetRequiredService<IShopBackend>();

        await Assert.ThrowsAnyAsync<Exception>(() => a.RefreshAsync("refresh-dead"));

        revoked.Should().Be(1, "the revocation event fires exactly once");
        b.IsAuthenticated.Should().BeFalse("the OTHER instance must observe the revocation");
    }

    [Fact]
    public void Device_token_paired_on_one_print_backend_is_observed_by_another()
    {
        var (provider, _) = BuildProvider();
        using var __ = provider;
        var state = provider.GetRequiredService<AuthSessionState>();

        var pairingInstance = provider.GetRequiredService<HttpPrintShopBackend>();
        var otherInstance = provider.GetRequiredService<HttpPrintShopBackend>();
        pairingInstance.Should().NotBeSameAs(otherInstance);

        // Simulate the credential the pair/link flow establishes (shared state).
        state.SetDeviceToken(new DeviceToken
        {
            ShopId = "shop-1",
            AgentId = "agent-1",
            Token = "device-secret-token",
            IssuedAt = DateTimeOffset.UtcNow,
        });

        otherInstance.IsAuthenticated.Should().BeTrue(
            "a fresh print-backend resolution must see the device credential (previously per-instance)");
    }

    [Fact]
    public void Device_token_change_notifies_subscribers_exactly_once()
    {
        using var provider = BuildProvider().Provider;
        var state = provider.GetRequiredService<AuthSessionState>();
        var changes = 0;
        state.DeviceTokenChanged += _ => changes++;

        state.SetDeviceToken(new DeviceToken { ShopId = "s", AgentId = "a", Token = "t1", IssuedAt = DateTimeOffset.UtcNow });
        state.SetDeviceToken(new DeviceToken { ShopId = "s", AgentId = "a", Token = "t2", IssuedAt = DateTimeOffset.UtcNow });
        state.ClearDeviceToken();

        changes.Should().Be(3, "each transition raises exactly one notification");
        state.HasDeviceToken.Should().BeFalse();
    }

    [Fact]
    public void Account_signout_never_touches_the_device_credential()
    {
        using var provider = BuildProvider().Provider;
        var state = provider.GetRequiredService<AuthSessionState>();
        state.SetSession(Session("a", "r"));
        state.SetDeviceToken(new DeviceToken { ShopId = "s", AgentId = "a", Token = "device-tok", IssuedAt = DateTimeOffset.UtcNow });

        state.ClearSession();

        state.HasDeviceToken.Should().BeTrue("account identity and machine identity are independent (R1–R5)");
        state.CurrentSession.Should().BeNull();
    }
}
