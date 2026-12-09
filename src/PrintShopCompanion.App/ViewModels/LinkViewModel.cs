namespace PrintShopCompanion.App.ViewModels;

using CommunityToolkit.Mvvm.ComponentModel;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Infrastructure.Connection;
using PrintShopCompanion.Infrastructure.Storage;

/// <summary>
/// Link page: pairing (ticket from the web dashboard QR, or a pasted device
/// token — contract §15c) + the paired identity + local unpair.
/// </summary>
public sealed partial class LinkViewModel : ObservableObject
{
    private readonly PairingService _pairing;
    private readonly CloudLink _link;

    [ObservableProperty] private string _ticket = "";
    [ObservableProperty] private string _pastedToken = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private string? _success;
    [ObservableProperty] private DevicePairingMetadata? _paired;

    public LinkViewModel(PairingService pairing, CloudLink link)
    {
        _pairing = pairing;
        _link = link;
        _paired = DevicePairingMetadataStore.Load(null);
        _link.StateChanged += _ => RefreshPaired();
    }

    public void PrefillTicket(string ticket)
    {
        Ticket = ticket.Trim();
        Error = null;
    }

    public void PrefillToken(string token)
    {
        PastedToken = token.Trim();
        Error = null;
    }

    public bool IsPaired => _link.State is not (CloudLink.LinkState.Unpaired or CloudLink.LinkState.Revoked);

    public async Task PairWithTicketAsync()
    {
        if (Busy) return;
        Busy = true; Error = null; Success = null;
        try
        {
            var result = await _pairing.PairWithTicketAsync(Ticket);
            Success = $"Paired with {result.ShopName}. This PC now receives that shop's print jobs.";
            Ticket = "";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            Busy = false;
            RefreshPaired();
        }
    }

    public async Task PairWithTokenAsync()
    {
        if (Busy) return;
        Busy = true; Error = null; Success = null;
        try
        {
            var result = await _pairing.PairWithPastedTokenAsync(PastedToken);
            Success = $"Paired with {result.ShopName} via pasted token.";
            PastedToken = "";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            Busy = false;
            RefreshPaired();
        }
    }

    public async Task UnpairAsync()
    {
        if (Busy) return;
        Busy = true; Error = null; Success = null;
        try
        {
            await _pairing.UnpairLocalAsync();
            Success = "Unpaired. The web dashboard can revoke this device from Settings → Devices.";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            Busy = false;
            RefreshPaired();
        }
    }

    private void RefreshPaired()
    {
        Paired = DevicePairingMetadataStore.Load(null);
        OnPropertyChanged(nameof(IsPaired));
    }
}
