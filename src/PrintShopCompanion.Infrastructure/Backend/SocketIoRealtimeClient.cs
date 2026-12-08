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
/// <para><b>Events to listen for (contract v1.3 — full catalog):</b> the
/// client subscribes to the original 8 (auth handshake, job.dispatch,
/// agent/device revocation, device.command.issued, device.kicked,
/// sync.pushed) plus the 21 v1.3 additions: the job.* lifecycle events, the
/// order:* family (NOTE: <c>order:new</c> uses a colon), agent.heartbeat,
/// delivery.received, the device config events and the queue-v2 envelope
/// family (see <c>SubscribedServerEvents</c> for the authoritative list).
/// PrintEXE should NOT emit any custom events (other than the initial
/// <c>auth</c>) — all communication is via REST, and the v1.3 subscriptions
/// are notification-only: consumers refetch authoritative state via REST
/// rather than trusting event payloads.</para>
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

    // ─── Contract v1.3 event surface (additive, notification-only) ──────────
    // Design: small, payload-light events. Handlers refetch authoritative
    // state via REST instead of trusting event payloads — the same
    // notification-not-record discipline as device.command.issued above.

    /// <summary>
    /// Contract v1.3 — raised for the queue-v2 envelope family
    /// (<c>queue.updated</c>, <c>task.claimed</c>, <c>task.released</c>,
    /// <c>task.priority.changed</c>, <c>task.held</c>, <c>task.status</c>,
    /// <c>printer.status</c>, <c>agent.status</c>) with the envelope's
    /// <c>queueVersion</c> (0 when the server omits it). Handlers refetch the
    /// queue snapshot when they see a version gap.
    /// </summary>
    public event Action<long>? QueueChanged;

    /// <summary>
    /// Contract v1.3 — raised for <c>job.printing</c> / <c>job.completed</c> /
    /// <c>job.failed</c> / <c>job.needs_review</c> with the affected jobId.
    /// </summary>
    public event Action<string>? JobStatusChanged;

    /// <summary>
    /// Contract v1.3 — raised for <c>order:new</c> / <c>order.paid</c> /
    /// <c>order.ready</c> / <c>order.cancelled</c> with the affected orderId.
    /// </summary>
    public event Action<string>? OrderChanged;

    /// <summary>Contract v1.3 — the server acknowledged our heartbeat.</summary>
    public event Action? AgentHeartbeat;

    /// <summary>Contract v1.3 — the backend confirmed receipt of a delivery.</summary>
    public event Action? DeliveryReceived;

    /// <summary>
    /// Contract v1.3 — raised for <c>device.disabled</c> / <c>device.enabled</c>
    /// / <c>device.token_rotated</c> with the server event name, only when the
    /// payload's <c>agentId</c> is ours (same <see cref="IsUs"/> guard as
    /// <c>device.command.issued</c>). NOTE: <see cref="DeviceDisabled"/> is NOT
    /// raised from this path — it stays driven by the auth-error / REST-403
    /// rejection paths; subscribe here for config-driven refreshes. A rotated
    /// device token is picked up on the next credential restore (no hot-swap).
    /// </summary>
    public event Action<string>? DeviceConfigChanged;

    /// <summary>
    /// Contract v1.3 — the FULL server-event catalog this client subscribes
    /// to: the 27 events the SaaS realtime service can emit at a paired agent
    /// (docs/contracts/companion-v1.schema.json <c>socketEvents.server</c>),
    /// plus the two auth-handshake responses (<c>auth-ok</c> /
    /// <c>auth-error</c>). Internal-static so Infrastructure.Tests can assert
    /// set-equality with the authoritative contract list — a CI drift
    /// tripwire: a name missing here means a server event arrives and is
    /// silently ignored by SocketIOClient.
    ///
    /// <para>NOTE: <c>order:new</c> uses a COLON, not a dot — the contract
    /// spelling; Socket.IO event names are exact-match.</para>
    /// </summary>
    internal static readonly IReadOnlyList<string> SubscribedServerEvents = new[]
    {
        // auth handshake (client protocol, not a SaaS emission)
        "auth-ok",
        "auth-error",
        // job lifecycle
        "job.dispatch",
        "job.printing",
        "job.completed",
        "job.failed",
        "job.needs_review",
        // order family
        "order:new",
        "order.paid",
        "order.ready",
        "order.cancelled",
        // agent + delivery
        "agent.heartbeat",
        "agent.revoked",
        "delivery.received",
        // device lifecycle
        "device.command.issued",
        "device.revoked",
        "device.disabled",
        "device.enabled",
        "device.token_rotated",
        "device.kicked",
        // sync
        "sync.pushed",
        // queue-v2 envelope family
        "queue.updated",
        "task.claimed",
        "task.released",
        "task.priority.changed",
        "task.held",
        "task.status",
        "printer.status",
        "agent.status",
    };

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

        // Contract v1.3 — the remaining 21 catalog events. The 8 handlers
        // above keep their original semantics untouched; everything below is
        // additive and notification-only. See SubscribedServerEvents for the
        // authoritative list and SocketEventCatalogTests for the CI tripwire.
        SubscribeToCatalogEvents();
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

    /// <summary>
    /// Contract v1.3 — subscriptions for the 21 server events beyond the
    /// original 8 (see <see cref="SubscribedServerEvents"/>). Grouped here to
    /// keep the constructor readable. Every handler is DEFENSIVE: payload
    /// parsing AND event invocation are wrapped in try/catch (a throwing
    /// handler can tear down the Socket.IO connection) and log a short
    /// prefixed line before raising the matching CLR event.
    /// </summary>
    private void SubscribeToCatalogEvents()
    {
        // Job lifecycle — the backend moved a job we may be tracking.
        _socket.On("job.printing", ev => HandleJobStatusChanged("job.printing", ev));
        _socket.On("job.completed", ev => HandleJobStatusChanged("job.completed", ev));
        _socket.On("job.failed", ev => HandleJobStatusChanged("job.failed", ev));
        _socket.On("job.needs_review", ev => HandleJobStatusChanged("job.needs_review", ev));

        // Order family — NOTE: `order:new` uses a COLON, not a dot (contract
        // v1.3 spelling; Socket.IO event names are exact-match).
        _socket.On("order:new", ev => HandleOrderChanged("order:new", ev));
        _socket.On("order.paid", ev => HandleOrderChanged("order.paid", ev));
        _socket.On("order.ready", ev => HandleOrderChanged("order.ready", ev));
        _socket.On("order.cancelled", ev => HandleOrderChanged("order.cancelled", ev));

        // agent.heartbeat — the server acked our heartbeat (high-frequency:
        // Debug level to keep the log quiet).
        _socket.On("agent.heartbeat", ev =>
        {
            try
            {
                _logger.LogDebug("Socket.IO agent.heartbeat — server acknowledged our heartbeat");
                AgentHeartbeat?.Invoke();
            }
            catch (Exception ex) { _logger.LogWarning(ex, "agent.heartbeat handler failed"); }
        });

        // delivery.received — the backend confirmed receipt of a transfer
        // (the delivery state machine's `received` gate).
        _socket.On("delivery.received", ev =>
        {
            try
            {
                _logger.LogInformation("Socket.IO delivery.received — backend confirmed a delivery");
                DeliveryReceived?.Invoke();
            }
            catch (Exception ex) { _logger.LogWarning(ex, "delivery.received handler failed"); }
        });

        // Device config family — payloads carry {agentId}; only react when
        // it's us (same guard as device.command.issued above).
        _socket.On("device.disabled", ev => HandleDeviceConfigChanged("device.disabled", ev));
        _socket.On("device.enabled", ev => HandleDeviceConfigChanged("device.enabled", ev));
        _socket.On("device.token_rotated", ev => HandleDeviceConfigChanged("device.token_rotated", ev));

        // Queue-v2 envelope family — all eight share one envelope
        // { shopId, queueVersion, event, payload, ts }.
        _socket.On("queue.updated", ev => HandleQueueV2("queue.updated", ev));
        _socket.On("task.claimed", ev => HandleQueueV2("task.claimed", ev));
        _socket.On("task.released", ev => HandleQueueV2("task.released", ev));
        _socket.On("task.priority.changed", ev => HandleQueueV2("task.priority.changed", ev));
        _socket.On("task.held", ev => HandleQueueV2("task.held", ev));
        _socket.On("task.status", ev => HandleQueueV2("task.status", ev));
        _socket.On("printer.status", ev => HandleQueueV2("printer.status", ev));
        _socket.On("agent.status", ev => HandleQueueV2("agent.status", ev));
    }

    /// <summary>
    /// Contract v1.3 — shared handler for job.printing / job.completed /
    /// job.failed / job.needs_review. The payload is <c>{jobId}</c> (the
    /// contract also allows extra fields, e.g. fileId/error — ignored); the
    /// nested <c>{job:{id}}</c> shape is tolerated defensively. Raises
    /// <see cref="JobStatusChanged"/> with the jobId; a payload carrying no
    /// id is logged at Debug and ignored.
    /// </summary>
    private void HandleJobStatusChanged(string eventName, SocketIOResponse ev)
    {
        try
        {
            var jobId = ev.GetValue<JobStatusEventPayload>()?.ResolveJobId();
            if (string.IsNullOrEmpty(jobId))
            {
                _logger.LogDebug("Socket.IO {Event} — payload carried no jobId, ignoring", eventName);
                return;
            }
            _logger.LogInformation("Socket.IO {Event} — job {JobId}", eventName, jobId);
            JobStatusChanged?.Invoke(jobId);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "{Event} handler failed", eventName); }
    }

    /// <summary>
    /// Contract v1.3 — shared handler for order:new / order.paid /
    /// order.ready / order.cancelled. Payloads carry <c>orderId</c> (or the
    /// nested <c>{order:{id}}</c> shape — tolerated defensively). Raises
    /// <see cref="OrderChanged"/> with the orderId.
    /// </summary>
    private void HandleOrderChanged(string eventName, SocketIOResponse ev)
    {
        try
        {
            var orderId = ev.GetValue<OrderEventPayload>()?.ResolveOrderId();
            if (string.IsNullOrEmpty(orderId))
            {
                _logger.LogDebug("Socket.IO {Event} — payload carried no orderId, ignoring", eventName);
                return;
            }
            _logger.LogInformation("Socket.IO {Event} — order {OrderId}", eventName, orderId);
            OrderChanged?.Invoke(orderId);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "{Event} handler failed", eventName); }
    }

    /// <summary>
    /// Contract v1.3 — shared handler for device.disabled / device.enabled /
    /// device.token_rotated. The payload carries <c>{agentId}</c>; only reacts
    /// when it is us (<see cref="IsUs"/>). Raises
    /// <see cref="DeviceConfigChanged"/> with the server event name.
    /// Deliberately does NOT raise <see cref="DeviceDisabled"/> (that stays
    /// driven by the auth-error / REST-403 rejection paths), and for
    /// token_rotated the rotated token is picked up on the next credential
    /// restore — no hot-swap (an in-flight swap risks racing the server's
    /// own propagation of the rotated token).
    /// </summary>
    private void HandleDeviceConfigChanged(string eventName, SocketIOResponse ev)
    {
        try
        {
            var payload = ev.GetValue<DeviceConfigEventPayload>();
            if (!IsUs(payload?.AgentId))
            {
                _logger.LogDebug("Socket.IO {Event} — different agent ({AgentId}), ignoring",
                    eventName, payload?.AgentId);
                return;
            }
            _logger.LogInformation("Socket.IO {Event} — this device's server-side config changed", eventName);
            if (eventName == "device.token_rotated")
                _logger.LogInformation("Rotated device token will be picked up on the next credential restore (no hot-swap)");
            DeviceConfigChanged?.Invoke(eventName);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "{Event} handler failed", eventName); }
    }

    /// <summary>
    /// Contract v1.3 — shared handler for the queue-v2 envelope family
    /// (queue.updated, task.claimed, task.released, task.priority.changed,
    /// task.held, task.status, printer.status, agent.status). All eight share
    /// the envelope <c>{ shopId, queueVersion, event, payload, ts }</c>; we
    /// surface the <c>queueVersion</c> via <see cref="QueueChanged"/> (0 when
    /// the server omits it) and let handlers refetch the queue snapshot when
    /// they see a version gap. The per-event payload stays opaque here — no
    /// consumer needs it yet (notification-only discipline).
    /// </summary>
    private void HandleQueueV2(string eventName, SocketIOResponse ev)
    {
        try
        {
            var envelope = ev.GetValue<QueueV2Envelope>();
            var version = envelope?.Version ?? 0;
            _logger.LogDebug("Socket.IO {Event} (queue-v2) — queueVersion={QueueVersion}", eventName, version);
            QueueChanged?.Invoke(version);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "{Event} handler failed", eventName); }
    }

    // internal static for Infrastructure.Tests regression coverage (Phase 11).
    // B-1 fix (contract v1.2 parity): mirrors HttpPrintShopBackend.MapToRecord —
    // the v1.2 task-aware fields (task, taskDownloadUrl, taskPdfSha256) are
    // honored: task settings are the TRUTH for planner-built tasks, the imposed
    // task PDF is the download target when present, and the checksum target
    // switches to taskPdfSha256 (pdfSha256 hashes the ORIGINAL bytes and would
    // never match the imposed task PDF). The socket path previously ignored
    // all three and diverged from the HTTP poll path.
    internal static PrintJobRecord MapDtoToRecord(PrintJobDto dto, string? knownShopId, string? knownDeviceId) => new()
    {
        JobId = dto.JobId,
        // Decision D-12: stamp the device's shop id so every record carries its
        // owner (the Phase 0 audit found ShopId was always empty here).
        ShopId = knownShopId ?? "",
        DeviceId = knownDeviceId ?? "",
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
        // Phase 11: carry the backend's expected SHA-256 (was hardcoded null,
        // which disabled download verification for every socket-dispatched
        // job; the HTTP poll path already mapped it). B-1: the integrity gate
        // verifies the bytes we actually download — the task PDF's own hash
        // when using taskDownloadUrl (the original's pdfSha256 would never
        // match the imposed bytes), else the original's.
        PdfSha256 = dto.TaskDownloadUrl is null ? dto.PdfSha256 : dto.TaskPdfSha256,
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
/// Contract v1.3 — payload for the device-config events
/// (<c>device.disabled</c> / <c>device.enabled</c> / <c>device.token_rotated</c>):
/// <c>{agentId}</c>. Only events whose agentId is ours (IsUs) are surfaced.
/// </summary>
internal sealed class DeviceConfigEventPayload
{
    [System.Text.Json.Serialization.JsonPropertyName("agentId")]
    public string? AgentId { get; set; }
}

/// <summary>
/// Contract v1.3 — defensive payload for the job lifecycle events
/// (<c>job.printing</c> / <c>job.completed</c> / <c>job.failed</c> /
/// <c>job.needs_review</c>). The contract sends <c>{jobId}</c> (plus extra
/// fields like fileId/error which are ignored); the nested <c>{job:{id}}</c>
/// shape is tolerated so a server-side envelope tweak degrades to a Debug
/// log, never a thrown exception from a socket handler.
/// </summary>
internal sealed class JobStatusEventPayload
{
    [System.Text.Json.Serialization.JsonPropertyName("jobId")]
    public string? JobId { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("job")]
    public NestedIdPayload? Job { get; set; }

    /// <summary>The jobId from whichever shape the server sent; null when neither carries one.</summary>
    public string? ResolveJobId() => string.IsNullOrEmpty(JobId) ? Job?.Id : JobId;
}

/// <summary>
/// Contract v1.3 — defensive payload for the order events (<c>order:new</c> /
/// <c>order.paid</c> / <c>order.ready</c> / <c>order.cancelled</c>):
/// <c>{orderId}</c> or the nested <c>{order:{id}}</c> shape.
/// </summary>
internal sealed class OrderEventPayload
{
    [System.Text.Json.Serialization.JsonPropertyName("orderId")]
    public string? OrderId { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("order")]
    public NestedIdPayload? Order { get; set; }

    /// <summary>The orderId from whichever shape the server sent; null when neither carries one.</summary>
    public string? ResolveOrderId() => string.IsNullOrEmpty(OrderId) ? Order?.Id : OrderId;
}

/// <summary>Contract v1.3 — the <c>{id}</c> nested inside <c>{job:{id}}</c> / <c>{order:{id}}</c> payload shapes.</summary>
internal sealed class NestedIdPayload
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string? Id { get; set; }
}

/// <summary>
/// Contract v1.3 — the shared wire envelope of the queue-v2 event family
/// (<c>queue.updated</c>, <c>task.claimed</c>, <c>task.released</c>,
/// <c>task.priority.changed</c>, <c>task.held</c>, <c>task.status</c>,
/// <c>printer.status</c>, <c>agent.status</c>):
/// <c>{ shopId, queueVersion, event, payload, ts }</c>. The per-event
/// <c>payload</c> is deliberately left unmapped (opaque) — consumers refetch
/// the queue snapshot via REST (notification-only discipline).
/// </summary>
internal sealed class QueueV2Envelope
{
    [System.Text.Json.Serialization.JsonPropertyName("shopId")]
    public string? ShopId { get; set; }

    /// <summary>Monotonic queue revision. Null when the server omits it — use <see cref="Version"/> (0 then).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("queueVersion")]
    public long? QueueVersion { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("event")]
    public string? Event { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("ts")]
    public string? Ts { get; set; }

    /// <summary>The effective queue version: <see cref="QueueVersion"/> when present, else 0.</summary>
    public long Version => QueueVersion ?? 0;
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
