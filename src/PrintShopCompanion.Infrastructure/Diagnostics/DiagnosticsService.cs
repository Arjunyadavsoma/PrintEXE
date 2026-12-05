namespace PrintShopCompanion.Infrastructure.Diagnostics;

using System.IO.Compression;
using System.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Queue;
using PrintShopCompanion.Infrastructure.Storage;
using PrintShopCompanion.Core.Services;

/// <summary>
/// Aggregates the agent's health into one model for the Diagnostics screen
/// and produces the one-shot diagnostics export (decision D-07; patterns from
/// QZ Tray's "Zip logs to Desktop" and PaperCut's collect-logs-for-support).
///
/// <para>Platform-neutral: everything here compiles and runs on any OS so the
/// aggregation logic is unit-tested. Windows-only specifics (printer probing)
/// are optional — the service tolerates a missing <see cref="IPrinterService"/>
/// (the neutral build registers none).</para>
///
/// <para>Privacy: the export contains NO document content — only structural
/// state, queue counts, redacted settings names and log files. The redactor
/// (decision D-06) is wired into the log pipeline itself, so log files in the
/// bundle are already scrubbed.</para>
///
/// <para><b>v1.0.2 (incident 2026-12-01) — INDEPENDENT checks.</b> The old
/// implementation conflated everything into one heartbeat call: a 401
/// rejection (the backend ANSWERING!) was reported as "Reachable: False",
/// and "Token valid" showed local credential PRESENCE, not backend validity.
/// The new model separates: (1) network reachability — an answer at ANY HTTP
/// status proves DNS+TCP+TLS+server, only transport failures are
/// "unreachable"; (2) authentication — did the backend ACCEPT the credential;
/// (3) registration — is there a server-confirmed device identity; each with
/// its own timestamp and, for auth, the backend's stable error code.</para>
/// </summary>
public sealed class DiagnosticsService
{
    private readonly IOptionsMonitor<BackendOptions> _backendOpts;
    private readonly IPrintShopBackend _backend;
    private readonly IJobQueue _queue;
    private readonly IQueueDiagnostics? _queueStats;
    private readonly IQueueController? _queueController;
    private readonly IPrinterService? _printers;
    private readonly LocalStorageLayout _layout;
    private readonly ILogger<DiagnosticsService> _logger;
    private readonly DatabaseRecoveryState? _recovery;
    private readonly ShopDataStore? _store;

    /// <summary>When this service last saw a successful heartbeat (its own check or a prior one).</summary>
    private DateTimeOffset? _lastSuccessfulHeartbeatUtc;

    public DiagnosticsService(
        IOptionsMonitor<BackendOptions> backendOpts,
        IPrintShopBackend backend,
        IJobQueue queue,
        LocalStorageLayout layout,
        ILogger<DiagnosticsService> logger,
        IQueueDiagnostics? queueStats = null,
        IQueueController? queueController = null,
        IPrinterService? printers = null,
        DatabaseRecoveryState? recovery = null,
        ShopDataStore? store = null)
    {
        _backendOpts = backendOpts;
        _backend = backend;
        _queue = queue;
        _layout = layout;
        _logger = logger;
        _queueStats = queueStats;
        _queueController = queueController;
        _printers = printers;
        _store = store;
        // Phase 9: recovery state is DI-optional so unit tests can construct
        // this service without a queue; production gets the DI singleton.
        _recovery = recovery ?? (queue as SqliteJobQueue)?.RecoveryState;
    }

    /// <summary>Collect the current health snapshot. Never throws — every check degrades to an error entry.</summary>
    public async Task<DiagnosticsSnapshot> CollectAsync(CancellationToken ct = default)
    {
        var snap = new DiagnosticsSnapshot { CollectedAt = DateTimeOffset.UtcNow };
        await CollectCloudAsync(snap, ct);
        snap.BaseUrl = _backendOpts.CurrentValue.BaseUrl;

        // Last-known pairing identity (non-secret) — WHO this machine was
        // paired as, even while the current credential is rejected. The
        // incident's screenshot showed empty Device ID / Shop ID with no way
        // to tell which shop the dead credential belonged to.
        snap.LastKnownPairing = DevicePairingMetadataStore.Load(_layout);

        // Phase 8 (device-auth incident 2026-12-01): sync observability from
        // the shared store — snapshot order count, last successful sync,
        // realtime/poll state, last error category. Non-secret identifiers
        // only; never tokens or documents.
        try
        {
            if (_store is not null)
            {
                snap.SnapshotOrderCount = _store.Orders.Count;
                snap.LastSuccessfulSyncUtc = _store.LastSync == DateTimeOffset.MinValue ? null : _store.LastSync;
                snap.LastSyncErrorCategory = _store.LastSyncError;
                snap.RealtimeState = _store.RealtimeConnected ? "connected" : "disconnected";
                snap.RestPollResult = _store.Online ? "ok" : "failed";
            }
        }
        catch (Exception ex)
        {
            snap.Errors.Add("Sync observability collection failed: " + ex.Message);
        }

        // Phase 9 (Stage 6): database recovery observability — health, last
        // recovery, error classification, retry counts. Never includes key
        // material, tokens or document contents.
        if (_recovery is not null)
        {
            snap.QueueHealth = _recovery.QueueHealth;
            snap.RecoveryStatus = _recovery.Status;
            snap.RecoveryCount = _recovery.RecoveryCount;
            snap.LastRecoveryUtc = _recovery.LastRecoveryUtc;
            snap.LastHealthyUtc = _recovery.LastHealthyUtc;
            snap.LastFailureClass = _recovery.LastFailureClass.ToString();
            snap.LastQuarantinedPath = _recovery.LastQuarantinedPath;
            snap.LastRecoverableJobs = _recovery.LastRecoverableJobs;
            snap.ConsecutiveDbFailures = _recovery.ConsecutiveFailures;
            snap.RecentRecoveryEvents = _recovery.RecentEntries()
                .Select(e => $"{e.Utc} [{e.FailureClass}] {e.Action} → {e.Outcome} (recoverable jobs: {e.RecoverableJobs?.ToString() ?? "unknown"})")
                .ToList();
            if (_recovery.Status is not RecoveryStatus.Healthy)
                snap.Errors.Add($"Queue health: {_recovery.QueueHealth} (last failure class: {_recovery.LastFailureClass})");
        }

        // Database health (integrity via the queue's own open path).
        try
        {
            if (_queueStats is not null)
            {
                snap.QueueCounts = await _queueStats.GetCountsByStatusAsync(ct);
                snap.LastSuccessfulPrintAt = await _queueStats.GetLastPrintedAtAsync(ct);
                snap.DatabaseHealthy = true;
            }
            else
            {
                snap.DatabaseHealthy = true; // counts unavailable, DB opened fine implicitly
            }
            snap.QueueDbPath = _layout.QueueDbPath;
        }
        catch (Exception ex)
        {
            snap.DatabaseHealthy = false;
            snap.Errors.Add("Queue database: " + ex.Message);
        }

        // Queue worker state.
        snap.QueuePaused = _queueController?.IsPaused;

        // Printer health (Windows only; absent on the neutral build).
        try
        {
            if (_printers is not null)
            {
                var printers = _printers.DiscoverPrinters();
                snap.PrinterCount = printers.Count;
                snap.SelectedPrinter = printers.FirstOrDefault(p => p.IsSelected)?.FullName
                    ?? printers.FirstOrDefault(p => p.IsDefault)?.FullName;
                snap.PrinterIssues = printers
                    .Where(p => p.IsOffline)
                    .Select(p => p.FullName + " (offline)")
                    .ToList();
            }
            else
            {
                snap.PrinterIssues.Add("Printer service unavailable on this build");
            }
        }
        catch (Exception ex)
        {
            snap.Errors.Add("Printer discovery failed: " + ex.Message);
        }

        // Disk space on the data volume.
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_layout.QueueDbPath)) ?? "/");
            snap.FreeDiskBytes = drive.IsReady ? drive.AvailableFreeSpace : null;
            if (snap.FreeDiskBytes is < 256 * 1024 * 1024)
                snap.Errors.Add("Low disk space (< 256 MB) — the queue refuses new downloads below this threshold");

            // v0.7.17: computed advice (rules live on the snapshot type, tested pure).
            snap.Recommendations = DiagnosticsSnapshot.ComputeRecommendations(
                snap.CloudReachable, snap.TokenValid, snap.DeviceRegistered, snap.DatabaseHealthy,
                snap.PrinterCount,
                hasDefaultPrinter: snap.PrinterIssues.All(i => !i.Contains("default", StringComparison.OrdinalIgnoreCase)) && snap.PrinterCount > 0,
                selectedPrinterOffline: snap.PrinterIssues.Any(i => i.Contains("offline", StringComparison.OrdinalIgnoreCase)),
                failedJobs: snap.QueueCounts.TryGetValue(JobStatus.Failed, out var failed) ? failed : 0);

            // v1.0.2: recovery advice keyed on the backend's stable auth code —
            // a generic "retry" must never be offered for permanent
            // authorization failures (incident lesson).
            if (snap.AuthErrorCode == "DEVICE_TOKEN_INVALID")
                snap.Recommendations.Add("The saved device token is no longer recognized by the backend (revoked, deleted, or rotated past recovery) — pair this computer again from the web dashboard's Printer Setup page.");
            else if (snap.AuthErrorCode == "DEVICE_DISABLED")
                snap.Recommendations.Add("This device was disabled by the shopkeeper from the web dashboard (/shop/devices). Ask them to re-enable it — the saved credential stays valid and works again once re-enabled.");
            else if (snap.AuthErrorCode == "TOKEN_OVERLAP_READ_ONLY")
                snap.Recommendations.Add("The device token is mid-rotation: only heartbeat and read-only polling are accepted until the rotation completes. Use Sync now or restart the app to finish it.");
            else if (snap.AuthErrorCode == "AUTH_CONFIGURATION_ERROR")
                snap.Recommendations.Add("The BACKEND's authentication is misconfigured (server-side). Contact support — re-pairing and retrying cannot fix this.");
            else if (!snap.CredentialsStored)
                snap.Recommendations.Add("No device credentials are stored on this computer — pair it from the web dashboard's Printer Setup page to enable cloud printing.");
        }
        catch (Exception ex)
        {
            snap.Errors.Add("Disk check failed: " + ex.Message);
        }

        _logger.LogInformation("Diagnostics collected: cloud={Cloud} auth={Auth} code={Code} db={Db} printers={Printers} errors={Errors}",
            snap.CloudReachable, snap.BackendAuthenticated, snap.AuthErrorCode ?? "-", snap.DatabaseHealthy, snap.PrinterCount, snap.Errors.Count);
        return snap;
    }

    /// <summary>
    /// v1.0.2: the cloud block — three INDEPENDENT facts, each with its own
    /// semantics. Reachability: ANY HTTP answer (2xx/401/403/500…) proves the
    /// backend is reachable; only DNS/TCP/TLS/timeout failures report
    /// unreachable. Authentication: the heartbeat's verdict on the credential
    /// (2xx accepted / 401 rejected / 403 recognized-but-disabled).
    /// Registration: a server-confirmed identity exists (set only by a
    /// successful pairing/restore, never fabricated locally).
    /// </summary>
    private async Task CollectCloudAsync(DiagnosticsSnapshot snap, CancellationToken ct)
    {
        // Credential PRESENCE (local fact, not a validity claim): the DPAPI
        // device token file (any of the three locations) or an in-memory
        // token. v0.8.1: the RAW-format file (device-token.raw.dat — written
        // by paste-pair/rotation since the v0.8.0 format separation) counts
        // too: a paste-paired device has NO JSON bundle on disk, only the
        // raw file, and reporting it as "no credential stored" would replay
        // the v1.0.2 incident's unpaired misdiagnosis for raw-only installs.
        snap.CredentialsStored =
            _backend.IsAuthenticated
            || File.Exists(_layout.DeviceTokenPath)
            || File.Exists(_layout.RawDeviceTokenPath)
            || (_layout.LegacyDeviceTokenPath is { } lp && File.Exists(lp));
        snap.CloudCheckUtc = DateTimeOffset.UtcNow;

        string? authErrorCode = null;
        Exception? cloudFailure = null;

        if (snap.CredentialsStored)
        {
            // Authenticated probe: the heartbeat itself. Every categorized
            // outcome below implies the backend ANSWERED (reachable = true);
            // only transport failures mean unreachable.
            try
            {
                await _backend.HeartbeatAsync(ct);
                snap.CloudReachable = true;
                snap.TokenValid = true;                  // backend ACCEPTED the credential
                snap.BackendAuthenticated = true;
                _lastSuccessfulHeartbeatUtc = DateTimeOffset.UtcNow;
                snap.HeartbeatResult = "ok";
            }
            catch (DeviceTokenRejectedException ex)
            {
                // 401 — the backend ANSWERED: reachable, credential dead.
                snap.CloudReachable = true;
                snap.TokenValid = false;
                snap.BackendAuthenticated = false;
                authErrorCode = ex.ErrorCode ?? "DEVICE_TOKEN_INVALID";
                snap.HeartbeatResult = "failed";
                cloudFailure = ex;
            }
            catch (DeviceDisabledException ex)
            {
                // 403 — the credential is RECOGNIZED (valid); the device is
                // disabled by the shopkeeper's explicit decision.
                snap.CloudReachable = true;
                snap.TokenValid = true;
                snap.BackendAuthenticated = false;
                authErrorCode = "DEVICE_DISABLED";
                snap.HeartbeatResult = "failed";
                cloudFailure = ex;
            }
            catch (BackendConfigurationException ex)
            {
                // 500 AUTH_CONFIGURATION_ERROR — the server's auth is broken.
                // Reachable: yes. Credential verdict: unknown (never tested).
                snap.CloudReachable = true;
                snap.TokenValid = false;
                snap.BackendAuthenticated = null;
                authErrorCode = "AUTH_CONFIGURATION_ERROR";
                snap.HeartbeatResult = "failed";
                cloudFailure = ex;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Not paired", StringComparison.Ordinal))
            {
                // The credential FILE exists but could not be loaded (corrupt
                // DPAPI blob / unreadable). No request was sent — probe
                // reachability unauthenticated instead.
                snap.TokenValid = false;
                snap.BackendAuthenticated = null;
                authErrorCode = "CREDENTIAL_UNREADABLE";
                snap.HeartbeatResult = "not attempted";
                cloudFailure = ex;
                snap.CloudReachable = await _backend.IsReachableAsync(ct);
                if (!snap.CloudReachable) authErrorCode = "NETWORK_UNAVAILABLE";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // collection cancelled by the caller — not a verdict
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TimeoutException)
            {
                // Transport-level failure: DNS / TCP / TLS / timeout. The
                // ONLY honest "unreachable" verdict. TokenValid stays false:
                // no evidence = no validity claim (credentials may still be
                // stored — that fact is CredentialsStored, not validity).
                snap.CloudReachable = false;
                snap.TokenValid = false;
                snap.BackendAuthenticated = null;
                authErrorCode = "NETWORK_UNAVAILABLE";
                snap.HeartbeatResult = "failed";
                cloudFailure = ex;
            }
            catch (Exception ex)
            {
                // The backend answered but the response was unusable (parse
                // error etc.) — reachable, verdict unknown.
                snap.CloudReachable = true;
                snap.BackendAuthenticated = null;
                authErrorCode = "PROTOCOL_ERROR";
                snap.HeartbeatResult = "failed";
                cloudFailure = ex;
            }
        }
        else
        {
            // UNPAIRED: no credentials to test. Reachability is probed
            // WITHOUT authentication — GET /ready accepts any status as
            // "answered". Authentication: not tested (null), never guessed.
            snap.CloudReachable = await _backend.IsReachableAsync(ct);
            snap.TokenValid = false;
            snap.BackendAuthenticated = null;
            authErrorCode = snap.CloudReachable ? "DEVICE_NOT_PAIRED" : "NETWORK_UNAVAILABLE";
            snap.HeartbeatResult = "not attempted";
        }

        snap.AuthErrorCode = authErrorCode;
        snap.LastHeartbeatUtc = _lastSuccessfulHeartbeatUtc;

        // Registration: a server-CONFIRMED identity only — CurrentDevice is
        // set exclusively by a successful pairing validation. Never
        // fabricated from local state.
        snap.DeviceRegistered = _backend.CurrentDevice is not null;
        snap.DeviceId = _backend.CurrentDevice?.DeviceId;
        snap.ShopId = _backend.CurrentShop?.ShopId is { } sid && sid != "" ? sid : _backend.CurrentShop?.Id;

        // Pairing state for the UI, keyed on the CATEGORY (not the message).
        snap.PairingState =
            authErrorCode == "AUTH_CONFIGURATION_ERROR" ? "backend-misconfigured"
            : !snap.CredentialsStored ? "unpaired"
            : authErrorCode == "DEVICE_DISABLED" ? "disabled"
            : authErrorCode is "DEVICE_TOKEN_INVALID" or "CREDENTIAL_UNREADABLE" ? "rejected"
            : snap.BackendAuthenticated == true ? "paired"
            : "connecting";

        if (cloudFailure is not null)
        {
            snap.Errors.Add(cloudFailure is DeviceDisabledException or BackendConfigurationException
                ? "Cloud check failed: " + cloudFailure.Message
                : "Cloud heartbeat failed: " + cloudFailure.Message);
        }
        else if (authErrorCode == "DEVICE_NOT_PAIRED")
        {
            snap.Errors.Add("Not paired with a shop — pair this computer from the web dashboard's Printer Setup page.");
        }
        else if (authErrorCode == "NETWORK_UNAVAILABLE")
        {
            // Unpaired AND unreachable (the paired-and-unreachable case is
            // covered by cloudFailure above): the reachability probe itself
            // failed at the transport level. The Errors list must never be
            // empty while CloudReachable is false — that silence was the
            // exact gap the old test caught in this redesign.
            snap.Errors.Add(
                "Backend unreachable — no answer at the transport level (DNS/network/TLS). " +
                "Cloud heartbeat not attempted (this computer has no stored device credential); " +
                "check the internet connection, then pair from the web dashboard's Printer Setup page.");
        }
    }

    /// <summary>
    /// Write a diagnostics bundle (zip): diagnostics.json + all current log
    /// files. Returns the zip path. Used by the Diagnostics screen's
    /// "Export diagnostics" button and suitable for support hand-off.
    /// </summary>
    public async Task<string> ExportDiagnosticsAsync(string outputZipPath, CancellationToken ct = default)
    {
        var snapshot = await CollectAsync(ct);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputZipPath))!);

        var tmp = outputZipPath + ".tmp";
        await using (var zip = File.Create(tmp))
        {
            using var archive = new ZipArchive(zip, ZipArchiveMode.Create);
            var entry = archive.CreateEntry("diagnostics.json", CompressionLevel.Optimal);
            await using (var w = new StreamWriter(entry.Open()))
            {
                var json = System.Text.Json.JsonSerializer.Serialize(snapshot, DiagnosticsJson);
                await w.WriteAsync(json);
            }

            var logDir = CompanionLogDir();
            if (Directory.Exists(logDir))
            {
                foreach (var file in Directory.EnumerateFiles(logDir, "*.log", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        archive.CreateEntryFromFile(file, "logs/" + Path.GetFileName(file), CompressionLevel.Optimal);
                    }
                    catch (IOException)
                    {
                        // The newest log is typically locked by Serilog — skip it;
                        // yesterday's files cover the same history.
                    }
                }
            }
        }
        File.Move(tmp, outputZipPath, overwrite: true);
        _logger.LogInformation("Diagnostics bundle written to {Path}", outputZipPath);
        return outputZipPath;
    }

    private static string CompanionLogDir() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PrintShop", "Companion", "logs");

    private static readonly System.Text.Json.JsonSerializerOptions DiagnosticsJson = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
}

/// <summary>Health snapshot for the Diagnostics screen. All fields are structural state — never document content.</summary>
public sealed class DiagnosticsSnapshot
{
    public DateTimeOffset CollectedAt { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>v1.0.2 semantics: TRUE when the backend ANSWERED at the HTTP level (any status — 2xx, 401, 403, 500). FALSE only on transport failure (DNS/TCP/TLS/timeout). A 401 rejection is REACHABLE — the incident's screenshot wrongly showed otherwise.</summary>
    public bool CloudReachable { get; set; }

    /// <summary>v1.0.2 semantics: the BACKEND's verdict on the credential (heartbeat accepted). NOT local credential presence — see <see cref="CredentialsStored"/>. True for a recognized-but-disabled device (403: the token hash matched).</summary>
    public bool TokenValid { get; set; }

    /// <summary>The backend's stable error code for the auth check (DEVICE_TOKEN_INVALID / DEVICE_DISABLED / TOKEN_OVERLAP_READ_ONLY / AUTH_CONFIGURATION_ERROR / NETWORK_UNAVAILABLE / DEVICE_NOT_PAIRED / CREDENTIAL_UNREADABLE / PROTOCOL_ERROR), or null when everything succeeded.</summary>
    public string? AuthErrorCode { get; set; }

    /// <summary>Local fact: a device credential FILE (or in-memory token) exists. Presence is NOT validity — the incident's "Token valid: True" lied exactly this way.</summary>
    public bool CredentialsStored { get; set; }

    /// <summary>Backend authentication verdict: true (accepted), false (rejected/disabled), null (not tested — unpaired or unreachable).</summary>
    public bool? BackendAuthenticated { get; set; }

    /// <summary>When the reachability + authentication check ran (this collection).</summary>
    public DateTimeOffset CloudCheckUtc { get; set; }

    /// <summary>Last time a heartbeat succeeded through this service, or null if never.</summary>
    public DateTimeOffset? LastHeartbeatUtc { get; set; }

    public bool DeviceRegistered { get; set; }
    public string? DeviceId { get; set; }
    public string? ShopId { get; set; }

    /// <summary>Last-known pairing identity (non-secret) — survives credential rejection so support can see WHO this machine was paired as.</summary>
    public DevicePairingMetadata? LastKnownPairing { get; set; }

    public bool DatabaseHealthy { get; set; }
    public string? QueueDbPath { get; set; }
    public bool? QueuePaused { get; set; }
    public int PrinterCount { get; set; }
    public string? SelectedPrinter { get; set; }
    public List<string> PrinterIssues { get; set; } = new();
    public long? FreeDiskBytes { get; set; }
    public DateTimeOffset? LastSuccessfulPrintAt { get; set; }
    public IReadOnlyDictionary<JobStatus, int> QueueCounts { get; set; } = new Dictionary<JobStatus, int>();
    public List<string> Errors { get; set; } = new();

    // ── Phase 9 (Stage 6): database & recovery observability ──
    /// <summary>healthy / recovered-from-corruption / degraded / storage-failing.</summary>
    public string? QueueHealth { get; set; }
    public RecoveryStatus RecoveryStatus { get; set; }
    public int RecoveryCount { get; set; }
    public DateTimeOffset? LastRecoveryUtc { get; set; }
    public DateTimeOffset? LastHealthyUtc { get; set; }
    public string? LastFailureClass { get; set; }
    public string? LastQuarantinedPath { get; set; }
    public int? LastRecoverableJobs { get; set; }
    public int ConsecutiveDbFailures { get; set; }
    public List<string> RecentRecoveryEvents { get; set; } = new();

    // ── Phase 8 (device-auth incident 2026-12-01): sync observability ──
    // All fields are NON-SECRET identifiers/counts/timestamps/categories.
    // Never tokens, headers, credentials, or customer document contents.
    /// <summary>unpaired | pairing | paired | rejected | disabled | backend-misconfigured | connecting — the device's pairing state as of collection.</summary>
    public string? PairingState { get; set; }
    /// <summary>heartbeat ok | heartbeat failed | not attempted.</summary>
    public string? HeartbeatResult { get; set; }
    /// <summary>Count of orders from the last successful shop snapshot (device or session path).</summary>
    public int SnapshotOrderCount { get; set; }
    /// <summary>Last successful sync (any path), or null if never.</summary>
    public DateTimeOffset? LastSuccessfulSyncUtc { get; set; }
    /// <summary>Socket.IO: connected | disconnected | never-started.</summary>
    public string? RealtimeState { get; set; }
    /// <summary>REST jobs poll: ok | failed | not-attempted (per the last poll cycle).</summary>
    public string? RestPollResult { get; set; }
    /// <summary>Category of the last sync failure (offline | device-token-rejected | session-expired | snapshot-failed), or null.</summary>
    public string? LastSyncErrorCategory { get; set; }

    /// <summary>v0.7.17: actionable advice computed from the facts above (technique adapted from PrintHub's GetDiagnosticsAsync — MIT; docs/research/OPEN_SOURCE_FEATURE_EVIDENCE_MATRIX.md G1).</summary>
    public List<string> Recommendations { get; set; } = new();

    /// <summary>
    /// v1.02 semantics: healthy requires the backend to be reachable AND to
    /// have ACCEPTED the credential AND a registered device — an answered 401
    /// no longer counts as "cloud ok" (the old Healthy computed only
    /// reachability-flags that lied during the incident).
    /// </summary>
    public bool Healthy => CloudReachable && TokenValid && DeviceRegistered && DatabaseHealthy && Errors.Count == 0;

    /// <summary>Pure rule set — static so tests drive it without services.</summary>
    public static List<string> ComputeRecommendations(
        bool cloudReachable, bool tokenValid, bool deviceRegistered, bool databaseHealthy,
        int printerCount, bool hasDefaultPrinter, bool selectedPrinterOffline, int failedJobs)
    {
        var r = new List<string>();
        if (!cloudReachable) r.Add("Backend is unreachable — check internet, then try Sync now. Jobs queue locally and print when the connection returns.");
        if (!tokenValid) r.Add("Device token is invalid or expired — pair this computer again (web dashboard → Devices → Add Computer).");
        if (!deviceRegistered) r.Add("This computer is not registered with a shop yet — finish pairing.");
        if (!databaseHealthy) r.Add("The local queue database failed its health check — restart the companion; if it persists, reinstall (queued jobs are preserved on disk).");
        if (printerCount == 0) r.Add("No printers installed — add one in Windows Settings → Bluetooth & devices → Printers & scanners, then refresh.");
        else if (!hasDefaultPrinter) r.Add("No Windows default printer set — pick one on the Printers page so jobs always have a target.");
        if (selectedPrinterOffline) r.Add("The selected printer reports offline — check power and cable, then use Test print to confirm.");
        if (failedJobs > 0) r.Add($"{failedJobs} job(s) failed — open Print Queue, review the error, then Retry or Reprint.");
        return r;
    }
}
