namespace PrintShopCompanion.App.Views;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.App.ViewModels;

public partial class PrintQueueView : UserControl
{
    private readonly PrintQueueViewModel _vm;
    private readonly INavigationService _nav;

    public PrintQueueView(PrintQueueViewModel vm, INavigationService nav)
    {
        InitializeComponent();
        _vm = vm;
        _nav = nav;
        DataContext = vm;
        Loaded += (s, e) => vm.Refresh();
        // Phase 11 (P1 leak): the transient view model owns a 3s DispatcherTimer
        // and a store subscription - stop both when the page unloads.
        Unloaded += (s, e) => vm.Detach();
    }
    private void Refresh_Click(object sender, RoutedEventArgs e) => _vm.Refresh();

    private async void Retry_Click(object sender, RoutedEventArgs e) => await _vm.RetryCommand.ExecuteAsync(null);
    private async void CancelJob_Click(object sender, RoutedEventArgs e) => await _vm.CancelCommand.ExecuteAsync(null);
    private async void ClearFailed_Click(object sender, RoutedEventArgs e) => await _vm.ClearFailedCommand.ExecuteAsync(null);

    /// <summary>
    /// v1.1 wave 1: "Mark resolved" became the two cloud-confirmed resolve
    /// actions — the outcome string is the RelayCommand parameter.
    /// </summary>
    private async void ResolveCompleted_Click(object sender, RoutedEventArgs e) =>
        await _vm.ResolveCommand.ExecuteAsync("completed");

    private async void ResolveFailed_Click(object sender, RoutedEventArgs e) =>
        await _vm.ResolveCommand.ExecuteAsync("failed");

    private async void Reprint_Click(object sender, RoutedEventArgs e) => await _vm.ReprintCommand.ExecuteAsync(null);

    /// <summary>
    /// Cross-link to the cloud queue board. Navigates via the "PrintQueue"
    /// nav key — the shell maps that key to the CloudQueueView (the live
    /// Printelyx Cloud queue); this page itself lives on under "Print Jobs".
    /// </summary>
    private void OpenCloudQueueHint_Click(object sender, MouseButtonEventArgs e) =>
        _nav.NavigateTo("PrintQueue");
}
