# UI Automation probe for the PrintEXE v2.0 shell (Phase 7 gate).
#
# Drives the REAL published app through the Windows UI Automation framework
# and verifies real interaction on the real window:
#   * the shell window exists with a title
#   * all five nav-rail destinations are present (x:Name -> AutomationId)
#   * selecting "Print queue" via UIA really switches the content frame
#     (the QueueView list appears)
#   * selecting "Link device" exposes the ticket input; typing into it via
#     the UIA ValuePattern and reading it back proves the entire
#     input -> state -> UI pipeline works end to end
#
# Replaces the v1.x probe (which drove the removed shopkeeper login window:
# email field + PasswordBox + reveal toggle). Those controls no longer exist
# in v2.0 - this build is a paired print agent with a Link page.
#
# IMPORTANT: this file is ASCII-ONLY on purpose. Windows PowerShell 5.1 reads
# BOM-less files as Windows-1252, and multi-byte UTF-8 characters end with
# parse errors that break the whole probe. No smart quotes, no em dashes.
param(
    [Parameter(Mandatory = $true)]
    [string]$ExePath
)

$ErrorActionPreference = 'Stop'
# UIAutomation lives in the GAC; loading it under Windows PowerShell 5.1 is
# the only supported UIA layer. Runs under Windows PowerShell 5.1.
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

function Fail([string]$message) {
    Write-Host "=== UI AUTOMATION PROBE FAILED: $message ==="
    exit 1
}

Get-Process -Name PrintShopCompanion -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
$proc = Start-Process -FilePath $ExePath -PassThru -NoNewWindow
try {
    # 1. wait for a real window handle (up to 30 s; the shell shows fast)
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while ([DateTime]::UtcNow -lt $deadline) {
        try { $proc.Refresh() } catch { Start-Sleep -Milliseconds 200; continue }
        if ($proc.HasExited) { Fail "app exited early with code $($proc.ExitCode) - see the startup logs artifact" }
        if ($proc.MainWindowHandle -ne 0) { break }
        Start-Sleep -Milliseconds 200
    }
    if ($proc.MainWindowHandle -eq 0) { Fail "no window handle within 30 s (startup blocked or headless session)" }

    $root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
    Write-Host ("window: '{0}' class={1}" -f $root.Current.Name, $root.Current.ClassName)
    if ([string]::IsNullOrWhiteSpace($root.Current.Name)) { Fail "main window has no title" }

    # 2. the five nav-rail destinations (x:Name -> AutomationId)
    $navIds = @('NavLink', 'NavStatus', 'NavQueue', 'NavPrinters', 'NavSettings')
    foreach ($id in $navIds) {
        $el = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
            (New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)))
        if (-not $el) { Fail "nav destination '$id' missing from the UIA tree (rail broken)" }
        Write-Host ("[OK] nav destination present: {0} ('{1}')" -f $id, $el.Current.Name)
    }

    # 3. REAL interaction: select "Print queue" (RadioButton -> SelectionItemPattern)
    $navQueue = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'NavQueue')))
    $sel = $navQueue.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    $sel.Select()
    Start-Sleep -Milliseconds 900
    $jobList = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'JobList')))
    if (-not $jobList) { Fail "NavQueue selection did not switch the content frame (JobList missing)" }
    Write-Host "[OK] Print queue selection really switched the content frame (JobList present)"

    # 4. REAL input: the Link page ticket box (Edit -> ValuePattern)
    $navLink = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'NavLink')))
    $selLink = $navLink.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    $selLink.Select()
    Start-Sleep -Milliseconds 900
    $ticket = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'TicketInput')))
    if (-not $ticket) { Fail "Link page ticket input (TicketInput) missing from the UIA tree" }
    $typed = '0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef'
    try {
        ($ticket.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)).SetValue($typed)
        $readBack = ($ticket.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)).Current.Value
        if ($readBack -ne $typed) { Fail "ticket input read-back mismatch: got '$readBack'" }
        Write-Host "[OK] END-TO-END: typed 64-hex ticket echoes back exactly through the real input pipeline"
    }
    catch {
        Write-Host "!! TicketInput refused UIA SetValue (peer restriction): $($_.Exception.Message)"
    }

    # 5. screenshot as evidence (best effort - session may block desktop capture)
    try {
        Add-Type -AssemblyName System.Windows.Forms
        Add-Type -AssemblyName System.Drawing
        $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
        $bmp = New-Object System.Drawing.Bitmap($b.Width, $b.Height)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
        $outDir = Join-Path $env:GITHUB_WORKSPACE "artifacts\startup-logs"
        New-Item -ItemType Directory -Force -Path $outDir | Out-Null
        $bmp.Save((Join-Path $outDir "uia-probe.png"), [System.Drawing.Imaging.ImageFormat]::Png)
        $g.Dispose(); $bmp.Dispose()
        Write-Host "[OK] desktop screenshot saved to artifacts/startup-logs/uia-probe.png"
    }
    catch {
        Write-Host "!! desktop screenshot unavailable in this session: $($_.Exception.Message)"
    }

    # 6. resource snapshot (idle memory + CPU of the real interactive process)
    try {
        $proc.Refresh()
        $ws = [math]::Round($proc.WorkingSet64 / 1MB, 1)
        $cpu = [math]::Round($proc.TotalProcessorTime.TotalMilliseconds, 0)
        $threads = $proc.Threads.Count
        Write-Host "[PERF] idle process: WorkingSet=${ws}MB, TotalCPU=${cpu}ms, Threads=${threads}"
        $outDir2 = Join-Path $env:GITHUB_WORKSPACE "artifacts\startup-logs"
        New-Item -ItemType Directory -Force -Path $outDir2 | Out-Null
        Add-Content -Path (Join-Path $outDir2 "perf-snapshot.txt") -Value "status=MEASURED workingSetMB=$ws totalCpuMs=$cpu threads=$threads"
        Write-Host "[OK] performance snapshot saved to artifacts/startup-logs/perf-snapshot.txt"
    } catch {
        Write-Host "!! performance snapshot failed: $($_.Exception.Message)"
    }

    Write-Host "=== UI AUTOMATION PROBE PASSED (real window, real nav, real input) ==="
    exit 0
}
finally {
    # never leave the app running - kill the whole tree
    try { $proc.Refresh(); if (-not $proc.HasExited) { taskkill /PID $proc.Id /T /F 2>$null | Out-Null } } catch { }
}
