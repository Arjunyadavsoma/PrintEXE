namespace PrintShopCompanion.App.Views;

using System.Windows;
using System.Windows.Controls;
using PrintShopCompanion.App.ViewModels;

/// <summary>
/// Cloud Print Queue page (the Printelyx Cloud operator board). The
/// code-behind stays thin: it forwards row-action clicks to the view model's
/// RelayCommands with the row as the parameter, owns the one confirmation
/// dialog (reprint), and attaches/detaches the VM's live sources on
/// Loaded/Unloaded — the PrintQueueView pattern.
/// </summary>
public partial class CloudQueueView : UserControl
{
    private readonly CloudQueueViewModel _vm;
    private readonly Core.Contracts.INavigationService _nav;

    public CloudQueueView(CloudQueueViewModel vm, Core.Contracts.INavigationService nav)
    {
        InitializeComponent();
        _vm = vm;
        _nav = nav;
        DataContext = vm;
        // Attach the realtime subscription + the 10s fallback poll on load;
        // detach both on unload (the VM is transient — a leaked timer or
        // socket subscription per navigation is the Phase 11 P1 leak class).
        Loaded += (s, e) => _vm.Start();
        Unloaded += (s, e) => _vm.Detach();
    }

    /// <summary>v1.2.0: jump to this device's local execution queue (the
    /// download→verify→print pipeline). Nav highlight stays on Print Queue.</summary>
    private void OpenDeviceJobs_Click(object sender, RoutedEventArgs e) =>
        _nav.NavigateTo("PrintJobs");

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = _vm.RefreshAsync();

    private void DismissActionError_Click(object sender, RoutedEventArgs e) =>
        _vm.DismissActionErrorCommand.Execute(null);

    /// <summary>Filter chip click — Tag carries the filter name.</summary>
    private void Filter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string filter })
            _vm.SetFilterCommand.Execute(filter);
    }

    /// <summary>Sort chip click — Tag carries the sort mode.</summary>
    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string mode })
            _vm.SetSortCommand.Execute(mode);
    }

    private static CloudTaskRow? RowOf(object sender) =>
        sender is FrameworkElement { DataContext: CloudTaskRow row } ? row : null;

    private async void Hold_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await _vm.HoldCommand.ExecuteAsync(row);
    }

    private async void Release_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await _vm.ReleaseCommand.ExecuteAsync(row);
    }

    private async void TogglePriority_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await _vm.TogglePriorityCommand.ExecuteAsync(row);
    }

    private async void ToTop_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await _vm.ToTopCommand.ExecuteAsync(row);
    }

    /// <summary>Reprint is the one destructive-ish action — confirm first:
    /// the server re-queues the task for a NEW physical attempt (a possible
    /// duplicate print if the original did come out).</summary>
    private async void Reprint_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        var confirmed = MessageBox.Show(
            "Server will re-queue this for a new physical attempt. Continue?",
            "Reprint task", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirmed != MessageBoxResult.Yes) return;
        await _vm.ReprintCommand.ExecuteAsync(row);
    }

    private async void ResolveCompleted_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await _vm.ResolveCompletedCommand.ExecuteAsync(row);
    }

    private async void ResolveFailed_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await _vm.ResolveFailedCommand.ExecuteAsync(row);
    }
}
