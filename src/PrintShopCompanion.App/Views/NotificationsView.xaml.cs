namespace PrintShopCompanion.App.Views;

using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;

public partial class NotificationsView : UserControl
{
    public NotificationsView(IServiceProvider services)
    {
        InitializeComponent();
        // Match the other screens: the view resolves its own VM from DI.
        DataContext = services.GetRequiredService<PrintShopCompanion.App.ViewModels.NotificationsViewModel>();
        Loaded += async (_, _) =>
        {
            if (DataContext is PrintShopCompanion.App.ViewModels.NotificationsViewModel vm)
                await vm.LoadAsync();
        };
    }
}
