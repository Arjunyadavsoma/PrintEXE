namespace PrintShopCompanion.App.Services;

using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using PrintShopCompanion.App.Tray;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Infrastructure.Notification;
using PrintShopCompanion.Infrastructure.Sync;

/// <summary>
/// The notification center + service. Surfaces meaningful events to the
/// shopkeeper through two channels:
///
/// <list type="bullet">
///   <item><b>Balloons</b> via the existing <see cref="TrayIconHost"/> singleton
///   (severity icon selected from the nested <see cref="Severity"/> enum —
///   the tray's severity-to-icon passthrough defect stays in TrayIcon.cs and
///   out of scope here).</item>
///   <item><b>The in-app center</b> — the <see cref="NotificationCenter"/>
///   history list, bound by NotificationsView.</item>
/// </list>
///
/// <para>REWRITE of the v0.4 dead-code scaffold (audit: never DI-registered,
/// never called). The pure logic (dedup, prefs gating, the 60-second outage
/// rule, redaction, ring buffer) lives in
/// PrintShopCompanion.Infrastructure.Notification so it is test-reachable —
/// the test projects reference Core/Infrastructure/Shared only; this App
/// project (WinExe WPF) is referenced by no test project. This class is the
/// event-wiring shell: realtime + sync events in, UI-marshalled publishes out.</para>
///
/// <para>Notifications stay deliberately conservative — the shopkeeper is busy
/// and we do not train them to ignore pop-ups:</para>
/// <list type="bullet">
///   <item>Identical <c>category:entityId</c> within 60 s is suppressed (dedup).</item>
///   <item>A realtime disconnect only announces after 60 s; a reconnect after
///   a real outage says "restored". Blips are silent.</item>
///   <item>Job terminal states are only announced when the job is known
///   LOCALLY (looked up via <see cref="IJobQueue"/>); unknown job ids are
///   skipped — never guessed.</item>
///   <item>Titles/bodies are redacted of token-like strings before anything
///   is user-visible (customer-supplied job titles included).</item>
/// </list>
///
/// <para>DI (registered by the shell owner): requires
/// <c>AddSingleton&lt;NotificationPreferencesStore&gt;()</c> (resolves the
/// already-registered <c>LocalStorageLayout</c>) plus this service, then call
/// <see cref="Start"/> once the UI is up.</para>
/// </summary>
public sealed class NotificationService
{
    // ── Wiring constants ──
    private static readonly TimeSpan DedupWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan OutageThreshold = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan OutagePollInterval = TimeSpan.FromSeconds(5);

    private readonly TrayIconHost _tray;
    private readonly SocketIoRealtimeClient _realtime;
    private readonly SyncEngine _syncEngine;
    private readonly IJobQueue _jobQueue;

    /// <summary>Pure pipeline: dedup → mute → redact → history → balloon gate.</summary>
    private readonly NotificationCenter _center;

    /// <summary>60-second connection outage rule (state machine, no timers).</summary>
    private readonly ConnectionOutageMonitor _outage = new(OutageThreshold);

    /// <summary>Drives <see cref="ConnectionOutageMonitor.Poll"/> while disconnected. UI thread.</summary>
    private DispatcherTimer? _outageTimer;

    private bool _started;

    public NotificationService(
        TrayIconHost tray,
        SocketIoRealtimeClient realtime,
        SyncEngine syncEngine,
        IJobQueue jobQueue,
        NotificationPreferencesStore preferencesStore)
    {
        _tray = tray ?? throw new ArgumentNullException(nameof(tray));
        _realtime = realtime ?? throw new ArgumentNullException(nameof(realtime));
        _syncEngine = syncEngine ?? throw new ArgumentNullException(nameof(syncEngine));
        _jobQueue = jobQueue ?? throw new ArgumentNullException(nameof(jobQueue));

        _center = new NotificationCenter(
            preferencesStore ?? throw new ArgumentNullException(nameof(preferencesStore)),
            dedupWindow: DedupWindow);
    }

    /// <summary>
    /// Tray balloon severity. Kept (name + members) from the v0.4 scaffold:
    /// TrayIconHost.ShowBalloon and MainWindow's minimize-to-tray balloon
    /// depend on this nested type.
    /// </summary>
    public enum Severity { Info, Success, Warning, Error }

    // ─────────────── surface for the view model / shell owner ───────────────

    /// <summary>In-memory history for the notification center view. Newest first.</summary>
    public NotificationHistory History => _center.History;

    /// <summary>Live preferences object. Mutate, then <see cref="SavePreferences"/>.</summary>
    public NotificationPreferences Preferences => _center.Preferences;

    /// <summary>Persist preferences now (called on every toggle — persist immediately).</summary>
    public void SavePreferences() => _center.SavePreferences();

    /// <summary>Re-read the prefs file (Refresh).</summary>
    public void ReloadPreferences() => _center.ReloadPreferences();

    /// <summary>
    /// Public entry point for the update wiring (shell owner calls this from
    /// the update service when a check finds a newer version).
    /// </summary>
    public void NotifyUpdateAvailable(string? version)
    {
        var label = string.IsNullOrWhiteSpace(version)
            ? "A new version"
            : $"Version {version}";
        OnUi(() => PublishToCenter(
            NotificationCategory.UpdateAvailable,
            "update",
            "Update available",
            $"{label} of PrintShop Companion is available. Open Settings to install it.",
            NotificationSeverity.Info));
    }

    // ─────────────── lifecycle ───────────────

    /// <summary>
    /// Subscribe to realtime + sync events. Idempotent. Call once the UI is
    /// up (the outage timer is created on the UI thread).
    /// </summary>
    public void Start()
    {
        if (_started) return;
        _started = true;

        _center.ReloadPreferences();

        // Create the outage timer BEFORE subscribing: a ConnectionChanged(false)
        // that arrives the instant we subscribe must find the timer ready.
        // OnUi is a blocking Invoke, so the timer exists by the time we subscribe.
        OnUi(() =>
        {
            _outageTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = OutagePollInterval,
            };
            _outageTimer.Tick += (_, _) => OnOutageTick();
        });

        _realtime.ConnectionChanged += OnRealtimeConnectionChanged;
        _realtime.JobDelivered += OnJobDelivered;
        _realtime.JobStatusChanged += OnJobStatusChanged;
        _realtime.CredentialRejected += OnCredentialRejected;
        _syncEngine.OnlineStatusChanged += OnSyncOnlineChanged;

        Serilog.Log.Information("NotificationService started (realtime + sync wiring)");
    }

    /// <summary>Unsubscribe and stop the outage timer.</summary>
    public void Stop()
    {
        if (!_started) return;
        _started = false;

        _realtime.ConnectionChanged -= OnRealtimeConnectionChanged;
        _realtime.JobDelivered -= OnJobDelivered;
        _realtime.JobStatusChanged -= OnJobStatusChanged;
        _realtime.CredentialRejected -= OnCredentialRejected;
        _syncEngine.OnlineStatusChanged -= OnSyncOnlineChanged;

        OnUi(() =>
        {
            _outageTimer?.Stop();
            _outageTimer = null;
        });
    }

    // ─────────────── realtime handlers (socket thread → UI thread) ───────────────

    private void OnRealtimeConnectionChanged(bool connected) => OnUi(() =>
    {
        if (!connected)
        {
            // Start the outage clock (silent — the 60 s rule decides if it is real).
            _outage.OnDisconnected(DateTimeOffset.UtcNow);
            _outageTimer?.Start();
            return;
        }

        _outageTimer?.Stop();
        var evt = _outage.OnReconnected(DateTimeOffset.UtcNow);
        if (evt.Kind == OutageEventKind.Restored)
        {
            var minutes = Math.Max(1, (int)Math.Round(evt.Duration.TotalMinutes));
            PublishToCenter(
                NotificationCategory.DeviceDisconnected,
                "connection-restored",
                "Connection restored",
                $"The PrintShop connection is back after about {minutes} min. Queued work will catch up now.",
                NotificationSeverity.Success);
        }
    });

    /// <summary>DispatcherTimer tick while disconnected — fires "lost" once at the 60 s mark.</summary>
    private void OnOutageTick()
    {
        if (_outage.Poll(DateTimeOffset.UtcNow) != OutageEventKind.Lost) return;

        _outageTimer?.Stop(); // announced once — no need to keep polling
        PublishToCenter(
            NotificationCategory.DeviceDisconnected,
            "connection-lost",
            "Connection lost",
            "Could not reach PrintShop for over a minute. Jobs will queue up locally and send when the connection returns.",
            NotificationSeverity.Warning);
    }

    private void OnJobDelivered(PrintJobRecord job) => OnUi(() =>
    {
        // job.dispatch to this device → NewJob. The job title is customer-
        // supplied → the center redacts it before it reaches a balloon.
        var copies = job.Copies > 1 ? $" ({job.Copies} copies)" : string.Empty;
        PublishToCenter(
            NotificationCategory.NewJob,
            job.JobId,
            "New print job",
            $"'{job.Title}' is ready to print{copies}.",
            NotificationSeverity.Info);
    });

    /// <summary>
    /// job.printing / job.completed / job.failed / job.needs_review — the event
    /// carries only the jobId. Look the job up in the LOCAL queue; if it is not
    /// known locally, skip (never guess a terminal state from a bare id).
    /// </summary>
    private void OnJobStatusChanged(string jobId) => _ = HandleJobStatusChangedAsync(jobId);

    private async Task HandleJobStatusChangedAsync(string jobId)
    {
        try
        {
            IReadOnlyList<PrintJobRecord> jobs;
            try
            {
                jobs = await _jobQueue.ListAsync();
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "NotificationService: job lookup failed for {JobId} (non-fatal)", jobId);
                return;
            }

            var job = jobs.FirstOrDefault(j => string.Equals(j.JobId, jobId, StringComparison.Ordinal));
            if (job is null)
            {
                // Not in the local queue — the event alone cannot tell us the
                // outcome. Skip rather than guess.
                return;
            }

            var title = job.Title;
            switch (job.Status)
            {
                case JobStatus.Printed:
                case JobStatus.ReportedPrinted:
                    OnUi(() => PublishToCenter(
                        NotificationCategory.JobCompleted, job.JobId,
                        "Print job completed",
                        $"'{title}' finished printing.",
                        NotificationSeverity.Success));
                    break;

                case JobStatus.Failed:
                {
                    var reason = job.LastError is null ? "unknown error" : job.LastError;
                    OnUi(() => PublishToCenter(
                        NotificationCategory.JobFailed, job.JobId,
                        "Print job failed",
                        $"'{title}' failed: {reason}",
                        NotificationSeverity.Error));
                    break;
                }

                case JobStatus.UncertainSpooled:
                case JobStatus.OutcomeUnknown:
                    OnUi(() => PublishToCenter(
                        NotificationCategory.JobNeedsReview, job.JobId,
                        "Print job needs your attention",
                        $"We could not confirm whether '{title}' actually printed. Check the printer and confirm in Print Queue.",
                        NotificationSeverity.Warning));
                    break;

                // Pending / Downloading / Rendering / Spooled / Cancelled —
                // not terminal, not worth a pop-up.
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "NotificationService: JobStatusChanged handling failed (non-fatal)");
        }
    }

    private void OnCredentialRejected() => OnUi(() => PublishToCenter(
        NotificationCategory.AuthExpiration,
        "credential-rejected",
        "Sign-in expired",
        "The device credential was rejected by PrintShop. Re-pair this PC from the web dashboard's Printer Setup page.",
        NotificationSeverity.Error));

    // ─────────────── sync handler (thread-pool → UI thread) ───────────────

    private void OnSyncOnlineChanged(bool isOnline)
    {
        // Only the FAILURE leg is a notification (a plain "sync completed" tick
        // every 15 s would be spam). OnlineStatusChanged only fires on a real
        // transition, so this is once per outage.
        if (isOnline) return;

        OnUi(() => PublishToCenter(
            NotificationCategory.SyncFailure,
            "sync-offline",
            "Sync problem",
            "Could not reach the PrintShop server. Your changes will sync when the connection returns.",
            NotificationSeverity.Warning));
    }

    // ─────────────── publish plumbing ───────────────

    /// <summary>Must run on the UI thread (history is an ObservableCollection bound by views; balloons need the dispatcher).</summary>
    private void PublishToCenter(
        NotificationCategory category,
        string entityId,
        string title,
        string body,
        NotificationSeverity severity)
    {
        var result = _center.Publish(category, entityId, title, body, severity);
        if (result.ShowBalloon && result.Record is not null)
        {
            // Balloon text comes from the RECORD — i.e. the redacted copy.
            _tray.ShowBalloon(result.Record.Title, result.Record.Body, MapSeverity(severity));
        }
    }

    private static Severity MapSeverity(NotificationSeverity severity) => severity switch
    {
        NotificationSeverity.Success => Severity.Success,
        NotificationSeverity.Warning => Severity.Warning,
        NotificationSeverity.Error => Severity.Error,
        _ => Severity.Info,
    };

    /// <summary>
    /// Marshal to the UI thread — same discipline as App.xaml.cs / the
    /// ShopDataStore registration: run inline when already on the dispatcher,
    /// otherwise a blocking Invoke (realtime handlers must complete before the
    /// socket library raises the next event).
    /// </summary>
    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.Invoke(action);
        }
    }
}
