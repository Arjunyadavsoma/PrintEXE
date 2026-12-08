namespace PrintShopCompanion.App.Views;

using System.Windows;
using System.Windows.Controls;
using PrintShopCompanion.App.ViewModels;

/// <summary>
/// Notification center page (nav key: "Notifications" — wired into the
/// MainWindow nav map by the shell owner). Attach/detach pattern from
/// PrintQueueView: the page is transient, the service + store are singletons.
/// </summary>
public partial class NotificationsView : UserControl
{
    private readonly NotificationsViewModel _vm;

    public NotificationsView(NotificationsViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Loaded += (s, e) => _vm.Refresh();
        // Phase 11 (P1 leak): drop the singleton-store subscription when the
        // page unloads — one subscription per visit would accumulate forever.
        Unloaded += (s, e) => _vm.Detach();
    }

    private void MarkAllRead_Click(object sender, RoutedEventArgs e) => _vm.MarkAllRead();

    private void Refresh_Click(object sender, RoutedEventArgs e) => _vm.Refresh();
}
