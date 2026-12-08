namespace PrintShopCompanion.Infrastructure.Notification;

/// <summary>
/// The notification pipeline — the single decision point for every
/// notification the companion emits. Lives in Infrastructure (NOT App/Services)
/// so the test projects can cover it: the test projects reference
/// Core/Infrastructure/Shared, and the App project (a WinExe WPF project) is
/// referenced by no test project.
///
/// <para>Publish order (see NotificationCenterTests):</para>
/// <list type="number">
///   <item><b>Dedup</b> — key = <c>category:entityId</c>; an identical key
///   within the window (default 60 s) is dropped entirely (no balloon, no
///   history entry).</item>
///   <item><b>Global mute</b> — MuteAll drops the notification entirely.</item>
///   <item><b>Redact</b> — token-looking strings in title/body become "***"
///   before anything is user-visible.</item>
///   <item><b>History</b> — the record is ALWAYS added (unless muted globally
///   or deduped) — a disabled category still shows in the center.</item>
///   <item><b>Balloon</b> — shown only when the category's enable flag is on.</item>
/// </list>
///
/// <para>Single-threaded by contract: the App service drives all publishes on
/// the UI thread (balloons need the dispatcher; the history is an
/// ObservableCollection bound by views). The tests drive it inline.</para>
/// </summary>
public sealed class NotificationCenter
{
    private readonly NotificationPreferencesStore _store;
    private readonly NotificationDeduplicator _dedup;
    private readonly Func<DateTimeOffset> _clock;

    public NotificationCenter(
        NotificationPreferencesStore store,
        TimeSpan? dedupWindow = null,
        Func<DateTimeOffset>? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _dedup = new NotificationDeduplicator(dedupWindow);
        _clock = clock ?? (static () => DateTimeOffset.UtcNow);

        History = new NotificationHistory(NotificationPreferences.DefaultMaxItems);
        ReloadPreferences();
    }

    /// <summary>In-memory history for the center view. Newest first, ring-buffer capped.</summary>
    public NotificationHistory History { get; }

    /// <summary>
    /// The live preferences object. Mutate and call <see cref="SavePreferences"/>
    /// (the view model persists immediately on every toggle).
    /// </summary>
    public NotificationPreferences Preferences { get; private set; } = new();

    /// <summary>
    /// Re-read the prefs file and apply it (constructor also calls this).
    /// Replaces the <see cref="Preferences"/> object; re-sync the UI afterwards.
    /// </summary>
    public void ReloadPreferences()
    {
        Preferences = _store.Load();
        History.MaxItems = Preferences.MaxItems;
    }

    /// <summary>Persist the current preferences (atomic write).</summary>
    public void SavePreferences() => _store.Save(Preferences);

    /// <summary>
    /// Publish one notification. The caller (App NotificationService) shows a
    /// balloon only when <see cref="PublishResult.ShowBalloon"/> is true, using
    /// the REDACTED text from <see cref="PublishResult.Record"/>.
    /// </summary>
    /// <param name="category">Category (prefs + chip).</param>
    /// <param name="entityId">Entity the notification is about (job id, "connection-lost", …) — part of the dedup key.</param>
    /// <param name="title">Plain-language title (redacted before use).</param>
    /// <param name="body">Plain-language body (redacted before use).</param>
    /// <param name="severity">Severity for the record + balloon icon.</param>
    /// <param name="at">Timestamp override (tests). Defaults to the injected clock.</param>
    public PublishResult Publish(
        NotificationCategory category,
        string entityId,
        string title,
        string body,
        NotificationSeverity severity,
        DateTimeOffset? at = null)
    {
        var now = at ?? _clock();
        var key = NotificationDeduplicator.BuildKey(category, entityId);

        // 1. Dedup — dropped entirely (no balloon, no history entry).
        if (!_dedup.TryAccept(key, now))
            return PublishResult.Dropped;

        // 2. Global mute — dropped entirely.
        if (Preferences.MuteAll)
            return PublishResult.Dropped;

        // 3. Redact before anything is user-visible.
        var record = new NotificationRecord(
            category,
            NotificationTextRedactor.Redact(title),
            NotificationTextRedactor.Redact(body),
            now,
            severity);

        // 4. History entry — always (a disabled category still appears here).
        History.Add(record);

        // 5. Balloon — only when the category's enable flag is on.
        return new PublishResult(Recorded: true, ShowBalloon: Preferences.IsCategoryEnabled(category), Record: record);
    }
}

/// <summary>The outcome of a publish. Dropped (dedup/global mute) or recorded (± balloon).</summary>
public readonly struct PublishResult
{
    public static readonly PublishResult Dropped = new(Recorded: false, ShowBalloon: false, Record: null);

    public PublishResult(bool Recorded, bool ShowBalloon, NotificationRecord? Record)
    {
        this.Recorded = Recorded;
        this.ShowBalloon = ShowBalloon;
        this.Record = Record;
    }

    /// <summary>True when a history entry was created (dedup/global-mute drops return false).</summary>
    public bool Recorded { get; init; }

    /// <summary>True when a balloon should be shown (prefs allow the category and nothing dropped it).</summary>
    public bool ShowBalloon { get; init; }

    /// <summary>The record actually stored (null when dropped). Carries the REDACTED text.</summary>
    public NotificationRecord? Record { get; init; }
}
