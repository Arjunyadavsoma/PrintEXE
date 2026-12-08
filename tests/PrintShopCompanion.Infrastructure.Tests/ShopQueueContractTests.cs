namespace PrintShopCompanion.Infrastructure.Tests;

using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Backend;
using Xunit;

/// <summary>
/// Wire-contract tests for the shopkeeper OPERATOR routes HttpShopBackend
/// implements for the Cloud Print Console and the device fleet:
/// shop/queue (+ action/reorder), shops/me/jobs (+ resolve) and
/// shops/me/devices (list, detail, PATCH rename, DELETE revoke, rotate-token).
///
/// <para>Same decision as DeviceLinkHttpContractTests/FakeLinkServer: a REAL
/// ASP.NET Core host serving the production envelope shapes — never a mocked
/// HttpClient. The stub server is file-local (FakeShopOpsServer) because
/// FakeLinkServer owns the device-linking auth/agents routes; these operator
/// routes are a separate contract surface, so the stub mirrors FakeLinkServer's
/// pattern (recorded requests, settable stub payloads, envelope + error-code
/// responses) for its own routes.</para>
/// </summary>
public sealed class ShopQueueContractTests : IDisposable
{
    /// <summary>Per-test shared auth state (2026-12-04 fix): all backend
    /// instances constructed in this test share one state, mirroring DI.</summary>
    private readonly AuthSessionState _authState = new();

    private readonly FakeShopOpsServer _server = new();
    private readonly HttpShopBackend _shop;

    public ShopQueueContractTests()
    {
        _server.StartAsync().GetAwaiter().GetResult();
        _shop = new HttpShopBackend(
            new HttpClient(),
            new StubOptionsMonitor<BackendOptions>(new BackendOptions { BaseUrl = _server.BaseUrl }),
            NullLogger<HttpShopBackend>.Instance,
            _authState);
    }

    public void Dispose()
    {
        _shop.Dispose();
        _server.Dispose();
    }

    private async Task<ShopSession> SignInAsync() =>
        await _shop.LoginAsync(FakeShopOpsServer.TestEmail, FakeShopOpsServer.TestPassword);

    /// <summary>The single recorded request for a method + path (the login POST never matches these paths).</summary>
    private FakeShopOpsServer.RecordedRequest Single(string method, string pathAndQuery) =>
        Assert.Single(_server.Requests.Where(r => r.Method == method && r.PathAndQuery == pathAndQuery));

    private static JsonElement BodyOf(FakeShopOpsServer.RecordedRequest request)
    {
        Assert.True(request.Body.HasValue, $"{request.Method} {request.PathAndQuery} should carry a JSON body");
        return request.Body.Value;
    }

    // ── GetCloudQueueAsync (GET /shop/queue) ────────────────────────

    [Fact]
    public async Task GetCloudQueueAsync_parses_every_task_field_including_nullables()
    {
        var session = await SignInAsync();

        var snap = await _shop.GetCloudQueueAsync();

        // The request: a shopkeeper-JWT GET on the operator queue route.
        var req = Single("GET", "/api/v1/shop/queue");
        Assert.Equal(session.AccessToken, req.Bearer);

        Assert.Equal(2, snap.Count);
        Assert.Equal(2, snap.Tasks.Count);

        var walkIn = snap.Tasks[0]; // queued AUTO task — the null-heavy shape
        Assert.Equal("task-1001", walkIn.Id);
        Assert.Null(walkIn.OrderId); // walk-in task: no originating order
        Assert.Equal("file-1001", walkIn.FileId);
        Assert.Equal("queued", walkIn.Status);
        Assert.Equal(0, walkIn.Priority);
        Assert.Equal("1", walkIn.Position);
        Assert.False(walkIn.IsHeld);
        Assert.Equal("AUTO", walkIn.ExecutorMode);
        Assert.Null(walkIn.ClaimedByAgentId);
        Assert.Equal("full", walkIn.Kind);
        Assert.Equal(2, walkIn.Copies);
        Assert.Equal("bw", walkIn.ColorMode);
        Assert.Null(walkIn.SetLabel);
        Assert.Null(walkIn.PrinterId);
        Assert.Equal(1, walkIn.Version);
        Assert.Null(walkIn.LastExecutorKind);
        Assert.Equal("Auto", walkIn.ExecutorLabel);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero), walkIn.CreatedAt);

        var held = snap.Tasks[1]; // held MANUAL_ONLY task — the set-heavy shape
        Assert.Equal("task-1002", held.Id);
        Assert.Equal("order-2002", held.OrderId);
        Assert.Equal("file-2002", held.FileId);
        Assert.Equal("printing", held.Status);
        Assert.Equal(10, held.Priority);
        Assert.Equal("2", held.Position);
        Assert.True(held.IsHeld);
        Assert.Equal("MANUAL_ONLY", held.ExecutorMode);
        Assert.Equal("agent-7", held.ClaimedByAgentId);
        Assert.Null(held.Kind);
        Assert.Null(held.Copies);
        Assert.Null(held.ColorMode);
        Assert.Equal("B", held.SetLabel);
        Assert.Equal("printer-3", held.PrinterId);
        Assert.Equal(4, held.Version);
        Assert.Equal("PC", held.LastExecutorKind);
        Assert.Equal("Front PC", held.ExecutorLabel);
    }

    [Fact]
    public async Task GetCloudQueueAsync_handles_an_empty_queue()
    {
        await SignInAsync();
        _server.QueuePayload = new { tasks = Array.Empty<object>(), count = 0 };

        var snap = await _shop.GetCloudQueueAsync();

        Assert.Empty(snap.Tasks);
        Assert.Equal(0, snap.Count);
    }

    // ── QueueActionAsync (POST /shop/queue/{taskId}/action) ────────

    [Theory]
    [InlineData(QueueAction.Hold, "hold")]
    [InlineData(QueueAction.Release, "release")]
    [InlineData(QueueAction.Reprint, "reprint")]
    [InlineData(QueueAction.ToTop, "toTop")]
    public async Task QueueActionAsync_sends_the_lowercase_wire_verb_without_priority(QueueAction action, string wire)
    {
        await SignInAsync();

        var result = await _shop.QueueActionAsync("task-1001", action);

        var req = Single("POST", "/api/v1/shop/queue/task-1001/action");
        var body = BodyOf(req);
        Assert.Equal(wire, body.GetProperty("action").GetString());
        Assert.False(body.TryGetProperty("priority", out _)); // priority is priority-action-only
        Assert.Equal(wire, result.Action);
        Assert.Equal("task-1001", result.TaskId);
        Assert.True(result.Done);
    }

    [Fact]
    public async Task QueueActionAsync_priority_sends_the_required_priority_value()
    {
        await SignInAsync();

        await _shop.QueueActionAsync("task-1002", QueueAction.Priority, priority: 10);

        var body = BodyOf(Single("POST", "/api/v1/shop/queue/task-1002/action"));
        Assert.Equal("priority", body.GetProperty("action").GetString());
        Assert.Equal(10, body.GetProperty("priority").GetInt32());
    }

    [Fact]
    public async Task QueueActionAsync_omits_priority_for_other_actions_even_when_the_caller_passes_one()
    {
        await SignInAsync();

        await _shop.QueueActionAsync("task-1001", QueueAction.Reprint, priority: 10);

        var body = BodyOf(Single("POST", "/api/v1/shop/queue/task-1001/action"));
        Assert.Equal("reprint", body.GetProperty("action").GetString());
        Assert.False(body.TryGetProperty("priority", out _));
    }

    [Fact]
    public async Task QueueActionAsync_priority_without_a_value_is_rejected_before_the_wire()
    {
        await SignInAsync();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            _shop.QueueActionAsync("task-1001", QueueAction.Priority));

        Assert.Equal("priority", ex.ParamName);
        Assert.DoesNotContain(_server.Requests, r => r.PathAndQuery.EndsWith("/action", StringComparison.Ordinal));
    }

    // ── ReorderQueueAsync (POST /shop/queue/reorder) ────────────────

    [Fact]
    public async Task ReorderQueueAsync_sends_only_the_provided_anchors()
    {
        await SignInAsync();

        await _shop.ReorderQueueAsync("task-1002", beforeId: "task-1001");

        var req = Single("POST", "/api/v1/shop/queue/reorder");
        var body = BodyOf(req);
        Assert.Equal("task-1002", body.GetProperty("taskId").GetString());
        Assert.Equal("task-1001", body.GetProperty("beforeId").GetString());
        Assert.False(body.TryGetProperty("afterId", out _)); // optional-not-nullable: omitted, never null
        Assert.False(body.GetProperty("toTop").GetBoolean());
    }

    [Fact]
    public async Task ReorderQueueAsync_toTop_sends_taskId_and_toTop_only()
    {
        await SignInAsync();

        await _shop.ReorderQueueAsync("task-1003", toTop: true);

        var body = BodyOf(Single("POST", "/api/v1/shop/queue/reorder"));
        Assert.Equal("task-1003", body.GetProperty("taskId").GetString());
        Assert.True(body.GetProperty("toTop").GetBoolean());
        Assert.False(body.TryGetProperty("beforeId", out _));
        Assert.False(body.TryGetProperty("afterId", out _));
    }

    [Fact]
    public async Task ReorderQueueAsync_with_no_anchor_is_rejected_before_the_wire()
    {
        await SignInAsync();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => _shop.ReorderQueueAsync("task-1002"));

        Assert.Equal("beforeId", ex.ParamName);
        Assert.DoesNotContain(_server.Requests, r => r.PathAndQuery.EndsWith("/reorder", StringComparison.Ordinal));
    }

    // ── ResolveJobAsync (POST /shops/me/jobs/{jobId}/resolve) ───────

    [Fact]
    public async Task ResolveJobAsync_success_maps_the_resolution_and_sends_outcome_and_note()
    {
        await SignInAsync();

        var res = await _shop.ResolveJobAsync("job-42", "completed", note: "Paper verified — printed cleanly.");

        Assert.Equal("job-42", res.JobId);
        Assert.Equal("completed", res.Status);
        Assert.Equal("user-1", res.ResolvedBy);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero), res.ResolvedAt);
        Assert.Equal("Job resolved by operator", res.Message);

        var req = Single("POST", "/api/v1/shops/me/jobs/job-42/resolve");
        var body = BodyOf(req);
        Assert.Equal("completed", body.GetProperty("outcome").GetString());
        Assert.Equal("Paper verified — printed cleanly.", body.GetProperty("note").GetString());
    }

    [Fact]
    public async Task ResolveJobAsync_omits_note_when_null()
    {
        await SignInAsync();

        var res = await _shop.ResolveJobAsync("job-42", "failed");

        Assert.Equal("failed", res.Status);
        var body = BodyOf(Single("POST", "/api/v1/shops/me/jobs/job-42/resolve"));
        Assert.Equal("failed", body.GetProperty("outcome").GetString());
        Assert.False(body.TryGetProperty("note", out _)); // optional-not-nullable: omitted, never null
    }

    [Fact]
    public async Task ResolveJobAsync_surfaces_409_JOB_NOT_IN_NEEDS_REVIEW_as_the_typed_exception()
    {
        await SignInAsync();
        _server.ResolveError = (409, "JOB_NOT_IN_NEEDS_REVIEW", "Job is no longer waiting for review");

        var ex = await Assert.ThrowsAsync<JobNotInReviewException>(() =>
            _shop.ResolveJobAsync("job-42", "completed"));

        // The typed wrapper preserves the API exception (status + code) as the cause.
        var api = Assert.IsType<PrintShopApiException>(ex.InnerException);
        Assert.Equal(HttpStatusCode.Conflict, api.StatusCode);
        Assert.Equal(JobNotInReviewException.Code, api.ErrorCode);
    }

    [Fact]
    public async Task ResolveJobAsync_propagates_other_errors_as_PrintShopApiException()
    {
        await SignInAsync();
        _server.ResolveError = (429, "RATE_LIMITED", "Too many resolutions — try again in a minute");

        var ex = await Assert.ThrowsAsync<PrintShopApiException>(() =>
            _shop.ResolveJobAsync("job-42", "completed"));

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Equal("RATE_LIMITED", ex.ErrorCode);
    }

    [Fact]
    public async Task ResolveJobAsync_rejects_an_unknown_outcome_before_the_wire()
    {
        await SignInAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => _shop.ResolveJobAsync("job-42", "printed"));

        Assert.DoesNotContain(_server.Requests, r => r.PathAndQuery.EndsWith("/resolve", StringComparison.Ordinal));
    }

    // ── ListJobsAsync (GET /shops/me/jobs) ──────────────────────────

    [Fact]
    public async Task ListJobsAsync_parses_rows_and_passes_the_status_filter()
    {
        await SignInAsync();

        var snap = await _shop.ListJobsAsync("needs_review");

        Assert.Equal(1, snap.Count);
        var job = Assert.Single(snap.Jobs);
        Assert.Equal("job-42", job.JobId);
        Assert.Equal("file-42", job.FileId);
        Assert.Equal("thesis.pdf", job.FileName);
        Assert.Equal("needs_review", job.Status);
        Assert.Equal(2, job.Attempts);
        Assert.Equal("Spooler did not confirm physical print", job.LastError);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 9, 10, 0, TimeSpan.Zero), job.StartedAt);
        Assert.Null(job.CompletedAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 9, 5, 0, TimeSpan.Zero), job.CreatedAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 9, 6, 0, TimeSpan.Zero), job.QueuedAt);
        Assert.Equal("device-1", job.DeviceId);
        Assert.Equal("Front PC", job.DeviceName);
        Assert.Equal("HP LaserJet 4050", job.DevicePrinterName);

        Single("GET", "/api/v1/shops/me/jobs?status=needs_review");

        // No filter → no query string.
        await _shop.ListJobsAsync();
        Single("GET", "/api/v1/shops/me/jobs");
    }

    // ── ListDevicesDetailedAsync (GET /shops/me/devices) ────────────

    [Fact]
    public async Task ListDevicesDetailedAsync_parses_fleet_rows_including_nulls()
    {
        await SignInAsync();

        var fleet = await _shop.ListDevicesDetailedAsync();

        Single("GET", "/api/v1/shops/me/devices");
        Assert.Equal(2, fleet.Devices.Count);

        var pc = fleet.Devices[0];
        Assert.Equal("device-1", pc.Id);
        Assert.Equal("Front PC", pc.Name);
        Assert.True(pc.IsOnline);
        Assert.True(pc.IsEnabled);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 9, 30, 0, TimeSpan.Zero), pc.LastSeenAt);
        Assert.Equal("HP LaserJet 4050", pc.PrinterName);
        Assert.Equal("1.0.3", pc.Version);
        Assert.Equal("win32", pc.Os);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.Zero), pc.CreatedAt);

        var tablet = fleet.Devices[1]; // never-seen disabled row — the null-heavy shape
        Assert.Equal("device-2", tablet.Id);
        Assert.Equal("Counter Tablet", tablet.Name);
        Assert.False(tablet.IsOnline);
        Assert.False(tablet.IsEnabled);
        Assert.Null(tablet.LastSeenAt);
        Assert.Null(tablet.PrinterName);
        Assert.Null(tablet.Version);
        Assert.Equal("android", tablet.Os);
    }

    // ── GetDeviceDetailAsync (GET /shops/me/devices/{deviceId}) ─────

    [Fact]
    public async Task GetDeviceDetailAsync_parses_the_full_dossier()
    {
        await SignInAsync();

        var detail = await _shop.GetDeviceDetailAsync("device-1");

        Single("GET", "/api/v1/shops/me/devices/device-1");

        // fleet-row fields
        Assert.Equal("device-1", detail.Id);
        Assert.Equal("Front PC", detail.Name);
        Assert.True(detail.IsOnline);
        Assert.True(detail.IsEnabled);
        Assert.NotNull(detail.LastSeenAt);

        // detail-only fields
        Assert.Equal("online", detail.Health);
        Assert.Equal("PC", detail.Kind);
        Assert.Equal("windows", detail.Platform);
        Assert.Equal("1.0.3", detail.AppVersion);
        Assert.Equal(["print", "cancel", "test_print"], detail.Capabilities);
        Assert.Equal("Front PC", detail.AgentName);
        Assert.NotNull(detail.UpdatedAt);

        var printer = Assert.Single(detail.Printers);
        Assert.Equal("printer-1", printer.Id);
        Assert.Equal("HP LaserJet 4050", printer.SystemName);
        Assert.Equal("Front Desk LaserJet", printer.DisplayName);
        Assert.False(printer.SupportsColor);
        Assert.True(printer.SupportsDuplex);
        Assert.Equal(["A4", "A5", "Letter"], printer.PaperSizes);
        Assert.Equal("ready", printer.Status);
        Assert.True(printer.Enabled);
        Assert.NotNull(printer.LastSeenAt);

        var task = Assert.Single(detail.ActiveTasks);
        Assert.Equal("task-1001", task.Id);
        Assert.Equal("printing", task.Status);
        Assert.NotNull(task.ClaimLeaseExpiresAt);
        Assert.Equal(3, task.Version);
        Assert.NotNull(task.UpdatedAt);

        var cmd = Assert.Single(detail.Commands);
        Assert.Equal("cmd-1", cmd.Id);
        Assert.Equal("test_print", cmd.CommandType);
        Assert.Equal("succeeded", cmd.Status);
        Assert.True(cmd.Payload.HasValue);
        Assert.Equal("HP LaserJet 4050", cmd.Payload.Value.GetProperty("printerName").GetString());
        Assert.True(cmd.Result.HasValue);
        Assert.True(cmd.Result.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("user-1", cmd.InitiatedBy);
        Assert.NotNull(cmd.ExpiresAt);
        Assert.NotNull(cmd.DeliveredAt);
        Assert.NotNull(cmd.ExecutedAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 9, 30, 0, TimeSpan.Zero), cmd.CreatedAt);
    }

    // ── RenameDeviceAsync (PATCH /shops/me/devices/{deviceId}) ──────

    [Fact]
    public async Task RenameDeviceAsync_sends_only_the_name_and_maps_the_updated_row()
    {
        await SignInAsync();

        var updated = await _shop.RenameDeviceAsync("device-1", "Front Desk PC");

        Assert.Equal("device-1", updated.Id);
        Assert.Equal("Front Desk PC", updated.Name);
        Assert.True(updated.IsEnabled);
        Assert.Equal("HP LaserJet 4050", updated.PrinterName);

        var req = Single("PATCH", "/api/v1/shops/me/devices/device-1");
        var body = BodyOf(req);
        Assert.Equal("Front Desk PC", body.GetProperty("name").GetString());
        Assert.False(body.TryGetProperty("isEnabled", out _)); // rename never touches the enabled flag
    }

    // ── RevokeDeviceByIdAsync (DELETE /shops/me/devices/{deviceId}) ─

    [Fact]
    public async Task RevokeDeviceByIdAsync_uses_the_devices_route_and_maps_the_cancellation_counts()
    {
        await SignInAsync();

        var rev = await _shop.RevokeDeviceByIdAsync("device-1");

        Assert.Equal("device-1", rev.Id);
        Assert.Equal("Front PC", rev.Name);
        Assert.True(rev.Revoked);
        Assert.Equal(2, rev.CancelledJobs);
        Assert.Equal("Device revoked. 2 queued jobs were cancelled.", rev.Message);

        Single("DELETE", "/api/v1/shops/me/devices/device-1");
    }

    // ── RotateDeviceTokenAsync (POST .../rotate-token) ──────────────

    [Fact]
    public async Task RotateDeviceTokenAsync_parses_the_one_time_token()
    {
        await SignInAsync();

        var rot = await _shop.RotateDeviceTokenAsync("device-1");

        Assert.Equal("device-1", rot.Id);
        Assert.Equal("Front PC", rot.Name);
        Assert.Equal(FakeShopOpsServer.RotatedToken, rot.DeviceToken);
        Assert.Matches("^[0-9a-f]{64}$", rot.DeviceToken); // 64-char hex, shown ONCE
        Assert.NotNull(rot.Warning);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 10, 5, 0, TimeSpan.Zero), rot.RotatedAt);

        Single("POST", "/api/v1/shops/me/devices/device-1/rotate-token");
    }
}

/// <summary>
/// A REAL HTTP host serving the shopkeeper OPERATOR contract these tests
/// exercise (FakeLinkServer owns the device-linking auth/agents routes — see
/// docs/device-linking/API-CONTRACTS.md). Every response uses the production
/// envelope {success, data | error:{code, message}}; the server records every
/// request (method, path+query, bearer, body) so tests can assert the exact
/// wire payloads HttpShopBackend sends. Stub payloads are settable properties
/// so individual tests can vary the responses.
/// </summary>
internal sealed class FakeShopOpsServer : IDisposable
{
    public const string TestEmail = "owner@printelyx.test";
    public const string TestPassword = "correct-horse-battery";

    /// <summary>The 64-hex device token the rotate-token stub returns (shown once).</summary>
    public const string RotatedToken = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    public sealed record RecordedRequest(string Method, string PathAndQuery, string? Bearer, JsonElement? Body);

    private readonly WebApplication _app;
    private readonly object _lock = new();

    /// <summary>Shopkeeper access tokens issued by /auth/login.</summary>
    private readonly Dictionary<string, string> _accountTokens = new();

    /// <summary>Live refresh tokens (single-use rotation, like the SaaS).</summary>
    private readonly HashSet<string> _refreshTokens = new();

    public string BaseUrl { get; private set; } = "";
    public List<RecordedRequest> Requests { get; } = new();

    // ── Settable stub payloads / error injections ──────────────────

    public object QueuePayload { get; set; } = new
    {
        tasks = new object[]
        {
            new
            {
                id = "task-1001",
                orderId = (string?)null, // walk-in task: no originating order
                fileId = "file-1001",
                status = "queued",
                priority = 0,
                position = "1",
                isHeld = false,
                executorMode = "AUTO",
                claimedByAgentId = (string?)null,
                kind = "full",
                copies = 2,
                colorMode = "bw",
                setLabel = (string?)null,
                printerId = (string?)null,
                version = 1,
                lastExecutorKind = (string?)null,
                executorLabel = "Auto",
                createdAt = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero),
            },
            new
            {
                id = "task-1002",
                orderId = "order-2002",
                fileId = "file-2002",
                status = "printing",
                priority = 10,
                position = "2",
                isHeld = true,
                executorMode = "MANUAL_ONLY",
                claimedByAgentId = "agent-7",
                kind = (string?)null, // not a set task
                copies = (int?)null,
                colorMode = (string?)null,
                setLabel = "B",
                printerId = "printer-3",
                version = 4,
                lastExecutorKind = "PC",
                executorLabel = "Front PC",
                createdAt = new DateTimeOffset(2026, 12, 4, 9, 5, 0, TimeSpan.Zero),
            },
        },
        count = 2,
    };

    public object JobsPayload { get; set; } = new
    {
        jobs = new object[]
        {
            new
            {
                jobId = "job-42",
                fileId = "file-42",
                fileName = "thesis.pdf",
                status = "needs_review",
                attempts = 2,
                lastError = "Spooler did not confirm physical print",
                startedAt = new DateTimeOffset(2026, 12, 4, 9, 10, 0, TimeSpan.Zero),
                completedAt = (DateTimeOffset?)null,
                createdAt = new DateTimeOffset(2026, 12, 4, 9, 5, 0, TimeSpan.Zero),
                queuedAt = new DateTimeOffset(2026, 12, 4, 9, 6, 0, TimeSpan.Zero),
                deviceId = "device-1",
                deviceName = "Front PC",
                devicePrinterName = "HP LaserJet 4050",
            },
        },
        count = 1,
    };

    public object DevicesPayload { get; set; } = new
    {
        devices = new object[]
        {
            new
            {
                id = "device-1",
                name = "Front PC",
                isOnline = true,
                isEnabled = true,
                lastSeenAt = new DateTimeOffset(2026, 12, 4, 9, 30, 0, TimeSpan.Zero),
                printerName = "HP LaserJet 4050",
                version = "1.0.3",
                os = "win32",
                createdAt = new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.Zero),
            },
            new
            {
                id = "device-2",
                name = "Counter Tablet",
                isOnline = false,
                isEnabled = false,
                lastSeenAt = (DateTimeOffset?)null,
                printerName = (string?)null,
                version = (string?)null,
                os = "android",
                createdAt = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero),
            },
        },
    };

    public object DeviceDetailPayload { get; set; } = new
    {
        device = new
        {
            id = "device-1",
            name = "Front PC",
            isOnline = true,
            isEnabled = true,
            lastSeenAt = new DateTimeOffset(2026, 12, 4, 9, 30, 0, TimeSpan.Zero),
            printerName = "HP LaserJet 4050",
            version = "1.0.3",
            os = "win32",
            createdAt = new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.Zero),
            health = "online",
            kind = "PC",
            platform = "windows",
            appVersion = "1.0.3",
            capabilities = new[] { "print", "cancel", "test_print" },
            agentName = "Front PC",
            updatedAt = new DateTimeOffset(2026, 12, 4, 9, 30, 0, TimeSpan.Zero),
        },
        printers = new object[]
        {
            new
            {
                id = "printer-1",
                systemName = "HP LaserJet 4050",
                displayName = "Front Desk LaserJet",
                supportsColor = false,
                supportsDuplex = true,
                paperSizes = new[] { "A4", "A5", "Letter" },
                status = "ready",
                enabled = true,
                lastSeenAt = new DateTimeOffset(2026, 12, 4, 9, 30, 0, TimeSpan.Zero),
            },
        },
        activeTasks = new object[]
        {
            new
            {
                id = "task-1001",
                status = "printing",
                claimLeaseExpiresAt = new DateTimeOffset(2026, 12, 4, 9, 35, 0, TimeSpan.Zero),
                version = 3,
                updatedAt = new DateTimeOffset(2026, 12, 4, 9, 31, 0, TimeSpan.Zero),
            },
        },
        commands = new object[]
        {
            new
            {
                id = "cmd-1",
                commandType = "test_print",
                status = "succeeded",
                payload = new { printerName = "HP LaserJet 4050" },
                result = new { ok = true },
                initiatedBy = "user-1",
                expiresAt = new DateTimeOffset(2026, 12, 4, 9, 40, 0, TimeSpan.Zero),
                deliveredAt = new DateTimeOffset(2026, 12, 4, 9, 30, 5, TimeSpan.Zero),
                executedAt = new DateTimeOffset(2026, 12, 4, 9, 30, 9, TimeSpan.Zero),
                createdAt = new DateTimeOffset(2026, 12, 4, 9, 30, 0, TimeSpan.Zero),
            },
        },
    };

    /// <summary>When set, POST .../resolve answers with this error instead of the success payload.</summary>
    public (int Status, string Code, string Message)? ResolveError { get; set; }

    public FakeShopOpsServer()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0"); // OS-assigned port
        _app = builder.Build();

        // ── helpers ──────────────────────────────────────────────────
        static IResult Envelope(object data) =>
            Results.Json(new { success = true, data });
        static IResult Err(int code, string errCode, string message) =>
            Results.Json(new { success = false, error = new { code = errCode, message } }, statusCode: code);

        bool AccountOk(HttpRequest req)
        {
            var bearer = req.Headers.Authorization.ToString();
            if (!bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
            var token = bearer["Bearer ".Length..].Trim();
            lock (_lock) return _accountTokens.ContainsKey(token);
        }

        void Record(string method, HttpRequest req, JsonElement? body)
        {
            var bearer = req.Headers.Authorization.ToString();
            lock (_lock)
            {
                Requests.Add(new RecordedRequest(
                    method,
                    $"{req.Path}{req.QueryString}",
                    bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                        ? bearer["Bearer ".Length..].Trim()
                        : null,
                    body));
            }
        }

        // ── POST /api/v1/auth/login (shopkeeper email/password) ─────
        _app.MapPost("/api/v1/auth/login", async (HttpRequest req) =>
        {
            using var doc = await JsonDocument.ParseAsync(req.Body);
            var email = doc.RootElement.TryGetProperty("email", out var e) ? e.GetString() : null;
            var password = doc.RootElement.TryGetProperty("password", out var p) ? p.GetString() : null;
            if (email != TestEmail || password != TestPassword)
                return Err(401, "INVALID_CREDENTIALS", "Invalid email or password");

            var access = $"account-jwt-{Guid.NewGuid():N}";
            var refresh = $"refresh-{Guid.NewGuid():N}";
            lock (_lock)
            {
                _accountTokens[access] = TestEmail;
                _refreshTokens.Add(refresh);
            }
            return Envelope(new
            {
                accessToken = access,
                refreshToken = refresh,
                expiresIn = 900,
                user = new { id = "user-1", email = TestEmail, role = "owner", shopId = "shop-ops-1" },
            });
        });

        // ── POST /api/v1/auth/refresh (single-use rotation) ─────────
        _app.MapPost("/api/v1/auth/refresh", async (HttpRequest req) =>
        {
            using var doc = await JsonDocument.ParseAsync(req.Body);
            var refresh = doc.RootElement.TryGetProperty("refreshToken", out var r) ? r.GetString() : null;
            lock (_lock)
            {
                if (refresh is null || !_refreshTokens.Remove(refresh))
                    return Err(401, "DEVICE_REFRESH_INVALID", "Refresh token is invalid, expired, or already used");
            }
            var access = $"account-jwt-{Guid.NewGuid():N}";
            var next = $"refresh-{Guid.NewGuid():N}";
            lock (_lock)
            {
                _accountTokens[access] = TestEmail;
                _refreshTokens.Add(next);
            }
            return Envelope(new { accessToken = access, refreshToken = next });
        });

        // ── GET /api/v1/shop/queue ──────────────────────────────────
        _app.MapGet("/api/v1/shop/queue", (HttpRequest req) =>
        {
            if (!AccountOk(req)) return Err(401, "UNAUTHORIZED", "Not signed in");
            Record("GET", req, null);
            return Envelope(QueuePayload);
        });

        // ── POST /api/v1/shop/queue/{taskId}/action ─────────────────
        _app.MapPost("/api/v1/shop/queue/{taskId}/action", async (string taskId, HttpRequest req) =>
        {
            if (!AccountOk(req)) return Err(401, "UNAUTHORIZED", "Not signed in");
            using var doc = await JsonDocument.ParseAsync(req.Body);
            var body = doc.RootElement.Clone();
            Record("POST", req, body);
            // Lenient echo of the production response { action, taskId, done }.
            var action = body.TryGetProperty("action", out var a) ? a.GetString() : null;
            return Envelope(new { action, taskId, done = true });
        });

        // ── POST /api/v1/shop/queue/reorder ─────────────────────────
        _app.MapPost("/api/v1/shop/queue/reorder", async (HttpRequest req) =>
        {
            if (!AccountOk(req)) return Err(401, "UNAUTHORIZED", "Not signed in");
            using var doc = await JsonDocument.ParseAsync(req.Body);
            Record("POST", req, doc.RootElement.Clone());
            return Envelope(new { reordered = true });
        });

        // ── POST /api/v1/shops/me/jobs/{jobId}/resolve ──────────────
        _app.MapPost("/api/v1/shops/me/jobs/{jobId}/resolve", async (string jobId, HttpRequest req) =>
        {
            if (!AccountOk(req)) return Err(401, "UNAUTHORIZED", "Not signed in");
            using var doc = await JsonDocument.ParseAsync(req.Body);
            var body = doc.RootElement.Clone();
            Record("POST", req, body);
            if (ResolveError is { } err)
                return Err(err.Status, err.Code, err.Message);
            var outcome = body.TryGetProperty("outcome", out var o) ? o.GetString() : null;
            return Envelope(new
            {
                jobId,
                status = outcome,
                resolvedBy = "user-1",
                resolvedAt = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero),
                message = "Job resolved by operator",
            });
        });

        // ── GET /api/v1/shops/me/jobs ───────────────────────────────
        _app.MapGet("/api/v1/shops/me/jobs", (HttpRequest req) =>
        {
            if (!AccountOk(req)) return Err(401, "UNAUTHORIZED", "Not signed in");
            Record("GET", req, null);
            return Envelope(JobsPayload);
        });

        // ── GET /api/v1/shops/me/devices (fleet list) ───────────────
        _app.MapGet("/api/v1/shops/me/devices", (HttpRequest req) =>
        {
            if (!AccountOk(req)) return Err(401, "UNAUTHORIZED", "Not signed in");
            Record("GET", req, null);
            return Envelope(DevicesPayload);
        });

        // ── GET /api/v1/shops/me/devices/{deviceId} (dossier) ───────
        _app.MapGet("/api/v1/shops/me/devices/{deviceId}", (string deviceId, HttpRequest req) =>
        {
            if (!AccountOk(req)) return Err(401, "UNAUTHORIZED", "Not signed in");
            Record("GET", req, null);
            return Envelope(DeviceDetailPayload);
        });

        // ── PATCH /api/v1/shops/me/devices/{deviceId} ───────────────
        _app.MapPatch("/api/v1/shops/me/devices/{deviceId}", async (string deviceId, HttpRequest req) =>
        {
            if (!AccountOk(req)) return Err(401, "UNAUTHORIZED", "Not signed in");
            using var doc = await JsonDocument.ParseAsync(req.Body);
            var body = doc.RootElement.Clone();
            Record("PATCH", req, body);
            string? name = null;
            if (body.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                name = n.GetString();
            bool? isEnabled = null;
            if (body.TryGetProperty("isEnabled", out var en) && (en.ValueKind is JsonValueKind.True or JsonValueKind.False))
                isEnabled = en.GetBoolean();
            // The production route returns the UPDATED device row (same shape
            // as the fleet list): echo the PATCHed fields over the base row.
            return Envelope(new
            {
                id = deviceId,
                name = name ?? "Front PC",
                isOnline = true,
                isEnabled = isEnabled ?? true,
                lastSeenAt = new DateTimeOffset(2026, 12, 4, 9, 30, 0, TimeSpan.Zero),
                printerName = "HP LaserJet 4050",
                version = "1.0.3",
                os = "win32",
                createdAt = new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.Zero),
            });
        });

        // ── DELETE /api/v1/shops/me/devices/{deviceId} ──────────────
        _app.MapDelete("/api/v1/shops/me/devices/{deviceId}", (string deviceId, HttpRequest req) =>
        {
            if (!AccountOk(req)) return Err(401, "UNAUTHORIZED", "Not signed in");
            Record("DELETE", req, null);
            return Envelope(new
            {
                id = deviceId,
                name = "Front PC",
                revoked = true,
                cancelledJobs = 2,
                message = "Device revoked. 2 queued jobs were cancelled.",
            });
        });

        // ── POST /api/v1/shops/me/devices/{deviceId}/rotate-token ───
        _app.MapPost("/api/v1/shops/me/devices/{deviceId}/rotate-token", (string deviceId, HttpRequest req) =>
        {
            if (!AccountOk(req)) return Err(401, "UNAUTHORIZED", "Not signed in");
            Record("POST", req, null);
            return Envelope(new
            {
                id = deviceId,
                name = "Front PC",
                deviceToken = RotatedToken, // returned ONCE
                warning = "Copy this token now — it will not be shown again.",
                rotatedAt = new DateTimeOffset(2026, 12, 4, 10, 5, 0, TimeSpan.Zero),
            });
        });
    }

    public async Task StartAsync()
    {
        await _app.StartAsync();
        BaseUrl = _app.Urls.First(u => u.StartsWith("http://"));
    }

    public void Dispose() => _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
}
