namespace PrintShopCompanion.App.ViewModels;

using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Options;

/// <summary>
/// Help &amp; Support page (nav key "Help", sidebar "Help & Support").
/// Everything here is REAL content matched to this codebase — the getting-
/// started steps describe the actual pairing flow (web dashboard → Devices →
/// Add Computer → 5-minute single-use ticket), the troubleshooting entries
/// mirror docs/PRINTEXE_TROUBLESHOOTING.md, and every link/button works.
///
/// <para>Facts are read live where they exist: the app version comes from
/// <see cref="AppVersion"/> (never hardcoded — the old Settings page taught us
/// that lesson), the device id from the same backend source Diagnostics uses
/// (<see cref="IPrintShopBackend.CurrentDevice"/>), and the web-app URL from
/// the bound <see cref="BackendOptions"/> (Backend/PrintShop sections).</para>
///
/// <para>Static content, no loading states — one status line reports the
/// result of the copy/open actions.</para>
/// </summary>
public partial class HelpViewModel : ObservableObject
{
    // GitHub repository — matches Directory.Build.props RepositoryUrl and the
    // manual-download URLs shown by MainWindow's update failure dialog.
    public const string GitHubIssuesUrl = "https://github.com/Arjunyadavsoma/PrintEXE/issues";
    public const string DocsUrl = "https://github.com/Arjunyadavsoma/PrintEXE/tree/main/docs";
    public const string ReleasesUrl = "https://github.com/Arjunyadavsoma/PrintEXE/releases/latest";

    private readonly IPrintShopBackend _backend;
    private readonly IOptionsMonitor<BackendOptions> _backendOpts;

    /// <summary>Result of the last open/copy action (never a dead end).</summary>
    [ObservableProperty]
    private string _statusMessage = "";

    public HelpViewModel(
        IPrintShopBackend backend,
        IOptionsMonitor<BackendOptions> backendOpts)
    {
        _backend = backend;
        _backendOpts = backendOpts;
    }

    // ── Live facts (same sources as Settings/Diagnostics — never faked) ──

    /// <summary>Display version, e.g. "v0.4.3", from the assembly.</summary>
    public string AppVersionDisplay => AppVersion.Prefixed;

    /// <summary>Printelyx web app base URL from the configuration chain.</summary>
    public string WebAppUrl => _backendOpts.CurrentValue.BaseUrl ?? "https://printelyx.cc.cd";

    /// <summary>Full device id (mono font), or "(not paired)".</summary>
    public string DeviceId => _backend.CurrentDevice?.DeviceId ?? "(not paired)";

    /// <summary>Paired shop name, or "(not paired)".</summary>
    public string ShopName => _backend.CurrentShop?.ShopName ?? "(not paired)";

    // ── Link buttons (Process.Start + UseShellExecute — the OS default browser) ──

    [RelayCommand]
    private void OpenGitHubIssues() => OpenLink(GitHubIssuesUrl);

    [RelayCommand]
    private void OpenDocs() => OpenLink(DocsUrl);

    [RelayCommand]
    private void OpenWebApp() => OpenLink(WebAppUrl);

    [RelayCommand]
    private void OpenReleases() => OpenLink(ReleasesUrl);

    private void OpenLink(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            StatusMessage = $"Opened {url}";
        }
        catch (Exception ex)
        {
            // UseShellExecute "open" can fail (no default browser, OS policy);
            // never leave the click silently dead.
            StatusMessage = $"Couldn't open {url} — {ex.Message}";
        }
    }

    // ── Copy diagnostics summary ──

    /// <summary>
    /// Copies a compact, secret-free summary for support hand-off: app
    /// version, OS, device id, shop name, backend URL. No tokens, no document
    /// content (the full bundle remains Diagnostics → Export).
    /// </summary>
    [RelayCommand]
    private void CopyDiagnosticsSummary()
    {
        var summary = string.Join(Environment.NewLine,
            $"PrintShop Companion {AppVersion.Prefixed}",
            $"OS: {Environment.OSVersion.VersionString}",
            $"Device: {DeviceId}",
            $"Shop: {ShopName}",
            $"Backend: {WebAppUrl}");
        try
        {
            // SetDataObject(copy: true) retries the clipboard internally —
            // SetText throws when another process briefly holds the clipboard.
            System.Windows.Clipboard.SetDataObject(summary, true);
            StatusMessage = "Diagnostics summary copied to the clipboard.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Couldn't copy to the clipboard — {ex.Message}";
        }
    }
}
