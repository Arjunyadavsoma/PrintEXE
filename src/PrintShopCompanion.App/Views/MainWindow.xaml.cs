namespace PrintShopCompanion.App.Views;

using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using PrintShopCompanion.App;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Connection;
using PrintShopCompanion.Infrastructure.Queue;
using Microsoft.Extensions.Options;

public partial class MainWindow : Window
{
    private readonly NavigationService _nav;
    private readonly CloudLink _link;
    private readonly JobProcessor _processor;
    private readonly IJobQueue _queue;
    private readonly IOptionsMonitor<PrinterOptions> _printerOptions;

    public MainWindow()
    {
        InitializeComponent();
        var services = App.Services;
        _nav = services.GetRequiredService<NavigationService>();
        _link = services.GetRequiredService<CloudLink>();
        _processor = services.GetRequiredService<JobProcessor>();
        _queue = services.GetRequiredService<IJobQueue>();
        _printerOptions = services.GetRequiredService<IOptionsMonitor<PrinterOptions>>();

        _nav.Attach(ContentFrame);
        _link.StateChanged += _ => Dispatcher.Invoke(RefreshHeader);
        _link.JobEnqueued += _ => Dispatcher.Invoke(RefreshHeader);
        Loaded += (_, _) =>
        {
            RefreshHeader();
            // The Link page is the landing page until a credential exists.
            _nav.NavigateTo(_link.State is CloudLink.LinkState.Unpaired
                ? NavigationService.Link
                : NavigationService.Status);
            NavStatus.IsChecked = _nav.Current == NavigationService.Status;
            NavLink.IsChecked = _nav.Current == NavigationService.Link;
            NavQueue.IsChecked = _nav.Current == NavigationService.Queue;
            NavPrinters.IsChecked = _nav.Current == NavigationService.Printers;
            NavSettings.IsChecked = _nav.Current == NavigationService.Settings;
        };
        var app = App.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<AppOptions>>();
        var tray = App.Services.GetRequiredService<Tray.TrayIcon>();
        tray.SetCloseToTray(app.CurrentValue.MinimizeToTrayOnClose);
        StripVersion.Text = "v" + AppVersion.Short;
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag }) _nav.NavigateTo(tag);
    }

    private async void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (_processor.IsPaused)
        {
            await _processor.ResumeAsync();
            PauseButton.Content = "Pause printing";
        }
        else
        {
            await _processor.PauseAsync();
            PauseButton.Content = "Resume printing";
        }
        RefreshHeader();
    }

    private void RefreshHeader()
    {
        var (bg, fg, label) = _link.State switch
        {
            CloudLink.LinkState.Online => ("Brush.SuccessSoft", "Brush.Success", "online"),
            CloudLink.LinkState.Offline => ("Brush.WarningSoft", "Brush.Warning", "offline"),
            CloudLink.LinkState.Revoked => ("Brush.DangerSoft", "Brush.Danger", "revoked"),
            CloudLink.LinkState.Disabled => ("Brush.DangerSoft", "Brush.Danger", "disabled"),
            CloudLink.LinkState.Unpaired => ("Brush.Hover", "Brush.TextMuted", "not paired"),
            _ => ("Brush.WarningSoft", "Brush.Warning", "connecting…"),
        };
        StatePill.SetResourceReference(BackgroundProperty, bg);
        StatePillText.SetResourceReference(ForegroundProperty, fg);
        StatePillText.Text = _link.State is CloudLink.LinkState.Online && _link.RealtimeAuthed
            ? "online · realtime"
            : label;

        ShopLabel.Text = string.IsNullOrEmpty(_link.ShopName)
            ? ""
            : $"{_link.ShopName} · {_link.AgentName}";

        StripPrinter.Text = $"printer: {_printerOptions.CurrentValue.SelectedPrinter ?? "(default)"}";
        StripHeartbeat.Text = _link.LastHeartbeatAt is { } at
            ? $"heartbeat: {at:HH:mm:ss}"
            : "heartbeat: —";
        var jobs = _queue.ListAsync().GetAwaiter().GetResult();
        StripQueue.Text = $"queue: {jobs.Count}";
        PauseButton.Content = _processor.IsPaused ? "Resume printing" : "Pause printing";
    }
}
