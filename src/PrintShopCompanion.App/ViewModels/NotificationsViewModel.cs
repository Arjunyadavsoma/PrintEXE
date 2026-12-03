namespace PrintShopCompanion.App.ViewModels;

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;

/// <summary>
/// Unified-shopkeeper M2: the shop's notification stream, read through the
/// DEVICE credential (<c>GET /companion/notifications</c>) — the same durable
/// rows the web Notifications page renders (new_order, payment_submitted,
/// payment_confirmed, order_ready).
/// <para>READ-ONLY by contract: the companion has no mark-read path — read
/// state is shopkeeper-owned and cleared from the web for the whole shop.
/// The view states this so the shopkeeper knows where "mark read" lives.</para>
/// <para>Conservative toasts (same policy as <see cref="NotificationService"/>):
/// only NEW unread rows discovered by a refresh fire a toast — never the
/// initial load (the shopkeeper just opened the page, a toast would be
/// noise), and never more than one toast per refresh.</para>
/// </summary>
public partial class NotificationsViewModel : ObservableObject
{
    private readonly IPrintShopBackend _backend;
    private readonly NotificationService _toasts;

    /// <summary>Ids seen by the PREVIOUS load — detects newly-arrived unread rows.</summary>
    private readonly HashSet<string> _previouslySeenUnread = new();

    public NotificationsViewModel(IPrintShopBackend backend, NotificationService toasts)
    {
        _backend = backend;
        _toasts = toasts;
    }

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private int _unreadCount;
    [ObservableProperty] private string? _lastUpdated;

    /// <summary>All rows from the last load (newest first), filter applied for display.</summary>
    public ObservableCollection<DeviceNotification> Notifications { get; } = new();

    public static readonly string[] FilterOptions = { "All", "Unread" };

    [ObservableProperty] private string _selectedFilter = "All";

    partial void OnSelectedFilterChanged(string value) => ApplyFilter();

    private List<DeviceNotification> _latest = new();

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            if (!_backend.IsAuthenticated)
            {
                ErrorMessage = "Link this device to your shop to see notifications.";
                return;
            }

            var result = await _backend.GetNotificationsAsync(limit: 50);
            _latest = result.Notifications.ToList();
            UnreadCount = result.UnreadCount;
            LastUpdated = DateTimeOffset.Now.ToString("g");

            // Conservative toast: only rows that were NOT unread in the
            // previous successful load AND this is not the first load.
            var currentUnread = _latest.Where(n => n.IsUnread).Select(n => n.Id).ToHashSet();
            if (_previouslySeenUnread.Count > 0)
            {
                var fresh = _latest.FirstOrDefault(n => n.IsUnread && !_previouslySeenUnread.Contains(n.Id));
                if (fresh is not null)
                {
                    _toasts.Show(fresh.KindLabel, fresh.Describe(), NotificationService.Severity.Info);
                }
            }
            _previouslySeenUnread.Clear();
            foreach (var id in currentUnread) _previouslySeenUnread.Add(id);

            ApplyFilter();
        }
        catch (OperationCanceledException)
        {
            // Page closing — not an error.
        }
        catch (Exception ex)
        {
            // Network/auth failures keep the LAST known rows on screen with an
            // error line — the stream is read-only, so stale data is safe to
            // display (and the shopkeeper keeps context).
            ErrorMessage = $"Could not refresh notifications: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ApplyFilter()
    {
        Notifications.Clear();
        foreach (var n in _latest)
        {
            if (SelectedFilter == "Unread" && !n.IsUnread) continue;
            Notifications.Add(n);
        }
    }

    [RelayCommand]
    private void SetFilter(string filter) => SelectedFilter = filter;
}
