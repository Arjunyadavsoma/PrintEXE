namespace PrintShopCompanion.App.ViewModels;

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Printers;

/// <summary>
/// Unified-shopkeeper M4: the shop's device fleet. THIS device is identified
/// by the server-assigned agent id (<see cref="IPrintShopBackend.ServerAgentId"/>)
/// and offers two self-directed actions (reconnect cloud, sync now — the same
/// real behaviors the restart-class command hooks use). SIBLING devices are
/// display-only: management actions on them (rename, disable, revoke, rotate
/// token, send commands) are shopkeeper-session actions on the web dashboard —
/// the view says so instead of faking controls.
/// </summary>
public partial class DevicesViewModel : ObservableObject
{
    private readonly IPrintShopBackend _backend;
    private readonly RemoteControlHooks _hooks;
    private readonly PrinterSyncService _printerSync;

    public DevicesViewModel(IPrintShopBackend backend, RemoteControlHooks hooks, PrinterSyncService printerSync)
    {
        _backend = backend;
        _hooks = hooks;
        _printerSync = printerSync;
    }

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _statusLine;
    [ObservableProperty] private string? _lastUpdated;

    /// <summary>All devices of the shop (oldest first — stable ordering), current device included.</summary>
    public ObservableCollection<ShopDeviceEntry> Devices { get; } = new();

    /// <summary>The server-assigned id of THIS device (null until the first authenticated call).</summary>
    public string? ThisDeviceId => _backend.ServerAgentId ?? _backend.CurrentDevice?.DeviceId;

    /// <summary>This device's row, resolved from the last load (null when absent/offline-list).</summary>
    [ObservableProperty] private ShopDeviceEntry? _thisDevice;

    /// <summary>Sibling rows (every device that is not this one).</summary>
    public ObservableCollection<ShopDeviceEntry> OtherDevices { get; } = new();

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
                ErrorMessage = "Link this device to your shop to see the device fleet.";
                return;
            }

            var result = await _backend.GetShopDevicesAsync();
            Devices.Clear();
            foreach (var d in result.Devices) Devices.Add(d);

            ThisDevice = result.Devices.FirstOrDefault(d => d.DeviceId == ThisDeviceId);
            OtherDevices.Clear();
            foreach (var d in result.Devices.Where(d => d.DeviceId != ThisDeviceId)) OtherDevices.Add(d);

            LastUpdated = DateTimeOffset.Now.ToString("g");
            OnPropertyChanged(nameof(ThisDeviceId));
        }
        catch (OperationCanceledException)
        {
            // Page closing — not an error.
        }
        catch (Exception ex)
        {
            // Keep the last known fleet on screen with an error line.
            ErrorMessage = $"Could not refresh devices: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    /// Self-directed reconnect — the SAME real behavior the server-issued
    /// restart_cloud_connection command triggers (Socket.IO ForceReconnect).
    /// Fails honestly when the hook is not wired in this build.
    /// </summary>
    [RelayCommand]
    private async Task ReconnectCloudAsync()
    {
        if (_hooks.RestartCloudConnection is null)
        {
            StatusLine = "Cloud restart is not wired in this build — restart PrintEXE manually.";
            return;
        }
        StatusLine = "Reconnecting to the cloud…";
        try
        {
            var result = await _hooks.RestartCloudConnection(CancellationToken.None);
            StatusLine = result;
        }
        catch (Exception ex)
        {
            StatusLine = $"Reconnect failed: {ex.Message}";
        }
    }

    /// <summary>
    /// Self-directed printer + inventory sync — the same real behavior the
    /// server-issued request_safe_sync command triggers.
    /// </summary>
    [RelayCommand]
    private async Task SyncNowAsync()
    {
        StatusLine = "Syncing printers and shop data…";
        try
        {
            await _printerSync.SyncNowAsync(CancellationToken.None);
            StatusLine = "Sync requested — check Printers in a few seconds.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Sync failed: {ex.Message}";
        }
    }
}
