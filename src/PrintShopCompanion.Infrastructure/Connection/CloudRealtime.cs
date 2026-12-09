namespace PrintShopCompanion.Infrastructure.Connection;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Shared.Constants;
using SocketIOClient;

/// <summary>
/// The realtime half of the v2.0 connection (replaces SocketIoRealtimeClient).
/// One responsibility: hold ONE authenticated Socket.IO connection to the
/// relay, keep its JWT fresh, and fan the contract §12 events out to the
/// <see cref="CloudLink"/>. Every ingest decision (poll, enqueue, claim)
/// belongs to the link — the database is the source of truth, realtime is
/// only a notification mechanism (contract §13).
///
/// <para>Reconnection (contract §13): the library reconnects automatically
/// (1 s initial, 30 s cap, infinite attempts); on every (re)connect we
/// re-authenticate (<c>auth {token}</c> → <c>auth-ok</c>) and then raise
/// <see cref="Reconnected"/> so the link runs the reconciliation sequence:
/// poll pending jobs, poll commands, resume heartbeat cadence.</para>
///
/// <para>JWT lifecycle (contract §11): the token expires after 15 minutes.
/// It is refreshed proactively every 12 minutes while authed, and once more
/// on <c>auth-error</c> (a mid-life expiry) before the link falls back to
/// REST polling.</para>
/// </summary>
public sealed class CloudRealtime : IDisposable
{
    private readonly ICloudClient _cloud;
    private readonly IOptionsMonitor<BackendOptions> _options;
    private readonly AuthSessionState _auth;
    private readonly ILogger<CloudRealtime> _logger;
    private readonly SemaphoreSlim _authGate = new(1, 1);

    private SocketIO? _socket;
    private Timer? _jwtRefreshTimer;
    private volatile bool _authed;
    private bool _refreshedOnceOnAuthError;
    private int _disposed;

    /// <summary>Raised when the socket is connected AND auth-ok — safe to treat realtime as live.</summary>
    public event Action? Authenticated;
    /// <summary>Raised on every completed re-authentication (contract §13 reconciliation trigger).</summary>
    public event Action? Reconnected;
    /// <summary>Raised when the authenticated session drops (transport loss or auth failure).</summary>
    public event Action<string>? SessionLost;
    /// <summary>job.dispatch (contract §12) — payload is the same job shape as /agents/jobs/pending.</summary>
    public event Action<WireJob>? JobDispatched;
    /// <summary>device.command.issued for THIS device — poll /companion/commands immediately.</summary>
    public event Action? CommandIssued;
    /// <summary>agent.revoked / device.revoked for THIS device — clear the credential and stop.</summary>
    public event Action? Revoked;
    /// <summary>The relay kicked us (device.kicked) — the reason is logged; the reconnect path surfaces the cause.</summary>
    public event Action<string>? Kicked;
    /// <summary>auth-error — the JWT was rejected; one refresh is attempted before this surfaces.</summary>
    public event Action<string>? AuthFailed;

    public bool IsAuthed => _authed;

    public CloudRealtime(
        ICloudClient cloud,
        IOptionsMonitor<BackendOptions> options,
        AuthSessionState auth,
        ILogger<CloudRealtime> logger)
    {
        _cloud = cloud;
        _options = options;
        _auth = auth;
        _logger = logger;
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (_disposed == 1) throw new ObjectDisposedException(nameof(CloudRealtime));
        if (_socket is not null) return; // idempotent

        var url = _options.CurrentValue.SocketIoUrl;
        if (string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("Backend:SocketIoUrl is not configured");

        var socket = new SocketIO(url, new SocketIOOptions
        {
            // Contract §13: automatic reconnection, 1 s initial, 30 s max,
            // exponential backoff with jitter (built into the library).
            Reconnection = true,
            ReconnectionAttempts = int.MaxValue,
            ReconnectionDelay = 1000,
            ReconnectionDelayMax = 30000,
            Transport = SocketIOClient.Transport.TransportProtocol.WebSocket
        });
        _socket = socket;

        socket.OnConnected += (_, _) => _ = HandleConnectedAsync();
        socket.OnDisconnected += (_, reason) =>
        {
            var wasAuthed = _authed;
            _authed = false;
            if (wasAuthed)
            {
                _logger.LogWarning("Realtime session lost ({Reason})", reason);
                SessionLost?.Invoke(reason);
            }
        };
        socket.OnReconnected += (_, _) => _ = HandleConnectedAsync();
        socket.OnError += (_, err) => _logger.LogDebug("Socket.IO transport error: {Error}", err);

        // ── Server → device events (contract §12) ────────────────────────
        socket.On(CompanionProtocol.SocketIoEventAuthOk, res =>
        {
            _authed = true;
            _refreshedOnceOnAuthError = false;
            _logger.LogInformation("Realtime authenticated (auth-ok: {Shop})", res.GetValue<AuthOkPayload>()?.ShopId);
            Authenticated?.Invoke();
            Reconnected?.Invoke();
        });
        socket.On(CompanionProtocol.SocketIoEventAuthError, res =>
        {
            var message = res.GetValue<AuthErrorPayload>()?.Message ?? "invalid or expired token";
            _logger.LogWarning("Realtime auth rejected: {Message}", message);
            _ = HandleAuthErrorAsync(message);
        });
        socket.On(CompanionProtocol.SocketIoEventJobDispatch, res =>
        {
            try
            {
                var dto = res.GetValue<WireJob>();
                if (dto?.JobId is null) return;
                // The relay scopes dispatches to our shop (the socket is
                // authenticated as our device); the poll path already carries
                // the same payloads. Defense in depth: ignore empty ids.
                _logger.LogInformation("Realtime: job {JobId} dispatched", dto.JobId);
                JobDispatched?.Invoke(dto);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "job.dispatch handler failed");
            }
        });
        socket.On("device.command.issued", res =>
        {
            try
            {
                var payload = res.GetValue<DeviceCommandIssuedPayload>();
                if (IsUs(payload?.AgentId))
                {
                    _logger.LogInformation("Realtime: command {Type} issued ({Id})", payload?.CommandType, payload?.CommandId);
                    CommandIssued?.Invoke();
                }
            }
            catch (Exception ex) { _logger.LogWarning(ex, "device.command.issued handler failed"); }
        });
        socket.On(CompanionProtocol.SocketIoEventAgentRevoked, res =>
        {
            try
            {
                var payload = res.GetValue<AgentRevokedPayload>();
                if (IsUs(payload?.AgentId))
                {
                    _logger.LogWarning("Realtime: this device was revoked by the shopkeeper (cancelled jobs: {Count})", payload?.CancelledJobs);
                    Revoked?.Invoke();
                }
            }
            catch (Exception ex) { _logger.LogWarning(ex, "agent.revoked handler failed"); }
        });
        socket.On("device.revoked", res =>
        {
            try
            {
                if (IsUs(res.GetValue<AgentRevokedPayload>()?.AgentId))
                    Revoked?.Invoke();
            }
            catch (Exception ex) { _logger.LogWarning(ex, "device.revoked handler failed"); }
        });
        socket.On("device.kicked", res =>
        {
            try
            {
                var reason = res.GetValue<ServerKickPayload>()?.Reason ?? "(no reason)";
                _logger.LogWarning("Disconnected by the server (device.kicked — {Reason})", reason);
                Kicked?.Invoke(reason);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "device.kicked handler failed"); }
        });

        await socket.ConnectAsync();
        // Keep the 15-minute JWT fresh: proactive refresh every 12 minutes.
        _jwtRefreshTimer?.Dispose();
        _jwtRefreshTimer = new Timer(_ => _ = RefreshJwtAsync(), null,
            TimeSpan.FromMinutes(12), TimeSpan.FromMinutes(12));
    }

    private async Task HandleConnectedAsync()
    {
        // Every (re)connect needs the auth handshake — emit("auth", {token}).
        try
        {
            await _authGate.WaitAsync();
            try
            {
                var jwt = await _cloud.ExchangeDeviceTokenForJwtAsync();
                // If the transport is not ready yet the EmitAsync throws —
                // absorbed below; the §13 reconciliation poll carries the load.
                await _socket.EmitAsync(CompanionProtocol.SocketIoEventAuth, new { token = jwt });
            }
            finally { _authGate.Release(); }
        }
        catch (Exception ex)
        {
            // JWT exchange failed (backend unreachable / token rejected): fall
            // back to REST polling; the §14 exceptions surface through the link.
            _authed = false;
            _logger.LogWarning(ex, "Realtime auth could not be established — falling back to REST polling");
            SessionLost?.Invoke("auth-unavailable");
        }
    }

    private async Task RefreshJwtAsync()
    {
        if (!_authed || _socket is null) return;
        try
        {
            var jwt = await _cloud.ExchangeDeviceTokenForJwtAsync();
            await _socket.EmitAsync(CompanionProtocol.SocketIoEventAuth, new { token = jwt });
            _logger.LogDebug("Realtime JWT refreshed proactively");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Proactive JWT refresh failed — will re-auth on next connect");
        }
    }

    private async Task HandleAuthErrorAsync(string message)
    {
        // One refresh retry on auth-error (the JWT may have expired mid-life);
        // if the refreshed token is also rejected, surface and let the link poll.
        if (!_refreshedOnceOnAuthError)
        {
            _refreshedOnceOnAuthError = true;
            _logger.LogInformation("Retrying realtime auth with a fresh JWT");
            await HandleConnectedAsync();
            return;
        }
        _authed = false;
        AuthFailed?.Invoke(message);
        SessionLost?.Invoke("auth-error");
    }

    /// <summary>Force a full teardown + reconnect (refresh_cloud_connection). Never throws — transport errors are absorbed by the reconnect backoff.</summary>
    public async Task RequestRealtimeReconnectAsync(CancellationToken ct = default)
    {
        try
        {
            await ReconnectAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Realtime reconnect failed — REST polling continues");
        }
    }

    /// <summary>Force a full reconnect (internal).</summary>
    public async Task ReconnectAsync(CancellationToken ct = default)
    {
        var old = _socket;
        _socket = null;
        _authed = false;
        if (old is not null)
        {
            try { await old.DisconnectAsync(); } catch { /* best effort */ }
            old.Dispose();
        }
        await ConnectAsync(ct);
    }

    private bool IsUs(string? agentId)
    {
        if (string.IsNullOrEmpty(agentId)) return false;
        var ours = _auth.CurrentDeviceToken?.AgentId ?? _auth.CurrentDevice?.DeviceId;
        return string.Equals(agentId, ours, StringComparison.Ordinal);
    }

    public async Task DisconnectAsync()
    {
        _jwtRefreshTimer?.Dispose();
        _jwtRefreshTimer = null;
        if (_socket is { } socket)
        {
            _authed = false;
            try { await socket.DisconnectAsync(); } catch { /* best effort */ }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _jwtRefreshTimer?.Dispose();
        _authGate.Dispose();
        _socket?.Dispose();
    }
}

// ─── event payloads ─────────────────────────────────────────────────────────

public sealed class AuthOkPayload
{
    [System.Text.Json.Serialization.JsonPropertyName("shopId")] public string? ShopId { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("role")] public string? Role { get; set; }
}

public sealed class AuthErrorPayload
{
    [System.Text.Json.Serialization.JsonPropertyName("message")] public string? Message { get; set; }
}

public sealed class AgentRevokedPayload
{
    [System.Text.Json.Serialization.JsonPropertyName("agentId")] public string? AgentId { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("agentName")] public string? AgentName { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("cancelledJobs")] public int? CancelledJobs { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("jobId")] public string? JobId { get; set; }
}

public sealed class DeviceCommandIssuedPayload
{
    [System.Text.Json.Serialization.JsonPropertyName("commandId")] public string? CommandId { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("agentId")] public string? AgentId { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("commandType")] public string? CommandType { get; set; }
}

public sealed class ServerKickPayload
{
    [System.Text.Json.Serialization.JsonPropertyName("reason")] public string? Reason { get; set; }
}
