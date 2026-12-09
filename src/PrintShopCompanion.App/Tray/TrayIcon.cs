namespace PrintShopCompanion.App.Tray;

using System.IO;
using System.Windows;
using System.Windows.Controls;
using H.NotifyIcon;
using PrintShopCompanion.Infrastructure.Connection;
using PrintShopCompanion.Infrastructure.Queue;

/// <summary>
/// Fresh v2.0 tray icon (replaces the legacy TrayIcon.cs): presence in the
/// notification area with a context menu (Open / Pause / Resume / Exit),
/// a balloon when the cloud connection state changes, and hide-to-tray on
/// close when the shopkeeper chose MinimizeToTrayOnClose.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private TaskbarIcon? _icon;
    private Window? _window;
    private CloudLink? _link;
    private JobProcessor? _processor;
    private MenuItem? _pauseItem;
    private CloudLink.LinkState _lastState = CloudLink.LinkState.Unpaired;

    public void Attach(Window window, CloudLink link, JobProcessor processor)
    {
        _window = window;
        _link = link;
        _processor = processor;
        _link.StateChanged += OnStateChanged;

        _icon = new TaskbarIcon
        {
            ToolTipText = "PrintEXE",
            Visibility = Visibility.Visible,
        };
        try
        {
            // The .ico ships next to the app (csproj None item) — load it
            // directly; no resource plumbing.
            var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Icons", "app.ico");
            if (File.Exists(icoPath))
                _icon.IconSource = new System.Windows.Media.Imaging.BitmapImage(new Uri(icoPath));
        }
        catch { /* the tray shows the default icon; never fatal */ }

        var menu = new ContextMenu();
        var open = new MenuItem { Header = "Open PrintEXE" };
        open.Click += (_, _) => ShowWindow();
        _pauseItem = new MenuItem { Header = "Pause printing" };
        _pauseItem.Click += async (_, _) => await TogglePauseAsync();
        var exit = new MenuItem { Header = "Exit" };
        exit.Click += (_, _) =>
        {
            if (_window is not null) _window.Close(); // ShutdownMode=OnMainWindowClose
        };
        menu.Items.Add(open);
        menu.Items.Add(_pauseItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(exit);
        _icon.ContextMenu = menu;
        _icon.TrayLeftMouseUp += (_, _) => ShowWindow();

        // When the window is closed to tray, keep the app alive.
        _window.Closing += (_, args) =>
        {
            if (_toTrayOnClose)
            {
                args.Cancel = true;
                _window.Hide();
            }
        };
    }

    private volatile bool _toTrayOnClose;

    /// <summary>Called by the shell when the close behavior preference changes.</summary>
    public void SetCloseToTray(bool enabled) => _toTrayOnClose = enabled;

    private void OnStateChanged(CloudLink.LinkState state)
    {
        if (state == _lastState) return;
        _lastState = state;
        var (title, message) = state switch
        {
            CloudLink.LinkState.Online => ("PrintEXE is online", "Connected to the shop backend — heartbeat healthy."),
            CloudLink.LinkState.Offline => ("PrintEXE is offline", "The backend is unreachable; jobs and commands retry in the background."),
            CloudLink.LinkState.Revoked => ("Device revoked", "This device was revoked on the web dashboard. Re-pair it there."),
            CloudLink.LinkState.Disabled => ("Device disabled", "A shopkeeper disabled this device on the web dashboard."),
            _ => (null, null),
        };
        if (title is null || _icon is null) return;
        try
        {
            // H.NotifyIcon exposes ShowNotification (Win32 NOTIFYICONDATA balloon API).
            _icon.ShowNotification(title, message!);
        }
        catch { /* balloon is best-effort; some shells refuse it */ }
    }

    private void ShowWindow()
    {
        if (_window is null) return;
        _window.Show();
        _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private async Task TogglePauseAsync()
    {
        if (_processor is null || _pauseItem is null) return;
        if (_processor.IsPaused)
        {
            await _processor.ResumeAsync();
            _pauseItem.Header = "Pause printing";
        }
        else
        {
            await _processor.PauseAsync();
            _pauseItem.Header = "Resume printing";
        }
    }

    public void Dispose()
    {
        if (_link is not null) _link.StateChanged -= OnStateChanged;
        _icon?.Dispose();
    }
}
