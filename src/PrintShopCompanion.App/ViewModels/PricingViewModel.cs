namespace PrintShopCompanion.App.ViewModels;

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;

/// <summary>
/// Unified-shopkeeper M5: the shop's ACTIVE pricing — what customers are
/// charged right now, read with the DEVICE credential. Read-only by
/// contract: editing pricing is a shopkeeper action on the web dashboard
/// (versioned, authorized) — the view states where editing lives instead of
/// faking controls.
/// </summary>
public partial class PricingViewModel : ObservableObject
{
    private readonly IPrintShopBackend _backend;

    public PricingViewModel(IPrintShopBackend backend) => _backend = backend;

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _errorMessage;

    public ObservableCollection<PriceRuleEntry> Rules { get; } = new();
    public ObservableCollection<AddonEntry> Addons { get; } = new();

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            if (!_backend.IsAuthenticated)
            {
                ErrorMessage = "Link this device to your shop to see pricing.";
                return;
            }

            var pricing = await _backend.GetPricingAsync();
            Rules.Clear();
            foreach (var r in pricing.Rules) Rules.Add(r);
            Addons.Clear();
            foreach (var a in pricing.Addons) Addons.Add(a);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not load pricing: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }
}
