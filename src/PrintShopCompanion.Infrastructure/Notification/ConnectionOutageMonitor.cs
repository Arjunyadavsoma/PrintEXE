namespace PrintShopCompanion.Infrastructure.Notification;

/// <summary>What the outage monitor decided on a poll / reconnect.</summary>
public enum OutageEventKind
{
    /// <summary>Nothing to announce.</summary>
    None,

    /// <summary>The realtime link has now been down for ≥ the threshold — announce "connection lost".</summary>
    Lost,

    /// <summary>The link came back after an outage of ≥ the threshold — announce "connection restored".</summary>
    Restored,
}

/// <summary>
/// The 60-second connection outage rule.
///
/// <para>Realtime links blip constantly (laptop sleep, Wi-Fi roam, backend
/// deploy). Announcing every blip trains the shopkeeper to ignore the tray.
/// The monitor therefore only speaks when an outage is REAL:</para>
/// <list type="bullet">
///   <item><b>Disconnect</b> starts tracking but announces nothing.</item>
///   <item>The owner polls (<see cref="Poll"/>) — when the outage has lasted
///   ≥ the threshold, <c>Lost</c> fires exactly once.</item>
///   <item><b>Reconnect</b> before the threshold: silent (a blip — no
///   "lost", no "restored").</item>
///   <item><b>Reconnect</b> at or after the threshold: <c>Restored</c> fires
///   with the outage duration.</item>
/// </list>
///
/// <para>State machine only — no timers, no threads. The App service drives it
/// from a DispatcherTimer tick and from <c>ConnectionChanged</c> events; the
/// tests drive it with synthetic clocks.</para>
/// </summary>
public sealed class ConnectionOutageMonitor
{
    public static readonly TimeSpan DefaultThreshold = TimeSpan.FromSeconds(60);

    private readonly TimeSpan _threshold;
    private DateTimeOffset? _disconnectedAt;
    private bool _lostAnnounced;

    /// <param name="threshold">How long an outage must last before it is worth announcing. Clamped to ≥ 0.</param>
    public ConnectionOutageMonitor(TimeSpan? threshold = null)
    {
        var t = threshold ?? DefaultThreshold;
        _threshold = t < TimeSpan.Zero ? TimeSpan.Zero : t;
    }

    /// <summary>True while an outage is being tracked (between disconnect and reconnect).</summary>
    public bool IsTracking => _disconnectedAt is not null;

    /// <summary>How long the current/most-recent outage had lasted, if tracking.</summary>
    public TimeSpan? CurrentDuration =>
        _disconnectedAt is null ? null : DateTimeOffset.UtcNow - _disconnectedAt.Value;

    /// <summary>
    /// Record a disconnect. Keeps the EARLIEST start if called repeatedly while
    /// already down (a second ConnectionChanged(false) never resets the clock,
    /// and never re-arms an already-announced Lost).
    /// </summary>
    public void OnDisconnected(DateTimeOffset at)
    {
        if (_disconnectedAt is not null) return; // duplicate while already down — keep state

        _disconnectedAt = at;
        _lostAnnounced = false; // fresh outage — nothing announced yet
    }

    /// <summary>
    /// Owner tick (e.g. every 5 s). Returns <c>Lost</c> the first time the
    /// outage is found to have lasted ≥ the threshold; <c>None</c> before
    /// that and on every subsequent poll.
    /// </summary>
    public OutageEventKind Poll(DateTimeOffset now)
    {
        if (_disconnectedAt is null) return OutageEventKind.None;
        if (_lostAnnounced) return OutageEventKind.None;

        if (now - _disconnectedAt.Value >= _threshold)
        {
            _lostAnnounced = true;
            return OutageEventKind.Lost;
        }
        return OutageEventKind.None;
    }

    /// <summary>
    /// Record a reconnect. Returns <c>Restored</c> (with the total outage
    /// duration) only when the outage lasted ≥ the threshold; a shorter blip
    /// returns <c>None</c> — nothing was announced, so nothing is retraced.
    /// </summary>
    public OutageEvent OnReconnected(DateTimeOffset at)
    {
        if (_disconnectedAt is null)
        {
            // Reconnect without a tracked disconnect (out-of-order events).
            _lostAnnounced = false;
            return new OutageEvent(OutageEventKind.None, TimeSpan.Zero);
        }

        var duration = at - _disconnectedAt.Value;
        _disconnectedAt = null;
        _lostAnnounced = false;

        return duration >= _threshold
            ? new OutageEvent(OutageEventKind.Restored, duration)
            : new OutageEvent(OutageEventKind.None, duration);
    }

    /// <summary>Forget any tracked outage (tests).</summary>
    public void Reset()
    {
        _disconnectedAt = null;
        _lostAnnounced = false;
    }
}

/// <summary>An outage decision plus its duration (total for Restored, elapsed for Lost).</summary>
public readonly record struct OutageEvent(OutageEventKind Kind, TimeSpan Duration);
