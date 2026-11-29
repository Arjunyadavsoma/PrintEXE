namespace PrintShopCompanion.Infrastructure.Backend;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Shared.Dto;
using SocketIOClient;

/// <summary>
/// Socket.IO realtime client. Connects to the backend's realtime service
/// (via the Caddy gateway) and receives <c>job.dispatch</c> events when new
/// print jobs are available for this agent.
///
/// <para><b>Connection URL (v0.4.7+):</b> the URL MUST include the
/// <c>?XTransformPort=3003</c> query parameter — without it, Caddy routes
/// to the Next.js app (port 3000) which doesn't serve Socket.IO. The URL is
/// configured via <c>Backend:SocketIoUrl</c> in appsettings.json.</para>
///
/// <para><b>Auth handshake (v0.4.7+):</b> after connecting, PrintEXE emits an
/// <c>auth</c> event with the JWT (exchanged from the device token via
/// <c>POST /api/v1/agents/token</c>). The server responds with
/// <c>auth-ok</c> (joined to room <c>shop:&lt;shopId&gt;</c>) or
/// <c>auth-error</c> (invalid/expired JWT — must refresh and reconnect).</para>
///
/// <para><b>Events to listen for (per integration guide section 4.4):</b>
/// <c>job.dispatch</c>, <c>order.paid</c>, <c>order.ready</c>,
/// <c>job.printing</c>, <c>job.completed</c>, <c>agent.revoked</c>,
/// <c>sync.pushed</c>. PrintEXE should NOT emit any custom events (other
/// than the initial <c>auth</c>) — all communication is via REST.</para>
/// </summary>
public sealed class SocketIoRealtimeClient : IDisposable
{
    private readonly SocketIO _socket;
    private readonly IPrintShopBackend _backend;
    private readonly IJobQueue _queue;
    private readonly IOptionsMonitor<BackendOptions> _opts;
    private readonly ILogger<SocketIoRealtimeClient> _logger;
    private readonly HttpFallbackPoller _poller;
    private CancellationTokenSource? _cts;
    private string? _currentJwt;

    public event Action<PrintJobRecord>? JobDelivered;
    public event Action<bool>? ConnectionChanged;
    public event Action? Revoked;

    /// <summary>
    /// Integration program Phase 2 — raised when a token-authenticated call
    /// made on this client's behalf was rejected with 401 (credential dead:
    /// revoked or unknown). Raised from the Socket.IO auth-refresh path and
    /// the REST fallback poller; App.xaml.cs routes it to the circuit
    /// breaker (stop everything, clear credential, return to Login).
    /// </summary>
    public event Action? CredentialRejected;

    /// <summary>
    /// Integration program Phase 2 — raised when a token-authenticated call
    /// was rejected with 403 DEVICE_DISABLED (the shopkeeper suspended this
    /// device). The credential is kept; App.xaml.cs stops cloud activity and
    /// starts the slow re-enable recovery watch.
    /// </summary>
    public event Action? DeviceDisabled;

    /// <summary>
    /// v1 contract §12 — raised when the server emits <c>device.command.issued</c>
    /// <c>{commandId, agentId, commandType}</c>. The companion responds by
    /// polling <c>GET /companion/commands</c> immediately (rather than waiting
    /// for the next poll tick) to fetch the command + execute it.
    /// </summary>
    public event Action<string?>? CommandIssued;

    public bool IsConnected => _socket.Connected;

    public SocketIoRealtimeClient(
        IPrintShopBackend backend,
        IJobQueue queue,
        IOptionsMonitor<BackendOptions> opts,
        ILogger<SocketIoRealtimeClient> logger,
        HttpFallbackPoller poller)
    {
        _backend = backend;
        _queue = queue;
        _opts = opts;
        _logger = logger;
        _poller = poller;
        _socket = new SocketIO(BuildUri(), new SocketIOOptions
        {
            // Path = "/" because the Caddy gateway routes based on the
            // ?XTransformPort=3003 query (which is in BuildUri()).
            Path = "/",
            Reconnection = true,
            ReconnectionAttempts = int.MaxValue,
            // v0.7.17: exponential backoff with a ceiling instead of a fixed
            // 2 s delay. A fixed delay makes every agent of every shop
            // reconnect in lockstep after a backend blip (thundering herd).
            // Technique: standard capped exponential backoff with full
            // jitter (printpapi's agent uses the same discipline —
            // docs/research/OPEN_SOURCE_FEATURE_EVIDENCE_MATRIX.md C1).
            // 500 ms base doubling to a 30 s ceiling, ±randomness, so the
            // long-run average settles ~15 s without synchronization.
            ReconnectionDelay = 500,
            ReconnectionDelayMax = 30_000,
            RandomizationFactor = 0.5,
            Transport = SocketIOClient.Transport.TransportProtocol.WebSocket
        });

        _socket.OnConnected += OnConnected;
        _socket.OnDisconnected += OnDisconnected;
        _socket.OnError += OnError;

        // v0.7.20 (FIX: event forwarding): the HTTP fallback poller delivered
        // jobs through ITS own JobDelivered event, but nothing forwarded it to
        // THIS class's event — App.xaml.cs subscribes to the realtime client,
        // so REST-delivered jobs never bumped the queue UI revision.
        _poller.JobDelivered += record => JobDelivered?.Invoke(record);
        // Phase 2: surface 401/403 rejections from the REST poll loop through
        // this class's events so App.xaml.cs can trip the circuit breaker
        // instead of the poller retrying forever.
        _poller.CredentialRejected += () => CredentialRejected?.Invoke();
        _poller.DeviceDisabled += () => DeviceDisabled?.Invoke();

        // Auth handshake responses
        _socket.On("auth-ok", response =>
        {
            _logger.LogInformation("Socket.IO auth-ok — joined shop room");
            ConnectionChanged?.Invoke(true);
        });
        _socket.On("auth-error", async response =>
        {
            _logger.LogWarning("Socket.IO auth-error — JWT may be expired, refreshing");
            // The JWT is short-lived (15 min). On auth-error we re-exchange
            // the device token for a fresh JWT and reconnect. NOTE (integration
            // program Phase 2): after a server-side revocation the relay BARS
            // re-authentication and kicks the socket — the exchange below then
            // surfaces the real 401/403 so the circuit breaker can stop the
            // loops instead of silently retrying forever.
            try
            {
                _currentJwt = await _backend.ExchangeDeviceTokenForJwtAsync();
                _logger.LogInformation("Refreshed JWT — reconnecting");
                await _socket.DisconnectAsync();
                await _socket.ConnectAsync();
            }
            catch (DeviceTokenRejectedException)
            {
                _logger.LogError("Device credential REJECTED during JWT refresh — raising circuit-breaker signal");
                CredentialRejected?.Invoke();
            }
            catch (DeviceDisabledException)
            {
                _logger.LogWarning("Device DISABLED during JWT refresh — raising disabled signal");
                DeviceDisabled?.Invoke();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "JWT refresh failed — falling back to polling");
            }
        });

        // Phase 2: the relay disconnects us server-side on revoke/disable
        // (device.kicked, emitted with the reason before the disconnect).
        // Log the reason; the reconnect + auth-error path above then surfaces
        // the underlying 401/403 through the circuit breaker.
        _socket.On("device.kicked", ev =>
        {
            try
            {
                var reason = ev.GetValue<ServerKickPayload>()?.Reason ?? "(no reason)";
                _logger.LogWarning("Disconnected by the server (device.kicked — reason: {Reason})", reason);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "device.kicked handler failed");
            }
        });

        // job.dispatch — the main event: a new job is available for this agent.
        _socket.On("job.dispatch", async ev =>
        {
            try
            {
                var dto = ev.GetValue<PrintJobDto>();
                var record = MapDtoToRecord(dto, _backend.CurrentShop?.Id, _backend.CurrentDevice?.DeviceId);
                // Decision D-12 — shop-ownership defense in depth. The backend
                // scopes dispatches to our shop; if a payload ever names a
                // different shop, refuse to enqueue it.
                if (!JobOwnershipValidator.IsAcceptable(record, _backend.CurrentShop?.Id))
                {
                    _logger.LogError(
                        "Rejected job {JobId}: shop mismatch (job shop '{JobShop}' != device shop '{DeviceShop}')",
                        record.JobId, record.ShopId, _backend.CurrentShop?.Id);
                    return;
                }
                record = await _queue.EnqueueAsync(record);
                JobDelivered?.Invoke(record);
                _logger.LogInformation("Job {JobId} delivered via Socket.IO and persisted", dto.JobId);
                // Per the integration guide: PrintEXE does NOT emit any custom
                // events back. The job is claimed later via
                // POST /agents/jobs/{id}/status {status:"printing"} when the
                // JobProcessor dequeues it.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "OnJobDispatched failed");
            }
        });

        // agent.revoked — if the revoked agentId is ours, the device token is
        // no longer valid. Show "Device revoked" + stop.
        _socket.On("agent.revoked", ev =>
        {
            try
            {
                var payload = ev.GetValue<AgentRevokedPayload>();
                if (IsUs(payload?.AgentId))
                {
                    _logger.LogWarning("This device was revoked by the shopkeeper");
                    Revoked?.Invoke();
                }
            }
            catch (Exception ex) { _logger.LogWarning(ex, "agent.revoked handler failed"); }
        });

        // v1 contract §12 — device.command.issued: a command was created for this
        // device. Trigger an immediate command poll so the executor fetches +
        // executes it without waiting for the next poll tick. The payload has
        // {commandId, agentId, commandType}; we pass commandType (or null) as a
        // hint — the executor still fetches via GET /companion/commands to get
        // the authoritative payload + expiry.
        _socket.On("device.command.issued", ev =>
        {
            try
            {
                var payload = ev.GetValue<DeviceCommandIssuedPayload>();
                if (IsUs(payload?.AgentId))
                {
                    _logger.LogInformation("Socket.IO device.command.issued — type={CommandType} id={CommandId}",
                        payload?.CommandType, payload?.CommandId);
                    CommandIssued?.Invoke(payload?.CommandType);
                }
            }
            catch (Exception ex) { _logger.LogWarning(ex, "device.command.issued handler failed"); }
        });

        // v1 contract §12 — device.revoked: same effect as agent.revoked but the
        // newer event name. Clear credential + stop. Some deployments may emit
        // either; handle both.
        _socket.On("device.revoked", ev =>
        {
            try
            {
                var payload = ev.GetValue<DeviceRevokedPayload>();
                if (IsUs(payload?.AgentId))
                {
                    _logger.LogWarning("This device was revoked (device.revoked event)");
                    Revoked?.Invoke();
                }
            }
            catch (Exception ex) { _logger.LogWarning(ex, "device.revoked handler failed"); }
        });

        // sync.pushed — new data available, trigger a sync pull
        _socket.On("sync.pushed", ev =>
        {
            try
            {
                _logger.LogInformation("Socket.IO sync.pushed — new data available on backend");
                // The SyncEngine's 15s poll will pick this up; we don't trigger
                // an immediate sync to avoid hammering the backend.
            }
            catch { }
        });
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            // Pre-exchange the device token for a JWT so we can emit `auth`
            // immediately on connect.
            _currentJwt = await _backend.ExchangeDeviceTokenForJwtAsync();
        }
        catch (Exception ex)
        {
            // REST is still alive even when this exchange fails; the poller
            // below is the delivery channel, and the socket auth refreshes
            // via OnConnected whenever a connection lands.
            _logger.LogWarning(ex, "JWT exchange for Socket.IO failed — REST fallback polling starts anyway");
        }

        // v0.7.20 (P0 fix, the 'nothing syncs' field report): NEVER await the
        // socket connect here. With the realtime endpoint unreachable (the
        // printelyx proxy currently answers the Engine.IO/WebSocket handshake
        // with the website's HTML), the client's reconnect loop
        // (ReconnectionAttempts=int.MaxValue) retries forever WITHOUT throwing
        // — the old code then never reached _poller.Start (it only started on
        // an exception) and a paired device received NO jobs at all while its
        // heartbeat kept saying "online". Connect in the background; if the
        // channel ever comes back, OnConnected performs the auth emit.
        _ = Task.Run(async () =>
        {
            try { await _socket.ConnectAsync(); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Socket.IO connect failed (background reconnect loop continues)");
            }
        });

        // The REST fallback poller now runs ALWAYS: 2 s while the socket is
        // down (the only delivery channel), 15 s while it is live (a safety
        // net for missed dispatches — guide §5.1 allows 10-15 s while up).
        _poller.Start(_cts.Token, () => _socket.Connected);
        _logger.LogInformation("REST fallback polling started (adaptive: 2 s offline / 15 s live)");
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        await _socket.DisconnectAsync();
        _poller.Stop();
    }

    /// <summary>
    /// Phase 3 (integration program): force a clean disconnect + reconnect
    /// (used after Windows sleep/wake — a post-resume socket is often
    /// half-dead, and waiting for the engine's backoff costs up to 30s).
    /// OnConnected re-emits the `auth` handshake.
    /// </summary>
    public async Task ForceReconnectAsync()
    {
        try { await _socket.DisconnectAsync(); }
        catch (Exception ex) { _logger.LogDebug(ex, "ForceReconnect: disconnect failed (continuing)"); }
        try { await _socket.ConnectAsync(); }
        catch (Exception ex) { _logger.LogDebug(ex, "ForceReconnect: connect failed (the reconnect backoff will retry)"); }
    }

    private Uri BuildUri()
    {
        var o = _opts.CurrentValue;
        // Prefer the explicit SocketIoUrl (with the XTransformPort=3003 query).
        // Fall back to BaseUrl + HubPath for backward compatibility (older
        // appsettings.json files might not have SocketIoUrl set).
        if (!string.IsNullOrWhiteSpace(o.SocketIoUrl))
            return new Uri(o.SocketIoUrl);
        if (!string.IsNullOrWhiteSpace(o.BaseUrl))
        {
            var baseUri = new Uri(o.BaseUrl);
            return new Uri(baseUri, o.HubPath.TrimStart('/'));
        }
        throw new InvalidOperationException("Socket.IO URL not configured — set Backend:SocketIoUrl in appsettings.json");
    }

    private async void OnConnected(object? sender, EventArgs e)
    {
        _logger.LogInformation("Socket.IO connected");
        // Per the integration guide section 4.3: after connecting, PrintEXE
        // must emit an `auth` event with the JWT. The server responds with
        // `auth-ok` (joined to room `shop:<shopId>`) or `auth-error`.
        try
        {
            if (string.IsNullOrEmpty(_currentJwt))
                _currentJwt = await _backend.ExchangeDeviceTokenForJwtAsync();
            await _socket.EmitAsync("auth", new { token = _currentJwt });
            _logger.LogInformation("Emitted auth event with JWT");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to emit auth event after Socket.IO connect");
        }
    }

    private void OnDisconnected(object? sender, string reason)
    {
        _logger.LogWarning("Socket.IO disconnected: {Reason}; HTTP poll fallback active", reason);
        ConnectionChanged?.Invoke(false);
        _poller.Start(_cts?.Token ?? CancellationToken.None);
    }

    private void OnError(object? sender, string err) => _logger.LogError("Socket.IO error: {Err}", err);

    /// <summary>
    /// v0.7.2 sync: revocation/command events carry the SERVER-assigned agentId
    /// (PrintAgent uuid from pair/heartbeat/pending responses). Match on that
    /// (the local-GUID comparison stays for backward compatibility) —
    /// previously the local GUID never equaled the server id, so
    /// agent.revoked / device.revoked were silently ignored and a revoked
    /// device kept printing.
    /// </summary>
    private bool IsUs(string? payloadAgentId) =>
        string.IsNullOrEmpty(payloadAgentId) ||
        payloadAgentId == _backend.ServerAgentId ||
        payloadAgentId == ThisApp.DeviceId.ToString("N");

    // internal static for Infrastructure.Tests regression coverage (Phase 11).
    internal static PrintJobRecord MapDtoToRecord(PrintJobDto dto, string? knownShopId, string? knownDeviceId) => new()
    {
        JobId = dto.JobId,
        // Decision D-12: stamp the device's shop id so every record carries its
        // owner (the Phase 0 audit found ShopId was always empty here).
        ShopId = knownShopId ?? "",
        DeviceId = knownDeviceId ?? "",
        Title = dto.Filename,
        PrinterName = null,
        Copies = dto.Copies,
        PageRange = dto.PageRange,
        PaperSize = dto.PaperSize,
        Color = dto.ColorMode == "color",
        Duplex = dto.Duplex,
        PdfUrl = Uri.TryCreate(dto.DownloadUrl, UriKind.Absolute, out var u) ? u : null,
        // Phase 11: carry the backend's expected SHA-256 (was hardcoded null,
        // which disabled download verification for every socket-dispatched
        // job; the HTTP poll path already mapped it).
        PdfSha256 = dto.PdfSha256,
        Status = JobStatus.Pending,
        AttemptCount = 0,
        CreatedAt = DateTimeOffset.UtcNow,
        QueuedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    public void Dispose()
    {
        _socket.Dispose();
        _poller.Dispose();
    }
}

/// <summary>
/// Wire payload for the `agent.revoked` Socket.IO event.
/// </summary>
internal sealed class AgentRevokedPayload
{
    [System.Text.Json.Serialization.JsonPropertyName("agentId")]
    public string? AgentId { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("agentName")]
    public string? AgentName { get; set; }
}

/// <summary>
/// v1 contract §12 — payload for the <c>device.command.issued</c> Socket.IO event.
/// <c>{commandId, agentId, commandType}</c>. The companion polls
/// <c>GET /companion/commands</c> on receipt to fetch the authoritative payload
/// + expiry (defense in depth: the event is a notification, not a record).
/// </summary>
internal sealed class DeviceCommandIssuedPayload
{
    [System.Text.Json.Serialization.JsonPropertyName("commandId")]
    public string? CommandId { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("agentId")]
    public string? AgentId { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("commandType")]
    public string? CommandType { get; set; }
}

/// <summary>
/// v1 contract §12 — payload for the <c>device.revoked</c> Socket.IO event.
/// <c>{agentId}</c>. Treated the same as <c>agent.revoked</c> (clear credential + stop).
/// </summary>
internal sealed class DeviceRevokedPayload
{
    [System.Text.Json.Serialization.JsonPropertyName("agentId")]
    public string? AgentId { get; set; }
}

/// <summary>Wire payload of the relay's server-side kick (`device.kicked`).</summary>
internal sealed class ServerKickPayload
{
    [System.Text.Json.Serialization.JsonPropertyName("reason")]
    public string? Reason { get; set; }
}

/// <summary>
/// REST job-delivery poll. Per the integration guide section 5.1, PrintEXE
/// polls GET /agents/jobs/pending and claims the first job it can.
///
/// <para><b>v0.7.20:</b> this poller runs ALWAYS — not only as an exceptional
/// fallback. The realtime channel (Socket.IO) is a latency optimization, not a
/// dependency: when it is down the poller runs at 2 s and is the ONLY delivery
/// channel (the field report of 2026-11-29: the proxy answered the socket
/// handshake with HTML, no exception was thrown, the poller never started and
/// a paired device received nothing). While the socket is live the poller
/// idles at 15 s as a missed-dispatch safety net.</para>
/// </summary>
public sealed class HttpFallbackPoller : IDisposable
{
    private readonly IPrintShopBackend _backend;
    private readonly IJobQueue _queue;
    private readonly ILogger<HttpFallbackPoller> _logger;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private Func<bool>? _isRealtimeConnected;

    public event Action<PrintJobRecord>? JobDelivered;

    /// <summary>Phase 2 — 401 from the poll loop: the credential is dead.
    /// The loop stops itself; App routes this to the circuit breaker.</summary>
    public event Action? CredentialRejected;

    /// <summary>Phase 2 — 403 DEVICE_DISABLED from the poll loop. The loop
    /// stops itself; App starts the re-enable recovery watch.</summary>
    public event Action? DeviceDisabled;

    public bool IsRunning => _loop is { IsCompleted: false };

    public HttpFallbackPoller(IPrintShopBackend backend, IJobQueue queue, ILogger<HttpFallbackPoller> logger)
    {
        _backend = backend;
        _queue = queue;
        _logger = logger;
    }

    /// <param name="ct">Stops the poll loop when cancelled.</param>
    /// <param name="isRealtimeConnected">Optional probe: while it reports
    /// true the poller idles at 15 s; while false (or null) it polls at 2 s.</param>
    public void Start(CancellationToken ct, Func<bool>? isRealtimeConnected = null)
    {
        if (IsRunning) return;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _isRealtimeConnected = isRealtimeConnected;
        _loop = Task.Run(() => RunAsync(_cts.Token), _cts.Token);
    }

    private static readonly TimeSpan OfflinePollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RealtimeLivePollInterval = TimeSpan.FromSeconds(15);

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { /* ignore */ }
        _cts?.Dispose();
        _cts = null;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        _logger.LogInformation("HTTP poll fallback started");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_backend.IsAuthenticated)
                {
                    var jobs = await _backend.FetchPendingJobsAsync(ct);
                    foreach (var record in jobs)
                    {
                        // Decision D-12 — same shop-ownership defense as the
                        // socket path (poll fallback must not bypass it).
                        if (!JobOwnershipValidator.IsAcceptable(record, _backend.CurrentShop?.Id))
                        {
                            _logger.LogError(
                                "Rejected polled job {JobId}: shop mismatch (job shop '{JobShop}' != device shop '{DeviceShop}')",
                                record.JobId, record.ShopId, _backend.CurrentShop?.Id);
                            continue;
                        }
                        var queued = await _queue.EnqueueAsync(record);
                        JobDelivered?.Invoke(queued);
                    }
                }
            }
            catch (DeviceTokenRejectedException ex)
            {
                _logger.LogWarning(ex, "Device credential REJECTED while polling — stopping the poll loop (circuit breaker)");
                CredentialRejected?.Invoke();
                break;
            }
            catch (DeviceDisabledException ex)
            {
                _logger.LogWarning(ex, "Device DISABLED while polling — pausing the poll loop until re-enabled");
                DeviceDisabled?.Invoke();
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "HTTP poll iteration failed");
            }
            // v0.7.20: adaptive cadence — 2 s while the realtime channel is
            // down (sole delivery channel), 15 s while it is live (safety net
            // for missed dispatches; the guide allows 10-15 s while up).
            var delay = _isRealtimeConnected?.Invoke() == true
                ? RealtimeLivePollInterval
                : OfflinePollInterval;
            await Task.Delay(delay, ct);
        }
        _logger.LogInformation("HTTP poll fallback stopped");
    }

    public void Dispose() => Stop();
}
