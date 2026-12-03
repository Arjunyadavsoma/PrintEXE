namespace PrintShopCompanion.App.Views;

using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;

public partial class ReportsView : UserControl
{
    public ReportsView(IServiceProvider services)
    {
        InitializeComponent();
        DataContext = services.GetRequiredService<PrintShopCompanion.App.ViewModels.ReportsViewModel>();
        Loaded += async (_, _) =>
        {
            if (DataContext is PrintShopCompanion.App.ViewModels.ReportsViewModel vm)
                await vm.LoadAsync();
        };
    }
}
