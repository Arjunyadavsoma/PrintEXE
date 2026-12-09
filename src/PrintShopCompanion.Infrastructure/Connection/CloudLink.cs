namespace PrintShopCompanion.Infrastructure.Connection;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Commands;
using PrintShopCompanion.Infrastructure.Storage;

/// <summary>
/// The v2.0 connection authority (replaces LinkingService + CommandPoller +
/// SyncEngine + the notification/outage stack). One class owns the entire
/// online lifecycle of the paired device:
///
/// <list type="bullet">
///  <item>Bootstrap: load the DPAPI credential, validate it against
///  <c>/agents/me</c>, resolve the shop identity, or land in
///  Unpaired / Revoked / Disabled.</item>
///  <item>Liveness: heartbeat every 15 s; two consecutive failures latch
///  Offline (poll-only mode) until a heartbeat succeeds again.</item>
///  <item>Ingest: job.dispatch events when realtime is authed, the §13
///  REST poll (3 s) when it is not — both funnel through the ONE
///  <c>EnqueueAsync</c> path, which is idempotent on JobId (the
///  never-print-twice guard lives in the durable queue, not in the wire).</item>
///  <item>Commands: device.command.issued events + the §13 REST poll,
///  executed by the ported <see cref="CommandExecutor"/> and reported with
///  the honest crash semantics of the <see cref="CommandJournal"/>
///  (outcome_unknown on restart, restart-marker evidence for
///  restart_application).</item>
/// </list>
///
/// <para>Hard rules honoured here: realtime is a notification mechanism, never
/// a persistence layer (contract §13); 401/403-disabled are terminal and never
/// retried; the state machine never invents success.</para>
/// </summary>
public sealed class CloudLink
{
    public enum LinkState
    {
        /// <summary>No credential on this machine — the Link page is shown.</summary>
        Unpaired,
        /// <summary>The credential exists but was rejected (401) — revocation self-discovery.</summary>
        Revoked,
        /// <summary>The device exists but isEnabled=false (403 DEVICE_DISABLED).</summary>
        Disabled,
        /// <summary>Bootstrapping (first validation in flight).</summary>
        Connecting,
        /// <summary>Heartbeat is failing — REST poll mode, realtime down or redundant.</summary>
        Offline,
        /// <summary>Heartbeat healthy (realtime may be up or down — it is an optimization).</summary>
        Online,
    }

    private readonly ICloudClient _cloud;
    private readonly CloudRealtime _realtime;
    private readonly CommandExecutor _executor;
    private readonly IJobQueue _queue;
    private readonly CommandJournal _journal;
    private readonly IOptionsMonitor<BackendOptions> _backendOpts;
    private readonly IOptionsMonitor<PrinterOptions> _printerOpts;
    private readonly AuthSessionState _auth;
    private readonly DeviceTokenStore _tokenStore;
    private readonly LocalStorageLayout _layout;
    private readonly ILogger<CloudLink> _logger;

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private LinkState _state = LinkState.Unpaired;
    private readonly object _stateLock = new();
    private DateTimeOffset _nextHeartbeat;
    private DateTimeOffset _nextJobs;
    private DateTimeOffset _nextCommands;
    private DateTimeOffset _nextProbe;
    private int _heartbeatFailures;
    private bool _credentialCleared;
    private bool _started;
    private readonly List<ActivityEntry> _activity = new();
    private readonly object _activityLock = new();

    // ─── UI-facing surface ────────────────────────────────────────────────

    public sealed record ActivityEntry(DateTimeOffset At, string Kind, string Message);

    public LinkState State { get { lock (_stateLock) return _state; } private set { lock (_stateLock) _state = value; } }
    public DateTimeOffset? LastHeartbeatAt { get; private set; }
    public string? LastError { get; private set; }
    public string? ShopName => _auth.CurrentShop?.Name ?? DevicePairingMetadataStore.Load(_layout)?.ShopName;
    public string? AgentName => _auth.CurrentDevice?.Name ?? Environment.MachineName;
    public bool RealtimeAuthed => _realtime.IsAuthed;
    public IReadOnlyList<ActivityEntry> Activity { get { lock (_activityLock) return _activity.ToList(); } }

    public event Action<LinkState>? StateChanged;
    public event Action<PrintJobRecord>? JobEnqueued;
    public event Action<ActivityEntry>? NewActivity;

    public CloudLink(
        ICloudClient cloud,
        CloudRealtime realtime,
        CommandExecutor executor,
        IJobQueue queue,
        CommandJournal journal,
        IOptionsMonitor<BackendOptions> backendOpts,
        IOptionsMonitor<PrinterOptions> printerOpts,
        AuthSessionState auth,
        DeviceTokenStore tokenStore,
        LocalStorageLayout layout,
        ILogger<CloudLink> logger)
    {
        _cloud = cloud;
        _realtime = realtime;
        _executor = executor;
        _queue = queue;
        _journal = journal;
        _backendOpts = backendOpts;
        _printerOpts = printerOpts;
        _auth = auth;
        _tokenStore = tokenStore;
        _layout = layout;
        _logger = logger;
    }

    // ─── lifecycle ────────────────────────────────────────────────────────

    /// <summary>
    /// Bootstrap + start the supervision loop. Safe to call once; idempotent
    /// afterwards. If no credential is present the loop idles in Unpaired and
    /// the UI shows the Link page — nothing is started against the backend.
    /// </summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        if (_started) return Task.CompletedTask;
        _started = true;

        // Wire the realtime fan-out (contract §12 → ingest).
        _realtime.JobDispatched += dto => _ = IngestDispatchedAsync(dto);
        _realtime.CommandIssued += () => SpeedUpCommands();
        _realtime.Reconnected += () =>
        {
            // Contract §13 reconciliation: after reconnection, poll pending
            // jobs and commands to catch anything dispatched while offline.
            LogActivity("realtime", "Realtime reconnected — reconciling jobs and commands");
            _nextJobs = DateTimeOffset.UtcNow;
            _nextCommands = DateTimeOffset.UtcNow;
        };
        _realtime.Revoked += () => _ = HandleRevokedAsync("realtime event");
        _realtime.Kicked += reason => LogActivity("realtime", $"Kicked by the server: {reason}");
        _realtime.SessionLost += reason =>
        {
            if (State == LinkState.Online)
                LogActivity("realtime", $"Realtime session lost ({reason}) — REST polling carries the load");
        };

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(() => RunAsync(_cts.Token));
        return Task.CompletedTask;
    }

    /// <summary>Stop with a bounded wait. If the loop is still running after 3 s the references are KEPT (never disposed under a live loop) and the failure is logged loudly.</summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        try { _cts?.Cancel(); } catch { /* shutting down */ }
        if (_loop is not null)
        {
            var completed = false;
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                // ConfigureAwait(false): during OnExit the caller (UI thread) blocks
                // on this task — a context-capturing resumption deadlocks there.
                completed = await Task.WhenAny(_loop, Task.Delay(TimeSpan.FromSeconds(3), linked.Token)).ConfigureAwait(false) == _loop;
            }
            catch { /* wait aborted — completion NOT established */ }
            if (!completed)
            {
                _logger.LogError("CloudLink loop did NOT exit within the 3 s shutdown window — task references KEPT (loop still running)");
                return;
            }
        }
        _cts?.Dispose();
        _cts = null;
        _loop = null;
    }

    // ─── bootstrap ────────────────────────────────────────────────────────

    /// <summary>Load the DPAPI credential into the in-memory state (call before <see cref="StartAsync"/>; the App does this at boot).</summary>
    public async Task LoadPersistedCredentialAsync(CancellationToken ct = default)
    {
        if (_auth.HasDeviceToken) return;
        var stored = await _tokenStore.LoadAsync(ct);
        if (stored?.DeviceToken is { } token)
        {
            _auth.SetDeviceToken(token);
            LogActivity("pairing", "Persisted device credential loaded (DPAPI)");
        }
    }

    /// <summary>
    /// Called by the UI after a successful pairing (ticket or pasted token):
    /// the credential is live in memory + DPAPI; connect everything now.
    /// </summary>
    public async Task ActivateFreshlyPairedAsync(CancellationToken ct = default)
    {
        SetState(LinkState.Connecting);
        LogActivity("pairing", $"Paired with {ShopName ?? "the shop"} — connecting");
        await BootstrapRealtimeAsync(ct);
        _nextHeartbeat = DateTimeOffset.UtcNow;
        _nextJobs = DateTimeOffset.UtcNow;
        _nextCommands = DateTimeOffset.UtcNow;
    }

    private async Task BootstrapRealtimeAsync(CancellationToken ct)
    {
        if (!_auth.HasDeviceToken) return;
        try
        {
            if (_realtime.IsAuthed) return;
            await _realtime.ConnectAsync(ct);
        }
        catch (Exception ex)
        {
            // Realtime is an optimization — REST polling carries the load.
            LogActivity("realtime", $"Realtime connect failed ({ex.Message}) — REST polling active");
        }
    }

    // ─── supervision loop ─────────────────────────────────────────────────

    private async Task RunAsync(CancellationToken ct)
    {
        // Startup pass: journal orphans first (honest crash semantics), then
        // validate the credential (or idle in Unpaired).
        try
        {
            await _journal.RecoverOrphansAsync(
                reportAsync: (commandId, status, result) => _cloud.ReportCommandStatusAsync(commandId, status, result, ct), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Command-journal orphan recovery failed — will retry on next start");
        }

        if (_auth.HasDeviceToken)
        {
            SetState(LinkState.Connecting);
            await ValidateCredentialAsync(ct);
            await BootstrapRealtimeAsync(ct);
            _nextHeartbeat = DateTimeOffset.UtcNow;
            _nextJobs = DateTimeOffset.UtcNow;
            _nextCommands = DateTimeOffset.UtcNow;
        }
        else
        {
            SetState(LinkState.Unpaired);
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var delay = await TickAsync(ct);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (DeviceTokenRejectedException ex)
            {
                await HandleRevokedAsync(ex.Message);
            }
            catch (DeviceDisabledException ex)
            {
                LastError = ex.Message;
                SetState(LinkState.Disabled);
                LogActivity("state", $"Device disabled by the shopkeeper — {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
            catch (BackendUnreachableException ex)
            {
                LastError = ex.Message;
                if (State is LinkState.Online or LinkState.Connecting)
                {
                    SetState(LinkState.Offline);
                    LogActivity("state", $"Backend unreachable — offline mode ({ex.Message})");
                }
                _nextProbe = DateTimeOffset.UtcNow.AddSeconds(10);
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CloudLink tick failed");
                LastError = ex.Message;
                if (State is not (LinkState.Unpaired or LinkState.Revoked or LinkState.Disabled))
                {
                    SetState(LinkState.Offline);
                    _nextProbe = DateTimeOffset.UtcNow.AddSeconds(10);
                }
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
        _logger.LogInformation("CloudLink loop stopped (state={State})", State);
    }

    /// <summary>One supervision pass. Returns how long the loop should sleep.</summary>
    private async Task<TimeSpan> TickAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;

        switch (State)
        {
            case LinkState.Unpaired:
            case LinkState.Revoked:
            case LinkState.Disabled:
                return TimeSpan.FromSeconds(30);
        }

        // Offline probe: cheap liveness check; on answer, re-validate.
        if (State == LinkState.Offline && now >= _nextProbe)
        {
            _nextProbe = now.AddSeconds(10);
            if (await _cloud.IsReachableAsync(ct))
            {
                LogActivity("state", "Backend answered — re-validating the credential");
                await ValidateCredentialAsync(ct);
                if (State is LinkState.Online or LinkState.Connecting)
                {
                    await BootstrapRealtimeAsync(ct);
                    _nextHeartbeat = now;
                    _nextJobs = now;
                    _nextCommands = now;
                }
            }
            return TimeSpan.Zero;
        }

        var nextDue = DateTimeOffset.MaxValue;

        // Heartbeat: 15 s cadence (contract §4); two consecutive failures latch Offline.
        if (now >= _nextHeartbeat)
        {
            _nextHeartbeat = now.AddSeconds(15);
            nextDue = _nextHeartbeat;
            try
            {
                await _cloud.HeartbeatAsync(ct, _printerOpts.CurrentValue.SelectedPrinter);
                LastHeartbeatAt = DateTimeOffset.UtcNow;
                if (_heartbeatFailures > 0)
                    LogActivity("state", "Heartbeat recovered");
                _heartbeatFailures = 0;
                if (State is LinkState.Offline or LinkState.Connecting)
                {
                    SetState(LinkState.Online);
                    LogActivity("state", "Heartbeat healthy — online");
                }
            }
            catch (DeviceTokenRejectedException) { throw; }
            catch (DeviceDisabledException) { throw; }
            catch (Exception ex)
            {
                _heartbeatFailures++;
                LastError = ex.Message;
                if (_heartbeatFailures == 1)
                    _logger.LogWarning("Heartbeat failed once ({Message}) — will retry", ex.Message);
                if (_heartbeatFailures >= 2 && State != LinkState.Offline)
                {
                    SetState(LinkState.Offline);
                    LogActivity("state", $"Heartbeat failing — offline mode ({ex.Message})");
                }
            }
        }

        // Job ingest: event-driven when realtime is authed (60 s safety poll);
        // the §13 REST poll (3 s) when it is not.
        var jobsInterval = _realtime.IsAuthed
            ? TimeSpan.FromSeconds(60)
            : TimeSpan.FromSeconds(Math.Max(2, _backendOpts.CurrentValue.PollIntervalSeconds));
        if (now >= _nextJobs)
        {
            _nextJobs = now.Add(jobsInterval);
            nextDue = Min(nextDue, _nextJobs);
            await IngestPendingJobsAsync(ct);
        }
        else nextDue = Min(nextDue, _nextJobs);

        // Command ingest: event-driven when authed (60 s safety); 5 s REST poll otherwise.
        var commandsInterval = _realtime.IsAuthed ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(5);
        if (now >= _nextCommands)
        {
            _nextCommands = now.Add(commandsInterval);
            nextDue = Min(nextDue, _nextCommands);
            await PollCommandsAsync(ct);
        }
        else nextDue = Min(nextDue, _nextCommands);

        var sleep = nextDue - DateTimeOffset.UtcNow;
        return sleep < TimeSpan.FromMilliseconds(500)
            ? TimeSpan.FromMilliseconds(500)
            : sleep > TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : sleep;
    }

    // ─── credential validation ────────────────────────────────────────────

    private async Task ValidateCredentialAsync(CancellationToken ct)
    {
        try
        {
            var status = await _cloud.GetAgentStatusAsync(ct);
            // Mirror the authoritative identity into the in-memory state —
            // agents/me is the reliable revocation self-discovery path.
            if (!string.IsNullOrEmpty(status.AgentId) && !string.IsNullOrEmpty(status.ShopId))
            {
                _auth.SetShop(new ShopInfo { Id = status.ShopId, Name = status.ShopName ?? "(unknown shop)", Slug = status.ShopId });
                _auth.SetDevice(new DeviceRegistration
                {
                    DeviceId = status.AgentId,
                    ShopId = status.ShopId,
                    Hostname = Environment.MachineName,
                    OperatingSystem = Environment.OSVersion.ToString(),
                    AppVersion = status.AppVersion ?? "0.0.0",
                    RegisteredAt = DateTimeOffset.UtcNow,
                    LastSeenAt = status.LastSeenAt ?? DateTimeOffset.UtcNow,
                    Name = status.Name ?? Environment.MachineName,
                });
            }
            LastError = null;
            SetState(LinkState.Online);
            LogActivity("state", $"Credential valid — {status.ShopName ?? ShopName ?? "shop"} / {status.Presence ?? "fresh"}");
        }
        catch (DeviceTokenRejectedException ex)
        {
            await HandleRevokedAsync(ex.Message);
        }
        catch (DeviceDisabledException ex)
        {
            LastError = ex.Message;
            SetState(LinkState.Disabled);
            LogActivity("state", $"Device disabled — {ex.Message}");
        }
        catch (Exception ex)
        {
            // Unreachable at boot — latch Offline; the probe path re-validates.
            LastError = ex.Message;
            SetState(LinkState.Offline);
            LogActivity("state", $"Could not validate the credential yet ({ex.Message})");
        }
    }

    private async Task HandleRevokedAsync(string reason)
    {
        if (_credentialCleared) return;
        _credentialCleared = true;
        _logger.LogWarning("Device credential rejected/revoked ({Reason}) — clearing the local credential", reason);
        LastError = reason;
        SetState(LinkState.Revoked);
        try { await _cloud.RevokeDeviceAsync(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Local revoke cleanup failed"); }
        LogActivity("state", "This device was revoked — re-pair from the web dashboard");
        try { await _realtime.DisconnectAsync(); } catch { /* best effort */ }
    }

    // ─── ingest paths (both funnel through the ONE idempotent enqueue) ────

    private async Task IngestDispatchedAsync(WireJob dto)
    {
        try
        {
            if (!_auth.HasDeviceToken) return;
            var shopId = _auth.CurrentShop?.Id ?? "";
            var deviceId = _auth.CurrentDevice?.DeviceId ?? "";
            var record = JobMapping.ToRecord(dto, shopId, deviceId);
            var stored = await _queue.EnqueueAsync(record);
            if (stored.Status is JobStatus.Printed or JobStatus.ReportedPrinted or JobStatus.Cancelled or JobStatus.UncertainSpooled or JobStatus.OutcomeUnknown)
                _logger.LogInformation("Realtime redelivery of {JobId} absorbed (already {Status}) — never reprinted", dto.JobId, stored.Status);
            else
                LogActivity("job", $"Job {dto.JobId} ({dto.Filename ?? "document"}) dispatched — queued locally");
            JobEnqueued?.Invoke(stored);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Dispatch ingest failed for {JobId}", dto.JobId);
        }
    }

    private async Task IngestPendingJobsAsync(CancellationToken ct)
    {
        if (!_auth.HasDeviceToken) return;
        var jobs = await _cloud.FetchPendingJobsAsync(ct);
        foreach (var record in jobs)
        {
            var stored = await _queue.EnqueueAsync(record, ct);
            if (stored.Status is JobStatus.Pending or JobStatus.Downloading)
                LogActivity("job", $"Job {record.JobId} ({record.Title}) offered by the backend — queued locally");
            else
                _logger.LogInformation("Pending poll: {JobId} already {Status} — duplicate absorbed", record.JobId, stored.Status);
            JobEnqueued?.Invoke(stored);
        }
    }

    private async Task PollCommandsAsync(CancellationToken ct)
    {
        if (!_auth.HasDeviceToken) return;
        var commands = await _cloud.FetchPendingCommandsAsync(ct);
        if (commands.Count == 0) return;
        _logger.LogInformation("Polled {Count} command(s)", commands.Count);
        foreach (var command in commands)
        {
            if (command.IsExpired)
            {
                _logger.LogWarning("Command {Id} ({Type}) expired before execution — reporting outcome_unknown is WRONG for expiry; reporting failed", command.Id, command.CommandType);
                await _journal.MarkExecutingAsync(command, ct);
                var result = new CommandExecutionResult(command.Id, "failed", null, "expired before execution");
                await _journal.MarkTerminalAsync(command.Id, "failed", ct);
                await ReportCommandAsync(command.Id, result, ct);
                continue;
            }
            try
            {
                await _journal.MarkExecutingAsync(command, ct);
                var result = await _executor.ExecuteAsync(command, ct);
                await _journal.MarkTerminalAsync(command.Id, result.Status, ct);
                await ReportCommandAsync(command.Id, result, ct);
                LogActivity("command", $"Command {command.CommandType} {result.Status}");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Command {Id} ({Type}) crashed the executor path", command.Id, command.CommandType);
                await _journal.MarkTerminalAsync(command.Id, "failed", ct);
                await ReportCommandAsync(command.Id,
                    new CommandExecutionResult(command.Id, "failed", null, ex.Message), ct);
            }
        }
    }

    private async Task ReportCommandAsync(string commandId, CommandExecutionResult result, CancellationToken ct)
    {
        var payload = result.Status == "failed" && !string.IsNullOrEmpty(result.Error)
            ? result.ResultJson ?? System.Text.Json.JsonSerializer.Serialize(new { error = result.Error })
            : result.ResultJson;
        await _cloud.ReportCommandStatusAsync(commandId, result.Status, payload, ct);
    }

    private void SpeedUpCommands()
    {
        // device.command.issued — poll immediately instead of waiting for the tick.
        _nextCommands = DateTimeOffset.UtcNow;
    }

    // ─── misc ─────────────────────────────────────────────────────────────

    /// <summary>User-initiated local unpair: the link idles in Unpaired until a new pairing succeeds.</summary>
    public void MarkLocalUnpaired()
    {
        _credentialCleared = false;
        LastError = null;
        SetState(LinkState.Unpaired);
        LogActivity("pairing", "Unpaired locally — the Link page is shown");
    }

    /// <summary>refresh_cloud_connection: force a realtime teardown + reconnect. Never throws.</summary>
    public async Task RequestRealtimeReconnectAsync(CancellationToken ct = default)
    {
        try
        {
            await _realtime.ReconnectAsync(ct);
            LogActivity("realtime", "Cloud connection refresh requested");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Realtime reconnect failed — REST polling continues");
        }
    }

    private void SetState(LinkState next)
    {
        LinkState prev;
        lock (_stateLock) { prev = _state; _state = next; }
        if (prev != next)
        {
            _logger.LogInformation("Link state {Prev} → {Next}", prev, next);
            StateChanged?.Invoke(next);
        }
    }

    private void LogActivity(string kind, string message)
    {
        var entry = new ActivityEntry(DateTimeOffset.UtcNow, kind, message);
        lock (_activityLock)
        {
            _activity.Insert(0, entry);
            if (_activity.Count > 100) _activity.RemoveAt(_activity.Count - 1);
        }
        _logger.LogInformation("[activity:{Kind}] {Message}", kind, message);
        NewActivity?.Invoke(entry);
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
