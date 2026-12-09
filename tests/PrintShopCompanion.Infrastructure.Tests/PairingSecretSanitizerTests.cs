namespace PrintShopCompanion.Infrastructure.Tests;

using System.Text;
using System.Text.Json;
using FluentAssertions;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Infrastructure.Connection;
using PrintShopCompanion.Core.Services;
using Xunit;

/// <summary>
/// v1.0.0 regression gates for the "pairing still not working" field report
/// (2026-11-29, third wave). The shopkeeper pasted a code whose VISIBLE
/// characters were exactly 64 valid hex — the app still rejected it with
/// "must be exactly 64 hex characters". The paste carried invisible copy
/// noise (a newline in the middle, from the website rendering the code
/// across two lines; or zero-width characters). These tests prove a messy
/// paste now reaches the server CLEANED at every entry point.
/// </summary>
public class PairingSecretSanitizerTests
{
    /// <summary>Per-test shared auth state (2026-12-04 fix): all backend
    /// instances constructed in this test share one state, mirroring DI.</summary>
    private readonly AuthSessionState _authState = new();

    private const string ValidTicket = "ecb718f7989a16e6ed4294f310961f6376578fe44bc94098385e71b72a1530d3";
    private const string ValidToken = "11111111-2222-3333-4444-555555555555-66666666-7777-8888-9999-aaaaaaaaaaaa";

    [Theory]
    [InlineData("​", "")]                                  // zero-width space
    [InlineData("﻿", "")]                                  // BOM
    public void Clean_strips_invisible_copy_noise(string noise, string expectedLeftover)
    {
        PairingSecretSanitizer.Clean(noise + ValidTicket + noise).Should().Be(ValidTicket);
        expectedLeftover.Should().BeEmpty();
    }

    [Fact]
    public void Clean_strips_a_newline_in_the_middle_of_the_code()
    {
        // The website renders the 64-char code wrapped across two lines;
        // selecting the rendered text copies a real '\n' into the middle.
        var dirty = ValidTicket[..32] + "\r\n" + ValidTicket[32..];
        PairingSecretSanitizer.Clean(dirty).Should().Be(ValidTicket);
    }

    [Fact]
    public void Clean_strips_spaces_tabs_and_trailing_crlf()
    {
        var dirty = "  " + ValidTicket[..20] + "\t" + ValidTicket[20..] + "\r\n";
        PairingSecretSanitizer.Clean(dirty).Should().Be(ValidTicket);
    }

    [Fact]
    public void Clean_keeps_non_hex_letters_untouched()
    {
        // CI regression guard (v1.0.0 draft): a token format that is NOT
        // hex-and-dashes must pass through UNCORRUPTED. The first draft
        // stripped every non-hex character and mangled this exact token.
        var token = "fresh-device-token-unit-test";
        PairingSecretSanitizer.Clean(token).Should().Be(token);
        PairingSecretSanitizer.Clean(token + " \r\n").Should().Be(token);
    }

    [Fact]
    public void Clean_on_a_device_token_keeps_only_hex_and_dashes()
    {
        // insert noise mid-token (do NOT skip any real character)
        var dirty = "\uFEFF" + ValidToken[..36] + " " + ValidToken[36..] + "\n";
        PairingSecretSanitizer.Clean(dirty).Should().Be(ValidToken);
    }

    [Fact]
    public void Classifier_routes_a_dirty_64_hex_paste_to_the_ticket_flow()
    {
        // Before v1.0.0 this fell through to DeviceToken (Trim kept the
        // mid-string newline → length 65 ≠ 64) and the code was sent as a
        // Bearer credential → guaranteed 401.
        var dirty = ValidTicket[..32] + "\n" + ValidTicket[32..] + " ";
        PairingInputClassifier.Classify(dirty).Should().Be(PairingInputKind.PairingTicket);
    }

    // ─────────── backend entry points send the CLEANED secret ───────────

    private (CloudClient Backend, CapturingHandler Handler) MakeBackend(
        string responseBody, System.Net.HttpStatusCode status)
    {
        var handler = new CapturingHandler(responseBody, status);
        var http = new HttpClient(handler);
        var opts = Microsoft.Extensions.Options.Options.Create(
            new PrintShopCompanion.Core.Options.BackendOptions
            {
                BaseUrl = "https://printelyx.cc.cd",
                ApiBasePath = "/api/v1",
            });
        var monitor = new FakeBackendOptionsMonitor(opts);
        var logger = Microsoft.Extensions.Logging.Abstractions
            .NullLogger<CloudClient>.Instance;
        // HERMETIC layout (Windows CI run 320 fix): PairWithDeviceTokenAsync
        // with a 200-OK stub SUCCEEDS and calls PersistDeviceTokenAsync — with
        // layout:null that wrote the REAL %AppData%\PrintShop\Companion\
        // device.dat on the Windows runner (the old comment assumed a
        // non-Windows host where DPAPI fails). Pin the token path AND the
        // legacy root into a per-test temp dir so nothing real is touched.
        var root = Path.Combine(Path.GetTempPath(), "psh-sanitizer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var layout = new PrintShopCompanion.Infrastructure.Storage.LocalStorageLayout(
            Microsoft.Extensions.Options.Options.Create(
                new PrintShopCompanion.Core.Options.StorageOptions
                {
                    DeviceTokenPath = Path.Combine(root, "Security", "device.dat"),
                }),
            legacyRootOverride: Path.Combine(root, "legacy"),
            rootOverride: root);
        var tokenStore = new PrintShopCompanion.Infrastructure.Storage.DeviceTokenStore(
            layout, Microsoft.Extensions.Logging.Abstractions.NullLogger<PrintShopCompanion.Infrastructure.Storage.DeviceTokenStore>.Instance);
        return (new CloudClient(http, monitor, _authState, tokenStore, layout,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CloudClient>.Instance, "1.0.0-test"), handler);
    }

    private sealed class FakeBackendOptionsMonitor(
        Microsoft.Extensions.Options.IOptions<PrintShopCompanion.Core.Options.BackendOptions> opts)
        : Microsoft.Extensions.Options.IOptionsMonitor<PrintShopCompanion.Core.Options.BackendOptions>
    {
        public PrintShopCompanion.Core.Options.BackendOptions CurrentValue => opts.Value;
        public PrintShopCompanion.Core.Options.BackendOptions Get(string? name) => opts.Value;
        public IDisposable? OnChange(Action<PrintShopCompanion.Core.Options.BackendOptions, string?> listener) => null;
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly string _body;
        private readonly System.Net.HttpStatusCode _status;
        public HttpRequestMessage? LastRequest;
        public string? LastRequestBody;

        public CapturingHandler(string body, System.Net.HttpStatusCode status)
        {
            _body = body; _status = status;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            if (request.Content is not null)
                LastRequestBody = await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json")
            };
        }
    }

    [Fact]
    public async Task PairWithTicketAsync_sends_a_mid_newline_ticket_as_clean_64_hex()
    {
        var (backend, handler) = MakeBackend(
            """{"success":false,"error":{"code":"UNAUTHORIZED","message":"Invalid ticket."}}""",
            System.Net.HttpStatusCode.Unauthorized);
        var dirty = ValidTicket[..32] + "\r\n" + ValidTicket[32..];

        // Must pass LOCAL validation (would throw PairingTicketException
        // before any HTTP call if the newline survived).
        var act = async () => await backend.PairWithTicketAsync(dirty, "My-PC");
        await act.Should().ThrowAsync<PairingTicketException>("the stub server rejects any ticket");

        // The request that DID go out must carry the cleaned ticket.
        handler.LastRequestBody.Should().NotBeNull("local validation must pass for a messy paste");
        using var doc = JsonDocument.Parse(handler.LastRequestBody!);
        doc.RootElement.GetProperty("ticket").GetString().Should().Be(ValidTicket);
    }

    [Fact]
    public async Task PairWithDeviceTokenAsync_sends_a_dirty_token_as_a_clean_bearer()
    {
        var (backend, handler) = MakeBackend(
            """{"success":true,"data":{"agentId":"97ac1cbf-9577-4989-8e1d-85b23caf01f3","shopId":"6f1c2e00-0000-4000-8000-000000000001","shopName":"QuickPrint","isEnabled":true,"presence":"fresh","lastSeenAt":"2026-11-29T12:00:00Z","machineId":null,"appVersion":"1.0.0"}}""",
            System.Net.HttpStatusCode.OK);
        var dirty = " " + ValidToken[..36] + "\n" + ValidToken[36..] + " ";

        // Non-Windows test host: DPAPI persistence fails internally and is
        // logged as non-fatal — pairing itself must still succeed.
        var act = () => backend.PairWithDeviceTokenAsync(dirty, "My-PC");
        await act.Should().NotThrowAsync("a messy paste is cleaned, not rejected");

        handler.LastRequest.Should().NotBeNull();
        handler.LastRequest!.Headers.Authorization?.Parameter.Should().Be(ValidToken,
            "the Bearer credential must be the cleaned token");
    }
}
