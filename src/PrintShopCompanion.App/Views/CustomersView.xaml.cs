namespace PrintShopCompanion.App.Views;

using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;

public partial class CustomersView : UserControl
{
    public CustomersView(IServiceProvider services)
    {
        InitializeComponent();
        // The VM derives customers from the shared store (no per-open load).
        DataContext = services.GetRequiredService<PrintShopCompanion.App.ViewModels.CustomersViewModel>();
    }
}
