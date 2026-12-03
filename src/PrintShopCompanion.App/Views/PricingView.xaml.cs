namespace PrintShopCompanion.App.Views;

using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;

public partial class PricingView : UserControl
{
    public PricingView(IServiceProvider services)
    {
        InitializeComponent();
        DataContext = services.GetRequiredService<PrintShopCompanion.App.ViewModels.PricingViewModel>();
        Loaded += async (_, _) =>
        {
            if (DataContext is PrintShopCompanion.App.ViewModels.PricingViewModel vm)
                await vm.LoadAsync();
        };
    }
}
