namespace PrintShopCompanion.Infrastructure.Backend;

using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Storage;
using PrintShopCompanion.Shared.Constants;
using PrintShopCompanion.Shared.Dto;

/// <summary>
/// HTTP REST client for the PrintShop backend. Implements <see cref="IPrintShopBackend"/>.
///
/// <para><b>Auth model (v0.4.7+):</b> the companion authenticates with a
/// device token sent as <c>Authorization: Bearer &lt;deviceToken&gt;</c>.
/// The token is obtained by the shopkeeper on the web dashboard via
/// <c>POST /api/v1/agents/register</c> and pasted into PrintEXE.</para>
///
/// <para>The token is never logged; the Serilog setup redacts headers
/// named <c>Authorization</c> and any property containing "Token".</para>
/// </summary>
public sealed class HttpPrintShopBackend : IPrintShopBackend, IDisposable
{
    private readonly HttpClient _http;
    private readonly IOptionsMonitor<BackendOptions> _opts;
    private readonly IOptionsMonitor<PrinterOptions>? _printerOpts;
    private readonly ILogger<HttpPrintShopBackend> _logger;
    private readonly LocalStorageLayout? _layout;
    /// <summary>
    /// SHARED authentication state (2026-12-04 fix — same remediation as
    /// HttpShopBackend). This typed client is TRANSIENT; the device token
    /// used to live in a per-instance field, so only the instance that
    /// paired/rotated held the credential while fresh resolutions re-read
    /// disk (TryRestoreTokenFromDiskSync band-aid) or saw nothing. The
    /// credential now lives in the process-wide AuthSessionState: pair,
    /// rotate, unlink and lazy-restore are visible to every instance and
    /// every consumer (JobProcessor, SyncEngine, command poller, UI).
    /// </summary>
    private readonly AuthSessionState _auth;
    private DeviceRegistration? _device;
    private ShopInfo? _shop;
    /// <summary>v0.7.2 sync: agent id assigned by the SERVER (pair/heartbeat/pending responses) — see <see cref="IPrintShopBackend.ServerAgentId"/>.</summary>
    private string? _serverAgentId;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Write-side serializer: NEVER emit JSON nulls. v0.7.2 sync with the SaaS
    /// route zod (<c>agents/jobs/[id]/status</c>): <c>lastError</c> and
    /// <c>printerName</c> are <c>.optional()</c> but NOT <c>.nullable()</c> —
    /// a literal <c>"lastError":null</c> in the body fails validation with
    /// 400 VALIDATION_ERROR on the production backend (the integration fake
    /// now enforces the same rule). Internal so tests can assert the omission.
    /// </summary>
    internal static readonly JsonSerializerOptions JsonWrite = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public HttpPrintShopBackend(
        HttpClient http,
        IOptionsMonitor<BackendOptions> opts,
        ILogger<HttpPrintShopBackend> logger,
        AuthSessionState auth,
        LocalStorageLayout? layout = null,
        IOptionsMonitor<PrinterOptions>? printerOpts = null)
    {
        _http = http;
        _opts = opts;
        _printerOpts = printerOpts;
        _logger = logger;
        _layout = layout;
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
    }

    public bool IsAuthenticated => _auth.HasDeviceToken;
    public ShopInfo? CurrentShop => _shop;
    public DeviceRegistration? CurrentDevice => _device;

    /// <inheritdoc cref="IPrintShopBackend.ServerAgentId"/>
    public string? ServerAgentId => _serverAgentId;

    /// <summary>
    /// v0.7.18 self-heal: after <see cref="RestoreAsync"/> returned false, this
    /// flag says WHY. True = the backend actually answered 401 (the credential
    /// is dead — re-pairing can recover). False = the token file is missing,
    /// unreadable, or the backend was unreachable (re-pairing would only spam
    /// the backend and must NOT run). The App's startup self-heal keys on this.
    /// </summary>
    public bool LastRestoreWasAuthRejection { get; private set; }

    /// <summary>
    /// v0.7.18: does this exception chain end in a CONFIRMED credential
    /// rejection (401 from the backend)? Walks inner exceptions because
    /// <see cref="PairWithDeviceTokenAsync"/> wraps the heartbeat failure in
    /// an InvalidOperationException while preserving the cause.
    /// Deliberately excludes <see cref="DeviceDisabledException"/> (403): a
    /// disabled device is an ADMIN DECISION — the shopkeeper suspended this
    /// PC from the dashboard, and silently re-registering it would defeat
    /// that control.
    /// </summary>
    public static bool IsDeviceTokenRejection(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is DeviceTokenRejectedException) return true;
        }
        return false;
    }

    /// <summary>
    /// Store the device token obtained from the web dashboard. The shopkeeper
    /// pastes the token into PrintEXE; PrintEXE stores it (DPAPI-encrypted)
    /// and uses it as the Bearer credential on every subsequent call.
    /// <para>This method ALSO validates the token by calling heartbeat — if
    /// the backend rejects it, the token is not stored.</para>
    /// </summary>
    public async Task PairWithDeviceTokenAsync(string deviceToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceToken))
            throw new ArgumentException("Device token cannot be empty", nameof(deviceToken));

        // v1.0.0: strip copy noise from a pasted token (whitespace anywhere,
        // zero-width chars, BOM) before using it as a Bearer credential.
        deviceToken = PairingSecretSanitizer.Clean(deviceToken);
        if (deviceToken.Length == 0)
            throw new ArgumentException("Device token cannot be empty", nameof(deviceToken));

        var o = _opts.CurrentValue;
        var baseUri = !string.IsNullOrWhiteSpace(o.BaseUrl)
            ? new Uri(o.BaseUrl)
            : throw new InvalidOperationException("Backend BaseUrl is not configured");

        // Temporarily set the token and call heartbeat to validate it.
        // (Shared state: every consumer observes the candidate immediately.)
        _auth.SetDeviceToken(new DeviceToken
        {
            ShopId = "",  // will be filled in by heartbeat response (via shop resolution)
            AgentId = "",  // not known until heartbeat
            Token = deviceToken,
            IssuedAt = DateTimeOffset.UtcNow
        });
        // v1.0.2 fix: keep a REAL shop context when the caller already knows
        // it (PairWithTicketAsync resolves the shop from the pair response
        // BEFORE calling in) — previously this placeholder clobbered it, so a
        // ticket-paired device lost its shop id until the first snapshot.
        if (_shop is null || string.IsNullOrEmpty(_shop.Id))
        {
            _shop = new ShopInfo
            {
                Id = "",
                Slug = "",
                Name = "(validating...)",
                BaseUrl = baseUri,
                ApiBasePath = o.ApiBasePath
            };
        }

        try
        {
            var hb = await HeartbeatAsync(ct);
            _logger.LogInformation("Device token validated: serverTime={ServerTime}", hb.ServerTime);
        }
        catch (Exception ex)
        {
            _auth.ClearDeviceToken();
            _shop = null;
            throw new InvalidOperationException(
                "Device token validation failed. The token may be invalid, expired, or revoked. " +
                "Generate a new one from the web dashboard's Printer Setup page.", ex);
        }

        // v1.0.2: persist the LAST-KNOWN pairing identity (non-secret ids/names
        // only) so diagnostics can show who this machine was paired as even
        // while a later credential is being rejected. Best-effort — a metadata
        // write failure never fails the pairing itself.
        TryUpdatePairingMetadata(
            shopId: _shop?.Id is { Length: > 0 } sid ? sid : null,
            shopName: _shop?.Name is { Length: > 0 } sname && !sname.StartsWith('(') ? sname : null,
            verified: true);

        // Persist the token via the atomic DPAPI helper (.tmp/.bak/verify —
        // the same safety pattern used for rotation).
        try
        {
            await PersistDeviceTokenAsync(deviceToken, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist device token (non-fatal — will need to re-paste on restart)");
        }

        _device = new DeviceRegistration
        {
            DeviceId = ThisApp.DeviceId.ToString("N"),
            ShopId = _shop.Id,
            Hostname = Environment.MachineName,
            OperatingSystem = "win32",
            AppVersion = ThisApp.Version,
            RegisteredAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow,
            Revoked = false
        };
    }

    /// <summary>
    /// v1 contract §2 — exchange a pairing ticket for a device token.
    /// POST /api/v1/companion/pair with NO Authorization header (the ticket
    /// IS the authorization). On success, persist the returned device token
    /// via the same DPAPI path as <see cref="PairWithDeviceTokenAsync"/> and
    /// store the <see cref="PairResult.ProtocolVersion"/>.
    /// <para>Throws <see cref="PairingTicketException"/> for the contract's
    /// ticket-specific error codes so the UI can map each to a user state.</para>
    /// </summary>
    public async Task<PairResult> PairWithTicketAsync(
        string ticket,
        string deviceName,
        string? version = null,
        string? os = null,
        string? printerName = null,
        CancellationToken ct = default)
    {
        // Local validation BEFORE the network call — fail fast with a clear error.
        // Caps match the actual SaaS zod schema (Phase 3 fix — the published contract
        // said deviceName 1-255 but the implementation caps at 120; version/os at 40;
        // printerName at 200). See docs/PHASE3_CONTRACT_MATRIX.md Mismatch #4.
        if (string.IsNullOrWhiteSpace(ticket))
            throw new PairingTicketException("VALIDATION_ERROR", "Pairing code cannot be empty.");
        // Contract §2: ticket is 64 hex chars. Tolerate messy paste: strip ALL
        // copy noise (whitespace anywhere, zero-width chars, BOM) — Trim alone
        // misses a newline in the MIDDLE, which the website's two-line code
        // rendering produces when the shopkeeper selects the rendered text
        // (v1.0.0 field report: a valid 64-hex code was rejected as "not
        // exactly 64 hex characters" because of exactly this).
        var trimmed = PairingSecretSanitizer.Clean(ticket);
        if (trimmed.Length != 64 || !trimmed.All(c => "0123456789abcdefABCDEF".Contains(c)))
            throw new PairingTicketException("VALIDATION_ERROR",
                "Pairing code must be 64 hex characters. Check that you copied the whole code.");
        if (string.IsNullOrWhiteSpace(deviceName))
            throw new PairingTicketException("VALIDATION_ERROR", "Device name is required.");
        if (deviceName.Length > 120)
            throw new PairingTicketException("VALIDATION_ERROR", "Device name must be 120 characters or fewer.");
        if (version is { Length: > 40 })
            throw new PairingTicketException("VALIDATION_ERROR", "Version string must be 40 characters or fewer.");
        if (os is { Length: > 40 })
            throw new PairingTicketException("VALIDATION_ERROR", "OS string must be 40 characters or fewer.");
        if (printerName is { Length: > 200 })
            throw new PairingTicketException("VALIDATION_ERROR", "Printer name must be 200 characters or fewer.");

        var o = _opts.CurrentValue;
        var baseUri = !string.IsNullOrWhiteSpace(o.BaseUrl)
            ? new Uri(o.BaseUrl)
            : throw new InvalidOperationException("Backend BaseUrl is not configured");

        // Set up a minimal shop so ApiUrl() can resolve. The real shopId/name
        // come from the pair response and overwrite these below.
        _shop = new ShopInfo
        {
            Id = "",
            Slug = "",
            Name = "(pairing...)",
            BaseUrl = baseUri,
            ApiBasePath = o.ApiBasePath,
        };

        var url = ApiUrl("companion/pair");
        var body = new PairTicketRequestDto
        {
            Ticket = trimmed,
            DeviceName = deviceName,
            Version = version ?? ThisApp.Version,
            Os = os ?? "win32",
            PrinterName = printerName,
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            // P1 fix (release audit M1): serialize with the null-OMITTING
            // writer. Both production callers omit printerName, and the SaaS
            // zod schema is printerName: z.string().max(200).optional() —
            // NOT nullable — so a literal "printerName":null fails validation
            // with 400 VALIDATION_ERROR and ticket pairing cannot succeed.
            // Same defect class + fix as RegisterDeviceForLinkAsync
            // (JsonOmitNulls) and the job-status route (JsonWrite).
            Content = JsonContent.Create(body, mediaType: null, options: JsonWrite),
        };
        // NO AddAuth — the ticket IS the authorization for this endpoint.
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("PrintShopCompanion", ThisApp.Version));

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var (code, message) = await ReadErrorAsync(resp, ct);
            // Actual SaaS error codes (Phase 3 fix — see docs/PHASE3_CONTRACT_MATRIX.md Mismatch #4):
            // 400 VALIDATION_ERROR (zod fail)
            // 401 UNAUTHORIZED (no ticket / unknown ticket / EXPIRED ticket — server deliberately
            //    uses the same code for unknown+expired to avoid ticket enumeration)
            // 409 PAIRING_TICKET_UNAVAILABLE (status != 'active' but not consumed — e.g. 'revoked')
            // 409 PAIRING_TICKET_CONSUMED (lost the consume race — another request got there first)
            // 404 NOT_FOUND (shop deleted between begin & pair)
            // 429 RATE_LIMITED
            throw new PairingTicketException(
                code ?? "UNKNOWN",
                $"Pairing failed: {message ?? resp.StatusCode.ToString()}");
        }

        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<PairTicketResponseDto>>(Json, ct)
            ?? throw new PairingTicketException("UNKNOWN", "Empty pair response.");
        var dto = envelope.Data
            ?? throw new PairingTicketException("UNKNOWN", "Pair response missing data field.");

        // v0.7.2 sync: capture the SERVER-assigned agent id — Socket.IO
        // agent.revoked / device.command.issued events carry it.
        _serverAgentId = dto.AgentId ?? _serverAgentId;

        // Persist the returned device token via the same path as paste-token
        // pairing (DPAPI, current-user scope). This reuses PairWithDeviceTokenAsync
        // so the heartbeat-validation + storage logic is identical.
        _shop = new ShopInfo
        {
            Id = dto.ShopId,
            Slug = "",
            Name = dto.ShopName,
            BaseUrl = baseUri,
            ApiBasePath = o.ApiBasePath,
        };
        await PairWithDeviceTokenAsync(dto.DeviceToken, ct);

        _logger.LogInformation(
            "Paired via ticket: agentId={AgentId} shop={ShopName} protocolVersion={ProtocolVersion}",
            dto.AgentId, dto.ShopName, dto.ProtocolVersion);

        return new PairResult
        {
            AgentId = dto.AgentId,
            DeviceToken = dto.DeviceToken,
            ShopId = dto.ShopId,
            ShopName = dto.ShopName,
            ProtocolVersion = dto.ProtocolVersion,
        };
    }

    /// <summary>
    /// v1 contract §6 — GET /api/v1/companion/commands. Fetch pending remote
    /// commands for this device. The backend returns only commands with
    /// status='requested' AND expiresAt > now; the companion still validates
    /// <see cref="PendingCommand.IsExpired"/> locally before executing.
    /// <para><b>Phase 3 fix:</b> the actual SaaS returns commands with field
    /// <c>commandId</c> (not <c>id</c>), <c>payload</c> as a parsed JSON object,
    /// and an <c>issuedAt</c> field. We re-serialize the payload object back
    /// to a string for the executor's <c>JsonDocument.Parse</c> path.</para>
    /// </summary>
    public async Task<IReadOnlyList<PendingCommand>> FetchPendingCommandsAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var url = ApiUrl("companion/commands");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureNotDisabledAsync(resp, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw await DeviceTokenRejectedAsync(resp, ct);
        await EnsureNotBackendMisconfiguredAsync(resp, ct);
        resp.EnsureSuccessStatusCode();

        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<PendingCommandsEnvelopeDto>>(Json, ct)
            ?? throw new InvalidOperationException("Empty commands response");
        var cmds = envelope.Data?.Commands ?? new List<PendingCommandDto>();
        return cmds.Select(c => new PendingCommand
        {
            Id = c.CommandId,
            CommandType = c.CommandType,
            // The server sends payload as a parsed JSON object (or null/garbage
            // → empty object). Re-serialize to a string for the executor's
            // JsonDocument.Parse path. JsonElement with ValueKind=Undefined (the
            // default when the field is absent) → "{}".
            PayloadJson = c.Payload.ValueKind == System.Text.Json.JsonValueKind.Undefined
                || c.Payload.ValueKind == System.Text.Json.JsonValueKind.Null
                ? "{}"
                : c.Payload.GetRawText(),
            IssuedAt = c.IssuedAt,
            ExpiresAt = c.ExpiresAt,
        }).ToList();
    }

    /// <summary>
    /// v1 contract §7 — POST /api/v1/companion/commands. Acknowledge receipt
    /// and/or report execution result. Idempotent on (commandId, status).
    /// <para><b>Phase 3 fix:</b> the actual SaaS zod wants <c>result</c> as an
    /// object (not a JSON string) and returns <c>{commandId, status, updatedAt}</c>
    /// (not <c>{applied}</c>). We parse the executor's result JSON string back
    /// to a JsonElement before sending.</para>
    /// </summary>
    public async Task<CommandReportResult> ReportCommandStatusAsync(
        string commandId, string status, string? resultJson = null, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        if (string.IsNullOrWhiteSpace(commandId))
            throw new ArgumentException("commandId is required", nameof(commandId));
        if (!CommandStatus.All.Contains(status))
            throw new ArgumentException(
                $"status must be one of {string.Join(", ", CommandStatus.All)} (got '{status}')", nameof(status));

        // Parse the executor's result JSON string back to a JsonElement so the
        // SaaS zod (`z.record(z.string(), z.unknown())`) accepts it. A null or
        // malformed string → omit `result` (it's optional in the zod schema).
        System.Text.Json.JsonElement? resultElement = null;
        if (!string.IsNullOrWhiteSpace(resultJson))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(resultJson);
                // Clone the element (the doc is disposed) — GetRawText + reparse
                // is the simplest clone that survives the using scope.
                resultElement = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
                    doc.RootElement.GetRawText());
            }
            catch (System.Text.Json.JsonException ex)
            {
                _logger.LogWarning(ex, "Could not parse result JSON for command {CommandId}; omitting result field", commandId);
            }
        }

        var url = ApiUrl("companion/commands");
        var body = new ReportCommandRequestDto
        {
            CommandId = commandId,
            Status = status,
            Result = resultElement,
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(body),
        };
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureNotDisabledAsync(resp, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw await DeviceTokenRejectedAsync(resp, ct);
        resp.EnsureSuccessStatusCode();

        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<ReportCommandResponseDto>>(Json, ct)
            ?? throw new InvalidOperationException("Empty command-report response");
        var dto = envelope.Data;
        return new CommandReportResult(
            CommandId: dto?.CommandId,
            Status: dto?.Status,
            UpdatedAt: dto?.UpdatedAt);
    }

    /// <summary>
    /// Contract v1.3 (Phase C.2) — POST /api/v1/agents/config/ack, device-token
    /// auth. Reports whether a desired printer-config revision
    /// (<c>apply_printer_settings</c>) was APPLIED locally. A server-accepted
    /// command NEVER implies applied configuration — this ack is the truth:
    /// <c>applied:true</c> advances the printer's acknowledged revision;
    /// <c>applied:false</c> records the error while the desired config is kept.
    /// <para>The SaaS zod (<c>AckSchema</c>) requires <c>error</c> when
    /// <c>applied:false</c> and FORBIDS it when <c>applied:true</c>; this client
    /// enforces the same rule before the network round-trip and truncates the
    /// error to the 1000-char cap (the same discipline as
    /// <see cref="TruncateForWire"/>) so a long failure reason cannot 400 the
    /// whole ack.</para>
    /// <para>Idempotent per (printerId, ackRev): the response carries
    /// <c>idempotentReplay</c> (duplicate absorbed) and, for a stale
    /// out-of-order ack, <c>skipped:true</c> + <c>reason</c> (the acknowledged
    /// revision never regresses).</para>
    /// </summary>
    public async Task<ConfigAckResult> ReportConfigAckAsync(
        string printerId, int ackRev, bool applied, string? error = null, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        if (string.IsNullOrWhiteSpace(printerId))
            throw new ArgumentException("printerId is required", nameof(printerId));
        if (ackRev < 1)
            throw new ArgumentOutOfRangeException(nameof(ackRev),
                $"ackRev must be >= 1 (the SaaS zod enforces a positive revision; got {ackRev}).");
        if (applied && !string.IsNullOrWhiteSpace(error))
            throw new ArgumentException(
                "error must be omitted when applied is true (the SaaS zod rejects a success ack carrying an error).", nameof(error));
        if (!applied && string.IsNullOrWhiteSpace(error))
            throw new ArgumentException(
                "error is required when applied is false (the SaaS zod rejects a failure ack without a reason).", nameof(error));
        if (error is { Length: > 1000 })
            error = error[..1000];

        var url = ApiUrl("agents/config/ack");
        var body = new ConfigAckRequestDto
        {
            PrinterId = printerId,
            AckRev = ackRev,
            Applied = applied,
            Error = error,
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            // JsonWrite omits the null `error` (a literal "error":null fails
            // the SaaS zod's applied/error mutual-exclusion refine).
            Content = JsonContent.Create(body, mediaType: null, options: JsonWrite),
        };
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureNotDisabledAsync(resp, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw await DeviceTokenRejectedAsync(resp, ct, "config ack");
        resp.EnsureSuccessStatusCode();

        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<ConfigAckResponseDto>>(Json, ct)
            ?? throw new InvalidOperationException("Empty config-ack response");
        var dto = envelope.Data;
        return new ConfigAckResult(
            PrinterId: dto?.PrinterId,
            AckRev: dto?.AckRev ?? ackRev,
            Applied: dto?.Applied ?? applied,
            ConfigAckRev: dto?.ConfigAckRev,
            DesiredConfigRev: dto?.DesiredConfigRev,
            Error: dto?.Error,
            IdempotentReplay: dto?.IdempotentReplay ?? false,
            Skipped: dto?.Skipped,
            Reason: dto?.Reason);
    }

    /// <summary>Wire DTO for the POST /api/v1/agents/config/ack request body (contract v1.3, Phase C.2).</summary>
    private sealed class ConfigAckRequestDto
    {
        [JsonPropertyName("printerId")]
        public required string PrinterId { get; init; }

        /// <summary>The desiredConfigRev the device is acknowledging (≥1).</summary>
        [JsonPropertyName("ackRev")]
        public required int AckRev { get; init; }

        /// <summary>true = applied locally; false = application FAILED (error required).</summary>
        [JsonPropertyName("applied")]
        public required bool Applied { get; init; }

        /// <summary>Why the application failed — required when applied:false, forbidden when applied:true (omitted when null via JsonWrite).</summary>
        [JsonPropertyName("error")]
        public string? Error { get; init; }
    }

    /// <summary>Wire DTO for the data field of the config-ack response (contract v1.3, Phase C.2).</summary>
    private sealed class ConfigAckResponseDto
    {
        [JsonPropertyName("printerId")]
        public string? PrinterId { get; init; }

        [JsonPropertyName("ackRev")]
        public int AckRev { get; init; }

        [JsonPropertyName("applied")]
        public bool Applied { get; init; }

        /// <summary>The printer's acknowledged revision after this ack (null when the printer was never acked and this ack failed).</summary>
        [JsonPropertyName("configAckRev")]
        public int? ConfigAckRev { get; init; }

        [JsonPropertyName("desiredConfigRev")]
        public int? DesiredConfigRev { get; init; }

        [JsonPropertyName("error")]
        public string? Error { get; init; }

        [JsonPropertyName("idempotentReplay")]
        public bool IdempotentReplay { get; init; }

        [JsonPropertyName("skipped")]
        public bool? Skipped { get; init; }

        [JsonPropertyName("reason")]
        public string? Reason { get; init; }
    }

    /// <summary>
    /// Restore the saved device token from the DPAPI-encrypted file. Called
    /// by App startup to resume a previous session without re-pairing.
    /// </summary>
    public async Task<bool> RestoreAsync(CancellationToken ct = default)
    {
        // v0.7.18: reset per call — the flag describes the LATEST restore only.
        LastRestoreWasAuthRejection = false;
        try
        {
            // v0.8.0 (Phase 0.3 fix): format-aware read — raw file first, then
            // the legacy shared file with bundle extraction. A JSON bundle at
            // the legacy path is no longer mis-sent as the token itself.
            var deviceToken = await TryReadPersistedTokenAsync(ct);
            if (string.IsNullOrWhiteSpace(deviceToken))
            {
                _logger.LogInformation("No saved device token — user needs to pair");
                return false;
            }
            await PairWithDeviceTokenAsync(deviceToken, ct);
            return true;
        }
        catch (Exception ex)
        {
            // v0.7.18: classify the failure. A confirmed 401 rejection sets
            // LastRestoreWasAuthRejection=true, which lets the App's startup
            // self-heal attempt automatic re-pairing with the shopkeeper
            // session. Network failures leave it false — re-pairing on a
            // network hiccup would only spam the backend with new devices.
            LastRestoreWasAuthRejection = IsDeviceTokenRejection(ex);
            _logger.LogWarning(ex, "Failed to restore device token — user needs to re-pair");
            return false;
        }
    }

    /// <summary>
    /// Exchange the device token for a short-lived JWT (15 min TTL) for
    /// Socket.IO auth. The JWT is returned as a raw string — PrintEXE does
    /// NOT need to verify it (the Socket.IO server does that).
    /// </summary>
    public async Task<string> ExchangeDeviceTokenForJwtAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var url = ApiUrl("agents/token");
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureNotDisabledAsync(resp, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw await DeviceTokenRejectedAsync(resp, ct, "token exchange");
        resp.EnsureSuccessStatusCode();

        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<AgentTokenResponseDto>>(Json, ct)
            ?? throw new InvalidOperationException("Empty token response");
        if (envelope.Data is null)
            throw new InvalidOperationException("Token response missing data field");

        _logger.LogInformation("Exchanged device token for JWT (expires in {ExpiresIn}s)", envelope.Data.ExpiresIn);
        return envelope.Data.AccessToken;
    }

    /// <summary>
    /// GET /api/v1/companion/shop-snapshot — read-only shop data pulled with
    /// the DEVICE credential. Used when the companion is paired but has no
    /// shopkeeper session: <c>shops/me/*</c> are session endpoints and are
    /// closed to device JWTs, so a paired-only PC reads its own shop's queue
    /// through its device token instead (Universal Print model). The response
    /// reuses the exact wire shapes of <c>shops/me</c> + <c>shops/me/orders</c>
    /// + <c>shops/me/analytics</c>, so the mapping is shared with
    /// <see cref="HttpShopBackend.MapOrder"/> / <see cref="HttpShopBackend.MapAnalytics"/>.
    /// <para>v1.0.2 contract (was: returned null on 401): throws
    /// <see cref="DeviceTokenRejectedException"/> when the backend rejects the
    /// device token (revoked/rotated away/unpaired) and
    /// <see cref="InvalidOperationException"/> for an unusable response — the
    /// SyncEngine maps the two to distinct user-visible sync-error categories
    /// (device-token-rejected vs snapshot-failed) instead of guessing.</para>
    /// </summary>
    public async Task<ShopSnapshot> GetShopSnapshotAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var url = ApiUrl("companion/shop-snapshot");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureNotDisabledAsync(resp, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            _logger.LogWarning("Shop snapshot: device token rejected (revoked or rotated away)");
            throw await DeviceTokenRejectedAsync(resp, ct, "shop snapshot");
        }
        resp.EnsureSuccessStatusCode();

        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<ShopSnapshotDto>>(Json, ct);
        var d = envelope?.Data;
        if (d?.Shop is null)
        {
            _logger.LogWarning("Shop snapshot: no shop in response");
            throw new InvalidOperationException("Shop snapshot response had no shop");
        }

        // v1.0.2: the snapshot is where a paste-token-paired device learns its
        // REAL shop identity (the pair-with-token flow seeds an empty shop and
        // the heartbeat response carries no shopId). Capture it in-memory AND
        // in the non-secret pairing metadata so diagnostics can show the shop
        // even while a credential is being rejected later.
        if (_shop is null || _shop.Id == "" || _shop.Name == "(validating...)" || _shop.Name == "(restored — shop name pending first sync)")
        {
            var o = _opts.CurrentValue;
            _shop = new ShopInfo
            {
                Id = d.Shop.Id,
                Slug = d.Shop.Slug,
                Name = d.Shop.Name,
                BaseUrl = new Uri(o.BaseUrl),
                ApiBasePath = o.ApiBasePath,
            };
        }
        TryUpdatePairingMetadata(shopId: d.Shop.Id, shopName: d.Shop.Name, verified: true);

        return new ShopSnapshot
        {
            ShopName = d.Shop.Name,
            Analytics = d.Analytics is null ? null : HttpShopBackend.MapAnalytics(d.Analytics),
            Orders = (d.Orders ?? new List<OrderDto>()).Select(HttpShopBackend.MapOrder).ToList()
        };
    }

    /// <summary>
    /// Device linking (Phase 3): GET /api/v1/agents/me — the current-device
    /// status endpoint, device-token-authed. NON-SECRET response (no token
    /// material, no hashes). Used by PrintEXE for:
    /// <list type="bullet">
    ///   <item>link validation immediately after registration (proves the
    ///     freshly-issued credential authenticates and the row is enabled);</item>
    ///   <item>startup resolution (Linked vs DeviceRejected vs DeviceDisabled);</item>
    ///   <item>the Device Link page's "Refresh connection" action;</item>
    ///   <item>the reliable revocation self-discovery path when Socket.IO is
    ///     down (a deleted row answers 401 DEVICE_TOKEN_INVALID here).</item>
    /// </list>
    /// Throws <see cref="DeviceTokenRejectedException"/> on 401 (revoked /
    /// rotated away / row deleted) and surfaces 403 DEVICE_DISABLED via
    /// <see cref="EnsureNotDisabledAsync"/> — the same classification the
    /// heartbeat path uses, so the DeviceLinkState coordinator can transition
    /// to DeviceRejected / DeviceDisabled precisely.
    /// </summary>
    public async Task<DeviceLinkStatus> GetAgentStatusAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var url = ApiUrl("agents/me");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureNotDisabledAsync(resp, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            _logger.LogWarning("Device link status: device token rejected (revoked or rotated away)");
            throw await DeviceTokenRejectedAsync(resp, ct, "agents/me");
        }
        resp.EnsureSuccessStatusCode();

        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<AgentStatusDto>>(Json, ct);
        var d = envelope?.Data;
        if (d is null)
        {
            _logger.LogWarning("Device link status: empty data in response");
            throw new InvalidOperationException("agents/me response had no data");
        }
        return new DeviceLinkStatus
        {
            AgentId = d.AgentId,
            Name = d.Name,
            MachineId = d.MachineId,
            ShopId = d.ShopId,
            ShopName = d.ShopName,
            IsEnabled = d.IsEnabled,
            Presence = d.Presence ?? "offline",
            LastSeenAt = d.LastSeenAt,
            RegisteredAt = d.RegisteredAt,
            AppVersion = d.AppVersion,
            Os = d.Os,
        };
    }

    private sealed class ShopSnapshotDto
    {
        [JsonPropertyName("shop")]
        public SnapshotShopDto? Shop { get; init; }

        [JsonPropertyName("orders")]
        public List<OrderDto>? Orders { get; init; }

        [JsonPropertyName("analytics")]
        public AnalyticsDto? Analytics { get; init; }
    }

    private sealed class SnapshotShopDto
    {
        [JsonPropertyName("id")]
        public required string Id { get; init; }

        [JsonPropertyName("name")]
        public required string Name { get; init; }

        [JsonPropertyName("slug")]
        public required string Slug { get; init; }

        [JsonPropertyName("timezone")]
        public string? Timezone { get; init; }
    }

    /// <summary>
    /// POST /api/v1/agents/heartbeat — refresh presence.
    /// <para><b>printerName fix (Phase 0 audit):</b> previously this sent the
    /// machine HOSTNAME in the contract's printerName field, so the website's
    /// Devices page showed a computer name where a printer belongs. It now
    /// sends the actually-selected printer (explicit parameter, then the
    /// configured <c>Printer:SelectedPrinter</c>), falling back to the
    /// hostname only when no printer is known.</para>
    /// </summary>
    public async Task<HeartbeatResult> HeartbeatAsync(CancellationToken ct = default, string? printerName = null)
    {
        EnsureAuthenticated();
        var url = ApiUrl("agents/heartbeat");
        var resolvedPrinter = printerName
            ?? _printerOpts?.CurrentValue.SelectedPrinter
            ?? _device?.Hostname
            ?? Environment.MachineName;
        var body = new
        {
            printerName = resolvedPrinter,
            version = ThisApp.Version,
            os = "win32"
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(body)
        };
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureNotDisabledAsync(resp, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw await DeviceTokenRejectedAsync(resp, ct);
        await EnsureNotBackendMisconfiguredAsync(resp, ct);
        resp.EnsureSuccessStatusCode();

        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<AgentHeartbeatResponseDto>>(Json, ct)
            ?? throw new InvalidOperationException("Empty heartbeat response");
        var dto = envelope.Data;
        // v0.7.2 sync: heartbeat response carries the server agent id — capture it.
        _serverAgentId = dto?.AgentId ?? _serverAgentId;
        var serverTime = dto?.Ts ?? DateTimeOffset.UtcNow;
        // If the heartbeat returned a shopId, update our shop info.
        // (The /agents/heartbeat response doesn't currently include shopId,
        // but the auth middleware resolves it server-side. We use the
        // previously-stored shopId from the device token.)
        return new HeartbeatResult(serverTime, TokenStillValid: true, RecommendedBackendVersion: null);
    }

    /// <summary>GET /api/v1/agents/jobs/pending — fetch queued print jobs (up to 10).</summary>
    public async Task<IReadOnlyList<PrintJobRecord>> FetchPendingJobsAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var url = ApiUrl("agents/jobs/pending");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureNotDisabledAsync(resp, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw await DeviceTokenRejectedAsync(resp, ct);
        resp.EnsureSuccessStatusCode();

        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<PendingJobsEnvelopeDto>>(Json, ct)
            ?? throw new InvalidOperationException("Empty pending-jobs response");
        // v0.7.2 sync: capture the server agent id from the pending response.
        _serverAgentId = envelope.Data?.AgentId ?? _serverAgentId;
        // v0.7.2 sync: the real route also returns failedJobs (jobs the backend
        // could not prepare: DOCUMENT_MISSING, JOB_INVALID, STORAGE_UNAVAILABLE).
        // They are dead server-side — log them, never enqueue them.
        if (envelope.Data?.FailedJobs is { Count: > 0 } failed)
            _logger.LogWarning(
                "Backend reported {FailedJobCount} failed job(s): {FailedJobSummary}",
                failed.Count,
                string.Join("; ", failed.Take(5).Select(f => $"{f.JobId}={f.Code ?? "UNKNOWN"}")));
        var jobs = envelope.Data?.Jobs ?? new List<PrintJobDto>();
        return jobs.Select(MapToRecord).ToList();
    }

    /// <summary>
    /// POST /api/v1/agents/jobs/{id}/status — claim / complete / fail a job.
    /// Atomic claim semantics: sending <c>status:"printing"</c> succeeds only
    /// if the job is still in <c>queued</c> state. If another agent claimed
    /// it first, the response has <c>skipped:true</c>.
    /// </summary>
    public async Task<JobStatusReport> ReportJobStatusAsync(
        string jobId, string status, string? printerName, string? errorMessage,
        int? attempt = null, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var url = ApiUrl($"agents/jobs/{jobId}/status");
        var body = new AgentJobStatusRequestDto
        {
            Status = status,
            // v0.7.2 sync: the SaaS zod caps lastError at 500 and printerName at
            // 200 — truncate client-side instead of failing the whole report
            // with 400 VALIDATION_ERROR.
            PrinterName = TruncateForWire(printerName, 200),
            LastError = TruncateForWire(errorMessage, 500),
            // Guide §6.5: crash-replayed reports with the same attempt are
            // de-duplicated server-side (24 h cache) instead of re-applying.
            Attempt = attempt,
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            // JsonWrite (WhenWritingNull): a literal "lastError":null body is
            // rejected by the SaaS zod (.optional(), not .nullable()) with 400.
            Content = new StringContent(
                JsonSerializer.Serialize(body, JsonWrite),
                System.Text.Encoding.UTF8,
                "application/json")
        };
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureNotDisabledAsync(resp, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw await DeviceTokenRejectedAsync(resp, ct);
        resp.EnsureSuccessStatusCode();

        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<AgentJobStatusResponseDto>>(Json, ct)
            ?? throw new InvalidOperationException("Empty status response");
        var dto = envelope.Data;
        return new JobStatusReport(
            JobId: dto?.JobId,
            Status: dto?.Status,
            Applied: dto?.Applied ?? false,
            Skipped: dto?.Skipped ?? false,
            Reason: dto?.Reason);
    }

    /// <summary>
    /// POST /api/v1/agents/jobs/{id}/lease/renew — extend the 60s claim lease
    /// while this device is actively printing a job (item H). Same device-token
    /// auth + envelope shape as the other agent routes; the route reads no
    /// request body. <c>stale:true</c> responses are benign no-ops (the job's
    /// state moved on or a newer write won the version race) — see
    /// <see cref="LeaseRenewalResult"/>.
    /// </summary>
    public async Task<LeaseRenewalResult> RenewJobLeaseAsync(string jobId, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var url = ApiUrl($"agents/jobs/{jobId}/lease/renew");
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureNotDisabledAsync(resp, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw await DeviceTokenRejectedAsync(resp, ct);
        await EnsureNotBackendMisconfiguredAsync(resp, ct);
        resp.EnsureSuccessStatusCode();

        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<LeaseRenewResponseDto>>(Json, ct)
            ?? throw new InvalidOperationException("Empty lease-renew response");
        var dto = envelope.Data;
        return new LeaseRenewalResult(
            LeaseExpiresAt: dto?.LeaseExpiresAt,
            Stale: dto?.Stale ?? false,
            Reason: dto?.Reason);
    }

    /// <summary>
    /// POST /api/v1/shop/printers/sync (guide §4.4) — the dispatcher-gate feed.
    /// The response body is not part of the documented contract, so it is only
    /// validated as a success envelope and logged at debug level (no field of
    /// it is mapped — nothing was invented).
    /// </summary>
    public async Task SyncPrintersAsync(IReadOnlyList<PrinterInventoryEntry> printers, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var url = ApiUrl("shop/printers/sync");
        var body = new PrinterSyncRequestDto
        {
            Printers = printers.Select(p => new PrinterSyncPrinterDto
            {
                SystemName = TruncateForWire(p.SystemName, 200) ?? "printer",
                DisplayName = TruncateForWire(p.DisplayName, 200),
                PrinterUuid = p.PrinterUuid,
                SupportsColor = p.SupportsColor,
                SupportsDuplex = p.SupportsDuplex,
                PaperSizes = p.PaperSizes,
                Paths = p.Paths.Select(path => new PrinterSyncPathDto
                {
                    Kind = path.Kind,
                    Uri = path.Uri,
                    Status = path.Status,
                }).ToArray(),
            }).ToArray(),
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(body, JsonWrite),
                System.Text.Encoding.UTF8,
                "application/json")
        };
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureNotDisabledAsync(resp, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw await DeviceTokenRejectedAsync(resp, ct);
        resp.EnsureSuccessStatusCode();

        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<JsonElement>>(Json, ct);
        if (envelope is { Success: false })
            throw new InvalidOperationException("Printer sync rejected by backend");
        _logger.LogDebug("Printer sync accepted for {Count} printers", printers.Count);
    }

    /// <summary>
    /// Download the PDF bytes for a job. The <paramref name="pdfUrl"/> is a
    /// presigned S3/Supabase URL with 15-minute TTL — no auth needed (the
    /// signature is in the URL).
    /// </summary>
    public async Task<DownloadedPdf> DownloadPdfAsync(string jobId, Uri pdfUrl, string? expectedSha256, CancellationToken ct = default)
    {
        // Phase 11 hardening — validate BOTH server-controlled inputs before
        // any file I/O: the job id (used to build the local path — must be
        // traversal-safe) and the download URL (must be http/https — a
        // hostile backend must not be able to point the companion at
        // file:///, ftp://, smb:// or other schemes).
        LocalStorageLayout.ValidateJobId(jobId);
        ValidateDownloadUrl(pdfUrl);

        // v0.5: use LocalStorageLayout for managed paths with atomic rename.
        // Fall back to the old %Temp% path if layout is not injected (Linux build
        // without the DI registration, or backward compat).
        string finalPath;
        string tempPath;

        if (_layout is not null)
        {
            _layout.EnsureDirectories();
            finalPath = _layout.GetPdfPath(jobId, "queued");
            tempPath = _layout.GetIncomingTempPath(jobId);
        }
        else
        {
            var cacheDir = Path.Combine(Path.GetTempPath(), "PrintShop", "Companion", "pdfs");
            Directory.CreateDirectory(cacheDir);
            finalPath = Path.Combine(cacheDir, $"{jobId}.pdf");
            tempPath = finalPath + ".tmp";
        }

        // If we already have the FINAL file and the hash matches, skip download.
        if (File.Exists(finalPath) && !string.IsNullOrEmpty(expectedSha256))
        {
            var actual = await Sha256Async(finalPath, ct);
            if (string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                return new DownloadedPdf(finalPath, actual, new FileInfo(finalPath).Length);
        }

        // Download to .tmp file (NOT the final path). If the download crashes
        // midway, the .tmp file is incomplete but the final path is untouched.
        // On next run, we detect the stale .tmp + re-download.
        using var req = new HttpRequestMessage(HttpMethod.Get, pdfUrl);
        // Presigned URL — no auth header needed (the signature is in the URL).
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        // Refuse oversized PDFs.
        const long maxPdfBytes = 100 * 1024 * 1024; // 100 MB — matches the SaaS upload cap
        if (resp.Content.Headers.ContentLength is { } len && len > maxPdfBytes)
            throw new InvalidOperationException($"PDF exceeds the 100 MB limit (got {len} bytes)");

        await using (var fs = File.Create(tempPath))
        {
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            // Phase 11: the Content-Length check above is advisory — a
            // hostile/chunked response may omit it entirely (or lie). Enforce
            // the cap DURING the copy so a server can never stream unbounded
            // data onto the shop's disk (disk-fill attack).
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
            {
                total += read;
                if (total > maxPdfBytes)
                {
                    // Drop the partial .tmp — the caller's catch paths also
                    // clean up, but be explicit before leaving the loop.
                    fs.SetLength(0);
                    throw new InvalidOperationException("PDF stream exceeded the 100 MB limit mid-download — aborting (disk-fill protection).");
                }
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }

        // Verify SHA-256 of the .tmp file BEFORE atomic rename.
        var sha = await Sha256Async(tempPath, ct);
        if (!string.IsNullOrEmpty(expectedSha256) &&
            !string.Equals(sha, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            // Hash mismatch — delete the .tmp and throw. The cloud copy is NOT
            // deleted (the companion never called /received for this file).
            try { File.Delete(tempPath); } catch { }
            throw new InvalidOperationException($"PDF hash mismatch (expected {expectedSha256}, got {sha})");
        }

        // ATOMIC RENAME: .tmp → .pdf. On Windows, File.Move is atomic when both
        // paths are on the same volume (which they are — both under %LocalAppData%
        // or both under %Temp%). If the final file already exists (e.g. from a
        // previous run), delete it first.
        if (File.Exists(finalPath))
        {
            try { File.Delete(finalPath); } catch { /* may be locked — rename will fail below */ }
        }
        try
        {
            File.Move(tempPath, finalPath);
        }
        catch (IOException)
        {
            // If the rename fails (e.g. final file is locked by the spooler),
            // fall back to copy + delete. This is NOT atomic but is the best
            // we can do on Windows when the target is locked.
            File.Copy(tempPath, finalPath, overwrite: true);
            try { File.Delete(tempPath); } catch { }
        }

        return new DownloadedPdf(finalPath, sha, new FileInfo(finalPath).Length);
    }

    /// <summary>Revoke the device token locally. Clears the in-memory + persisted credentials.</summary>
    public async Task RevokeDeviceAsync(CancellationToken ct = default)
    {
        // Best-effort: notify the backend so the dashboard shows us offline immediately.
        // We don't have a DELETE /agents/{id} call here (that's a JWT-auth endpoint
        // called from the web dashboard). We just clear the local token.
        try
        {
            var credPath = ResolveDeviceTokenPath();
            if (File.Exists(credPath)) File.Delete(credPath);
            try { if (File.Exists(credPath + ".bak")) File.Delete(credPath + ".bak"); } catch { }
            _logger.LogInformation("Device token deleted from {Path}", credPath);

            // v0.8.0 (Phase 0.3 fix): a legacy RAW-format file at the shared
            // bundle path (written by pre-v0.8.0 rotations) must also go —
            // otherwise the next restore would resurrect the revoked token.
            // Only delete it when it is NOT the JSON bundle (deleting the
            // bundle here would destroy the user's session — logout owns
            // that via DeviceTokenStore.ClearAsync).
            if (_layout is not null)
            {
                var sharedPath = _layout.DeviceTokenPath;
                if (File.Exists(sharedPath) && !string.Equals(sharedPath, credPath, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var plain = ProtectedData.Unprotect(
                            File.ReadAllBytes(sharedPath), null, DataProtectionScope.CurrentUser);
                        if (!System.Text.Encoding.UTF8.GetString(plain).TrimStart().StartsWith('{'))
                        {
                            File.Delete(sharedPath);
                            _logger.LogInformation("Legacy raw-format token file removed from {Path}", sharedPath);
                        }
                    }
                    catch { /* unreadable file — leave it; the server already revoked the token */ }
                }
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete device token file"); }
        _auth.ClearDeviceToken(); _device = null; _shop = null;
    }

    /// <summary>
    /// Rotate the device credential — POST /api/v1/companion/token/rotate.
    /// The backend mints a new 256-bit token, stores only its HMAC verifier,
    /// and keeps the previous hash for a 10-minute overlap window.
    /// <para><b>Persist-before-transition:</b> the new token is DPAPI-encrypted
    /// and atomically written BEFORE the in-memory credential is switched. If
    /// the persist fails, the old (still-valid-in-window) credential is kept
    /// and the rotation can be retried — a failed rotation must not lock out a
    /// healthy device.</para>
    /// <para>The caller decides WHEN to rotate (e.g. credential older than a
    /// policy threshold); this method never rotates automatically on a timer.</para>
    /// </summary>
    public async Task<TokenRotationResult> RotateDeviceTokenAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var url = ApiUrl("companion/token/rotate");
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(new { })
        };
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureNotDisabledAsync(resp, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw await DeviceTokenRejectedAsync(resp, ct, "rotation requires a currently-valid token");
        resp.EnsureSuccessStatusCode();

        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<TokenRotationResponseDto>>(Json, ct)
            ?? throw new InvalidOperationException("Empty token-rotation response");
        var dto = envelope.Data
            ?? throw new InvalidOperationException("Token-rotation response missing data field");
        if (string.IsNullOrWhiteSpace(dto.DeviceToken))
            throw new InvalidOperationException("Token-rotation response returned an empty device token");

        // 1. Persist the NEW credential FIRST (DPAPI, atomic .tmp/.bak write).
        //    Only after the write verifies do we switch the in-memory token.
        await PersistDeviceTokenAsync(dto.DeviceToken, ct);

        var oldToken = _auth.CurrentDeviceToken;
        _auth.SetDeviceToken(new DeviceToken
        {
            ShopId = oldToken?.ShopId ?? "",
            AgentId = dto.AgentId ?? oldToken?.AgentId ?? "",
            Token = dto.DeviceToken,
            IssuedAt = DateTimeOffset.UtcNow,
        });

        _logger.LogInformation(
            "Device token rotated (agentId={AgentId}, old token accepted until {OverlapExpiresAt})",
            dto.AgentId, dto.OverlapExpiresAt?.ToString("O") ?? "(unspecified)");

        return new TokenRotationResult(
            DeviceToken: dto.DeviceToken,
            RotatedAt: dto.RotatedAt ?? DateTimeOffset.UtcNow,
            OverlapExpiresAt: dto.OverlapExpiresAt,
            Warning: dto.Warning);
    }

    /// <summary>
    /// DPAPI-encrypt + atomically persist a device token to the credential
    /// file: write <c>.tmp</c> in the same directory, back up the existing
    /// file to <c>.bak</c>, atomic <c>File.Move</c>, then a decrypt
    /// round-trip verification; restore <c>.bak</c> on any failure.
    /// Mirrors <c>DeviceTokenStore</c>'s write-safety pattern for the raw
    /// token file used by <see cref="RestoreAsync"/>.
    /// </summary>
    public async Task PersistDeviceTokenAsync(string deviceToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(deviceToken))
            throw new InvalidOperationException("Refusing to persist an empty device token");

        var credPath = ResolveDeviceTokenPath();
        var dir = Path.GetDirectoryName(credPath)!;
        Directory.CreateDirectory(dir);
        var bakPath = credPath + ".bak";

        byte[] plaintext = System.Text.Encoding.UTF8.GetBytes(deviceToken);
        byte[] encrypted = System.Security.Cryptography.ProtectedData.Protect(
            plaintext, null, System.Security.Cryptography.DataProtectionScope.CurrentUser);

        // v0.7.17: the CI test matrix runs two testhost processes in
        // parallel on one runner (net10.0 + net10.0-windows legs) and both
        // legs exercise token persistence against the SAME %APPDATA% file
        // set. The shared ".tmp" staging name collided (IOException from
        // WriteAllBytesAsync on the second writer). Retry with a
        // process-unique staging name — each writer stages its own file,
        // and the final atomic Move (overwrite: true) makes the last
        // writer win cleanly, which is the same outcome the single-process
        // app always had.
        //
        // v0.8.1: the staging name is now unique PER CALL, not just per
        // process. Two same-process writers (concurrent pair/rotation — or
        // the parallel persistence test) sharing one "{path}.{pid}.tmp"
        // staged into each other's file: writer A's round-trip verification
        // decrypted writer B's blob, failed the token comparison, and threw
        // "DPAPI round-trip verification failed" even though every staged
        // blob was individually valid. A per-call Guid keeps every writer's
        // stage/verify/move sequence isolated; the loser's orphan is cleaned
        // by its own failure path, and the final Move still makes exactly
        // one writer's credential the durable file.
        var tmpPath = $"{credPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        var wroteTmp = false;
        for (var attempt = 0; attempt < 5 && !wroteTmp; attempt++)
        {
            try
            {
                await File.WriteAllBytesAsync(tmpPath, encrypted, ct);
                wroteTmp = true;
            }
            catch (IOException) when (attempt < 4)
            {
                await Task.Delay(50, ct);
            }
        }
        if (!wroteTmp)
            await File.WriteAllBytesAsync(tmpPath, encrypted, ct); // final attempt surfaces the real error

        // Round-trip verify the .tmp file BEFORE replacing the live credential.
        var verify = System.Security.Cryptography.ProtectedData.Unprotect(
            await File.ReadAllBytesAsync(tmpPath, ct), null,
            System.Security.Cryptography.DataProtectionScope.CurrentUser);
        if (System.Text.Encoding.UTF8.GetString(verify) != deviceToken)
        {
            try { File.Delete(tmpPath); } catch { }
            throw new InvalidOperationException("DPAPI round-trip verification failed — credential not persisted");
        }

        if (File.Exists(credPath))
        {
            try { File.Copy(credPath, bakPath, overwrite: true); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not back up the previous credential file (continuing)"); }
        }

        // v0.8.1: the atomic move gets the SAME transient-lock retry as the
        // staging write. Concurrent same-process writers (or an external
        // reader like antivirus/backup briefly holding credPath) can make
        // ReplaceFile fail with a sharing violation for a few ms — the old
        // code failed the whole persist for that. Retry transient
        // IOException/UnauthorizedAccessException with backoff; the final
        // attempt still surfaces a real, permanent failure. The old
        // credential is never touched until a Move succeeds, so a failed
        // retry sequence leaves the previous credential intact (the caller
        // keeps the old in-memory token — persist-before-transition).
        var moved = false;
        for (var attempt = 0; attempt < 5 && !moved; attempt++)
        {
            try
            {
                File.Move(tmpPath, credPath, overwrite: true);
                moved = true;
            }
            catch (IOException) when (attempt < 4)
            {
                await Task.Delay(50, ct);
            }
            catch (UnauthorizedAccessException) when (attempt < 4)
            {
                await Task.Delay(50, ct);
            }
        }
        if (!moved)
        {
            // Restore path: the old credential file was NOT touched if Move
            // failed before replacing; clean the tmp and rethrow so the
            // caller keeps the old in-memory token.
            try { File.Delete(tmpPath); } catch { }
            File.Move(tmpPath, credPath, overwrite: true); // final attempt surfaces the real error
        }

        try { if (File.Exists(bakPath)) File.Delete(bakPath); } catch { }
        _logger.LogInformation("Device token persisted to {Path}", credPath);
    }

    // ────────────────────────── sync endpoints ──────────────────────────

    public async Task<SyncPullResult> SyncPullAsync(string? cursor, int limit, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        // Initial cursor: 1970-01-01T00:00:00Z (pulls everything on first sync).
        var c = string.IsNullOrEmpty(cursor) ? "1970-01-01T00:00:00Z" : cursor;
        var url = ApiUrl($"sync/pull?cursor={Uri.EscapeDataString(c)}&limit={limit}");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<SyncPullResponseDto>>(Json, ct)
            ?? throw new InvalidOperationException("Empty sync/pull response");
        var dto = envelope.Data ?? throw new InvalidOperationException("sync/pull response missing data");
        return new SyncPullResult(
            Changes: dto.Changes.Select(c => new SyncChange(
                Entity: c.Entity, Id: c.Id, Action: c.Action,
                DataJson: c.Data.GetRawText() ?? "{}",
                Revision: c.Revision, UpdatedAt: c.UpdatedAt)).ToList(),
            NextCursor: dto.NextCursor,
            HasMore: dto.HasMore);
    }

    public async Task<SyncPushResult> SyncPushAsync(object changes, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var url = ApiUrl("sync/push");
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(changes)
        };
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<SyncPushResponseDto>>(Json, ct)
            ?? throw new InvalidOperationException("Empty sync/push response");
        var dto = envelope.Data ?? throw new InvalidOperationException("sync/push response missing data");
        return new SyncPushResult(
            Results: dto.Results.Select(r => new SyncPushResultItem(
                r.Id, r.Accepted, r.ServerRevision, r.Conflict)).ToList());
    }

    public async Task<SyncStatusResult> SyncStatusAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var url = ApiUrl("sync/status");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<SyncStatusResponseDto>>(Json, ct)
            ?? throw new InvalidOperationException("Empty sync/status response");
        var dto = envelope.Data ?? throw new InvalidOperationException("sync/status response missing data");
        return new SyncStatusResult(
            DeviceId: dto.DeviceId, ShopId: dto.ShopId,
            SyncCursor: dto.SyncCursor, LastSyncAt: dto.LastSyncAt,
            AgentName: dto.AgentName, IsOnline: dto.IsOnline);
    }

    /// <summary>
    /// Durable receipt acknowledgement — POST /api/v1/agents/jobs/{jobId}/received.
    /// Confirms the PDF is on the shop PC + SHA-256 verified + atomically persisted.
    /// The backend records the receipt + schedules cloud cleanup (15-min grace).
    /// Idempotent: calling twice returns success without re-scheduling.
    /// </summary>
    public async Task<ReceiptAcknowledgement> MarkJobReceivedAsync(
        string jobId, string checksum, long fileSize, DateTimeOffset receivedAt,
        CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var url = ApiUrl($"agents/jobs/{jobId}/received");

        // The backend zod schema expects checksum as a pure hex string
        // matching /^[a-f0-9]{64}$/i — NOT "sha256:" prefixed. Strip the
        // prefix if present (our internal code uses "sha256:" prefixed format).
        var hexChecksum = checksum.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? checksum.Substring("sha256:".Length)
            : checksum;

        var body = new JobReceivedRequestDto
        {
            Checksum = hexChecksum,           // pure hex, no prefix
            FileSize = fileSize,
            // P2 fix (release audit M3): the SaaS zod is z.string().datetime()
            // (offset:false) — a DateTimeOffset.ToString("O") carries a
            // "+00:00" offset, which the schema REJECTS with 400 (silently
            // swallowed by the JobProcessor's catch, so cloud cleanup was
            // never scheduled). DateTime(Kind=Utc).ToString("O") emits the
            // trailing "Z" the schema accepts.
            ReceivedAt = receivedAt.UtcDateTime.ToString("O"),
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(body)
        };
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureNotDisabledAsync(resp, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw await DeviceTokenRejectedAsync(resp, ct);
        // 404 = job not found or not in this shop (tenant isolation)
        // 409 = job already in terminal state (completed/cancelled)
        resp.EnsureSuccessStatusCode();

        var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<JobReceivedResponseDto>>(Json, ct)
            ?? throw new InvalidOperationException("Empty received response");
        var dto = envelope.Data;

        // Map the backend's actual response shape to our ReceiptAcknowledgement.
        // The backend returns { jobId, received, cleanupScheduled, cleanupScheduledAt?, message }
        return new ReceiptAcknowledgement(
            JobId: dto?.JobId,
            DeliveryStatus: dto?.Received == true ? "received" : null,
            StorageStatus: dto?.Received == true ? "local_verified" : null,
            CloudDeleteAfter: dto?.CleanupScheduledAt,
            Skipped: dto?.Received == true && dto?.CleanupScheduled == false,
            Reason: dto?.Message);
    }

    // ────────────────────────── helpers ──────────────────────────

    private void EnsureAuthenticated()
    {
        if (!_auth.HasDeviceToken) TryRestoreTokenFromDiskSync();
        if (!_auth.HasDeviceToken)
            throw new InvalidOperationException("Not paired with a shop — paste the device token from the web dashboard first");
    }

    /// <summary>
    /// Phase 1 (Defect C fix), hardened 2026-12-04: lazy, synchronous DPAPI
    /// restore when the SHARED AuthSessionState has no credential yet. The
    /// typed client is registered TRANSIENT, so before the shared-state fix
    /// every DI resolution yielded a fresh instance with no token —
    /// EnsureAuthenticated threw even though the device WAS paired (heartbeat
    /// timer, rotation policy, revocation all resolved their own instance
    /// and silently failed). Loads the DPAPI-protected credential from disk
    /// WITHOUT network validation (the first real call validates it); once
    /// per instance, and the result is published to every consumer via the
    /// shared state.
    /// </summary>
    private bool _restoreAttempted;
    private void TryRestoreTokenFromDiskSync()
    {
        if (_restoreAttempted) return;
        _restoreAttempted = true;
        // If the SHARED state already holds a credential (another transient
        // instance paired/rotated/restored), there is nothing to restore.
        if (_auth.HasDeviceToken) return;
        try
        {
            // v0.8.0 (Phase 0.3 fix): format-aware read (raw file first, then
            // the legacy shared file with bundle extraction).
            var deviceToken = TryReadPersistedToken();
            if (string.IsNullOrWhiteSpace(deviceToken)) return;
            // 2026-12-04 fix: the restored credential goes into the SHARED
            // AuthSessionState — previously it only fixed THIS instance and
            // every other fresh resolution had to re-restore (and instances
            // created between a rotation and their own restore would use a
            // STALE token). One restore, every consumer sees it.
            _auth.SetDeviceToken(new DeviceToken
            {
                ShopId = "",
                AgentId = "",
                Token = deviceToken,
                IssuedAt = DateTimeOffset.UtcNow,
            });
            // Phase 5 fix: the restore must also seed _shop, exactly like the
            // paste-token flow does before its validation heartbeat. Without
            // it, ApiUrl() dereferences a null _shop (NullReferenceException)
            // on the very first authenticated call from any instance that did
            // not pair in-process — the captured transient backends in the
            // job processor, heartbeat timer, and rotation policy. BaseUrl and
            // ApiBasePath are deployment configuration, not per-pairing state.
            var o = _opts.CurrentValue;
            _shop = new ShopInfo
            {
                Id = "",
                Slug = "",
                Name = "(restored — shop name pending first sync)",
                BaseUrl = new Uri(o.BaseUrl),
                ApiBasePath = o.ApiBasePath,
            };
            _logger.LogInformation("Device credential lazily restored from disk (unvalidated — first call will validate)");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lazy credential restore failed — treating device as unpaired");
        }
    }

    /// <summary>
    /// Read the backend's standard error envelope <c>{success:false, error:{code, message}}</c>
    /// from a non-2xx response. Returns (null, null) if the body is empty or not JSON.
    /// Never throws — used by callers to produce contract-specific exceptions.
    /// </summary>
    private async Task<(string? Code, string? Message)> ReadErrorAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var envelope = await resp.Content.ReadFromJsonAsync<ApiEnvelope<object>>(Json, ct);
            return (envelope?.Error?.Code, envelope?.Error?.Message);
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>
    /// v1 contract §3 + §14 — distinguish 403 FORBIDDEN / DEVICE_DISABLED from
    /// 401 UNAUTHORIZED. A disabled device still exists (token hash valid) but
    /// the shop admin suspended it; the companion must NOT clear the credential
    /// (the admin may re-enable it). Throws <see cref="DeviceDisabledException"/>
    /// for 403; leaves 401 handling to the caller.
    /// </summary>
    private async Task EnsureNotDisabledAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.StatusCode != System.Net.HttpStatusCode.Forbidden) return;
        var (code, message) = await ReadErrorAsync(resp, ct);
        throw new DeviceDisabledException(
            $"This device is disabled by the shop administrator{(code is null ? "" : $" ({code})")}. " +
            $"Contact your shop admin to re-enable it. {(message ?? "").Trim()}".Trim());
    }

    /// <summary>
    /// v1.0.2 (incident follow-up): 500 AUTH_CONFIGURATION_ERROR is a SERVER
    /// configuration failure (e.g. missing DEVICE_TOKEN_PEPPER) — an operator
    /// problem that re-pairing and retrying cannot fix. Detected on the two
    /// probes the Diagnostics screen relies on (heartbeat + commands). Never
    /// includes secret material; the code itself is the signal.
    /// </summary>
    private async Task EnsureNotBackendMisconfiguredAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.StatusCode != System.Net.HttpStatusCode.InternalServerError) return;
        var (code, _) = await ReadErrorAsync(resp, ct);
        if (code == "AUTH_CONFIGURATION_ERROR")
        {
            throw new BackendConfigurationException(
                "The backend's authentication is misconfigured (AUTH_CONFIGURATION_ERROR). " +
                "This is a server-side problem — contact support; re-pairing will not fix it.");
        }
    }

    /// <summary>
    /// v1.0.2: build the 401 rejection WITH the backend's stable error code
    /// (DEVICE_TOKEN_MISSING / DEVICE_TOKEN_INVALID / TOKEN_OVERLAP_READ_ONLY /
    /// …) so the Diagnostics screen and recovery UX can route precisely. The
    /// code is null on pre-code servers — callers treat null as
    /// DEVICE_TOKEN_INVALID. Never includes token material.
    /// </summary>
    private async Task<DeviceTokenRejectedException> DeviceTokenRejectedAsync(
        HttpResponseMessage resp, CancellationToken ct, string? context = null)
    {
        var (code, message) = await ReadErrorAsync(resp, ct);
        var suffix = context is null ? "" : $" ({context})";
        return new DeviceTokenRejectedException(
            $"Device token rejected by backend{suffix}" +
            (code is null ? "" : $" [{code}]") +
            (string.IsNullOrWhiteSpace(message) ? "" : $": {message}"),
            code);
    }

    /// <summary>
    /// v1.0.2 (incident follow-up): UNAUTHENTICATED reachability probe. An
    /// answer — ANY HTTP status, including 404/500 — proves DNS + TCP + TLS +
    /// a speaking HTTP server, so the Diagnostics screen can finally report
    /// "backend reachable" independently of authentication (the incident's
    /// screenshot showed "Reachable: False" while the backend was answering
    /// the heartbeat with 401). False ONLY on transport failure.
    /// </summary>
    public async Task<bool> IsReachableAsync(CancellationToken ct = default)
    {
        try
        {
            var o = _opts.CurrentValue;
            if (string.IsNullOrWhiteSpace(o.BaseUrl)) return false;
            var url = new Uri(new Uri(o.BaseUrl), $"{o.ApiBasePath.TrimStart('/')}/ready");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("PrintShopCompanion", ThisApp.Version));
            using var resp = await _http.SendAsync(req, timeoutCts.Token);
            // ANY status code is an ANSWER — the backend is reachable.
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the CALLER cancelled — not a reachability verdict
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TimeoutException)
        {
            return false; // DNS / TCP / TLS / probe timeout — genuinely unreachable
        }
    }

    /// <summary>
    /// Add <c>Authorization: Bearer &lt;deviceToken&gt;</c> to the request.
    /// This is the auth model the production backend expects per the
    /// integration guide (section 2.1). The previous v0.4.6 code used
    /// custom headers (X-PrintShop-Device-Token) — the production backend
    /// does NOT recognize those.
    /// <para>Also sends <c>X-PrintShop-Companion-Version</c> so the backend's
    /// version telemetry / future 426 gate works (Phase 0 audit: the header
    /// was declared in the contract but never actually sent).</para>
    /// </summary>
    private void AddAuth(HttpRequestMessage req)
    {
        var token = _auth.CurrentDeviceToken;
        if (token is null) return;
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("PrintShopCompanion", ThisApp.Version));
        if (!string.IsNullOrEmpty(CompanionProtocol.AppVersionHeader))
        {
            try { req.Headers.Add(CompanionProtocol.AppVersionHeader, ThisApp.Version); }
            catch { /* header add is best-effort */ }
        }
    }

    /// <summary>
    /// v1.0.2: merge the latest known identity into the non-secret pairing
    /// metadata file next to the device token (atomic write; null fields keep
    /// their previous values). Never throws — diagnostics metadata is never
    /// security state.
    /// </summary>
    private void TryUpdatePairingMetadata(string? shopId = null, string? shopName = null, bool verified = false)
    {
        try
        {
            var existing = DevicePairingMetadataStore.Load(_layout) ?? new DevicePairingMetadata();
            DevicePairingMetadataStore.Save(_layout, existing with
            {
                AgentId = _serverAgentId ?? existing.AgentId,
                ShopId = shopId ?? existing.ShopId,
                ShopName = shopName ?? existing.ShopName,
                DeviceName = _device?.Hostname ?? Environment.MachineName,
                PairedAtUtc = verified ? DateTimeOffset.UtcNow : existing.PairedAtUtc,
                LastVerifiedUtc = verified ? DateTimeOffset.UtcNow : existing.LastVerifiedUtc,
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Pairing metadata update skipped (non-fatal)");
        }
    }

    private Uri ApiUrl(string relative) => new(_shop!.BaseUrl, $"{_shop.ApiBasePath.TrimStart('/')}/{relative.TrimStart('/')}");

    /// <summary>
    /// Resolve the path to the DPAPI-encrypted RAW device-token file (token
    /// rotation + paste-pair persistence write here; restore reads it first).
    /// The <see cref="LocalStorageLayout"/> OWNS the path — it honours
    /// <c>Storage:RawDeviceTokenPath</c> and derives from
    /// <c>Storage:DeviceTokenPath</c> (see LocalStorageLayout's constructor).
    /// </summary>
    private string ResolveDeviceTokenPath()
    {
        // v0.8.1 (storage-path override fix): a backend constructed WITHOUT a
        // layout must never touch disk. The previous fallback silently
        // resolved to the REAL %AppData%\PrintShop\Companion\device.dat —
        // "backward compat with tests that don't inject the layout" — which is
        // exactly how Windows CI runs 319/320/47423211536 were polluted (a
        // layout-less test persisted a token into the machine-global profile
        // and every fail-closed test read the phantom credential back).
        // Production DI always injects the LocalStorageLayout singleton
        // (InfrastructureModule); fail fast instead of guessing a
        // machine-global path.
        if (_layout is null)
            throw new InvalidOperationException(
                "HttpPrintShopBackend requires a LocalStorageLayout to resolve device-token paths — "
                + "refusing to guess a machine-global location. Production DI injects the layout singleton; "
                + "tests must construct one with StorageOptions.DeviceTokenPath pinned to a temp root.");
        return _layout.RawDeviceTokenPath;
    }

    /// <summary>
    /// v0.8.0 (Phase 0.3 fix): format-aware device-token read. Returns the
    /// best persisted raw token, or null when nothing restorable exists.
    /// Read order:
    /// <list type="number">
    /// <item><c>RawDeviceTokenPath</c> — the current raw-format file (written
    /// by rotation / PersistDeviceTokenAsync since v0.8.0).</item>
    /// <item>Legacy shared file (<c>layout.DeviceTokenPath</c>) — BEFORE
    /// v0.8.0 rotation and the bundle writer both targeted this path. If
    /// the decrypted plaintext starts with <c>{</c> it is the JSON bundle:
    /// extract <c>deviceToken.token</c> instead of sending JSON as a token
    /// (the guaranteed-401 collision). Otherwise it is a legacy raw-format
    /// file — use it as-is.</item>
    /// </list>
    /// </summary>
    private async Task<string?> TryReadPersistedTokenAsync(CancellationToken ct)
    {
        // The persisted files are tiny (hundreds of bytes) and DPAPI is a
        // sync Win32 API — run the sync core off the caller's context.
        return await Task.Run(() => TryReadPersistedToken(), ct);
    }

    /// <summary>Synchronous core shared by RestoreAsync and the lazy restore.</summary>
    private string? TryReadPersistedToken()
    {
        var rawPath = ResolveDeviceTokenPath();
        if (File.Exists(rawPath))
        {
            try
            {
                var rawPlain = ProtectedData.Unprotect(
                    File.ReadAllBytes(rawPath), null, DataProtectionScope.CurrentUser);
                var token = System.Text.Encoding.UTF8.GetString(rawPlain);
                if (!string.IsNullOrWhiteSpace(token) && !token.TrimStart().StartsWith('{'))
                    return token;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Raw device-token file at {Path} failed to load — trying legacy locations", rawPath);
            }
        }

        // Legacy shared file (pre-v0.8.0 rotation writes / login bundles).
        if (_layout is not null)
        {
            var sharedPath = _layout.DeviceTokenPath;
            if (File.Exists(sharedPath) && !string.Equals(sharedPath, rawPath, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var plain = ProtectedData.Unprotect(
                        File.ReadAllBytes(sharedPath), null, DataProtectionScope.CurrentUser);
                    var text = System.Text.Encoding.UTF8.GetString(plain).TrimStart();
                    if (text.StartsWith('{'))
                    {
                        // JSON bundle — extract the embedded device token
                        // instead of mis-parsing the whole bundle as a token.
                        var bundle = JsonSerializer.Deserialize<BundleDto>(text);
                        var t = bundle?.DeviceToken?.Token;
                        if (!string.IsNullOrWhiteSpace(t)) return t;
                    }
                    else if (!string.IsNullOrWhiteSpace(text))
                    {
                        return text; // legacy raw-format file
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Legacy credential file at {Path} failed to load", sharedPath);
                }
            }
        }
        return null;
    }

    /// <summary>Shape of the JSON credential bundle for format-aware restore.</summary>
    private sealed class BundleDto
    {
        public BundleDeviceTokenDto? DeviceToken { get; set; }
    }

    private sealed class BundleDeviceTokenDto
    {
        public string? Token { get; set; }
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Phase 11 hardening — the download URL is SERVER-CONTROLLED (it rides
    /// in the job dispatch payload). A compromised or hostile backend must
    /// not be able to point the companion at non-HTTP schemes:
    /// <c>file:///C:/Windows/...</c> (local file read into the print queue),
    /// <c>ftp://</c>, <c>smb://</c> (UNC exfiltration), custom OS handlers,
    /// etc. Only <c>http</c> and <c>https</c> absolute URIs are accepted —
    /// http remains allowed because the backend base URL is operator
    /// configurable (staging/dev servers on plain http) and presigned URLs
    /// inherit that scheme.
    /// </summary>
    internal static void ValidateDownloadUrl(Uri url)
    {
        if (url is null)
            throw new InvalidOperationException("Download URL is missing (null) — refusing to download.");
        if (!url.IsAbsoluteUri)
            throw new InvalidOperationException($"Download URL '{url}' is not absolute — refusing to download.");
        if (!string.Equals(url.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(url.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Download URL scheme must be http or https, got '{url.Scheme}' (hostile backend?). Refusing to download '{url}'.");
    }

    private PrintJobRecord MapToRecord(PrintJobDto dto) => new()
    {
        JobId = dto.JobId,
        // D-12: stamp the paired shop id (audit: ShopId was always "" here).
        ShopId = _shop?.Id ?? "",
        DeviceId = CurrentDevice?.DeviceId ?? "",
        Title = dto.Filename,
        PrinterName = null,
        // Contract v1.2: task-level settings are the TRUTH for planner-built
        // tasks; the file-level fields are the legacy fallback.
        Copies = dto.Task?.Copies ?? dto.Copies,
        PageRange = dto.Task?.PageRange ?? dto.PageRange,
        PaperSize = dto.Task?.PaperSize ?? dto.PaperSize,
        ColorMode = dto.Task?.ColorMode ?? dto.ColorMode,
        Color = (dto.Task?.ColorMode ?? dto.ColorMode) == "color",
        Duplex = dto.Task?.Duplex ?? dto.Duplex,
        // Prefer the imposed task PDF (duplex/n-up already applied) when
        // present; the original downloadUrl + its sha256 are the legacy fallback.
        PdfUrl = Uri.TryCreate(dto.TaskDownloadUrl ?? dto.DownloadUrl, UriKind.Absolute, out var u) ? u : null,
        // The integrity gate verifies the bytes we actually download: the
        // task PDF's own hash when using taskDownloadUrl (the original's
        // pdfSha256 would never match the imposed bytes), else the original's.
        PdfSha256 = dto.TaskDownloadUrl is null ? dto.PdfSha256 : dto.TaskPdfSha256,
        Status = JobStatus.Pending,
        AttemptCount = 0,
        CreatedAt = DateTimeOffset.UtcNow,
        QueuedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    /// <summary>Truncate a string to the SaaS zod cap (the server 400s over-length strings).</summary>
    private static string? TruncateForWire(string? s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max];

    public void Dispose() => _http.Dispose();
}

/// <summary>Process-wide statics: device id, app version, install path.</summary>
internal static class ThisApp
{
    public static Guid DeviceId { get; set; } = LoadOrMintDeviceId();
    public static string Version { get; } =
        typeof(ThisApp).Assembly.GetName().Version?.ToString() ?? "0.1.0";

    private static Guid LoadOrMintDeviceId()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PrintShop", "Companion", "device-id.txt");

        // v0.7.16: the CI test matrix runs two testhost processes in
        // parallel on ONE machine (net10.0 + net10.0-windows legs), and
        // both legs static-initialize ThisApp. The old read-then-write
        // raced on the shared file: one process held device-id.txt while
        // the other's File.ReadAllText threw IOException, poisoning the
        // type initializer (TypeInitializationException) for every later
        // test in that leg. Read with FileShare so a concurrent writer
        // doesn't fault us, retry briefly, and never let this path throw:
        // a minted-but-unshared id is fine for a test process; the app
        // itself is single-process and keeps the durable behavior.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (TryReadDeviceId(path, out var existing)) return existing;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var fresh = Guid.NewGuid();
                File.WriteAllText(path, fresh.ToString());
                return fresh;
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException)
            {
                return Guid.NewGuid();
            }
        }
    }

    private static bool TryReadDeviceId(string path, out Guid id)
    {
        id = default;
        if (!File.Exists(path)) return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return Guid.TryParse(reader.ReadToEnd(), out id);
        }
        catch (IOException)
        {
            // Locked even with FileShare (writer mid-replace) — treat as
            // absent so the caller retries / re-mints.
            return false;
        }
    }
}
