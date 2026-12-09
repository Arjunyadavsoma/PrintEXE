namespace PrintShopCompanion.App.ViewModels;

using CommunityToolkit.Mvvm.ComponentModel;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Infrastructure.Connection;
using PrintShopCompanion.Infrastructure.Diagnostics;

/// <summary>
/// Status page: the link state card, quick recovery actions, and the live
/// activity feed (the lean replacement for the old notification center).
/// </summary>
public sealed partial class StatusViewModel : ObservableObject
{
    private readonly CloudLink _link;

    [ObservableProperty] private string _stateText = "…";
    [ObservableProperty] private string? _lastError;
    [ObservableProperty] private string? _lastHeartbeat;
    [ObservableProperty] private bool _busy;

    public System.Collections.ObjectModel.ObservableCollection<CloudLink.ActivityEntry> Activity { get; } = new();

    public StatusViewModel(CloudLink link)
    {
        _link = link;
        foreach (var entry in link.Activity) Activity.Insert(0, entry);
        link.StateChanged += _ => Refresh();
        link.NewActivity += entry => InsertActivity(entry);
        Refresh();
    }

    private void InsertActivity(CloudLink.ActivityEntry entry)
    {
        Activity.Insert(0, entry);
        while (Activity.Count > 50) Activity.RemoveAt(Activity.Count - 1);
    }

    private void Refresh()
    {
        StateText = _link.State switch
        {
            CloudLink.LinkState.Online => _link.RealtimeAuthed ? "Online (realtime)" : "Online (polling)",
            CloudLink.LinkState.Offline => "Offline — retrying",
            CloudLink.LinkState.Unpaired => "Not paired",
            CloudLink.LinkState.Revoked => "Revoked — re-pair from the web dashboard",
            CloudLink.LinkState.Disabled => "Disabled by the shopkeeper",
            _ => "Connecting…",
        };
        LastError = _link.LastError;
        LastHeartbeat = _link.LastHeartbeatAt is { } at ? $"{at:HH:mm:ss}" : null;
    }

    /// <summary>refresh_cloud_connection as a user action (same path as the remote command).</summary>
    public async Task RefreshConnectionAsync()
    {
        if (Busy) return;
        Busy = true;
        try { await _link.RequestRealtimeReconnectAsync(); }
        finally { Busy = false; }
    }
}
