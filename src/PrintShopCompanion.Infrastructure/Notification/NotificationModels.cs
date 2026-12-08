namespace PrintShopCompanion.Infrastructure.Notification;

using System.ComponentModel;

/// <summary>
/// The notification category taxonomy. One row per category in the
/// preferences card; one entry in the prefs JSON per category.
/// </summary>
/// <remarks>
/// Kept as a distinct enum (not a bitmask) so the prefs JSON, the center's
/// dedup keys and the view's chip triggers all stay readable. Categories with
/// no realtime wiring yet (<see cref="PrinterOffline"/> — the printer-status
/// envelope family is not surfaced as a distinct event by
/// SocketIoRealtimeClient) still exist here so the preference and the chip
/// vocabulary are stable when the wiring lands.
/// </remarks>
public enum NotificationCategory
{
    /// <summary>A job was dispatched to this device (job.dispatch / JobDelivered).</summary>
    NewJob,

    /// <summary>A locally-known job reached a terminal success state (Printed / ReportedPrinted).</summary>
    JobCompleted,

    /// <summary>A locally-known job failed permanently.</summary>
    JobFailed,

    /// <summary>A job's outcome could not be confirmed (UncertainSpooled / OutcomeUnknown).</summary>
    JobNeedsReview,

    /// <summary>A printer went offline while work was pending (reserved — no realtime wiring yet).</summary>
    PrinterOffline,

    /// <summary>The realtime link was lost (after the 60s grace) or restored after a real outage.</summary>
    DeviceDisconnected,

    /// <summary>The sync engine could not reach the server.</summary>
    SyncFailure,

    /// <summary>The device credential was rejected (needs re-pairing / sign-in).</summary>
    AuthExpiration,

    /// <summary>A new companion version is available.</summary>
    UpdateAvailable,
}

/// <summary>
/// Severity of a notification record. Mirrors the tray icon's severity
/// vocabulary (Info / Success / Warning / Error) without taking a dependency
/// on the App project — the App-side <c>NotificationService</c> maps this to
/// its nested <c>Severity</c> enum for balloon calls.
/// </summary>
public enum NotificationSeverity
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>Human-readable labels for the category chip in the notification center.</summary>
public static class NotificationCategoryInfo
{
    public static string DisplayName(NotificationCategory category) => category switch
    {
        NotificationCategory.NewJob => "New job",
        NotificationCategory.JobCompleted => "Completed",
        NotificationCategory.JobFailed => "Failed",
        NotificationCategory.JobNeedsReview => "Needs review",
        NotificationCategory.PrinterOffline => "Printer offline",
        NotificationCategory.DeviceDisconnected => "Connection",
        NotificationCategory.SyncFailure => "Sync",
        NotificationCategory.AuthExpiration => "Sign-in",
        NotificationCategory.UpdateAvailable => "Update",
        _ => category.ToString(),
    };
}

/// <summary>
/// One row in the notification center. Titles and bodies are REDACTED at
/// publish time (see <see cref="NotificationTextRedactor"/>) — customer-supplied
/// job titles must never carry token-looking strings into a balloon or the
/// history list.
/// </summary>
public sealed class NotificationRecord : INotifyPropertyChanged
{
    public NotificationCategory Category { get; }
    public string Title { get; }
    public string Body { get; }

    /// <summary>UTC timestamp. The view renders it via the LocalTime converter.</summary>
    public DateTimeOffset At { get; }

    public NotificationSeverity Severity { get; }

    /// <summary>Chip label for the view (computed; no converter needed in XAML).</summary>
    public string CategoryLabel => NotificationCategoryInfo.DisplayName(Category);

    private bool _isRead;

    /// <summary>Read state drives the unread badge count and the row emphasis.</summary>
    public bool IsRead
    {
        get => _isRead;
        set
        {
            if (_isRead == value) return;
            _isRead = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRead)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public NotificationRecord(
        NotificationCategory category,
        string title,
        string body,
        DateTimeOffset at,
        NotificationSeverity severity)
    {
        Category = category;
        Title = title;
        Body = body;
        At = at;
        Severity = severity;
    }
}

/// <summary>
/// Persisted user preferences for the notification center. Serialized as-is to
/// <c>notifications.json</c> (see <see cref="NotificationPreferencesStore"/>).
/// All categories default ON — the shopkeeper opts out, never in.
/// </summary>
public sealed class NotificationPreferences
{
    /// <summary>Default in-memory retention for the center (ring-buffer cap).</summary>
    public const int DefaultMaxItems = 200;

    /// <summary>Global kill switch: when true nothing is recorded AND no balloon is shown.</summary>
    public bool MuteAll { get; set; }

    // ── Per-category enable flags (balloon gating; history entry always) ──
    public bool NewJob { get; set; } = true;
    public bool JobCompleted { get; set; } = true;
    public bool JobFailed { get; set; } = true;
    public bool JobNeedsReview { get; set; } = true;
    public bool PrinterOffline { get; set; } = true;
    public bool DeviceDisconnected { get; set; } = true;
    public bool SyncFailure { get; set; } = true;
    public bool AuthExpiration { get; set; } = true;
    public bool UpdateAvailable { get; set; } = true;

    /// <summary>Ring-buffer cap for the in-memory history list.</summary>
    public int MaxItems { get; set; } = DefaultMaxItems;

    public bool IsCategoryEnabled(NotificationCategory category) => category switch
    {
        NotificationCategory.NewJob => NewJob,
        NotificationCategory.JobCompleted => JobCompleted,
        NotificationCategory.JobFailed => JobFailed,
        NotificationCategory.JobNeedsReview => JobNeedsReview,
        NotificationCategory.PrinterOffline => PrinterOffline,
        NotificationCategory.DeviceDisconnected => DeviceDisconnected,
        NotificationCategory.SyncFailure => SyncFailure,
        NotificationCategory.AuthExpiration => AuthExpiration,
        NotificationCategory.UpdateAvailable => UpdateAvailable,
        _ => true,
    };

    public void SetCategoryEnabled(NotificationCategory category, bool enabled)
    {
        switch (category)
        {
            case NotificationCategory.NewJob: NewJob = enabled; break;
            case NotificationCategory.JobCompleted: JobCompleted = enabled; break;
            case NotificationCategory.JobFailed: JobFailed = enabled; break;
            case NotificationCategory.JobNeedsReview: JobNeedsReview = enabled; break;
            case NotificationCategory.PrinterOffline: PrinterOffline = enabled; break;
            case NotificationCategory.DeviceDisconnected: DeviceDisconnected = enabled; break;
            case NotificationCategory.SyncFailure: SyncFailure = enabled; break;
            case NotificationCategory.AuthExpiration: AuthExpiration = enabled; break;
            case NotificationCategory.UpdateAvailable: UpdateAvailable = enabled; break;
        }
    }
}
