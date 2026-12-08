namespace PrintShopCompanion.App.Services;

using System.Windows;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Options;

public sealed class ThemeService
{
    private readonly IOptionsMonitor<AppOptions> _options;

    // ── System-theme watcher (static: ONE subscription per process) ──
    // ThemeService is not registered in the DI container (see the Settings
    // page repair), so SettingsViewModel may construct instances directly.
    // Several instances each subscribing to the STATIC SystemEvents event
    // would pile up handlers; instead the first instance arms the watcher
    // exactly once. Every instance receives the SAME IOptionsMonitor
    // singleton from DI, so the captured monitor is process-wide state.
    private static readonly object WatcherGate = new();
    private static bool _watcherArmed;
    private static IOptionsMonitor<AppOptions>? _watchedOptions;

    public ThemeService(IOptionsMonitor<AppOptions> options)
    {
        _options = options;
        ArmSystemThemeWatcher();
    }

    /// <summary>Applies the theme currently described by the bound options.</summary>
    public void ApplyFromOptions()
        => Apply(_options.CurrentValue.FollowSystemTheme, _options.CurrentValue.Theme);

    /// <summary>
    /// Applies an EXPLICIT theme decision immediately. The Settings page calls
    /// this with the just-toggled in-memory value because <c>IOptionsMonitor</c>
    /// reloads the per-user override file asynchronously (file watcher) — a
    /// monitor read immediately after <c>LocalSettingsStore.Set</c> can still
    /// return the PREVIOUS value, which would visibly apply the wrong theme.
    /// <para>
    /// <paramref name="theme"/> is only consulted when
    /// <paramref name="followSystemTheme"/> is false; null falls back to the
    /// bound <c>App:Theme</c> option. A <c>"system"</c> value (the default)
    /// resolves to light, matching the previous behaviour.
    /// </para>
    /// </summary>
    public void Apply(bool followSystemTheme, string? theme = null)
    {
        var effective = followSystemTheme
            ? (IsSystemThemeDark() ? "dark" : "light")
            : (theme ?? _options.CurrentValue.Theme);
        SwapThemeDictionary(effective == "dark");
    }

    /// <summary>
    /// Windows personalization: <c>HKCU\Software\Microsoft\Windows\CurrentVersion\
    /// Themes\Personalize\AppsUseLightTheme</c> (REG_DWORD; 0 = dark mode).
    /// Returns false (light) when the key is missing or unreadable — e.g. on
    /// Windows Server — which matches the WPF default palette that Light.xaml
    /// mirrors.
    /// </summary>
    internal static bool IsSystemThemeDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int appsUseLight)
                return appsUseLight == 0;
        }
        catch { /* registry unavailable — assume light */ }
        return false;
    }

    /// <summary>Swap the merged Light.xaml/Dark.xaml dictionary in place.</summary>
    private static void SwapThemeDictionary(bool isDark)
    {
        var app = Application.Current;
        if (app == null) return;
        try
        {
            // Swap ONLY the theme dictionary, matched by its Source. The old
            // implementation replaced MergedDictionaries[0] — which is
            // Tokens.xaml, the entire design system — nuking every token the
            // component styles reference. It also left Dark.xaml permanently
            // merged after Light.xaml, so duplicate keys resolved to the DARK
            // values even in light mode.
            var target = new Uri(
                $"pack://application:,,,/PrintShopCompanion.App;component/Themes/{(isDark ? "Dark" : "Light")}.xaml");

            var dicts = app.Resources.MergedDictionaries;
            for (var i = 0; i < dicts.Count; i++)
            {
                var src = dicts[i].Source;
                if (src is not null &&
                    (src.OriginalString.EndsWith("Light.xaml", StringComparison.OrdinalIgnoreCase)
                     || src.OriginalString.EndsWith("Dark.xaml", StringComparison.OrdinalIgnoreCase)))
                {
                    dicts[i] = new ResourceDictionary { Source = target };
                    return;
                }
            }

            // No theme dictionary found (unexpected) — append rather than
            // clobber the token dictionaries.
            dicts.Add(new ResourceDictionary { Source = target });
        }
        catch { }
    }

    /// <summary>Subscribe the process-wide Windows-preference watcher once.</summary>
    private void ArmSystemThemeWatcher()
    {
        lock (WatcherGate)
        {
            if (_watcherArmed) return;
            _watcherArmed = true;
            _watchedOptions ??= _options;
        }
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
    }

    private static void OnSystemPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        // Windows raises General for theme (light/dark) flips. Only react when
        // the app is configured to follow the system — a fixed theme must not
        // flicker when the OS changes.
        if (e.Category != Microsoft.Win32.UserPreferenceCategory.General) return;
        var options = _watchedOptions;
        var app = Application.Current;
        if (options is null || app is null) return;
        try
        {
            if (app.Dispatcher.CheckAccess()) ApplyFromMonitor(options);
            else app.Dispatcher.Invoke(() => ApplyFromMonitor(options));
        }
        catch { /* a theme swap must never crash the app */ }
    }

    private static void ApplyFromMonitor(IOptionsMonitor<AppOptions> options)
    {
        if (!options.CurrentValue.FollowSystemTheme) return;
        SwapThemeDictionary(IsSystemThemeDark());
    }
}
