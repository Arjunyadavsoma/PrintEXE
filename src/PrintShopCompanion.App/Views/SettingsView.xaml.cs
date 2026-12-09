namespace PrintShopCompanion.App.Views;

using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using PrintShopCompanion.App;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.App.ViewModels;
using PrintShopCompanion.Infrastructure.Connection;

public partial class SettingsView : UserControl
{
    private readonly SettingsViewModel _vm;
    private readonly CloudLink _link;

    public SettingsView()
    {
        InitializeComponent();
        _vm = App.Services.GetRequiredService<SettingsViewModel>();
        _link = App.Services.GetRequiredService<CloudLink>();
        _vm.PropertyChanged += (_, _) => Dispatcher.Invoke(Refresh);
        Loaded += Refresh;
        Refresh(null, null!);
    }

    private void Refresh(object? sender, RoutedEventArgs e)
    {
        AutoStartCheck.IsChecked = _vm.AutoStartWithWindows;
        TrayCheck.IsChecked = _vm.MinimizeToTrayOnClose;
        var pref = _vm.ThemePreference;
        ThemeLight.IsChecked = pref == ThemeService.Light;
        ThemeDark.IsChecked = pref == ThemeService.Dark;
        ThemeSystem.IsChecked = pref == ThemeService.System;
        BackendText.Text = _vm.BackendUrl;
        AgentText.Text = _link.ShopName is null
            ? "not paired"
            : $"{_link.ShopName} · {_link.AgentName}";
        AutoStartError.Text = _vm.AutoStartError ?? "";
        AutoStartError.Visibility = string.IsNullOrEmpty(_vm.AutoStartError) ? Visibility.Collapsed : Visibility.Visible;
        DiagnosticsText.Text = _vm.DiagnosticsMessage ?? _vm.UpdateMessage ?? "";
        VersionRun.Text = _vm.Version;
    }

    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (AutoStartCheck.IsChecked is { } v) _vm.AutoStartWithWindows = v;
    }

    private void Tray_Changed(object sender, RoutedEventArgs e)
    {
        if (TrayCheck.IsChecked is { } v) _vm.MinimizeToTrayOnClose = v;
    }

    private void Theme_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag }) _vm.ThemePreference = tag;
    }

    private async void RefreshConnection_Click(object sender, RoutedEventArgs e) =>
        await _link.RequestRealtimeReconnectAsync();

    private async void Unpair_Click(object sender, RoutedEventArgs e)
    {
        await _vm.UnpairAsync();
        Refresh(null, null!);
    }

    private void Logs_Click(object sender, RoutedEventArgs e) => _vm.OpenLogsFolder();

    private async void Update_Click(object sender, RoutedEventArgs e) => await _vm.CheckUpdatesAsync();
}
