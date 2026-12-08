namespace PrintShopCompanion.Infrastructure.Notification;

/// <summary>
/// Throttle/dedup for notification keys. The key is <c>category:entityId</c> —
/// an identical key published within the window is suppressed so a flapping
/// source (repeated job events for the same job, repeated sync failures) never
/// trains the shopkeeper to ignore pop-ups.
///
/// <para>Semantics (deliberate — see the tests): a SUPPRESSED arrival does not
/// refresh the window. The window is measured from the last ACCEPTED
/// notification, so a continuous event storm yields at most one notification
/// per window per key, not one per event.</para>
///
/// <para>Not thread-safe by itself; the owner (NotificationCenter, driven by the
/// App service on the UI thread) serializes access.</para>
/// </summary>
public sealed class NotificationDeduplicator
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(60);

    private readonly TimeSpan _window;
    private readonly Dictionary<string, DateTimeOffset> _lastAccepted = new();

    /// <param name="window">Suppression window. Clamped to ≥ 0 (0 = never suppress).</param>
    public NotificationDeduplicator(TimeSpan? window = null)
    {
        var w = window ?? DefaultWindow;
        _window = w < TimeSpan.Zero ? TimeSpan.Zero : w;
    }

    /// <summary>Dedup key for a category + entity pair.</summary>
    public static string BuildKey(NotificationCategory category, string entityId) =>
        category + ":" + (entityId ?? string.Empty);

    /// <summary>
    /// Try to accept a key. Returns true (and records the timestamp) when the
    /// key may notify; returns false when an identical key was accepted within
    /// the window and this one must be dropped. Rejected arrivals do not
    /// extend the window.
    /// </summary>
    public bool TryAccept(string key, DateTimeOffset now)
    {
        if (_lastAccepted.TryGetValue(key, out var lastAccepted) &&
            now - lastAccepted < _window)
        {
            return false; // duplicate within the window — drop
        }

        _lastAccepted[key] = now;
        return true;
    }

    /// <summary>Forget all accepted keys (tests / service restart).</summary>
    public void Reset() => _lastAccepted.Clear();
}
