namespace PrintShopCompanion.App.Views;

using System.Windows.Controls;
using PrintShopCompanion.App.ViewModels;

/// <summary>
/// Device linking (Phase 3): the Device Link page (States A–E). Constructed
/// by DI; receives its <see cref="DeviceLinkViewModel"/> and sets it as the
/// DataContext. The ViewModel binds to the singleton <see cref="Services.DeviceLinkState"/>.
/// </summary>
public partial class DeviceLinkView : UserControl
{
    public DeviceLinkView(DeviceLinkViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
    }
}
