namespace PrintShopCompanion.App.Views;

using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using PrintShopCompanion.App;
using PrintShopCompanion.App.ViewModels;
using PrintShopCompanion.Core.Models;

public partial class PrintersView : UserControl
{
    private readonly PrintersViewModel _vm;

    public PrintersView()
    {
        InitializeComponent();
        _vm = App.Services.GetRequiredService<PrintersViewModel>();
        PrinterList.ItemsSource = _vm.Inventory;
        _vm.PropertyChanged += (_, _) => Dispatcher.Invoke(() =>
        {
            TestPrintMessage.Text = _vm.TestPrintMessage ?? "";
            TestPrintMessage.Foreground = _vm.TestPrintConfirmed
                ? FindResource("Brush.Success") as System.Windows.Media.Brush
                : FindResource("Brush.Text") as System.Windows.Media.Brush;
            TestPrintButton.IsEnabled = !_vm.Busy;
        });
        Loaded += async (_, _) => await _vm.ReloadAsync();
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await _vm.ReloadAsync();

    private void Select_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PrinterInfo printer }) _vm.SelectPrinter(printer);
    }

    private async void TestOne_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PrinterInfo printer }) await _vm.TestPrintAsync(printer);
        else await _vm.TestPrintAsync(null);
    }

    private async void TestPrint_Click(object sender, RoutedEventArgs e) => await _vm.TestPrintAsync(null);
}
