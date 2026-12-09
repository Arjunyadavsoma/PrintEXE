namespace PrintShopCompanion.App.ViewModels;

using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Options;
using PrintShopCompanion.App.Services;
using Microsoft.Extensions.DependencyInjection;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Connection;
using PrintShopCompanion.Infrastructure.Diagnostics;
using PrintShopCompanion.Infrastructure.Storage;

/// <summary>
/// Settings page: theme, auto-start (PR #6 — the visible result feeds this
/// view), minimize-to-tray, diagnostics + log folder, update check, unpair.
/// All preferences persist immediately to appsettings.Local.json.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly IOptionsMonitor<AppOptions> _appOptions;
    private readonly ThemeService _theme;
    private readonly CloudLink _link;
    private readonly DiagnosticsService _diagnostics;
    private readonly IUpdateService _updates;

    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string? _autoStartError;
    [ObservableProperty] private string? _updateMessage;
    [ObservableProperty] private string? _diagnosticsMessage;

    public SettingsViewModel(
        IOptionsMonitor<AppOptions> appOptions,
        ThemeService theme,
        CloudLink link,
        DiagnosticsService diagnostics,
        IUpdateService updates)
    {
        _appOptions = appOptions;
        _theme = theme;
        _link = link;
        _diagnostics = diagnostics;
        _updates = updates;
        _updates.StateChanged += state => UpdateMessage = state switch
        {
            UpdateState.Available => "A new version is available.",
            UpdateState.Downloading or UpdateState.Verifying or UpdateState.Extracting => "Downloading update…",
            UpdateState.Installing or UpdateState.Restarting => "Installing update — the app restarts shortly.",
            UpdateState.UpToDate => "You are up to date.",
            UpdateState.Failed => "Update failed — check the logs.",
            _ => UpdateMessage,
        };
    }

    public string BackendUrl => CurrentBackend()?.BaseUrl ?? "(not configured)";
    public string Version => AppVersion.Short;

    private static BackendOptions? CurrentBackend() =>
        App.Services.GetService<Microsoft.Extensions.Options.IOptionsMonitor<BackendOptions>>()?.CurrentValue;

    // ─── theme ────────────────────────────────────────────────────────────

    public string ThemePreference
    {
        get => _appOptions.CurrentValue.Theme ?? ThemeService.System;
        set
        {
            LocalSettingsStore.Set("App:Theme", value);
            _theme.Preference = value;
            OnPropertyChanged();
        }
    }

    public bool AutoStartWithWindows
    {
        get => _appOptions.CurrentValue.AutoStartWithWindows;
        set
        {
            LocalSettingsStore.Set("App:AutoStartWithWindows", value ? "true" : "false");
            OnPropertyChanged();
            ApplyAutoStart();
        }
    }

    public bool MinimizeToTrayOnClose
    {
        get => _appOptions.CurrentValue.MinimizeToTrayOnClose;
        set
        {
            LocalSettingsStore.Set("App:MinimizeToTrayOnClose", value ? "true" : "false");
            OnPropertyChanged();
            App.Services.GetRequiredService<Tray.TrayIcon>().SetCloseToTray(value);
        }
    }

    /// <summary>Runs the PR #6 honest sync and surfaces its sanitized error here.</summary>
    public void ApplyAutoStart()
    {
        var autoStart = App.Services.GetService<AutoStartService>();
        if (autoStart is null) return;
        var result = autoStart.SyncFromOptions();
        AutoStartError = result.Success ? null : $"Auto-start could not be applied: {result.Error}";
    }

    // ─── diagnostics / update / unpair ────────────────────────────────────

    public async Task CollectDiagnosticsAsync()
    {
        if (Busy) return;
        Busy = true;
        try
        {
            var snapshot = await _diagnostics.CollectAsync();
            DiagnosticsMessage = snapshot.Errors.Count > 0
                ? $"Snapshot collected with {snapshot.Errors.Count} warning(s) — see the log folder."
                : "Snapshot collected — see the log folder.";
        }
        catch (Exception ex)
        {
            DiagnosticsMessage = $"Diagnostics failed: {ex.Message}";
        }
        finally { Busy = false; }
    }

    public async Task CheckUpdatesAsync()
    {
        if (Busy) return;
        Busy = true;
        UpdateMessage = "Checking…";
        try
        {
            var found = await _updates.CheckForUpdatesAsync();
            UpdateMessage = found ? "A newer version is available." : "You are up to date.";
        }
        catch (Exception ex)
        {
            UpdateMessage = $"Update check failed: {ex.Message}";
        }
        finally { Busy = false; }
    }

    public async Task UnpairAsync()
    {
        if (Busy) return;
        Busy = true;
        try
        {
            await App.Services.GetRequiredService<PairingService>().UnpairLocalAsync();
        }
        finally { Busy = false; }
    }

    public void OpenLogsFolder() => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
    {
        FileName = Infrastructure.Diagnostics.SystemDiagnostics.CompanionLogDir(),
        UseShellExecute = true,
    });
}
