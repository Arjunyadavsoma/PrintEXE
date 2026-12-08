namespace PrintShopCompanion.App.ViewModels;

using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Options;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Linking;

/// <summary>
/// Settings screen (Task 3-d repair). Every control on the page is REAL:
/// the three Application toggles are two-way bound to observable properties,
/// persist immediately via <see cref="OptionsWriter"/> (no Save button) and
/// apply instantly where the app can honour them; the Account section can
/// unlink this device (server-side revoke + local credential clear) and sign
/// out exactly the way <c>MainWindow.Logout_Click</c> does.
///
/// <para><b>DI reality (why AutoStartService/ThemeService are optional):</b>
/// neither service is registered in the container — App.xaml.cs registers
/// neither (its startup <c>GetRequiredService&lt;AutoStartService&gt;()</c> at
/// line ~588 is swallowed by its try/catch), so constructor-injecting them
/// would make <c>GetRequiredService&lt;SettingsViewModel&gt;()</c> throw and
/// the Settings page could never open. They are accepted as OPTIONAL
/// parameters (the MS DI container uses the default when a service is not
/// registered) and constructed from the shared <c>IOptionsMonitor</c> when
/// absent — both are stateless wrappers, so a local instance is functionally
/// identical to the singleton. If a later change registers them properly,
/// injection takes over automatically with no edit needed here.</para>
///
/// <para><b>Apply-vs-restart honesty (matches what the code actually does):</b>
/// <list type="bullet">
///   <item>Launch at startup — persisted AND applied immediately: the per-user
///   Startup shortcut is created/removed right away (AutoStartService), then
///   the end state is verified on disk.</item>
///   <item>Minimize to tray on close — persisted; <c>MainWindow.OnMainWindowClosing</c>
///   reads the LIVE options monitor when the window closes, so it takes effect
///   the NEXT window close — no restart needed.</item>
///   <item>Follow system theme — persisted AND applied immediately via
///   <see cref="ThemeService.Apply(bool, string?)"/> with the in-memory value
///   (the monitor reload is asynchronous and would race).</item>
/// </list></para>
/// </summary>
public partial class SettingsViewModel : ObservableObject
{
    private readonly IOptionsMonitor<AppOptions> _appOpts;
    private readonly IOptionsMonitor<PrinterOptions> _printerOpts;
    private readonly IOptionsMonitor<BackendOptions> _backendOpts;
    private readonly IPrintShopBackend _backend;
    private readonly IShopBackend _shopBackend;
    private readonly ICredentialStore _credentialStore;
    private readonly DeviceLinkState _linkState;
    private readonly LinkingService _linking;
    private readonly AutoStartService _autoStart;
    private readonly ThemeService _themeSvc;

    /// <summary>True while Load()/revert write properties programmatically —
    /// the On*Changed hooks must not re-apply.</summary>
    private bool _suppressApply;

    public SettingsViewModel(
        IOptionsMonitor<AppOptions> appOpts,
        IOptionsMonitor<PrinterOptions> printerOpts,
        IOptionsMonitor<BackendOptions> backendOpts,
        IPrintShopBackend backend,
        IShopBackend shopBackend,
        ICredentialStore credentialStore,
        DeviceLinkState linkState,
        LinkingService linking,
        // Optional: NOT registered in DI today (see class remarks).
        AutoStartService? autoStart = null,
        ThemeService? theme = null)
    {
        _appOpts = appOpts;
        _printerOpts = printerOpts;
        _backendOpts = backendOpts;
        _backend = backend;
        _shopBackend = shopBackend;
        _credentialStore = credentialStore;
        _linkState = linkState;
        _linking = linking;
        _autoStart = autoStart ?? new AutoStartService(appOpts);
        _themeSvc = theme ?? new ThemeService(appOpts);
        Load();
    }

    // ── Bound, toggleable settings (two-way from the checkboxes) ──

    [ObservableProperty]
    private bool _launchAtStartup;

    [ObservableProperty]
    private bool _minimizeToTray;

    [ObservableProperty]
    private bool _followSystemTheme;

    /// <summary>Fixed theme choice used when FollowSystemTheme is off. No UI
    /// picker exists yet — kept in sync with App:Theme, defaults to "system".</summary>
    [ObservableProperty]
    private string _theme = "system";

    // ── Busy / inline-error state (per row — the old page faked nothing, and
    //    failures must be visible exactly where they happened) ──

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isUnlinking;

    [ObservableProperty]
    private string? _autoStartError;

    [ObservableProperty]
    private string? _trayError;

    [ObservableProperty]
    private string? _themeError;

    [ObservableProperty]
    private string? _unlinkError;

    // ── Read-only facts ──

    [ObservableProperty]
    private string _shopName = "(not paired)";

    [ObservableProperty]
    private string _deviceId = "(not paired)";

    /// <summary>True when the backend holds a device registration — drives the
    /// honest Linked / Not linked pill (never fakes cloud reachability).</summary>
    [ObservableProperty]
    private bool _isDeviceLinked;

    /// <summary>Display version, e.g. "v0.4.3" — read from <see cref="AppVersion"/>,
    /// never hardcoded (the old page hardcoded "v0.4.3" and lied after updates).</summary>
    [ObservableProperty]
    private string _appVersionText = "";

    /// <summary>Backend base URL from options (Backend/PrintShop sections) —
    /// shown instead of a fake "Connected" pill.</summary>
    [ObservableProperty]
    private string _cloudUrl = "";

    [ObservableProperty]
    private string _renderer = "sumatra";

    [ObservableProperty]
    private string _selectedPrinter = "";

    /// <summary>Raised after a successful unlink + sign-out. The view
    /// subscribes and navigates to the login flow (the view owns
    /// INavigationService; the ViewModel stays navigation-free like its peers).</summary>
    public event Action? DeviceRevoked;

    private static string StartupShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Microsoft", "Windows", "Start Menu", "Programs", "Startup",
        "PrintShop Companion.lnk");

    private void Load()
    {
        _suppressApply = true;
        try
        {
            // Ground truth for "launch at startup" is the per-user Startup
            // shortcut AutoStartService manages — NOT the option. The app's
            // startup SyncFromOptions currently no-ops (the service is not in
            // DI), so the option alone could promise a launch that never got
            // registered. Showing the shortcut's real state keeps the page
            // honest; the first toggle self-heals any divergence.
            LaunchAtStartup = File.Exists(StartupShortcutPath);

            MinimizeToTray    = _appOpts.CurrentValue.MinimizeToTrayOnClose;
            FollowSystemTheme = _appOpts.CurrentValue.FollowSystemTheme;
            Theme             = _appOpts.CurrentValue.Theme;
            Renderer          = _printerOpts.CurrentValue.Renderer;
            SelectedPrinter   = _printerOpts.CurrentValue.SelectedPrinter ?? "(Windows default)";

            ShopName      = _backend.CurrentShop?.ShopName ?? "(not paired)";
            DeviceId      = _backend.CurrentDevice?.DeviceId ?? "(not paired)";
            IsDeviceLinked = _backend.CurrentDevice is not null;
            AppVersionText = AppVersion.Prefixed;
            CloudUrl       = _backendOpts.CurrentValue.BaseUrl ?? "https://printelyx.cc.cd";
        }
        finally
        {
            _suppressApply = false;
        }

        // Make the persisted theme real for THIS session too: nothing calls
        // ThemeService at app startup (App.xaml merges Light.xaml and leaves
        // it), so visiting Settings is where a saved dark/follow preference
        // first takes effect. Also arms the live follow-system watcher.
        try { _themeSvc.ApplyFromOptions(); } catch { /* theme must never crash Settings */ }
    }

    // ─────────────────── Toggle → persist + apply immediately ───────────────────

    partial void OnLaunchAtStartupChanged(bool value)
    {
        if (_suppressApply) return;
        _ = ApplyLaunchAtStartupAsync(value);
    }

    partial void OnMinimizeToTrayChanged(bool value)
    {
        if (_suppressApply) return;
        _ = ApplyMinimizeToTrayAsync(value);
    }

    partial void OnFollowSystemThemeChanged(bool value)
    {
        if (_suppressApply) return;
        ApplyFollowSystemTheme(value);
    }

    private async Task ApplyLaunchAtStartupAsync(bool desired)
    {
        IsBusy = true;
        AutoStartError = null;
        try
        {
            // 1) Persist to the per-user override file.
            OptionsWriter.Update("App:AutoStartWithWindows", desired ? "true" : "false");

            // 2) AutoStartService.SyncFromOptions acts on the OPTIONS MONITOR,
            //    which reloads the override file asynchronously (file watcher).
            //    Wait for the reload to land — syncing against a stale value
            //    would create/delete the opposite of what the user asked.
            var reflected = await WaitUntilOptionsReflectAsync(
                o => o.AutoStartWithWindows == desired, TimeSpan.FromSeconds(5));
            if (!reflected)
                throw new TimeoutException("the saved setting did not reload in time");

            // 3) Register/unregister the Startup shortcut (off the UI thread —
            //    shortcut creation shells out to PowerShell with a 5 s wait).
            //    The service reports its own outcome (helper started, exit
            //    code, timeout) — surface its sanitized error instead of
            //    swallowing it (item F).
            var sync = await Task.Run(() => _autoStart.SyncFromOptions());
            if (!sync.Success)
                throw new InvalidOperationException(sync.Error ?? "the Windows Startup shortcut was not updated");

            // 4) Belt-and-braces: verify the end state on disk — the helper
            //    could exit 0 while still failing to write the .lnk.
            if (File.Exists(StartupShortcutPath) != desired)
                throw new InvalidOperationException("the Windows Startup shortcut was not updated");
        }
        catch (Exception ex)
        {
            AutoStartError = $"Couldn't update the Windows startup shortcut ({ex.Message}). The switch was reverted.";
            RevertToggle(() => LaunchAtStartup = !desired, "App:AutoStartWithWindows", !desired);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ApplyMinimizeToTrayAsync(bool desired)
    {
        IsBusy = true;
        TrayError = null;
        try
        {
            OptionsWriter.Update("App:MinimizeToTrayOnClose", desired ? "true" : "false");
            // MainWindow reads the LIVE monitor in OnMainWindowClosing, so as
            // soon as the reload lands (usually well under a second) the new
            // behaviour applies to the very next window close — no restart.
            // A reload timeout is NOT an error here: the value is already on
            // disk and will be picked up.
            await WaitUntilOptionsReflectAsync(
                o => o.MinimizeToTrayOnClose == desired, TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            TrayError = $"Couldn't save the setting ({ex.Message}). The switch was reverted.";
            RevertToggle(() => MinimizeToTray = !desired, "App:MinimizeToTrayOnClose", !desired);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyFollowSystemTheme(bool desired)
    {
        IsBusy = true;
        ThemeError = null;
        try
        {
            OptionsWriter.Update("App:FollowSystemTheme", desired ? "true" : "false");
            // Apply NOW with the explicit in-memory decision — ThemeService.Apply
            // never reads the (still-reloading) monitor, so the swap is
            // deterministic and immediate.
            _themeSvc.Apply(desired, Theme);
        }
        catch (Exception ex)
        {
            ThemeError = $"Couldn't apply the theme ({ex.Message}). The switch was reverted.";
            RevertToggle(() => FollowSystemTheme = !desired, "App:FollowSystemTheme", !desired);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Revert a toggle visually without re-running its apply logic,
    /// and best-effort re-persist the reverted value so the file matches the
    /// real state again.</summary>
    private void RevertToggle(Action revert, string key, bool revertedValue)
    {
        _suppressApply = true;
        try
        {
            revert();
            try { OptionsWriter.Update(key, revertedValue ? "true" : "false"); } catch { }
        }
        finally
        {
            _suppressApply = false;
        }
    }

    /// <summary>Poll the options monitor until the async file-watcher reload
    /// reflects the just-saved value (bounded). Returns on the UI thread's
    /// synchronization context via awaited Task.Delays.</summary>
    private async Task<bool> WaitUntilOptionsReflectAsync(Func<AppOptions, bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate(_appOpts.CurrentValue)) return true;
            await Task.Delay(50);
        }
        return predicate(_appOpts.CurrentValue);
    }

    // ─────────────────── Unlink this device (real revoke) ───────────────────

    /// <summary>
    /// "Unlink this device": revokes the device SERVER-side first
    /// (<c>DELETE agents/{agentId}</c> via <see cref="LinkingService.UnlinkAsync"/>
    /// — the shopkeeper-session path; the local-only
    /// <see cref="IPrintShopBackend.RevokeDeviceAsync"/> alone would leave the
    /// row alive on the dashboard), clears this PC's device credential, then
    /// replicates <c>MainWindow.Logout_Click</c>: sign out and clear the
    /// persisted SESSION (keeping nothing device-related behind). The view
    /// navigates to Login on <see cref="DeviceRevoked"/>.
    /// </summary>
    [RelayCommand]
    private async Task RevokeDeviceAsync()
    {
        if (IsUnlinking) return;
        IsUnlinking = true;
        UnlinkError = null;
        try
        {
            // 1) Server-side revoke + persisted device-credential clear.
            //    UnlinkAsync needs the shopkeeper session (it authenticates
            //    the DELETE), so it MUST run before the sign-out below.
            var unlinked = await _linking.UnlinkAsync();
            if (!unlinked)
            {
                UnlinkError = "Couldn't revoke the device on the server — it may be unreachable. Try again in a moment.";
                return;
            }
        }
        catch (InvalidOperationException ex)
        {
            // EnsureAuthenticated: no shopkeeper session to authorise the DELETE.
            UnlinkError = $"{ex.Message} Sign in again first, then unlink.";
            return;
        }
        catch (Exception ex)
        {
            UnlinkError = "Unlink failed: " + ex.Message;
            return;
        }
        finally
        {
            // Always release the button — failure must leave the user able to retry.
            IsUnlinking = false;
        }

        // 2) Clear any residual in-memory / on-disk device credential the
        //    unlink above did not reach (HttpPrintShopBackend caches state).
        try { await _backend.RevokeDeviceAsync(); }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Unlink: local credential clear failed (non-fatal)"); }

        // 3) Replicate MainWindow.Logout_Click: end the session in memory and
        //    clear the persisted session from the DPAPI credential bundle.
        try
        {
            await _shopBackend.SignOutAsync();

            var creds = await _credentialStore.LoadAsync();
            var cleared = creds is null
                ? new PrintShopCompanion.Core.Models.StoredCredentials { Session = null }
                : creds with { Session = null };
            await _credentialStore.SaveAsync(cleared);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Unlink: clearing the persisted session failed (non-fatal)");
        }

        // 4) Reset the link-state machine and the visible facts.
        _linkState.Transition(DeviceLinkPhase.SignedOut, message: null);
        ShopName = "(not paired)";
        DeviceId = "(not paired)";
        IsDeviceLinked = false;

        DeviceRevoked?.Invoke();
    }
}

internal static class OptionsWriter
{
    /// <summary>
    /// Persists a dotted configuration key to the per-user override file
    /// (%AppData%\PrintShop\Companion\appsettings.Local.json) via
    /// LocalSettingsStore. The App/Worker configuration chain loads that file
    /// AFTER appsettings.json, so the override wins on the next startup.
    /// <para><b>Phase 0 audit fix:</b> the previous implementation wrote the
    /// values to a throwaway Utf8JsonWriter and then literally overwrote the
    /// file with "{}" — every settings save silently DISCARDED all overrides.
    /// It also targeted the install directory (not writable under Program
    /// Files). Both bugs are fixed by delegating to LocalSettingsStore.</para>
    /// </summary>
    public static void Update(string key, string value)
    {
        PrintShopCompanion.Infrastructure.Storage.LocalSettingsStore.Set(key, value);
    }
}
