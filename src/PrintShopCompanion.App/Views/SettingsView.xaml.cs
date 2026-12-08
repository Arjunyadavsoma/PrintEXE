namespace PrintShopCompanion.App.Views;

using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.App.ViewModels;
using PrintShopCompanion.Core.Contracts;

public partial class SettingsView : UserControl
{
    private readonly IServiceProvider _services;
    private readonly SettingsViewModel _vm;

    public SettingsView(IServiceProvider services)
    {
        InitializeComponent();
        _services = services;

        // Match the other screens: the view resolves its own VM from DI and
        // every label on the page binds to it (the old code-behind hardcoded
        // x:Name labels, including a stale "v0.4.3" version).
        _vm = services.GetRequiredService<SettingsViewModel>();
        DataContext = _vm;

        // After a successful unlink the app must land on the login flow the
        // same way MainWindow.Logout_Click does. MainWindow is out of scope
        // for this repair, so replicate the post-sign-out navigation here via
        // the DI navigation service.
        _vm.DeviceRevoked += OnDeviceRevoked;
    }

    private void OnDeviceRevoked()
    {
        _services.GetRequiredService<INavigationService>().NavigateTo("Login");
    }

    /// <summary>v1.2.0 nav consolidation: the de-navved pages remain one
    /// click away from Settings — no functionality removed.</summary>
    private void OpenSyncCenter_Click(object sender, RoutedEventArgs e) =>
        _services.GetRequiredService<INavigationService>().NavigateTo("SyncCenter");

    private void OpenDiagnostics_Click(object sender, RoutedEventArgs e) =>
        _services.GetRequiredService<INavigationService>().NavigateTo("Diagnostics");

    private void OpenHelp_Click(object sender, RoutedEventArgs e) =>
        _services.GetRequiredService<INavigationService>().NavigateTo("Help");

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "PrintShop", "Companion", "logs");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            Process.Start("explorer.exe", dir);
        }
        catch { }
    }

    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        // Phase 11 (P1): the previous fire-and-forget sign-out only cleared the
        // in-memory session - the DPAPI credential file kept the session, so
        // the next launch auto-restored it and the user appeared signed in
        // again without ever signing in. Mirrors MainWindow.Logout_Click: the
        // device pairing token (if present) is deliberately KEPT - pairing is
        // a device-level grant, not a user session.
        try
        {
            var backend = _services.GetService<IShopBackend>();
            if (backend != null) await backend.SignOutAsync();

            var store = _services.GetService<ICredentialStore>();
            if (store != null)
            {
                var creds = await store.LoadAsync();
                var cleared = creds is null
                    ? new PrintShopCompanion.Core.Models.StoredCredentials { Session = null }
                    : creds with { Session = null };
                await store.SaveAsync(cleared);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Settings sign-out: clearing the persisted session failed (non-fatal)");
        }
        _services.GetRequiredService<INavigationService>().NavigateTo("Login");
    }

    private void UnlinkDevice_Click(object sender, RoutedEventArgs e)
    {
        // A destructive action is never silent — confirm first, then run the
        // ViewModel's revoke command (server-side DELETE agents/{id} + local
        // credential clear + sign-out). The view navigates to Login when the
        // VM raises DeviceRevoked.
        var confirm = MessageBox.Show(
            "This device will lose access to new jobs and shop data. Continue?",
            "Unlink this device",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        if (_vm.RevokeDeviceCommand.CanExecute(null))
            _vm.RevokeDeviceCommand.Execute(null);
    }
}
