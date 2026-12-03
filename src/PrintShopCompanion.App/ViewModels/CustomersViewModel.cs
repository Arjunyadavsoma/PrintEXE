namespace PrintShopCompanion.App.ViewModels;

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Services;

/// <summary>
/// Unified-shopkeeper M5: the shop's customers — derived from the shared
/// <see cref="ShopDataStore"/>'s orders exactly the way the web Customers
/// page derives them (there is no dedicated customers API on either
/// surface): grouped by customer phone, newest-first, with order counts and
/// lifetime value. Updates live with the 15s sync engine — the same rows
/// the web page shows.
/// <para>Read-only: customer PII stays minimal (phone + order aggregates),
/// matching what the device already receives in the order snapshot.</para>
/// </summary>
public partial class CustomersViewModel : ObservableObject
{
    private readonly ShopDataStore _store;

    public CustomersViewModel(ShopDataStore store)
    {
        _store = store;
        _store.PropertyChanged += OnStoreChanged;
        Rebuild();
    }

    public ObservableCollection<CustomerSummary> Customers { get; } = new();

    /// <summary>True when the store has orders to derive customers from.</summary>
    [ObservableProperty]
    private bool _hasCustomers;

    private void OnStoreChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShopDataStore.Orders)) Rebuild();
    }

    private void Rebuild()
    {
        var groups = _store.Orders
            .Where(o => !string.IsNullOrWhiteSpace(o.CustomerPhone))
            .GroupBy(o => o.CustomerPhone!)
            .Select(g => new CustomerSummary(
                Phone: g.Key!,
                Orders: g.Count(),
                LifetimeValuePaise: g.Sum(o => o.TotalAmountPaise),
                LastOrderAt: g.Max(o => o.CreatedAt)))
            .OrderByDescending(c => c.LastOrderAt)
            .ToList();

        Customers.Clear();
        foreach (var c in groups) Customers.Add(c);
        HasCustomers = groups.Count > 0;
    }
}

/// <summary>One customer row: phone-keyed order aggregates.</summary>
public sealed record CustomerSummary(
    string Phone,
    int Orders,
    long LifetimeValuePaise,
    DateTimeOffset LastOrderAt)
{
    public string LifetimeValueFormatted => Core.Presentation.Rupees.Format(LifetimeValuePaise);
}
