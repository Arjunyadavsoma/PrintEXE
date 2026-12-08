namespace PrintShopCompanion.Infrastructure.Notification;

using System.Collections.ObjectModel;
using System.ComponentModel;

/// <summary>
/// In-memory notification history for the center. Newest first (index 0),
/// ring-buffer capped at <see cref="MaxItems"/> (retention for the center —
/// the list is UI-bindable via <see cref="Items"/> and lives on the UI thread;
/// the App service publishes through it).
///
/// <para><see cref="UnreadCount"/> is live (INotifyPropertyChanged) so the
/// header badge can bind to it directly.</para>
/// </summary>
public sealed class NotificationHistory : INotifyPropertyChanged
{
    private int _maxItems;
    private int _unreadCount;

    public NotificationHistory(int maxItems = NotificationPreferences.DefaultMaxItems)
    {
        _maxItems = Clamp(maxItems);
    }

    /// <summary>The record list, newest first. Bind ItemsSource to this.</summary>
    public ObservableCollection<NotificationRecord> Items { get; } = new();

    /// <summary>
    /// Ring-buffer cap. Clamped to ≥ 1. Lowering it trims the oldest entries
    /// immediately.
    /// </summary>
    public int MaxItems
    {
        get => _maxItems;
        set
        {
            var clamped = Clamp(value);
            if (_maxItems == clamped) return;
            _maxItems = clamped;
            Trim();
        }
    }

    /// <summary>Live unread count for the header badge. Bind to this path.</summary>
    public int UnreadCount => _unreadCount;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Insert a record at the top (newest first), count it as unread, and trim
    /// the oldest entries past the cap.
    /// </summary>
    public void Add(NotificationRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        Items.Insert(0, record);
        if (!record.IsRead) _unreadCount++;
        Trim();
        RaiseUnreadChanged();
    }

    /// <summary>Mark every record read and reset the unread count.</summary>
    public void MarkAllRead()
    {
        foreach (var record in Items)
            record.IsRead = true;

        if (_unreadCount == 0) return;
        _unreadCount = 0;
        RaiseUnreadChanged();
    }

    private void Trim()
    {
        while (Items.Count > _maxItems)
        {
            var evicted = Items[^1];
            Items.RemoveAt(Items.Count - 1);
            if (!evicted.IsRead && _unreadCount > 0) _unreadCount--;
        }
    }

    private void RaiseUnreadChanged() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UnreadCount)));

    private static int Clamp(int value) => value < 1 ? 1 : value;
}
