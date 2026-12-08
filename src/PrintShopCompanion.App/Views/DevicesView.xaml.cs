namespace PrintShopCompanion.App.Views;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PrintShopCompanion.App.ViewModels;

/// <summary>
/// Devices page (nav key "Devices"). Constructed by DI with its
/// <see cref="DevicesViewModel"/>; the view's job is lifecycle + the
/// destructive-action confirmations (the OrderDetailsView MessageBox
/// pattern — a destructive action is never silent). All state and data
/// work lives in the ViewModel.
/// </summary>
public partial class DevicesView : UserControl
{
    private readonly DevicesViewModel _vm;

    public DevicesView(DevicesViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        // Live wiring (PrintQueueView P1-leak pattern): subscribe to the
        // realtime events + start the 30s poll on Loaded, tear both down on
        // Unloaded so a transient VM never accumulates subscriptions.
        Loaded += (s, e) =>
        {
            _vm.Attach();
            _ = _vm.LoadAsync();
        };
        Unloaded += (s, e) => _vm.Detach();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = _vm.RefreshCommand.ExecuteAsync(null);

    // ── Inline rename keyboard support (Enter saves, Escape cancels) ──

    private void RenameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                if (ReferenceEquals(box, ThisDeviceRenameBox))
                    _ = _vm.SaveRenameThisDeviceCommand.ExecuteAsync(null);
                else
                    _ = _vm.SaveRenameFleetDeviceCommand.ExecuteAsync(null);
                break;
            case Key.Escape:
                e.Handled = true;
                if (ReferenceEquals(box, ThisDeviceRenameBox))
                    _vm.CancelRenameThisDeviceCommand.Execute(null);
                else
                    _vm.CancelRenameFleetDeviceCommand.Execute(null);
                break;
        }
    }

    private void RenameBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is TextBox box)
        {
            box.Focus();
            box.SelectAll();
        }
    }

    // ── Per-device actions (confirmations here; the VM does the work) ──

    private async void ToggleEnabled_Click(object sender, RoutedEventArgs e)
    {
        // Disabling is reversible but disruptive — confirm it. Enabling is not.
        if (_vm.IsToggleDisabling &&
            MessageBox.Show("Disable this device? It will stop receiving new jobs until re-enabled.",
                "Disable device", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        await _vm.ToggleEnabledCommand.ExecuteAsync(null);
    }

    private async void Revoke_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
                "This immediately revokes the device. It will stop receiving jobs and lose shop access. Continue?",
                "Revoke device", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        await _vm.RevokeCommand.ExecuteAsync(null);
    }

    private async void RotateToken_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
                "Rotate the device token? The device currently using the old token will need the new one to reconnect.",
                "Rotate device token", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        await _vm.RotateTokenCommand.ExecuteAsync(null);
    }
}
