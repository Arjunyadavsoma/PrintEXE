namespace PrintShopCompanion.App.Views;

using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;

public partial class DevicesView : UserControl
{
    public DevicesView(IServiceProvider services)
    {
        InitializeComponent();
        // Match the other screens: the view resolves its own VM from DI.
        DataContext = services.GetRequiredService<PrintShopCompanion.App.ViewModels.DevicesViewModel>();
        Loaded += async (_, _) =>
        {
            if (DataContext is PrintShopCompanion.App.ViewModels.DevicesViewModel vm)
                await vm.LoadAsync();
        };
    }
}
