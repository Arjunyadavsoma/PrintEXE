namespace PrintShopCompanion.Infrastructure.Tests;

using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Shared.Dto;
using Xunit;

/// <summary>
/// v0.7.20 regression gates for the "nothing syncs between website and app"
/// field report (2026-11-29). Root causes fixed and locked here:
/// <para>1. SocketIoRealtimeClient.StartAsync awaited the socket connect; with
/// the realtime endpoint broken (the printelyx proxy answers the Engine.IO
/// handshake with the website's HTML — no exception, reconnect loop retries
/// forever) the REST jobs poller never started, so a PAIRED device received no
/// jobs while its heartbeat kept reporting online.</para>
/// <para>2. The poller's JobDelivered event was never forwarded to the realtime
/// client's event, so REST-delivered jobs never refreshed the queue UI.</para>
/// <para>3. HttpShopBackend.RefreshAsync rotated the single-use refresh token in
/// memory only — the persisted session kept an already-used token, the next
/// launch had no valid session and skipped auto re-pairing.</para>
/// </summary>
public class SyncChainRecoveryTests
{
    // ────────────────── shared fakes ──────────────────

    private sealed class FakeOptionsMonitor : IOptionsMonitor<BackendOptions>
    {
        public FakeOptionsMonitor(BackendOptions value) => CurrentValue = value;
        public BackendOptions CurrentValue { get; }
        public BackendOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<BackendOptions, string?> listener) => null;
    }

    /// <summary>Counts job fetches; everything else mirrors the template fake
    /// used across the suite (JobProcessorIdempotencyTests).</summary>
    private class CountingBackend : IPrintShopBackend
    {
        public int JobFetchCount;
        public bool Authenticated = true;

        public Task<ShopSnapshot> GetShopSnapshotAsync(CancellationToken cancellationToken = default) => throw new PrintShopCompanion.Core.Contracts.DeviceTokenRejectedException("no device in fake");
        public bool IsAuthenticated => Authenticated;
        public ShopInfo? CurrentShop => new()
        {
            Id = "shop", Name = "Shop", Slug = "shop",
            BaseUrl = new Uri("https://shop.local"), ApiBasePath = "/api"
        };
        public DeviceRegistration? CurrentDevice => new()
        {
            DeviceId = "dev", ShopId = "shop", Hostname = "h", OperatingSystem = "os",
            AppVersion = "0", RegisteredAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow, Revoked = false
        };
        public Task PairWithDeviceTokenAsync(string deviceToken, CancellationToken ct = default) => Task.CompletedTask;
        public Task<PairResult> PairWithTicketAsync(string ticket, string deviceName, string? version, string? os, string? printerName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<PendingCommand>> FetchPendingCommandsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PendingCommand>>(new List<PendingCommand>());
        public Task<CommandReportResult> ReportCommandStatusAsync(string commandId, string status, string? resultJson, CancellationToken ct = default) => Task.FromResult(new CommandReportResult(CommandId: "test", Status: "succeeded", UpdatedAt: DateTimeOffset.UtcNow));
        public Task<string> ExchangeDeviceTokenForJwtAsync(CancellationToken ct = default) => Task.FromResult("test-jwt");
        public Task<bool> IsReachableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<HeartbeatResult> HeartbeatAsync(CancellationToken ct = default, string? printerName = null) => Task.FromResult(new HeartbeatResult(DateTimeOffset.UtcNow, TokenStillValid: true, RecommendedBackendVersion: null));
        public Task<TokenRotationResult> RotateDeviceTokenAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public virtual Task<IReadOnlyList<PrintJobRecord>> FetchPendingJobsAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref JobFetchCount);
            return Task.FromResult<IReadOnlyList<PrintJobRecord>>(new List<PrintJobRecord>());
        }
        public Task SyncPrintersAsync(IReadOnlyList<PrinterInventoryEntry> printers, CancellationToken ct = default) => Task.CompletedTask;
        public Task<JobStatusReport> ReportJobStatusAsync(string jobId, string status, string? printerName, string? errorMessage, int? attempt = null, CancellationToken ct = default)
            => Task.FromResult(new JobStatusReport(JobId: jobId, Status: status, Applied: true, Skipped: false, Reason: null));
        public Task<DownloadedPdf> DownloadPdfAsync(string jobId, Uri pdfUrl, string? expectedSha256, CancellationToken ct = default) => Task.FromResult(new DownloadedPdf("test.pdf", "sha", 1));
        public Task RevokeDeviceAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<SyncPullResult> SyncPullAsync(string? cursor, int limit, CancellationToken ct = default) => Task.FromResult(new SyncPullResult(new List<SyncChange>(), NextCursor: null, HasMore: false));
        public Task<SyncPushResult> SyncPushAsync(object changes, CancellationToken ct = default) => Task.FromResult(new SyncPushResult(new List<SyncPushResultItem>()));
        public Task<SyncStatusResult> SyncStatusAsync(CancellationToken ct = default) => Task.FromResult(new SyncStatusResult("dev", "shop", null, null, null, true));
        public Task<ReceiptAcknowledgement> MarkJobReceivedAsync(string jobId, string checksum, long fileSize, DateTimeOffset receivedAt, CancellationToken ct = default)
            => Task.FromResult(new ReceiptAcknowledgement(jobId, "received", "local_verified", DateTimeOffset.UtcNow.AddMinutes(15), Skipped: false, Reason: null));
    }

    private sealed class FakeQueue : IJobQueue
    {
        public Task<PrintJobRecord> EnqueueAsync(PrintJobRecord job, CancellationToken cancellationToken = default) => Task.FromResult(job);
        public Task<PrintJobRecord?> DequeueAsync(CancellationToken cancellationToken = default) => Task.FromResult<PrintJobRecord?>(null);
        public Task UpdateAsync(PrintJobRecord job, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkPrintedAsync(string jobId, DateTimeOffset printedAt, int spoolerJobId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkReportedPrintedAsync(string jobId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkFailedAsync(string jobId, string error, bool permanent, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ReleaseAsync(string jobId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CancelAsync(string jobId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<PrintJobRecord>> ListAsync(JobStatus? filterStatus = null, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<PrintJobRecord>>(new List<PrintJobRecord>());
        public Task ReplayInFlightAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PurgeTerminalAsync(TimeSpan olderThan, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkUncertainAsync(string jobId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkOutcomeUnknownAsync(string jobId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkResolvedByOperatorAsync(string jobId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>
    /// Reproduces the production failure mode bit-for-bit: an HTTP endpoint
    /// that answers EVERY request — including the Engine.IO / WebSocket
    /// handshake — with "200 OK" and the website's HTML. This is exactly what
    /// https://printelyx.cc.cd/?XTransformPort=3003 does today (verified by
    /// curl: WS upgrade → HTTP 200 text/html, not 101 Switching Protocols).
    /// </summary>
    private sealed class BrokenProxyEndpoint : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public int Port { get; }

        public BrokenProxyEndpoint()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { break; }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using (client)
                        using (var ns = client.GetStream())
                        {
                            // Drain whatever the client sent (best effort, short timeout).
                            client.ReceiveTimeout = 2000;
                            var buffer = new byte[4096];
                            try { await ns.ReadAsync(buffer, _cts.Token); } catch { /* don't care */ }
                            var body = Encoding.UTF8.GetBytes("<html><body>printelyx website</body></html>");
                            var head = Encoding.ASCII.GetBytes(
                                "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\n" +
                                $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                            await ns.WriteAsync(head, _cts.Token);
                            await ns.WriteAsync(body, _cts.Token);
                            await ns.FlushAsync(_cts.Token);
                        }
                    }
                    catch { /* client gave up — exactly the production behavior */ }
                });
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { /* ignore */ }
            _cts.Dispose();
        }
    }

    // ────────────────── 1. StartAsync never blocks; poller always runs ──────────────────

    [Fact]
    public async Task StartAsync_returns_promptly_and_poller_runs_against_broken_realtime_endpoint()
    {
        using var brokenEndpoint = new BrokenProxyEndpoint();
        var backend = new CountingBackend();
        using var poller = new HttpFallbackPoller(backend, new FakeQueue(), NullLogger<HttpFallbackPoller>.Instance);
        var opts = new FakeOptionsMonitor(new BackendOptions
        {
            BaseUrl = "https://printelyx.invalid",
            SocketIoUrl = $"http://127.0.0.1:{brokenEndpoint.Port}/?XTransformPort=3003"
        });
        using var realtime = new SocketIoRealtimeClient(backend, new FakeQueue(), opts, NullLogger<SocketIoRealtimeClient>.Instance, poller);

        // The v0.7.19-and-earlier bug: StartAsync awaited ConnectAsync, which
        // retries forever against this endpoint without throwing — the call
        // hung, the fallback poller never started, no jobs were ever received.
        var startTask = realtime.StartAsync(CancellationToken.None);
        var finished = await Task.WhenAny(startTask, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.True(finished == startTask, "StartAsync must not block on the socket connect (broken realtime endpoint)");
        await startTask; // surface any sync-path exception

        Assert.True(poller.IsRunning, "The REST fallback poller must ALWAYS run once the cloud connection starts — it is the only job-delivery channel when the realtime endpoint is broken");

        await realtime.StopAsync();
    }

    // ────────────────── 2. adaptive poll cadence ──────────────────

    [Fact]
    public async Task Fallback_poller_idles_at_15s_while_realtime_is_live()
    {
        var backend = new CountingBackend();
        using var cts = new CancellationTokenSource();
        using var poller = new HttpFallbackPoller(backend, new FakeQueue(), NullLogger<HttpFallbackPoller>.Instance);
        poller.Start(cts.Token, () => true); // realtime "connected"

        await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);
        cts.Cancel();
        Assert.True(backend.JobFetchCount <= 1,
            $"With realtime connected the poller must idle (1 immediate fetch expected, got {backend.JobFetchCount})");
    }

    [Fact]
    public async Task Fallback_poller_polls_every_2s_while_realtime_is_down()
    {
        var backend = new CountingBackend();
        using var cts = new CancellationTokenSource();
        using var poller = new HttpFallbackPoller(backend, new FakeQueue(), NullLogger<HttpFallbackPoller>.Instance);
        poller.Start(cts.Token, () => false); // realtime down — production state today

        await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);
        cts.Cancel();
        Assert.True(backend.JobFetchCount >= 2,
            $"With realtime down the poller must poll at 2 s (expected >= 2 fetches in 3 s, got {backend.JobFetchCount})");
    }

    // ────────────────── 3. poller events forwarded ──────────────────

    /// <summary>CountingBackend that returns exactly one job on the first fetch.</summary>
    private sealed class FirstJobBackend : CountingBackend
    {
        private int _delivered;
        public override Task<IReadOnlyList<PrintJobRecord>> FetchPendingJobsAsync(CancellationToken ct = default)
        {
            if (Interlocked.Exchange(ref _delivered, 1) == 0)
            {
                return Task.FromResult<IReadOnlyList<PrintJobRecord>>(new List<PrintJobRecord>
                {
                    new() { JobId = "job-1", ShopId = "shop", DeviceId = "dev", Title = "t", PdfUrl = new Uri("https://x/p.pdf") }
                });
            }
            return Task.FromResult<IReadOnlyList<PrintJobRecord>>(new List<PrintJobRecord>());
        }
    }

    [Fact]
    public async Task Poller_JobDelivered_is_forwarded_by_the_realtime_client()
    {
        // End-to-end through the REAL delivery path: the poller's RunAsync
        // fetches a job, enqueues it, raises ITS JobDelivered — and the realtime
        // client (v0.7.20) must forward that to its own JobDelivered, which is
        // what App.xaml.cs subscribes to for the queue UI refresh.
        var backend = new FirstJobBackend();
        using var cts = new CancellationTokenSource();
        using var poller = new HttpFallbackPoller(backend, new FakeQueue(), NullLogger<HttpFallbackPoller>.Instance);
        var opts = new FakeOptionsMonitor(new BackendOptions { BaseUrl = "https://printelyx.invalid", SocketIoUrl = "http://127.0.0.1:1/" });
        using var realtime = new SocketIoRealtimeClient(backend, new FakeQueue(), opts, NullLogger<SocketIoRealtimeClient>.Instance, poller);

        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        realtime.JobDelivered += r => seen.Enqueue(r.JobId);

        poller.Start(cts.Token);
        await Task.Delay(TimeSpan.FromSeconds(3), cts.Token); // one iteration + retry headroom
        cts.Cancel();

        Assert.True(seen.Count >= 1, "The poller's JobDelivered must be forwarded to the realtime client's event");
        Assert.Equal("job-1", seen.First());
    }

    // ────────────────── 4. session refresh rotation + persistence event ──────────────────

    private sealed class StubHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, string> Respond = _ => """{"success":true,"data":{"accessToken":"a2","refreshToken":"r2"}}""";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var json = Respond(request);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    private static HttpShopBackend MakeShopBackend(StubHandler handler) =>
        new(new HttpClient(handler),
            new FakeOptionsMonitor(new BackendOptions { BaseUrl = "https://printelyx.invalid" }),
            NullLogger<HttpShopBackend>.Instance,
            // 2026-12-04 fix: shared state is a ctor dependency; a fresh
            // per-backend state preserves this suite's per-test isolation.
            new AuthSessionState());

    private static ShopSession ExpiredSession() => new()
    {
        AccessToken = "a1",
        RefreshToken = "r1",
        ExpiresIn = 900,
        AccessExpiresAt = DateTimeOffset.UtcNow.AddHours(-12), // expired overnight — the field state
        User = new ShopkeeperUser { Id = "u", Email = "e", Role = "owner", ShopId = "shop" }
    };

    [Fact]
    public void RefreshAsync_rotates_tokens_and_fires_SessionChanged_with_the_new_refresh_token()
    {
        using var handler = new StubHandler();
        using var backend = MakeShopBackend(handler);
        backend.RestoreSession(ExpiredSession());

        Assert.False(backend.IsAuthenticated); // the field state: expired access token

        ShopSession? persisted = null;
        backend.SessionChanged += s => persisted = s;

        var refreshed = backend.RefreshAsync("r1").Result;

        Assert.True(backend.IsAuthenticated);
        Assert.Equal("r2", refreshed.RefreshToken); // rotated single-use token — MUST reach the credential file
        Assert.NotNull(persisted);
        Assert.Equal("r2", persisted!.RefreshToken);
        Assert.Equal("a2", persisted.AccessToken);
    }

    [Fact]
    public void Auto_repair_precondition_expired_session_plus_refresh_restores_authentication()
    {
        // The exact sequence TryAutoRepairPairingAsync now performs: restore the
        // stored (expired) session, refresh it, THEN the session is valid for
        // agents/register — the old code bailed at the first check.
        using var handler = new StubHandler();
        using var backend = MakeShopBackend(handler);
        var stored = ExpiredSession();

        Assert.False(backend.IsAuthenticated);
        backend.RestoreSession(stored);
        Assert.False(backend.IsAuthenticated); // still expired — restore alone is not enough
        backend.RefreshAsync(stored.RefreshToken).Wait();
        Assert.True(backend.IsAuthenticated); // ...but a live refresh token fixes it
    }
}
