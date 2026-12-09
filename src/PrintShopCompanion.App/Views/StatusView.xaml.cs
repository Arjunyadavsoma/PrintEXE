namespace PrintShopCompanion.App.Views;

using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using PrintShopCompanion.App;
using PrintShopCompanion.App.ViewModels;

public partial class StatusView : UserControl
{
    private readonly StatusViewModel _vm;

    public StatusView()
    {
        InitializeComponent();
        _vm = App.Services.GetRequiredService<StatusViewModel>();
        _vm.PropertyChanged += (_, _) => Dispatcher.Invoke(Refresh);
        ActivityList.ItemsSource = _vm.Activity;
        Refresh();
    }

    private void Refresh()
    {
        StateText.Text = _vm.StateText;
        HeartbeatText.Text = _vm.LastHeartbeat ?? "—";
        ErrorText.Text = _vm.LastError ?? "";
        ErrorText.Visibility = string.IsNullOrEmpty(_vm.LastError) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void RefreshConnection_Click(object sender, RoutedEventArgs e) =>
        await _vm.RefreshConnectionAsync();
}
