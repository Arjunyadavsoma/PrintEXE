namespace PrintShopCompanion.App.ViewModels;

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;

/// <summary>
/// Unified-shopkeeper M5: the daily reconciliation report — the same
/// aggregate the web dashboard's Reports page renders, read with the DEVICE
/// credential. Verified revenue means paidAt + paymentTxnId (a
/// customer-submitted UTR never counts as verified).
/// <para>A shop without the 'reports' entitlement gets a plan-gated state
/// (report null, reason ENTITLEMENT_REQUIRED) — rendered as a clear message,
/// never a broken screen.</para>
/// </summary>
public partial class ReportsViewModel : ObservableObject
{
    private readonly IPrintShopBackend _backend;

    public ReportsViewModel(IPrintShopBackend backend) => _backend = backend;

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private DailyReport? _report;
    [ObservableProperty] private bool _planGated;
    [ObservableProperty] private string _dateLabel = "Today";

    public ObservableCollection<DailyReportOrder> Orders { get; } = new();

    [RelayCommand]
    public async Task LoadAsync(string? date = null)
    {
        if (IsLoading) return;
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            if (!_backend.IsAuthenticated)
            {
                ErrorMessage = "Link this device to your shop to see reports.";
                return;
            }

            var result = await _backend.GetDailyReportAsync(date);
            if (result.Report is null)
            {
                PlanGated = result.Reason == "ENTITLEMENT_REQUIRED";
                Report = null;
                Orders.Clear();
                if (!PlanGated)
                    ErrorMessage = "The report is unavailable. Try again in a moment.";
                return;
            }

            PlanGated = false;
            Report = result.Report;
            DateLabel = date is null ? "Today" : date;
            Orders.Clear();
            foreach (var o in result.Report.Orders) Orders.Add(o);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not load the report: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Yesterday's report (yyyy-MM-dd in the local zone; the server
    /// re-bounds the day in the SHOP's timezone — authoritative either way).</summary>
    [RelayCommand]
    private Task LoadYesterdayAsync() => LoadAsync(DateTime.Now.AddDays(-1).ToString("yyyy-MM-dd"));

    [RelayCommand]
    private Task LoadTodayAsync() => LoadAsync(null);
}
