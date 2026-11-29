namespace PrintShopCompanion.App.Views;

using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.Core.Contracts;

public partial class SettingsView : UserControl
{
    private readonly IServiceProvider _services;

    public SettingsView(IServiceProvider services)
    {
        InitializeComponent();
        _services = services;

        // Always read the version from the assembly — never hardcode it.
        // The original SettingsView hardcoded "v0.4.1" which is why a successful
        // update still showed v0.4.1 in the UI even after the swap.
        VersionLabel.Text = AppVersion.Prefixed;
    }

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
}
