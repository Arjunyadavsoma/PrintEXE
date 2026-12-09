namespace PrintShopCompanion.App.Services;

using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

/// <summary>
/// Light/Dark/System theme of the v2.0 shell. Swaps the palette dictionary
/// at runtime and follows the Windows app theme when the preference is
/// "system" (dark title bar included, via the immersive DWM API).
/// </summary>
public sealed class ThemeService
{
    public const string Light = "light";
    public const string Dark = "dark";
    public const string System = "system";

    private const int DwmwaUseImmersiveDarkMode = 20;

    private string _preference = System;
    private Window? _window;

    public event Action? ThemeChanged;

    public string Preference
    {
        get => _preference;
        set
        {
            _preference = value;
            Apply();
        }
    }

    public void Attach(Window window)
    {
        _window = window;
        // Follow the OS theme while the preference is "system".
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        Apply();
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General && _preference == System)
            Apply();
    }

    public void Apply()
    {
        var effective = _preference switch
        {
            Light => Light,
            Dark => Dark,
            _ => SystemUsesDark() ? Dark : Light,
        };

        var dictionaries = Application.Current.Resources.MergedDictionaries;
        var light = new Uri("Themes/Theme.Light.xaml", UriKind.Relative);
        var dark = new Uri("Themes/Theme.Dark.xaml", UriKind.Relative);
        // Remove any existing palette, then append the effective one LAST so
        // its DynamicResource lookups win.
        foreach (var uri in new[] { light, dark })
        {
            var existing = dictionaries.FirstOrDefault(d =>
                d.Source is not null && d.Source.OriginalString.EndsWith(
                    uri.OriginalString, StringComparison.Ordinal));
            if (existing is not null) dictionaries.Remove(existing);
        }
        dictionaries.Add(new ResourceDictionary { Source = effective == Dark ? dark : light });

        if (_window is not null)
        {
            var hwnd = new WindowInteropHelper(_window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                var darkFlag = effective == Dark ? 1 : 0;
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkFlag, sizeof(int));
            }
        }
        ThemeChanged?.Invoke();
    }

    private static bool SystemUsesDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int useLight)
                return useLight == 0;
            return false;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
