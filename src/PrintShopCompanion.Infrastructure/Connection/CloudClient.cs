namespace PrintShopCompanion.Infrastructure.Connection;

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Storage;
using PrintShopCompanion.Shared.Constants;

/// <summary>
/// The one cloud client of the v2.0 rebuild (replaces HttpPrintShopBackend +
/// HttpShopBackend). Implements the agent protocol of COMPANION_V1_CONTRACT
/// v1.3 exactly: device-token auth, §14 retry policy, envelope parsing, and
/// the honest failure taxonomy (<see cref="DeviceTokenRejectedException"/>,
/// <see cref="DeviceDisabledException"/>, <see cref="BackendMisconfiguredException"/>).
///
/// <para>Credential lifecycle: the in-memory state lives in
/// <see cref="AuthSessionState"/> (the single authoritative store); the DPAPI
/// persistence in <see cref="DeviceTokenStore"/>. Pairing methods persist
/// BEFORE returning so a crash immediately after cannot lose the credential
/// (contract §15: persist before acknowledging anything else).</para>
/// </summary>
public sealed class CloudClient : ICloudClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly IOptionsMonitor<BackendOptions> _options;
    private readonly AuthSessionState _auth;
    private readonly DeviceTokenStore _tokenStore;
    private readonly LocalStorageLayout _layout;
    private readonly ILogger<CloudClient> _logger;
    private readonly string _appVersion;

    public CloudClient(
        HttpClient http,
        IOptionsMonitor<BackendOptions> options,
        AuthSessionState auth,
        DeviceTokenStore tokenStore,
        LocalStorageLayout layout,
        ILogger<CloudClient> logger,
        string? appVersion = null)
    {
        _http = http;
        _options = options;
        _auth = auth;
        _tokenStore = tokenStore;
        _layout = layout;
        _logger = logger;
        _appVersion = appVersion ?? "0.0.0";
    }

    // ─── URL / auth helpers ───────────────────────────────────────────────

    private string ApiUrl(string path) =>
        $"{_options.CurrentValue.BaseUrl.TrimEnd('/')}/{_options.CurrentValue.ApiBasePath.Trim('/')}/{path}";

    private void EnsureAuthenticated()
    {
        if (!_auth.HasDeviceToken)
            throw new InvalidOperationException(
                "Device is not paired — no device token. Pair first (ticket or pasted token).");
    }

    private void AddAuth(HttpRequestMessage req)
    {
        var token = _auth.CurrentDeviceToken?.Token;
        if (!string.IsNullOrEmpty(token))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("X-PrintShop-Companion-Version", _appVersion);
        req.Headers.Add("x-request-id", Guid.NewGuid().ToString("N"));
    }

    // ─── §14 retry core ───────────────────────────────────────────────────

    private static readonly int[] BackoffSeconds = [1, 2, 4, 8, 16, 30];

    /// <summary>
    /// Sends with the contract §14 policy. 401/403-disabled never retry;
    /// 429 honours Retry-After (cap 30 s); 5xx + transport errors back off
    /// (1, 2, 4, 8, 16, 30 s) up to 5 attempts; other 4xx fail fast.
    /// </summary>
    internal async Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> build,
        CancellationToken ct = default)
    {
        Exception? lastTransport = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            HttpResponseMessage resp;
            try
            {
                // HttpRequestMessage cannot be reused across sends; the builder
                // delegate manufactures a fresh one each attempt.
                resp = await _http.SendAsync(build(), ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The per-request timeout fired — treat like a transport error.
                lastTransport = new TimeoutException("The request timed out");
                if (attempt == 4) throw new BackendUnreachableException("The backend did not answer within the request timeout after 5 attempts");
                await Task.Delay(TimeSpan.FromSeconds(BackoffSeconds[attempt]), ct);
                continue;
            }
            catch (OperationCanceledException) { throw; }
            catch (HttpRequestException ex)
            {
                lastTransport = ex;
                if (attempt == 4) throw new BackendUnreachableException("The backend is unreachable after 5 attempts", ex);
                await Task.Delay(TimeSpan.FromSeconds(BackoffSeconds[attempt]), ct);
                continue;
            }

            if (resp.IsSuccessStatusCode) return resp;

            var status = (int)resp.StatusCode;
            if (status == 401)
            {
                var body = await SafeReadBodyAsync(resp, ct);
                throw new DeviceTokenRejectedException(
                    $"The backend rejected the device token (401). {body?.Error?.Message ?? "The token was revoked, rotated away, or never valid."}",
                    body?.Error?.Code ?? "DEVICE_TOKEN_INVALID");
            }
            if (status == 403)
            {
                var body = await SafeReadBodyAsync(resp, ct);
                if (string.Equals(body?.Error?.Code, "DEVICE_DISABLED", StringComparison.Ordinal))
                    throw new DeviceDisabledException(
                        "This device is disabled by the shopkeeper (DEVICE_DISABLED). Re-enable it from the web dashboard.");
                throw new BackendMisconfiguredException(
                    $"The backend refused the call (403 {body?.Error?.Code ?? "FORBIDDEN"}): {body?.Error?.Message ?? "unknown reason"}");
            }
            if (status == 429)
            {
                var retryAfter = RetryAfter(resp);
                resp.Dispose();
                if (attempt == 4) throw new HttpRequestException("Rate limited (429) and the retry budget is exhausted");
                var delay = retryAfter is > 0 ? Math.Min(retryAfter.Value, 30) : BackoffSeconds[attempt];
                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
                continue;
            }
            if (status >= 500)
            {
                // v1.0.2: 500 AUTH_CONFIGURATION_ERROR is a SERVER configuration
                // failure — an operator problem that retrying cannot fix. Fail fast.
                var body = await SafeReadBodyAsync(resp, ct);
                if (string.Equals(body?.Error?.Code, "AUTH_CONFIGURATION_ERROR", StringComparison.Ordinal))
                {
                    resp.Dispose();
                    throw new BackendMisconfiguredException(
                        "The backend's authentication is misconfigured (AUTH_CONFIGURATION_ERROR). This is a server-side problem — contact support; re-pairing will not fix it.");
                }
                if (attempt == 4)
                {
                    resp.Dispose();
                    throw new BackendUnreachableException($"The backend failed with {status} after 5 attempts: {body?.Error?.Message}");
                }
                await Task.Delay(TimeSpan.FromSeconds(BackoffSeconds[attempt]), ct);
                continue;
            }

            // Other 4xx: parse the envelope and fail fast (contract: do not retry).
            var errBody = await SafeReadBodyAsync(resp, ct);
            resp.Dispose();
            throw new BackendMisconfiguredException(
                $"The backend refused the call ({status} {errBody?.Error?.Code ?? "ERROR"}): {errBody?.Error?.Message ?? "validation failed"}");
        }
        throw lastTransport ?? new BackendUnreachableException("The backend is unreachable");
    }

    private static int? RetryAfter(HttpResponseMessage resp)
    {
        var ra = resp.Headers?.RetryAfter;
        if (ra is null) return null;
        if (ra.Delta is { } delta) return (int)Math.Min(delta.TotalSeconds, 30);
        if (ra.Date is { } date) return (int)Math.Min(Math.Max(0, (date - DateTimeOffset.UtcNow).TotalSeconds), 30);
        return null;
    }

    private async Task<ApiEnvelope<TData>?> SafeReadJsonAsync<TData>(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            return await resp.Content.ReadFromJsonAsync<ApiEnvelope<TData>>(Json, ct);
        }
        catch (JsonException)
        {
            // Not JSON — an HTML error page from a misconfigured gateway.
            var snippet = string.Empty;
            try
            {
                var raw = await resp.Content.ReadAsStringAsync(ct);
                snippet = raw.Length > 120 ? raw[..120] + "…" : raw;
            }
            catch { /* best effort */ }
            throw new BackendMisconfiguredException(
                $"The backend did not answer with the contract envelope (HTTP {(int)resp.StatusCode}); first bytes: {snippet}");
        }
    }

    private async Task<ApiEnvelope<object>?> SafeReadBodyAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try { return await resp.Content.ReadFromJsonAsync<ApiEnvelope<object>>(Json, ct); }
        catch { return null; }
    }

    // ─── Pairing & credentials ────────────────────────────────────────────

    public async Task<PairResult> PairWithTicketAsync(string ticket, string deviceName, string? version = null, string? os = null, string? printerName = null, CancellationToken ct = default)
    {
        // Local validation BEFORE the network call — fail fast with a clear,
        // user-safe error (caps match the actual SaaS zod schema).
        if (string.IsNullOrWhiteSpace(ticket))
            throw new PairingTicketException("VALIDATION_ERROR", isExpired: false, "Pairing code cannot be empty.");
        // Contract §2: 64 hex chars. Tolerate a messy paste: strip ALL copy
        // noise (whitespace anywhere, zero-width chars, BOM) — Trim alone
        // misses a newline in the MIDDLE, which the website's two-line code
        // rendering produces (v1.0.0 field report: a valid 64-hex code was
        // rejected as "not exactly 64 hex characters" because of exactly this).
        var trimmed = PairingSecretSanitizer.Clean(ticket);
        if (trimmed.Length != 64 || !trimmed.All(c => "0123456789abcdefABCDEF".Contains(c)))
            throw new PairingTicketException("VALIDATION_ERROR", isExpired: false,
                "Pairing code must be 64 hex characters. Check that you copied the whole code.");
        if (string.IsNullOrWhiteSpace(deviceName))
            throw new PairingTicketException("VALIDATION_ERROR", isExpired: false, "Device name is required.");
        if (deviceName.Length > 120)
            throw new PairingTicketException("VALIDATION_ERROR", isExpired: false, "Device name must be 120 characters or fewer.");
        if (version is { Length: > 40 })
            throw new PairingTicketException("VALIDATION_ERROR", isExpired: false, "Version string must be 40 characters or fewer.");
        if (os is { Length: > 40 })
            throw new PairingTicketException("VALIDATION_ERROR", isExpired: false, "OS string must be 40 characters or fewer.");
        if (printerName is { Length: > 200 })
            throw new PairingTicketException("VALIDATION_ERROR", isExpired: false, "Printer name must be 200 characters or fewer.");

        var payload = new Dictionary<string, object?>
        {
            ["ticket"] = trimmed,
            ["deviceName"] = deviceName,
            ["version"] = version ?? _appVersion,
            ["os"] = os ?? Environment.OSVersion.ToString(),
            ["printerName"] = printerName,
        };
        HttpResponseMessage resp;
        try
        {
            resp = await SendAsync(() => JsonRequest(HttpMethod.Post, ApiUrl("companion/pair"), payload, auth: false), ct);
        }
        catch (DeviceTokenRejectedException ex)
        {
            // Pair-endpoint 401 is a TICKET failure, not a device-token failure —
            // rethrow as the typed pairing exception with the envelope code.
            throw new PairingTicketException("UNAUTHORIZED", IsExpiredText(ex.Message),
                "The pairing code was not recognized (it may have expired). Generate a new one on the website.");
        }
        catch (BackendMisconfiguredException ex)
        {
            throw new PairingTicketException("PAIRING_TRANSPORT", isExpired: false, ex.Message);
        }
        using (resp)
        {
            var envelope = await SafeReadJsonAsync<PairWireDto>(resp, ct)
                ?? throw new BackendMisconfiguredException("Empty pairing response");
            var data = envelope.Data ?? throw new BackendMisconfiguredException("Pairing response has no data");
            var result = new PairResult
            {
                AgentId = data.AgentId ?? throw new BackendMisconfiguredException("Pairing response is missing agentId"),
                DeviceToken = data.DeviceToken ?? throw new BackendMisconfiguredException("Pairing response is missing deviceToken"),
                ShopId = data.ShopId ?? throw new BackendMisconfiguredException("Pairing response is missing shopId"),
                ShopName = data.ShopName ?? "(unknown shop)",
                ProtocolVersion = data.ProtocolVersion ?? 1,
            };
            PersistPairing(result, machineId: null);
            return result;
        }
    }

    public async Task<PairResult> PairWithDeviceTokenAsync(string deviceToken, string deviceName, string? version = null, string? os = null, CancellationToken ct = default)
    {
        // Same messy-paste cleaning as the ticket path (a pasted token with a
        // mid-string newline would otherwise go out as a dead Bearer credential).
        var cleaned = PairingSecretSanitizer.Clean(deviceToken ?? "");
        // Stage the pasted token in memory only (no persistence yet), validate it
        // live via /agents/me (contract §15c: any device-token-authed call acts as
        // the validator), then persist only after it proves live.
        _auth.SetDeviceToken(new DeviceToken { AgentId = "", ShopId = "", Token = cleaned });
        try
        {
            var status = await GetAgentStatusAsync(ct);
            var result = new PairResult
            {
                AgentId = status.AgentId ?? throw new BackendMisconfiguredException("/agents/me is missing agentId"),
                DeviceToken = cleaned,
                ShopId = status.ShopId ?? throw new BackendMisconfiguredException("/agents/me is missing shopId"),
                ShopName = status.ShopName ?? "(unknown shop)",
                ProtocolVersion = 1,
            };
            PersistPairing(result, machineId: status.MachineId);
            return result;
        }
        catch
        {
            _auth.ClearDeviceToken();
            throw;
        }
    }

    private static bool IsExpiredText(string message) =>
        message.Contains("expired", StringComparison.OrdinalIgnoreCase);

    private void PersistPairing(PairResult result, string? machineId)
    {
        // Persist FIRST (a crash between pairing and the next call must not lose
        // the only copy of the token), then mirror into the in-memory state.
        // On a non-Windows host DPAPI is unavailable: the failure is logged and
        // pairing still succeeds (the OLD client had the same semantics — the
        // credential simply cannot be persisted on that platform).
        try
        {
            _tokenStore.SaveAsync(new StoredCredentials
            {
                DeviceToken = new DeviceToken
                {
                    AgentId = result.AgentId,
                    ShopId = result.ShopId,
                    Token = result.DeviceToken,
                    ShopName = result.ShopName,
                    ProtocolVersion = result.ProtocolVersion,
                },
                MachineId = machineId ?? MachineIdentity,
            }, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (PlatformNotSupportedException ex)
        {
            _logger.LogWarning(ex, "DPAPI persistence unavailable on this host — the credential lives in memory only for this session");
        }

        ApplyPairingToState(result);
        DevicePairingMetadataStore.Save(_layout, new DevicePairingMetadata
        {
            AgentId = result.AgentId,
            ShopId = result.ShopId,
            ShopName = result.ShopName,
            DeviceName = Environment.MachineName,
            PairedAtUtc = DateTimeOffset.UtcNow,
            LastVerifiedUtc = DateTimeOffset.UtcNow,
        });
        _logger.LogInformation(
            "Paired as agent {AgentId} for shop {ShopName} ({ShopId}) — token DPAPI-persisted",
            result.AgentId, result.ShopName, result.ShopId);
    }

    private void ApplyPairingToState(PairResult result)
    {
        _auth.SetDeviceToken(new DeviceToken
        {
            AgentId = result.AgentId,
            ShopId = result.ShopId,
            Token = result.DeviceToken,
            ShopName = result.ShopName,
            ProtocolVersion = result.ProtocolVersion,
        });
        _auth.SetShop(new ShopInfo
        {
            Id = result.ShopId,
            Name = result.ShopName,
            Slug = result.ShopId, // pairing does not carry the slug; the id is a stable stand-in
        });
        _auth.SetDevice(new DeviceRegistration
        {
            DeviceId = result.AgentId,
            ShopId = result.ShopId,
            Hostname = Environment.MachineName,
            OperatingSystem = Environment.OSVersion.ToString(),
            AppVersion = _appVersion,
            RegisteredAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow,
            Name = Environment.MachineName,
        });
    }

    public async Task<TokenRotationResult> RotateDeviceTokenAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        using var resp = await SendAsync(() => JsonRequest(HttpMethod.Post, ApiUrl("companion/token/rotate"), new { }, auth: true), ct);
        var envelope = await SafeReadJsonAsync<RotateWireDto>(resp, ct)
            ?? throw new BackendMisconfiguredException("Empty rotation response");
        var data = envelope.Data ?? throw new BackendMisconfiguredException("Rotation response has no data");
        if (string.IsNullOrEmpty(data.DeviceToken))
            throw new BackendMisconfiguredException("Rotation response is missing the new deviceToken");

        var old = _auth.CurrentDeviceToken;
        // Persist the NEW token before anything else (contract §15: persist
        // before continuing other traffic; the old token stays valid server-side
        // for the 10-minute overlap window as recovery insurance).
        try
        {
            await _tokenStore.SaveAsync(new StoredCredentials
            {
                DeviceToken = new DeviceToken
                {
                    AgentId = old?.AgentId ?? "",
                    ShopId = old?.ShopId ?? "",
                    Token = data.DeviceToken,
                    ShopName = old?.ShopName,
                    ProtocolVersion = old?.ProtocolVersion ?? 1,
                },
                MachineId = MachineIdentity,
            }, ct);
        }
        catch (PlatformNotSupportedException ex)
        {
            _logger.LogWarning(ex, "DPAPI persistence unavailable on this host — the new credential lives in memory only for this session");
        }
        ApplyPairingToState(new PairResult
        {
            AgentId = old?.AgentId ?? "",
            DeviceToken = data.DeviceToken,
            ShopId = old?.ShopId ?? "",
            ShopName = old?.ShopName ?? "(unknown shop)",
        });
        _logger.LogInformation("Device token rotated and persisted at {RotatedAt}", data.RotatedAt);
        return new TokenRotationResult(
            data.DeviceToken,
            data.RotatedAt ?? DateTimeOffset.UtcNow,
            OverlapExpiresAt: null,
            Warning: null);
    }

    public async Task RevokeDeviceAsync(CancellationToken ct = default)
    {
        // Local-only: clear memory + DPAPI store + pairing metadata. The server
        // side is the shopkeeper's action (DELETE /shops/me/devices/:id).
        _auth.ClearDeviceToken();
        _auth.ClearDevice();
        _auth.ClearShop();
        await _tokenStore.ClearAsync(ct);
        try { File.Delete(DevicePairingMetadataStore.PathFor(_layout)); } catch { /* best effort */ }
        _logger.LogWarning("Local device credential revoked (cleared)");
    }

    public async Task<AgentStatus> GetAgentStatusAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        using var resp = await SendAsync(() => JsonRequest(HttpMethod.Get, ApiUrl("agents/me"), null, auth: true), ct);
        var envelope = await SafeReadJsonAsync<AgentMeWireDto>(resp, ct)
            ?? throw new BackendMisconfiguredException("Empty /agents/me response");
        var d = envelope.Data ?? throw new BackendMisconfiguredException("/agents/me has no data");
        return new AgentStatus(
            d.AgentId, d.Name, d.ShopId, d.ShopName, d.IsEnabled, d.Presence,
            d.LastSeenAt, d.MachineId, d.AppVersion);
    }

    // ─── Liveness & realtime credentials ──────────────────────────────────

    public async Task<HeartbeatResult> HeartbeatAsync(CancellationToken ct = default, string? printerName = null)
    {
        EnsureAuthenticated();
        var payload = new Dictionary<string, object?>
        {
            ["printerName"] = printerName,
            ["version"] = _appVersion,
            ["os"] = Environment.OSVersion.ToString(),
        };
        using var resp = await SendAsync(() => JsonRequest(HttpMethod.Post, ApiUrl("agents/heartbeat"), payload, auth: true), ct);
        var envelope = await SafeReadJsonAsync<HeartbeatWireDto>(resp, ct)
            ?? throw new BackendMisconfiguredException("Empty heartbeat response");
        var d = envelope.Data;
        return new HeartbeatResult(
            d?.Ts ?? DateTimeOffset.UtcNow,
            TokenStillValid: true,
            RecommendedBackendVersion: null);
    }

    public async Task<string> ExchangeDeviceTokenForJwtAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        using var resp = await SendAsync(() => JsonRequest(HttpMethod.Post, ApiUrl("agents/token"), new { }, auth: true), ct);
        var envelope = await SafeReadJsonAsync<TokenWireDto>(resp, ct)
            ?? throw new BackendMisconfiguredException("Empty token response");
        var accessToken = envelope.Data?.AccessToken;
        if (string.IsNullOrEmpty(accessToken))
            throw new BackendMisconfiguredException("Token response is missing accessToken");
        return accessToken;
    }

    public async Task<bool> IsReachableAsync(CancellationToken ct = default)
    {
        // "Reachable" means the backend ANSWERED — including 401/403 (the link
        // state machine wants to distinguish unreachable from rejected).
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var req = new HttpRequestMessage(HttpMethod.Get, ApiUrl("agents/me"));
            AddAuth(req);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or OperationCanceledException)
        {
            return false;
        }
    }

    // ─── Print jobs ───────────────────────────────────────────────────────

    public async Task<IReadOnlyList<PrintJobRecord>> FetchPendingJobsAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        using var resp = await SendAsync(() => JsonRequest(HttpMethod.Get, ApiUrl("agents/jobs/pending"), null, auth: true), ct);
        var envelope = await SafeReadJsonAsync<PendingJobsWireEnvelope>(resp, ct)
            ?? throw new BackendMisconfiguredException("Empty pending-jobs response");
        var data = envelope.Data ?? new PendingJobsWireEnvelope();

        // failedJobs are dead server-side — log, never enqueue (contract §9).
        if (data.FailedJobs is { Count: > 0 } failed)
            _logger.LogWarning(
                "Backend reported {Count} failed job(s): {Summary}",
                failed.Count,
                string.Join("; ", failed.Take(5).Select(f => $"{f.JobId}={f.Code ?? "UNKNOWN"}: {f.Message}")));

        var shopId = _auth.CurrentShop?.Id ?? "";
        var deviceId = _auth.CurrentDevice?.DeviceId ?? "";
        return (data.Jobs ?? [])
            .Where(j => j?.JobId is not null)
            .Select(j => JobMapping.ToRecord(j!, shopId, deviceId))
            .ToList();
    }

    public async Task<JobStatusReport> ReportJobStatusAsync(string jobId, string status, string? printerName = null, string? errorMessage = null, int? attempt = null, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var payload = new Dictionary<string, object?>
        {
            ["status"] = status,
            ["printerName"] = printerName,
        };
        if (!string.IsNullOrEmpty(errorMessage)) payload["lastError"] = errorMessage;
        if (attempt is > 0) payload["attempt"] = attempt;
        using var resp = await SendAsync(() => JsonRequest(HttpMethod.Post, ApiUrl($"agents/jobs/{jobId}/status"), payload, auth: true), ct);
        var envelope = await SafeReadJsonAsync<StatusWireDto>(resp, ct)
            ?? throw new BackendMisconfiguredException("Empty status response");
        var d = envelope.Data ?? new StatusWireDto();
        return new JobStatusReport(d.JobId, d.Status, d.Applied, d.Skipped, d.Reason);
    }

    public async Task<ReceiptAcknowledgement> MarkJobReceivedAsync(string jobId, string checksum, long sizeBytes, DateTimeOffset receivedAt, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var payload = new
        {
            checksum = checksum.StartsWith("sha256:", StringComparison.Ordinal) ? checksum[7..] : checksum,
            fileSize = sizeBytes,
            receivedAt = receivedAt,
        };
        using var resp = await SendAsync(() => JsonRequest(HttpMethod.Post, ApiUrl($"agents/jobs/{jobId}/received"), payload, auth: true), ct);
        var envelope = await SafeReadJsonAsync<ReceivedWireDto>(resp, ct)
            ?? throw new BackendMisconfiguredException("Empty receipt response");
        var d = envelope.Data ?? new ReceivedWireDto();
        return new ReceiptAcknowledgement(
            d.JobId ?? jobId,
            d.Received,
            d.CleanupScheduled ? receivedAt.AddMinutes(15) : null,
            d.Skipped,
            d.Reason);
    }

    public async Task<DownloadedPdf> DownloadPdfAsync(string jobId, Uri pdfUrl, string? expectedSha256, CancellationToken ct = default)
    {
        if (pdfUrl.IsAbsoluteUri is false) throw new ArgumentException("pdfUrl must be absolute", nameof(pdfUrl));
        ValidateDownloadUrl(pdfUrl, jobId);
        var target = _layout.GetPdfPath(jobId, "queued");
        var tmp = _layout.GetIncomingTempPath(jobId);
        Directory.CreateDirectory(_layout.JobsQueuedDir);
        Directory.CreateDirectory(_layout.JobsIncomingDir);

        await using (var disk = File.Create(tmp))
        using (var hasher = SHA256.Create())
        await using (var crypto = new CryptoStream(disk, hasher, CryptoStreamMode.Write))
        {
            // The presigned URL carries its own authorization — never add ours.
            using var req = new HttpRequestMessage(HttpMethod.Get, pdfUrl);
            req.Headers.Add("x-request-id", Guid.NewGuid().ToString("N"));
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var cloud = await resp.Content.ReadAsStreamAsync(ct);
            long written = 0;
            var buffer = new byte[81920];
            int read;
            while ((read = await cloud.ReadAsync(buffer, ct)) > 0)
            {
                written += read;
                if (written > CompanionProtocol.MaxPdfBytes)
                    throw new InvalidOperationException($"PDF exceeds the {CompanionProtocol.MaxPdfBytes / (1024 * 1024)} MB cap — refusing to download");
                await crypto.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            await crypto.FlushFinalBlockAsync(ct);
            var sha = Convert.ToHexString(hasher.Hash!).ToLowerInvariant();
            if (!string.IsNullOrEmpty(expectedSha256) &&
                !string.Equals(sha, expectedSha256.ToLowerInvariant(), StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"PDF SHA-256 mismatch for job {jobId}: expected {expectedSha256}, downloaded {sha} — refusing to print a document that fails verification");
            File.Move(tmp, target, overwrite: true);
            return new DownloadedPdf(target, sha, written);
        }
    }

    public async Task<LeaseRenewalResult> RenewJobLeaseAsync(string jobId, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        using var resp = await SendAsync(() => JsonRequest(HttpMethod.Post, ApiUrl($"agents/jobs/{jobId}/lease/renew"), null, auth: true), ct);
        var envelope = await SafeReadJsonAsync<LeaseWireDto>(resp, ct)
            ?? throw new BackendMisconfiguredException("Empty lease-renew response");
        var d = envelope.Data ?? new LeaseWireDto();
        return new LeaseRenewalResult(d.LeaseExpiresAt, d.Stale, d.Reason);
    }

    // ─── Remote commands ──────────────────────────────────────────────────

    public async Task<IReadOnlyList<PendingCommand>> FetchPendingCommandsAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        using var resp = await SendAsync(() => JsonRequest(HttpMethod.Get, ApiUrl("companion/commands"), null, auth: true), ct);
        var envelope = await SafeReadJsonAsync<CommandsWireEnvelope>(resp, ct)
            ?? throw new BackendMisconfiguredException("Empty commands response");
        var d = envelope.Data ?? new CommandsWireEnvelope();
        var commands = d.Commands ?? [];
        return commands
            .Where(c => c?.CommandId is not null && c.CommandType is not null)
            .Select(c => new PendingCommand
            {
                Id = c!.CommandId!,
                CommandType = c.CommandType!,
                // The SaaS sends the payload as a JSON OBJECT; re-serialize to a
                // string so the executor parses job-specific fields (contract §6).
                PayloadJson = SerializePayload(c.Payload),
                IssuedAt = c.IssuedAt,
                ExpiresAt = c.ExpiresAt ?? DateTimeOffset.UtcNow.AddMinutes(5),
            })
            .ToList();
    }

    private static string SerializePayload(object? payload) =>
        payload switch
        {
            null => "{}",
            JsonElement { ValueKind: JsonValueKind.Object } je => je.GetRawText(),
            JsonElement { ValueKind: JsonValueKind.String } je => je.GetString() is { } s && s.TrimStart().StartsWith('{') ? s : "{}",
            _ => "{}",
        };

    public async Task<CommandReportResult> ReportCommandStatusAsync(string commandId, string status, string? result = null, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var payload = new Dictionary<string, object?>
        {
            ["commandId"] = commandId,
            ["status"] = status,
            ["result"] = result,
        };
        using var resp = await SendAsync(() => JsonRequest(HttpMethod.Post, ApiUrl("companion/commands"), payload, auth: true), ct);
        var envelope = await SafeReadJsonAsync<CommandReportWireDto>(resp, ct)
            ?? throw new BackendMisconfiguredException("Empty command-report response");
        var d = envelope.Data ?? new CommandReportWireDto();
        return new CommandReportResult(d.CommandId ?? commandId, d.Status ?? status, d.UpdatedAt);
    }

    public async Task<ConfigAckResult> ReportConfigAckAsync(string printerId, int ackRev, bool applied, string? error = null, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var payload = new Dictionary<string, object?>
        {
            ["printerId"] = printerId,
            ["ackRev"] = ackRev,
            ["applied"] = applied,
        };
        if (!applied && !string.IsNullOrEmpty(error)) payload["error"] = error;
        using var resp = await SendAsync(() => JsonRequest(HttpMethod.Post, ApiUrl("agents/config/ack"), payload, auth: true), ct);
        var envelope = await SafeReadJsonAsync<ConfigAckWireDto>(resp, ct)
            ?? throw new BackendMisconfiguredException("Empty config-ack response");
        var d = envelope.Data ?? new ConfigAckWireDto();
        return new ConfigAckResult(
            d.PrinterId ?? printerId,
            d.AckRev ?? ackRev,
            d.Applied ?? applied,
            d.ConfigAckRev,
            d.DesiredConfigRev,
            d.Error,
            d.IdempotentReplay,
            Skipped: d.Skipped,
            Reason: d.Reason);
    }

    // ─── Printers ─────────────────────────────────────────────────────────

    public async Task SyncPrintersAsync(IReadOnlyList<PrinterInventoryEntry> printers, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var payload = new { printers };
        // The response body is not part of the documented contract — only the
        // status code is checked; a failure here is logged by the caller, never fatal.
        using var resp = await SendAsync(() => JsonRequest(HttpMethod.Post, ApiUrl("shop/printers/sync"), payload, auth: true), ct);
        _ = await SafeReadBodyAsync(resp, ct);
    }

    /// <summary>
    /// The presigned URL rides in the dispatch payload — a hostile backend must
    /// not be able to point the companion at file:///, ftp://, smb:// or a
    /// relative URI. Both gates run before a single byte is written.
    /// </summary>
    internal static void ValidateDownloadUrl(Uri url, string jobId)
    {
        if (url is null)
            throw new InvalidOperationException("Download URL is missing (null) — refusing to download.");
        if (!url.IsAbsoluteUri)
            throw new InvalidOperationException($"Download URL '{url}' is not absolute — refusing to download.");
        if (!string.Equals(url.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(url.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Download URL scheme must be http or https, got '{url.Scheme}' (hostile backend?). Refusing to download '{url}'.");
        LocalStorageLayout.ValidateJobId(jobId);
    }

    // ─── shared helpers ───────────────────────────────────────────────────

    private HttpRequestMessage JsonRequest(HttpMethod method, string url, object? payload, bool auth)
    {
        var req = new HttpRequestMessage(method, url);
        if (payload is not null)
        {
            req.Content = JsonContent.Create(payload, options: Json);
        }
        if (auth) AddAuth(req);
        else
        {
            req.Headers.Add("X-PrintShop-Companion-Version", _appVersion);
            req.Headers.Add("x-request-id", Guid.NewGuid().ToString("N"));
        }
        return req;
    }

    private string? _machineIdentity;
    private string MachineIdentity => _machineIdentity ??= Environment.MachineName.ToLowerInvariant() + "@printexe";

    public bool IsAuthenticated => _auth.HasDeviceToken;
    public DeviceRegistration? CurrentDevice => _auth.CurrentDevice;
    public ShopInfo? CurrentShop => _auth.CurrentShop;
    public string AppVersionText => _appVersion;

    public void Dispose() { /* HttpClient is owned by the DI container / caller */ }
}
