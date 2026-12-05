namespace PrintShopCompanion.Core.Options;

/// <summary>Backend connectivity settings. Bound from <c>appsettings.json</c> + environment.</summary>
public sealed class BackendOptions
{
    public const string SectionName = "Backend";

    /// <summary>Base URL of the PrintShop website. Set during pairing or via appsettings.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>API base path under <see cref="BaseUrl"/>. Default <c>/api/v1</c> per the production backend.</summary>
    public string ApiBasePath { get; set; } = "/api/v1";

    /// <summary>
    /// Full Socket.IO URL including the Caddy gateway query parameter.
    /// Default <c>https://printelyx.cc.cd/?XTransformPort=3003</c>.
    /// The <c>XTransformPort=3003</c> query is REQUIRED — without it Caddy routes
    /// to the Next.js app (port 3000) which doesn't serve Socket.IO.
    /// </summary>
    public string? SocketIoUrl { get; set; } = "https://printelyx.cc.cd/?XTransformPort=3003";

    /// <summary>
    /// Socket.IO path. Kept for backward compatibility — prefer <see cref="SocketIoUrl"/>.
    /// If <see cref="SocketIoUrl"/> is set, it wins.
    /// </summary>
    public string HubPath { get; set; } = "/?XTransformPort=3003";

    /// <summary>
    /// Heartbeat interval (POST /agents/heartbeat). Default <b>15s</b> per the
    /// v1 contract §4 (the server marks a device offline after 30s without a
    /// heartbeat). The earlier default of 60s was too slow — the device showed
    /// as offline during normal operation. Changed in the v1-contract integration.
    /// </summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Heartbeat interval in seconds. Used by code that prefers seconds over TimeSpan.</summary>
    public int HeartbeatIntervalSeconds { get; set; } = 15;

    /// <summary>HTTP long-poll interval used as a fallback when the realtime socket is down. Default 2s (within the contract's 2-5s range).</summary>
    public TimeSpan PollFallbackInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Poll interval in seconds. Used by code that prefers seconds over TimeSpan.</summary>
    public int PollIntervalSeconds { get; set; } = 2;

    /// <summary>Allowed origin(s) for the companion's local API (CORS).</summary>
    public string[] AllowedWebOrigins { get; set; } = Array.Empty<string>();

    /// <summary>JWT validation parameters for pairing tokens. Set from backend public key.</summary>
    public string? PairingIssuer { get; set; }

    /// <summary>Maximum time a single PDF download is allowed to take. Default 5 minutes per integration guide.</summary>
    public TimeSpan DownloadTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Download timeout in seconds. Used by code that prefers seconds over TimeSpan.</summary>
    public int DownloadTimeoutSeconds { get; set; } = 300;

    /// <summary>Maximum number of attempts per print job before marking it Failed. Default 5.</summary>
    public int MaxPrintAttempts { get; set; } = 5;

    /// <summary>True to skip TLS verification. Local mock only. Never enable in production.</summary>
    public bool BypassTlsVerification { get; set; } = false;
}

/// <summary>
/// v1 contract Appendix C — the <c>PrintShop</c> configuration section. The
/// contract documents the companion's config under <c>PrintShop:*</c>:
/// <code>
/// "PrintShop": {
///   "BaseUrl": "https://printelyx.cc.cd",
///   "PollingInterval": "00:00:03",
///   "HeartbeatInterval": "00:00:15",
///   "SocketIoUrl": "https://printelyx.cc.cd/?XTransformPort=3003"
/// }
/// </code>
/// The companion's historical section is <c>Backend:*</c> (see <see cref="BackendOptions"/>).
/// Both are bound at startup; <c>PrintShop</c> wins where both are set, so the
/// app works with either the contract-shape or the legacy-shape appsettings.json.
/// </summary>
public sealed class PrintShopOptions
{
    public const string SectionName = "PrintShop";

    /// <summary>Base URL of the PrintShop website. Overrides Backend:BaseUrl where set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>REST polling interval (jobs + commands). Contract default 3s; companion default 2s.</summary>
    public TimeSpan? PollingInterval { get; set; }

    /// <summary>Heartbeat interval. Contract §4 default 15s.</summary>
    public TimeSpan? HeartbeatInterval { get; set; }

    /// <summary>Full Socket.IO URL including the XTransformPort query.</summary>
    public string? SocketIoUrl { get; set; }

    /// <summary>
    /// Optional override for the DPAPI device-token file path. Contract Appendix C
    /// default: <c>%AppData%\PrintEXE\device-token.dat</c>. The companion honours
    /// this and migrates from the historical <c>%LocalAppData%\PrintShop\Companion\Security\device.dat</c>
    /// (and the older <c>%AppData%\PrintShop\Companion\device.dat</c>) on first run.
    /// </summary>
    public string? DeviceTokenPath { get; set; }
}

/// <summary>Printer selection and print behaviour.</summary>
public sealed class PrinterOptions
{
    public const string SectionName = "Printer";

    /// <summary>Last-selected printer FullName. Empty = use Windows default.</summary>
    public string? SelectedPrinter { get; set; }

    /// <summary>PDF rendering engine. One of <c>sumatra</c>, <c>gdi</c>. Default <c>sumatra</c>.</summary>
    public string Renderer { get; set; } = "sumatra";

    /// <summary>Fallback chain if the primary renderer fails. Empty = no fallback.</summary>
    public string[] FallbackRenderers { get; set; } = new[] { "gdi" };

    /// <summary>Path to the bundled SumatraPDF.exe. Resolved relative to the app dir if not absolute.</summary>
    public string? SumatraExePath { get; set; }

    /// <summary>Seconds to wait for the spooler to confirm a job has physically printed.</summary>
    public TimeSpan PrintConfirmTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Maximum number of attempts per job before marking it Failed.</summary>
    public int MaxAttempts { get; set; } = 5;
}

/// <summary>Local SQLite queue + cache paths.</summary>
public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    /// <summary>Path to the SQLite database file. Defaults to <c>%LocalAppData%\PrintShop\Companion\Database\queue.db</c>.</summary>
    public string? QueueDbPath { get; set; }

    /// <summary>Path to the directory used to cache downloaded PDFs.</summary>
    public string? PdfCacheDir { get; set; }

    /// <summary>Path to the directory used for Serilog rolling files.</summary>
    public string? LogDir { get; set; }

    /// <summary>
    /// Path to the DPAPI-encrypted file that stores the device token.
    /// Defaults to <c>%LocalAppData%\PrintShop\Companion\Security\device.dat</c>.
    /// </summary>
    public string? DeviceTokenPath { get; set; }

    /// <summary>
    /// Path to the RAW device-token file (DPAPI(utf8 token) — written by
    /// token rotation and paste-pair persistence, read first by restore;
    /// Phase 0.3 format separation from the JSON credential bundle that
    /// <see cref="DeviceTokenPath"/> holds). Resolution order, enforced by
    /// <c>LocalStorageLayout</c>:
    /// <list type="number">
    /// <item>this explicit override (verbatim, deterministic);</item>
    /// <item>when unset AND <see cref="DeviceTokenPath"/> is overridden, the
    /// raw path DERIVES as <c>&lt;DeviceTokenPath&gt;.raw.dat</c> so test
    /// isolation and portable installs automatically cover BOTH credential
    /// files;</item>
    /// <item>otherwise the default
    /// <c>%AppData%\PrintEXE\device-token.raw.dat</c>.</item>
    /// </list>
    /// Must differ from <see cref="DeviceTokenPath"/> — the layout's
    /// constructor fails fast on a colliding configuration (the two formats
    /// must never share a file).
    /// </summary>
    public string? RawDeviceTokenPath { get; set; }

    /// <summary>
    /// Local PDF retention in minutes after a terminal printing state
    /// (completed/failed/cancelled). The FileRetentionManager deletes the
    /// local PDF when localDeleteAfter &lt; now. Default 60.
    /// </summary>
    public int LocalRetentionMinutes { get; set; } = 60;

    /// <summary>
    /// Cloud PDF retention in minutes after verified local receipt. The
    /// server-side cron worker deletes the Supabase object when
    /// cloudDeleteAfter &lt; now. Default 15. (Server-side config; this
    /// is for the UI display only.)
    /// </summary>
    public int CloudRetentionMinutes { get; set; } = 15;

    /// <summary>
    /// Maximum total bytes for the Jobs/ directory. If exceeded, the
    /// companion aggressively cleans up completed files regardless of
    /// localDeleteAfter. Default 1 GB.
    /// </summary>
    public long MaxLocalStorageBytes { get; set; } = 1_000_000_000;

    /// <summary>Jobs older than this in a terminal state are purged on startup.</summary>
    public TimeSpan TerminalJobTtl { get; set; } = TimeSpan.FromDays(7);
}

/// <summary>Tray + auto-start behaviour.</summary>
public sealed class AppOptions
{
    public const string SectionName = "App";

    /// <summary>True to minimise to tray on close. Default FALSE — clicking X closes the app.
    /// The shopkeeper can still use the tray menu's "Open Dashboard" to restore a minimized window.
    /// Setting this to false prevents the "cannot reopen" issue where the user thinks they closed
    /// the app but it's still running in the tray.</summary>
    public bool MinimizeToTrayOnClose { get; set; } = false;

    /// <summary>True to launch on Windows startup. Default true.</summary>
    public bool AutoStartWithWindows { get; set; } = true;

    /// <summary>True to follow the Windows system light/dark preference. Default true.</summary>
    public bool FollowSystemTheme { get; set; } = true;

    /// <summary>Light or dark. Used when <see cref="FollowSystemTheme"/> is false.</summary>
    public string Theme { get; set; } = "system";
}
