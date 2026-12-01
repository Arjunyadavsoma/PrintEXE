namespace PrintShopCompanion.Infrastructure.Tests;

using PrintShopCompanion.Infrastructure.Linking;
using PrintShopCompanion.Core.Models;
using Xunit;

/// <summary>
/// Phase 6 state-machine coverage (docs/device-linking/DEVICE-STATE-MACHINE.md §1).
/// Every documented state, the convenience booleans the XAML binds to, the
/// atomicity of Transition, the status-preservation semantics, and the
/// repeated/out-of-order event safety the coordinator must have.
/// </summary>
public sealed class DeviceLinkStateTests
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

    [Fact]
    public void Initial_state_is_SignedOut_with_no_status()
    {
        var state = new DeviceLinkState();
        Assert.Equal(DeviceLinkPhase.SignedOut, state.State);
        Assert.Null(state.Status);
        Assert.Null(state.Message);
        Assert.True(state.NeedsSignIn);
        Assert.False(state.IsLinked);
        Assert.False(state.IsUnlinked);
    }

    public static TheoryData<DeviceLinkPhase> AllPhases => new()
    {
        DeviceLinkPhase.SignedOut,
        DeviceLinkPhase.Authenticating,
        DeviceLinkPhase.AuthenticatedUnlinked,
        DeviceLinkPhase.LinkingDevice,
        DeviceLinkPhase.Linked,
        DeviceLinkPhase.Reconnecting,
        DeviceLinkPhase.SessionExpired,
        DeviceLinkPhase.DeviceRejected,
        DeviceLinkPhase.DeviceDisabled,
        DeviceLinkPhase.NetworkUnavailable,
    };

    [Theory]
    [MemberData(nameof(AllPhases))]
    public void Transition_reaches_every_documented_state_and_the_booleans_are_exclusive(DeviceLinkPhase phase)
    {
        var state = new DeviceLinkState();
        state.Transition(phase);
        Assert.Equal(phase, state.State);

        // Exactly the right convenience booleans are set per state — the
        // Device Link page's five visual states key off these.
        Assert.Equal(phase == DeviceLinkPhase.AuthenticatedUnlinked, state.IsUnlinked);
        Assert.Equal(phase == DeviceLinkPhase.LinkingDevice, state.IsLinking);
        Assert.Equal(phase == DeviceLinkPhase.Linked, state.IsLinked);
        Assert.Equal(phase == DeviceLinkPhase.Reconnecting, state.IsReconnecting);
        Assert.Equal(phase == DeviceLinkPhase.DeviceRejected, state.IsDeviceRejected);
        Assert.Equal(phase == DeviceLinkPhase.DeviceDisabled, state.IsDeviceDisabled);
        Assert.Equal(phase == DeviceLinkPhase.NetworkUnavailable, state.IsNetworkUnavailable);
        Assert.Equal(
            phase is DeviceLinkPhase.SignedOut or DeviceLinkPhase.Authenticating or DeviceLinkPhase.SessionExpired,
            state.NeedsSignIn);
    }

    [Fact]
    public void Transition_is_atomic_status_and_message_update_together_with_one_Changed_event()
    {
        var state = new DeviceLinkState();
        var events = 0;
        state.Changed += () => events++;

        var status = SampleStatus();
        state.Transition(DeviceLinkPhase.Linked, status, "Linked and healthy");

        Assert.Equal(1, events); // ONE event for the whole transition
        Assert.Equal(DeviceLinkPhase.Linked, state.State);
        Assert.Same(status, state.Status);
        Assert.Equal("Linked and healthy", state.Message);
    }

    [Fact]
    public void Status_persists_across_transitions_that_do_not_supply_one()
    {
        var state = new DeviceLinkState();
        var status = SampleStatus();
        state.Transition(DeviceLinkPhase.Linked, status);

        // A transient network blip transitions WITHOUT a new status — the
        // Device Link page keeps showing the last server-validated identity.
        state.Transition(DeviceLinkPhase.Reconnecting, message: "reconnecting…");
        Assert.Equal(DeviceLinkPhase.Reconnecting, state.State);
        Assert.Same(status, state.Status);

        // And a later recovery keeps it too.
        state.Transition(DeviceLinkPhase.Linked);
        Assert.Same(status, state.Status);
    }

    [Fact]
    public void A_new_status_replaces_the_old_one()
    {
        var state = new DeviceLinkState();
        var first = SampleStatus("agent-old");
        var second = SampleStatus("agent-new");
        state.Transition(DeviceLinkPhase.Linked, first);
        state.Transition(DeviceLinkPhase.Linked, second);
        Assert.Same(second, state.Status);
    }

    [Fact]
    public void ClearStatus_removes_status_and_message_but_keeps_the_phase()
    {
        var state = new DeviceLinkState();
        state.Transition(DeviceLinkPhase.Linked, SampleStatus(), "linked");
        state.ClearStatus();
        Assert.Equal(DeviceLinkPhase.Linked, state.State);
        Assert.Null(state.Status);
        Assert.Null(state.Message);
    }

    [Fact]
    public void Repeated_and_out_of_order_events_are_safe_idempotent_transitions()
    {
        // A stale Socket.IO event or a duplicated heartbeat failure can fire
        // the same transition repeatedly, or regress Linked → Linked. The
        // coordinator must accept them without corrupting state.
        var state = new DeviceLinkState();
        var status = SampleStatus();

        state.Transition(DeviceLinkPhase.Linked, status);
        state.Transition(DeviceLinkPhase.Linked, status); // duplicate
        state.Transition(DeviceLinkPhase.Reconnecting);
        state.Transition(DeviceLinkPhase.Linked); // out-of-order recovery after a late event
        state.Transition(DeviceLinkPhase.DeviceRejected, message: "revoked");
        state.Transition(DeviceLinkPhase.DeviceRejected, message: "revoked"); // duplicate rejection

        Assert.Equal(DeviceLinkPhase.DeviceRejected, state.State);
        Assert.Same(status, state.Status); // never wiped by the duplicate events
        Assert.Equal("revoked", state.Message);
    }

    [Fact]
    public void Message_is_replaced_on_each_transition_and_can_be_cleared()
    {
        var state = new DeviceLinkState();
        state.Transition(DeviceLinkPhase.SessionExpired, message: "session expired");
        Assert.Equal("session expired", state.Message);
        state.Transition(DeviceLinkPhase.AuthenticatedUnlinked, message: null);
        Assert.Null(state.Message);
    }

    [Fact]
    public void The_full_journey_transitions_match_the_documented_flow()
    {
        // DEVICE-STATE-MACHINE.md §1.2: the happy path + the two recovery paths.
        var state = new DeviceLinkState();

        // First launch: SignedOut → Authenticating → AuthenticatedUnlinked
        state.Transition(DeviceLinkPhase.Authenticating);
        state.Transition(DeviceLinkPhase.AuthenticatedUnlinked);
        Assert.True(state.IsUnlinked);

        // Explicit link: → LinkingDevice → Linked (with validated status)
        state.Transition(DeviceLinkPhase.LinkingDevice);
        Assert.True(state.IsLinking);
        state.Transition(DeviceLinkPhase.Linked, SampleStatus());
        Assert.True(state.IsLinked);

        // Revocation mid-session (Socket.IO device:revoked): → DeviceRejected
        // while the ACCOUNT session stays alive (NeedsSignIn stays false).
        state.Transition(DeviceLinkPhase.DeviceRejected, message: "device revoked");
        Assert.True(state.IsDeviceRejected);
        Assert.False(state.NeedsSignIn);

        // Explicit re-link → Linked again.
        state.Transition(DeviceLinkPhase.LinkingDevice);
        state.Transition(DeviceLinkPhase.Linked, SampleStatus("agent-2"));
        Assert.True(state.IsLinked);

        // Account session expiry: → SessionExpired (device credential kept).
        state.Transition(DeviceLinkPhase.SessionExpired);
        Assert.True(state.NeedsSignIn);
        Assert.NotNull(state.Status); // last device identity still visible
    }
}
