namespace PrintShopCompanion.Infrastructure.Tests;

using System.Text.Json;
using FluentAssertions;
using PrintShopCompanion.Infrastructure.Backend;
using Xunit;

/// <summary>
/// Contract v1.3 tripwire for the realtime client's event catalog (task 2-a).
/// The audit found the client subscribed only 8 of the 29 server events — the
/// rest arrived and were silently dropped by SocketIOClient, leaving the
/// companion blind to job-status changes, order activity, queue updates and
/// device-config changes. <see cref="SocketIoRealtimeClient.SubscribedServerEvents"/>
/// pins the subscribed set; these tests assert it matches the AUTHORITATIVE
/// contract list (both the hand-verified list below AND the machine artifact
/// copied from the SaaS repo) so future drift — a dropped `_socket.On`, a
/// renamed server event — fails CI instead of muting a signal.
/// </summary>
public class SocketEventCatalogTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The authoritative v1.3 SaaS realtime catalog: every event the server can
    /// emit at a paired agent (27 names — docs/contracts/companion-v1.schema.json
    /// socketEvents.server), plus the two auth-handshake responses the client
    /// itself subscribes to (auth-ok / auth-error). NOTE: <c>order:new</c> uses
    /// a COLON, not a dot — that is the contract spelling.
    /// </summary>
    private static readonly string[] AuthoritativeCatalog =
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

    [Fact]
    public void Client_subscribes_to_the_full_29_event_server_catalog()
    {
        AuthoritativeCatalog.Should().HaveCount(29,
            "the v1.3 catalog is 27 SaaS events plus the two auth-handshake responses");
        SocketIoRealtimeClient.SubscribedServerEvents.Should().HaveCount(29,
            "a missing entry means a server event arrives and is silently ignored by SocketIOClient");
        SocketIoRealtimeClient.SubscribedServerEvents.Should().BeEquivalentTo(AuthoritativeCatalog,
            "the subscribed set must exactly match the authoritative contract catalog");
        // The colon spelling is load-bearing (Socket.IO event names are
        // exact-match) — pin it so a 'fix' to order.new cannot slip through.
        SocketIoRealtimeClient.SubscribedServerEvents.Should().Contain("order:new");
    }

    [Fact]
    public void Subscribed_catalog_matches_the_contract_artifact_server_events()
    {
        // Cross-repo drift tripwire: docs/contracts/companion-v1.schema.json is
        // the byte-identical copy of the SaaS repo's machine artifact. Its
        // socketEvents.server array is the authoritative server-emitted set;
        // our subscribed set must be exactly that PLUS the two auth-handshake
        // responses (auth-ok / auth-error — client-protocol events the
        // artifact deliberately does not list).
        using var doc = JsonDocument.Parse(LoadArtifact());
        var serverEvents = doc.RootElement
            .GetProperty("socketEvents")
            .GetProperty("server")
            .EnumerateArray()
            .Select(e => e.GetString())
            .Where(s => !string.IsNullOrEmpty(s))
            .Select(s => s!)
            .ToList();

        serverEvents.Should().HaveCount(27, "the server-emitted catalog in the contract artifact");

        var expected = serverEvents.Append("auth-ok").Append("auth-error").ToList();
        SocketIoRealtimeClient.SubscribedServerEvents.Should().BeEquivalentTo(expected,
            "the client must subscribe to every server event in the artifact (+ the auth handshake responses)");
    }

    [Fact]
    public void QueueV2_envelope_fixture_deserializes_and_defaults_missing_queueVersion_to_zero()
    {
        // The shared envelope of the queue-v2 family (contract v1.3):
        // { shopId, queueVersion, event, payload, ts }. The same
        // System.Text.Json attribute mapping the socket serializer uses.
        var envelopeJson = """
        {
          "shopId": "shop-uuid-0001",
          "queueVersion": 42,
          "event": "task.claimed",
          "payload": { "taskId": "task-uuid-0009" },
          "ts": "2026-12-14T09:00:00Z"
        }
        """;
        var envelope = JsonSerializer.Deserialize<QueueV2Envelope>(envelopeJson, WebJson);
        envelope.Should().NotBeNull();
        envelope!.ShopId.Should().Be("shop-uuid-0001");
        envelope.Event.Should().Be("task.claimed");
        envelope.Ts.Should().Be("2026-12-14T09:00:00Z");
        envelope.Version.Should().Be(42L, "queueVersion flows to the QueueChanged handlers");

        // queueVersion is optional — an envelope without it coalesces to 0
        // (the QueueChanged contract carries 0 when the server omits it).
        var bare = JsonSerializer.Deserialize<QueueV2Envelope>(
            """{ "shopId": "shop-uuid-0001", "event": "queue.updated" }""", WebJson);
        bare!.Version.Should().Be(0L, "an absent queueVersion must surface as 0, not null");
    }

    [Fact]
    public void Job_and_order_event_payloads_tolerate_flat_and_nested_id_shapes()
    {
        // Contract shape: {jobId} / {orderId} (plus extra fields like fileId —
        // ignored). Tolerated shape: {job:{id}} / {order:{id}}. A payload with
        // no id at all resolves to null (the handler logs at Debug and ignores).
        var flatJob = JsonSerializer.Deserialize<JobStatusEventPayload>("""{ "jobId": "job-1" }""", WebJson);
        flatJob!.ResolveJobId().Should().Be("job-1");

        var nestedJob = JsonSerializer.Deserialize<JobStatusEventPayload>("""{ "job": { "id": "job-2" } }""", WebJson);
        nestedJob!.ResolveJobId().Should().Be("job-2", "the {job:{id}} shape must be tolerated");

        var noId = JsonSerializer.Deserialize<JobStatusEventPayload>("""{ "status": "printing" }""", WebJson);
        noId!.ResolveJobId().Should().BeNull("no id in either shape → the handler ignores the event");

        var flatOrder = JsonSerializer.Deserialize<OrderEventPayload>("""{ "orderId": "order-1" }""", WebJson);
        flatOrder!.ResolveOrderId().Should().Be("order-1");

        var nestedOrder = JsonSerializer.Deserialize<OrderEventPayload>("""{ "order": { "id": "order-2" } }""", WebJson);
        nestedOrder!.ResolveOrderId().Should().Be("order-2");
    }

    /// <summary>
    /// Load the machine artifact — same repo-root walk as ContractArtifactTests
    /// (the .sln lives at the repo root; the artifact under docs/contracts/).
    /// </summary>
    private static string LoadArtifact()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !dir.EnumerateFiles("*.sln").Any())
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir); // repo root (.sln) must be reachable from the test output dir
        var path = Path.Combine(dir!.FullName, "docs", "contracts", "companion-v1.schema.json");
        return File.ReadAllText(path);
    }
}
