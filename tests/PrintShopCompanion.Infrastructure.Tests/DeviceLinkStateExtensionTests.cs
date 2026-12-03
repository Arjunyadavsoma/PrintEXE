namespace PrintShopCompanion.Infrastructure.Tests;

using FluentAssertions;
using PrintShopCompanion.Infrastructure.Linking;
using PrintShopCompanion.Core.Models;
using Xunit;

/// <summary>
/// Unified device control — the target-state extensions (program brief):
/// Updating, Offline (prolonged, distinct from Reconnecting), and
/// RecoveryRequired. All ADDITIVE to the T1–T22 suite (DeviceLinkStateTests)
/// — that suite is unchanged and still passes.
/// </summary>
public sealed class DeviceLinkStateExtensionTests
{
    private static DeviceLinkStatus SampleStatus(string agentId = "agent-1") => new()
    {
        AgentId = agentId,
        Name = "Front PC",
        MachineId = "machine-001",
        ShopId = "shop-1",
        ShopName = "Printelyx Test Shop",
        IsEnabled = true,
        Presence = "fresh",
        LastSeenAt = DateTimeOffset.UtcNow,
        RegisteredAt = DateTimeOffset.UtcNow,
        AppVersion = "1.0.3",
        Os = "win32",
    };

    // ── Updating ──

    [Fact]
    public void T23_Updating_is_enterable_from_Linked_and_restorable_on_failure()
    {
        var dls = new DeviceLinkState();
        dls.Transition(DeviceLinkPhase.Linked, SampleStatus());

        dls.Transition(DeviceLinkPhase.Updating, message: "Installing update...");
        dls.State.Should().Be(DeviceLinkPhase.Updating);
        dls.IsUpdating.Should().BeTrue();
        dls.IsLinked.Should().BeFalse();

        // A failed install restores the prior phase (a successful one ends
        // in application restart — fresh state on relaunch, no restore).
        dls.Transition(DeviceLinkPhase.Linked, message: "Update failed — previous version still running");
        dls.State.Should().Be(DeviceLinkPhase.Linked);
        dls.IsUpdating.Should().BeFalse();
    }

    [Fact]
    public void T24_Updating_preserves_the_last_server_validated_status()
    {
        var dls = new DeviceLinkState();
        dls.Transition(DeviceLinkPhase.Linked, SampleStatus());

        dls.Transition(DeviceLinkPhase.Updating);
        dls.Status.Should().NotBeNull("the status payload persists through the update window");
    }

    // ── Offline (prolonged, distinct from Reconnecting) ──

    [Fact]
    public void T25_Reconnecting_promotes_to_Offline_only_after_the_offline_window()
    {
        var dls = new DeviceLinkState();
        dls.Transition(DeviceLinkPhase.Linked, SampleStatus());

        // Outage begins → connectivity notes say offline; state goes to
        // Reconnecting (transient, bounded backoff — unchanged semantics).
        dls.NoteCloudConnectivity(online: false);
        dls.Transition(DeviceLinkPhase.Reconnecting);

        // Immediately evaluated: still Reconnecting (not yet prolonged).
        dls.EvaluateOfflineTransition(TimeSpan.FromMinutes(2));
        dls.State.Should().Be(DeviceLinkPhase.Reconnecting);
        dls.IsOffline.Should().BeFalse();

        // After the window elapses (simulated by back-dating the marker
        // through a second note that started 3 minutes ago).
        var dls2 = new DeviceLinkState();
        dls2.Transition(DeviceLinkPhase.Linked, SampleStatus());
        dls2.NoteCloudConnectivity(online: false);
        dls2.Transition(DeviceLinkPhase.NetworkUnavailable);
        dls2.MarkCloudOfflineSinceForTest(DateTimeOffset.UtcNow.AddMinutes(-3));
        dls2.EvaluateOfflineTransition(TimeSpan.FromMinutes(2));
        dls2.State.Should().Be(DeviceLinkPhase.Offline);
        dls2.IsOffline.Should().BeTrue();
        dls2.Message.Should().Contain("local-only");
    }

    [Fact]
    public void T26_Offline_returns_to_Linked_when_the_connection_is_restored()
    {
        var dls = new DeviceLinkState();
        dls.Transition(DeviceLinkPhase.Linked, SampleStatus());
        dls.Transition(DeviceLinkPhase.Offline);
        dls.IsOffline.Should().BeTrue();

        dls.NoteCloudConnectivity(online: true);
        dls.State.Should().Be(DeviceLinkPhase.Linked);
        dls.IsOffline.Should().BeFalse();
    }

    [Fact]
    public void T27_Offline_promotion_never_overrides_auth_verdicts()
    {
        var dls = new DeviceLinkState();
        dls.Transition(DeviceLinkPhase.DeviceRejected);
        dls.NoteCloudConnectivity(online: false);
        dls.MarkCloudOfflineSinceForTest(DateTimeOffset.UtcNow.AddMinutes(-10));

        dls.EvaluateOfflineTransition(TimeSpan.FromMinutes(2));

        dls.State.Should().Be(DeviceLinkPhase.DeviceRejected,
            "a rejected device stays rejected — connectivity promotion must never mask an auth verdict");
    }

    [Fact]
    public void T28_Offline_promotion_requires_a_recorded_outage()
    {
        var dls = new DeviceLinkState();
        dls.Transition(DeviceLinkPhase.Reconnecting);
        // No NoteCloudConnectivity(false) ever observed → no promotion.
        dls.EvaluateOfflineTransition(TimeSpan.Zero);
        dls.State.Should().Be(DeviceLinkPhase.Reconnecting);
    }

    // ── RecoveryRequired ──

    [Fact]
    public void T29_RecoveryRequired_is_enterable_and_keeps_local_operation_language()
    {
        var dls = new DeviceLinkState();
        dls.Transition(DeviceLinkPhase.Linked, SampleStatus());

        dls.Transition(DeviceLinkPhase.RecoveryRequired,
            message: "Local queue database recovered after corruption (a fresh queue was created)");
        dls.State.Should().Be(DeviceLinkPhase.RecoveryRequired);
        dls.IsRecoveryRequired.Should().BeTrue();
        dls.Message.Should().Contain("fresh queue");
    }

    [Fact]
    public void T30_all_extension_convenience_flags_are_disjoint_from_the_legacy_ten()
    {
        var dls = new DeviceLinkState();
        dls.Transition(DeviceLinkPhase.Updating);
        dls.IsUpdating.Should().BeTrue();
        dls.IsOffline.Should().BeFalse();
        dls.IsRecoveryRequired.Should().BeFalse();
        dls.IsLinked.Should().BeFalse();
        dls.IsReconnecting.Should().BeFalse();
        dls.NeedsSignIn.Should().BeFalse();

        dls.Transition(DeviceLinkPhase.Offline);
        dls.IsOffline.Should().BeTrue();
        dls.IsUpdating.Should().BeFalse();

        dls.Transition(DeviceLinkPhase.RecoveryRequired);
        dls.IsRecoveryRequired.Should().BeTrue();
        dls.IsOffline.Should().BeFalse();
    }
}

/// <summary>Test-only backdoor for simulating a PROLONGED outage without
/// sleeping in the test (the production marker is set by NoteCloudConnectivity).</summary>
internal static class DeviceLinkStateTestExtensions
{
    public static void MarkCloudOfflineSinceForTest(this DeviceLinkState dls, DateTimeOffset since)
        => dls.SetCloudOfflineSinceForTest(since);
}
