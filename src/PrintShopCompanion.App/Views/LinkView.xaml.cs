namespace PrintShopCompanion.App.Views;

using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using PrintShopCompanion.App;
using PrintShopCompanion.App.ViewModels;

public partial class LinkView : UserControl
{
    private readonly LinkViewModel _vm;

    public LinkView()
    {
        InitializeComponent();
        _vm = App.Services.GetRequiredService<LinkViewModel>();
        _vm.PropertyChanged += (_, _) => Dispatcher.Invoke(Refresh);
        Refresh();
    }

    private void Refresh()
    {
        var paired = _vm.IsPaired && _vm.Paired is not null;
        PairedCard.Visibility = paired ? Visibility.Visible : Visibility.Collapsed;
        PairCard.Visibility = paired ? Visibility.Collapsed : Visibility.Visible;
        if (paired && _vm.Paired is { } meta)
        {
            PairedShop.Text = meta.ShopName ?? "(unknown)";
            PairedAgent.Text = meta.DeviceName ?? meta.AgentId ?? "(unknown)";
            PairedAt.Text = meta.PairedAtUtc is { } at ? at.ToString("yyyy-MM-dd HH:mm") : "(unknown)";
        }
        SuccessText.Text = _vm.Success;
        SuccessText.Visibility = string.IsNullOrEmpty(_vm.Success) ? Visibility.Collapsed : Visibility.Visible;
        ErrorText.Text = _vm.Error;
        ErrorText.Visibility = string.IsNullOrEmpty(_vm.Error) ? Visibility.Collapsed : Visibility.Visible;
        PairTicketButton.IsEnabled = !_vm.Busy && _vm.Ticket.Length == 64;
        PairTokenButton.IsEnabled = !_vm.Busy && _vm.PastedToken.Length == 64;
    }

    private void TicketInput_TextChanged(object sender, TextChangedEventArgs e) =>
        _vm.PrefillTicket(TicketInput.Text);

    private void TokenInput_TextChanged(object sender, TextChangedEventArgs e) =>
        _vm.PrefillToken(TokenInput.Text);

    private async void PairTicket_Click(object sender, RoutedEventArgs e)
    {
        _vm.PrefillTicket(TicketInput.Text);
        await _vm.PairWithTicketAsync();
        TicketInput.Clear();
        Refresh();
    }

    private async void PairToken_Click(object sender, RoutedEventArgs e)
    {
        _vm.PrefillToken(TokenInput.Text);
        await _vm.PairWithTokenAsync();
        TokenInput.Clear();
        Refresh();
    }

    private async void Unpair_Click(object sender, RoutedEventArgs e)
    {
        await _vm.UnpairAsync();
        Refresh();
    }
}
