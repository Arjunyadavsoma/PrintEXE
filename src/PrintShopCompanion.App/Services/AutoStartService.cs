namespace PrintShopCompanion.App.Services;

using System.Diagnostics;
using System.IO;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Options;

/// <summary>
/// Manages the per-user "Run on Windows startup" shortcut in the
/// <c>%AppData%\Microsoft\Windows\Start Menu\Programs\Startup</c> folder.
/// No admin elevation is required — this is a per-user shortcut, not a
/// per-machine Run-key change.
/// </summary>
public sealed class AutoStartService
{
    private readonly IOptionsMonitor<AppOptions> _options;

    public AutoStartService(IOptionsMonitor<AppOptions> options) => _options = options;

    /// <summary>
    /// Outcome of a startup-shortcut sync (item F): failures are VISIBLE to
    /// the caller — the Settings page shows the sanitized <see cref="Error"/>
    /// under the toggle — instead of being swallowed into Debug-only output
    /// where the shopkeeper never sees them.
    /// </summary>
    public sealed record AutoStartResult
    {
        public required bool Success { get; init; }

        /// <summary>Sanitized, user-safe failure reason — no paths, no raw exception details.</summary>
        public string? Error { get; init; }
    }

    public AutoStartResult SyncFromOptions()
    {
        try
        {
            var startupDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Windows", "Start Menu", "Programs", "Startup");
            Directory.CreateDirectory(startupDir);
            var shortcutPath = Path.Combine(startupDir, "PrintShop Companion.lnk");

            if (_options.CurrentValue.AutoStartWithWindows)
            {
                if (!CreateShortcut(shortcutPath, Environment.ProcessPath!, "auto", out var error))
                    return new AutoStartResult { Success = false, Error = error ?? "the Windows startup shortcut could not be created" };
            }
            else
            {
                if (File.Exists(shortcutPath)) File.Delete(shortcutPath);
            }
            return new AutoStartResult { Success = true };
        }
        catch (Exception)
        {
            // Sanitized on purpose: the result surfaces in the UI — never leak
            // exception details or filesystem paths to the shopkeeper.
            System.Diagnostics.Debug.WriteLine("AutoStart sync failed (unexpected exception)");
            return new AutoStartResult { Success = false, Error = "the Windows Startup folder could not be updated" };
        }
    }

    private static bool CreateShortcut(string path, string target, string args, out string? error)
    {
        // Uses the Windows Script Host (WSH) via ProcessStart to create the .lnk.
        // Production build uses IWshRuntimeLibrary directly via COM; for the first
        // delivery we shell out to PowerShell so we don't need the interop assembly.
        var script = $"""
            $s = (New-Object -ComObject WScript.Shell).CreateShortcut("{path}")
            $s.TargetPath = "{target}"
            $s.Arguments = "{args}"
            $s.WorkingDirectory = "{Path.GetDirectoryName(target)}"
            $s.WindowStyle = 7
            $s.Description = "PrintShop Companion"
            $s.Save()
            """;
        var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -Command \"{script.Replace("\"", "`\"")}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // Item F: check the helper's completion AND exit code, and treat a
        // timeout as failure (the shortcut's existence is then unknown — the
        // previous `Process.Start(psi)?.WaitForExit(5000)` ignored all three).
        using var process = Process.Start(psi);
        if (process is null)
        {
            error = "the shortcut helper (PowerShell) could not be started";
            return false;
        }
        if (!process.WaitForExit(5000))
        {
            // The helper hung: the shortcut state is unknown, so kill it and
            // report failure rather than assuming the .lnk was written.
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch { /* best-effort cleanup of the hung helper */ }
            error = "the shortcut helper did not finish in time";
            return false;
        }
        if (process.ExitCode != 0)
        {
            error = $"the shortcut helper exited with code {process.ExitCode}";
            return false;
        }
        error = null;
        return true;
    }
}
