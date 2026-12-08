namespace PrintShopCompanion.App.ViewModels;

using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Notification;

/// <summary>
/// Notification center page. Binds DIRECTLY to the live
/// <see cref="NotificationHistory"/> owned by the shared
/// <see cref="App.Services.NotificationService"/> (newest first, unread badge,
/// category chips) and hosts the preferences card — every toggle persists
/// immediately.
///
/// <para>Attach/detach pattern from PrintQueueView (Phase 11 / P1 leak): the
/// page is transient but the service is a singleton, so Detach() drops the
/// ShopDataStore subscription on Unloaded.</para>
/// </summary>
public partial class NotificationsViewModel : ObservableObject
{
    private readonly NotificationService _service;
    private readonly ShopDataStore _store;

    /// <summary>True while SyncFromPreferences is pushing stored values into the UI — suppresses the write-back callbacks.</summary>
    private bool _syncing;

    public NotificationsViewModel(NotificationService service, ShopDataStore store)
    {
        _service = service;
        _store = store;

        IsLiveConnected = store.RealtimeConnected;
        _store.PropertyChanged += OnStorePropertyChanged;

        BuildCategoryRows();
        SyncFromPreferences();
    }

    // ─────────────── live history surface (bound by the view) ───────────────

    /// <summary>The shared history. Bind ItemsSource to History.Items, the badge to History.UnreadCount.</summary>
    public NotificationHistory History => _service.History;

    /// <summary>
    /// Realtime link state for the "no live connection" notice. Driven by the
    /// shared store (App.xaml.cs writes it from ConnectionChanged events).
    /// </summary>
    [ObservableProperty]
    private bool _isLiveConnected;

    private void OnStorePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShopDataStore.RealtimeConnected))
            IsLiveConnected = _store.RealtimeConnected;
    }

    // ─────────────── preferences card ───────────────

    /// <summary>Per-category toggles, in display order. Persisted on change.</summary>
    public ObservableCollection<PreferenceRow> Categories { get; } = new();

    /// <summary>Global mute. Persisted immediately on toggle.</summary>
    [ObservableProperty]
    private bool _muteAll;

    partial void OnMuteAllChanged(bool value)
    {
        if (_syncing) return;
        _service.Preferences.MuteAll = value;
        _service.SavePreferences();
    }

    private void SetCategoryEnabled(NotificationCategory category, bool enabled)
    {
        if (_syncing) return;
        _service.Preferences.SetCategoryEnabled(category, enabled);
        _service.SavePreferences();
    }

    /// <summary>Push the stored preference values into the UI without re-persisting.</summary>
    private void SyncFromPreferences()
    {
        _syncing = true;
        try
        {
            MuteAll = _service.Preferences.MuteAll;
            foreach (var row in Categories)
                row.IsChecked = _service.Preferences.IsCategoryEnabled(row.Category);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void BuildCategoryRows()
    {
        // (Category, row title, row description) — display order.
        (NotificationCategory Category, string Title, string Description)[] catalog =
        {
            (NotificationCategory.NewJob, "New print jobs",
                "Balloon when the dashboard dispatches a job to this PC"),
            (NotificationCategory.JobCompleted, "Job completed",
                "A print job finished printing"),
            (NotificationCategory.JobFailed, "Job failed",
                "A print job failed and needs attention"),
            (NotificationCategory.JobNeedsReview, "Job needs review",
                "An outcome could not be confirmed automatically"),
            (NotificationCategory.PrinterOffline, "Printer offline",
                "A printer went offline while jobs were pending"),
            (NotificationCategory.DeviceDisconnected, "Connection changes",
                "Realtime link lost or restored (after 60 s, not for blips)"),
            (NotificationCategory.SyncFailure, "Sync problems",
                "The PrintShop server could not be reached"),
            (NotificationCategory.AuthExpiration, "Sign-in expired",
                "The device credential was rejected"),
            (NotificationCategory.UpdateAvailable, "Update available",
                "A new companion version is available"),
        };

        foreach (var (category, title, description) in catalog)
        {
            Categories.Add(new PreferenceRow(category, title, description)
            {
                Apply = row => SetCategoryEnabled(row.Category, row.IsChecked),
            });
        }
    }

    // ─────────────── commands ───────────────

    [RelayCommand]
    public void MarkAllRead() => _service.History.MarkAllRead();

    /// <summary>Refresh: re-read the prefs file and re-sync the card.</summary>
    [RelayCommand]
    public void Refresh()
    {
        _service.ReloadPreferences();
        SyncFromPreferences();
    }

    /// <summary>Phase 11 (P1 leak): drop the store subscription on Unloaded.</summary>
    public void Detach()
    {
        _store.PropertyChanged -= OnStorePropertyChanged;
    }

    /// <summary>One toggle row of the preferences card.</summary>
    public partial class PreferenceRow : ObservableObject
    {
        public NotificationCategory Category { get; }
        public string Title { get; }
        public string Description { get; }

        /// <summary>Write-back into the prefs store. Two-way bound in XAML.</summary>
        [ObservableProperty]
        private bool _isChecked;

        /// <summary>Called after IsChecked changed (and not during a sync).</summary>
        public Action<PreferenceRow>? Apply;

        public PreferenceRow(NotificationCategory category, string title, string description)
        {
            Category = category;
            Title = title;
            Description = description;
        }

        partial void OnIsCheckedChanged(bool value) => Apply?.Invoke(this);
    }
}
