namespace PrintShopCompanion.App.Views;

using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using PrintShopCompanion.App;
using PrintShopCompanion.App.ViewModels;

public partial class QueueView : UserControl
{
    private readonly QueueViewModel _vm;

    public QueueView()
    {
        InitializeComponent();
        _vm = App.Services.GetRequiredService<QueueViewModel>();
        JobList.ItemsSource = _vm.Jobs;
        Loaded += async (_, _) => await _vm.ReloadAsync();
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await _vm.ReloadAsync();

    private async void Resolve_Click(object sender, RoutedEventArgs e) =>
        await Act(sender, _vm.ResolveAsync);

    private async void Retry_Click(object sender, RoutedEventArgs e) =>
        await Act(sender, _vm.RetryAsync);

    private async void Cancel_Click(object sender, RoutedEventArgs e) =>
        await Act(sender, _vm.CancelAsync);

    private static async Task Act(object sender, Func<QueueViewModel.QueueItem, Task> action)
    {
        if (sender is FrameworkElement { Tag: QueueViewModel.QueueItem item })
            await action(item);
    }
}
