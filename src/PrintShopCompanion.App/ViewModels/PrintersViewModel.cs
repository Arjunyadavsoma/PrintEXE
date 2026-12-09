namespace PrintShopCompanion.App.ViewModels;

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Storage;
using Microsoft.Extensions.Options;

/// <summary>
/// Printers page: inventory, default selection (persisted to
/// appsettings.Local.json via LocalSettingsStore → live reload through
/// IOptionsMonitor), and the honest three-state test print (PR #6):
/// submitted-and-confirmed in the spooler vs submitted-but-unconfirmed —
/// an exit code 0 is never fabricated into a confirmation.
/// </summary>
public sealed partial class PrintersViewModel : ObservableObject
{
    private readonly IPrinterService _printers;
    private readonly IOptionsMonitor<PrinterOptions> _printerOptions;

    public ObservableCollection<PrinterInfo> Inventory { get; } = new();
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string? _testPrintMessage;
    [ObservableProperty] private bool _testPrintConfirmed;

    public PrintersViewModel(IPrinterService printers, IOptionsMonitor<PrinterOptions> printerOptions)
    {
        _printers = printers;
        _printerOptions = printerOptions;
    }

    public string? SelectedPrinter => _printerOptions.CurrentValue.SelectedPrinter;

    public async Task ReloadAsync()
    {
        Busy = true;
        try
        {
            var found = _printers.DiscoverPrinters();
            Inventory.Clear();
            foreach (var printer in found) Inventory.Add(printer);
            OnPropertyChanged(nameof(SelectedPrinter));
        }
        finally { Busy = false; }
    }

    public void SelectPrinter(PrinterInfo printer)
    {
        // Persist to appsettings.Local.json — IOptionsMonitor (reloadOnChange)
        // picks it up live; the engine reads SelectedPrinter from the same options.
        LocalSettingsStore.Set("Printer:SelectedPrinter", printer.FullName);
        OnPropertyChanged(nameof(SelectedPrinter));
    }

    public async Task TestPrintAsync(PrinterInfo? printer)
    {
        if (Busy) return;
        Busy = true;
        TestPrintMessage = null; TestPrintConfirmed = false;
        try
        {
            var target = printer?.FullName ?? _printerOptions.CurrentValue.SelectedPrinter;
            if (string.IsNullOrEmpty(target))
            {
                TestPrintMessage = "Select a printer first.";
                return;
            }
            var result = await _printers.TestPrintAsync(target);
            // PR #6 honest 3-state: success + spooler-confirmed, or submitted
            // but unconfirmed — an exit code 0 alone is never a confirmation.
            if (result.Success && result.SpoolerConfirmed)
            {
                TestPrintConfirmed = true;
                TestPrintMessage = $"Test page sent to {target} and confirmed in the spooler (job #{result.SpoolerJobId}).";
            }
            else if (result.Success)
            {
                TestPrintMessage = $"Test page sent to {target} — could not confirm it in the spooler; check the printer physically.";
            }
            else
            {
                TestPrintMessage = $"Test print to {target} failed: {result.ErrorMessage ?? "unknown error"}.";
            }
        }
        catch (Exception ex)
        {
            TestPrintMessage = $"Test print failed: {ex.Message}";
        }
        finally { Busy = false; }
    }
}
