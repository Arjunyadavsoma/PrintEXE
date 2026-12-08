namespace PrintShopCompanion.App.ViewModels;

using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Backend;

/// <summary>
/// Cloud Print Queue page — the operator console board for the shop's LIVE
/// queue in Printelyx Cloud (nav "Print Queue"; the local device execution
/// queue lives on the renamed "Print Jobs" page).
///
/// <para><b>Data model:</b> the server snapshot (<c>GET /shop/queue</c>) is the
/// single source of truth. Rows are NEVER mutated locally — every action
/// (hold/release/priority/toTop/reprint/resolve) is sent to the server and the
/// snapshot is re-fetched afterwards, both on success and on failure. The
/// <c>GET /shops/me/jobs</c> list is fetched once per refresh and joined
/// client-side by job id (the queue task id IS the job id on the operator
/// routes) to enrich rows with attempts + last error.</para>
///
/// <para><b>Live updates:</b> the Socket.IO <c>QueueChanged</c> envelope family
/// (queue.updated, task.claimed/released/priority.changed/held/status,
/// printer.status, agent.status) triggers a refresh on a queueVersion gap, and
/// a 10s DispatcherTimer polls as a fallback while the page is visible. Both
/// paths share a single-flight gate so refreshes never overlap; event handlers
/// are marshaled to the UI thread (socket events arrive on background
/// threads). Subscriptions and the timer are attached on view Loaded and
/// detached on Unloaded (the PrintQueueViewModel Detach pattern).</para>
/// </summary>
public partial class CloudQueueViewModel : ObservableObject
{
    private readonly IShopBackend _backend;
    private readonly SocketIoRealtimeClient _realtime;
    private readonly ShopDataStore _store;

    private readonly DispatcherTimer _poll;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    private bool _subscribed;
    private bool _sessionRestoreWaited;
    private long _lastSeenQueueVersion = -1;

    /// <summary>The authoritative server snapshot (server composite order:
    /// isHeld ASC, priority DESC, position ASC, createdAt ASC).</summary>
    private IReadOnlyList<CloudQueueTask> _snapshot = Array.Empty<CloudQueueTask>();

    /// <summary>Jobs lookup joined by task id (attempts + last error).</summary>
    private IReadOnlyDictionary<string, ShopJobSummary> _jobsById =
        new Dictionary<string, ShopJobSummary>();

    /// <summary>Filter chips (segmented row) — the webpage's queue filters.</summary>
    public static readonly string[] FilterOptions =
        { "All", "Held", "In flight", "Needs review", "Completed", "Failed", "Cancelled" };

    /// <summary>Sort toggle — client-side only, never sent to the server.</summary>
    public static readonly string[] SortOptions = { "Server order", "Urgent first" };

    /// <summary>The "no printer filter" sentinel shown in the printer combo.</summary>
    public const string AnyPrinter = "Any printer";

    public CloudQueueViewModel(IShopBackend backend, SocketIoRealtimeClient realtime, ShopDataStore store)
    {
        _backend = backend;
        _realtime = realtime;
        _store = store;

        // 10s fallback poll — covers missed socket events and shop-side
        // changes the socket never reports. Cheap: one authenticated GET.
        _poll = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(10) };
        _poll.Tick += async (_, _) => await PollRefreshAsync();
    }

    // ── State surface ─────────────────────────────────────────────────────

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _actionError;
    [ObservableProperty] private bool _isUnauthenticated;
    [ObservableProperty] private bool _isLive;
    [ObservableProperty] private ObservableCollection<CloudTaskRow> _tasks = new();
    [ObservableProperty] private string _selectedFilter = "All";
    [ObservableProperty] private string _sortMode = "Server order";
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _selectedPrinter = AnyPrinter;
    [ObservableProperty] private ObservableCollection<string> _printerOptions = new() { AnyPrinter };

    /// <summary>The main content shows only when loaded, signed in and error-free.</summary>
    public bool ShowContent => !IsLoading && !IsUnauthenticated && string.IsNullOrEmpty(ErrorMessage);

    /// <summary>True once the server has returned at least a snapshot (even empty).</summary>
    public bool HasSnapshotTasks => _snapshot.Count > 0;

    public string TasksCountText => Tasks.Count == AllCount
        ? $"{AllCount} tasks"
        : $"{Tasks.Count} of {AllCount} tasks";

    // Summary stat chips — computed from the UNFILTERED snapshot. "Waiting"
    // deliberately excludes held tasks (Held has its own chip); "Printing"
    // mirrors the "In flight" filter (dispatched/received/printing/spooled).
    public int AllCount => _snapshot.Count;
    public int WaitingCount => _snapshot.Count(t => CloudQueueStatuses.IsWaiting(t.Status) && !t.IsHeld);
    public int HeldCount => _snapshot.Count(t => t.IsHeld);
    public int PrintingCount => _snapshot.Count(t => CloudQueueStatuses.IsInFlight(t.Status));
    public int NeedsReviewCount => _snapshot.Count(t => CloudQueueStatuses.IsReview(t.Status));

    /// <summary>
    /// Tasks completed/printed TODAY. Primary source: the jobs join's
    /// <c>CompletedAt</c>; fallback (join unavailable) counts done tasks
    /// CREATED today — the queue task carries no completion timestamp.
    /// </summary>
    public int DoneTodayCount
    {
        get
        {
            var today = DateTimeOffset.Now.Date;
            var anyJoined = false;
            var completedToday = 0;
            foreach (var t in _snapshot)
            {
                if (!CloudQueueStatuses.IsDone(t.Status)) continue;
                if (_jobsById.TryGetValue(t.Id, out var job))
                {
                    anyJoined = true;
                    if (job.CompletedAt?.ToLocalTime().Date == today) completedToday++;
                }
            }
            return anyJoined
                ? completedToday
                : _snapshot.Count(t => CloudQueueStatuses.IsDone(t.Status) && t.CreatedAt.ToLocalTime().Date == today);
        }
    }

    // ── Lifecycle (view Loaded / Unloaded — PrintQueueViewModel pattern) ──

    /// <summary>
    /// Attach live sources and kick the first load. Called from the view's
    /// Loaded event; idempotent (WPF can raise Loaded more than once when a
    /// page is re-hosted).
    /// </summary>
    public void Start()
    {
        if (_subscribed)
        {
            _poll.Start();
        }
        else
        {
            _subscribed = true;
            _realtime.QueueChanged += OnRealtimeQueueChanged;
            _realtime.ConnectionChanged += OnRealtimeConnectionChanged;
            _poll.Start();
        }
        IsLive = _realtime.IsConnected;
        _ = RefreshAsync();
    }

    /// <summary>
    /// Stop the 10s poll and detach from the singleton realtime client when
    /// the page unloads — the transient VM must not keep a timer + two socket
    /// subscriptions alive per navigation (the Phase 11 P1 leak class).
    /// </summary>
    public void Detach()
    {
        _poll.Stop();
        if (!_subscribed) return;
        _subscribed = false;
        _realtime.QueueChanged -= OnRealtimeQueueChanged;
        _realtime.ConnectionChanged -= OnRealtimeConnectionChanged;
    }

    // ── Realtime handlers (socket threads → UI thread) ────────────────────

    private void OnRealtimeQueueChanged(long queueVersion) => RunOnUi(() =>
    {
        // Version-gap discipline (contract v1.3): 0 means the server omitted
        // the version (refresh unconditionally); otherwise skip duplicate
        // notifications carrying a version we have already processed.
        if (queueVersion != 0 && queueVersion == _lastSeenQueueVersion) return;
        _lastSeenQueueVersion = queueVersion;
        _ = PollRefreshAsync();
    });

    private void OnRealtimeConnectionChanged(bool connected) => RunOnUi(() => IsLive = connected);

    private static void RunOnUi(Action action)
    {
        var app = Application.Current;
        if (app is null) return;
        if (app.CheckAccess()) action();
        else app.Dispatcher.BeginInvoke(action);
    }

    // ── Refresh pipeline ──────────────────────────────────────────────────

    /// <summary>Manual refresh (Refresh button / first load): shows the
    /// skeleton and waits its turn on the single-flight gate.</summary>
    [RelayCommand]
    public async Task RefreshAsync()
    {
        await _refreshGate.WaitAsync();
        try { await RefreshCoreAsync(silent: false, preserveNotice: false); }
        finally { _refreshGate.Release(); }
    }

    /// <summary>
    /// Poll path (10s timer + socket QueueChanged): SKIP when a refresh is
    /// already in flight — never queue a backlog of poll refreshes (the
    /// PrintQueueViewModel single-flight pattern).
    /// </summary>
    private async Task PollRefreshAsync()
    {
        if (!_refreshGate.Wait(0)) return;
        try { await RefreshCoreAsync(silent: true, preserveNotice: false); }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "CloudQueue poll refresh failed (non-fatal)");
        }
        finally { _refreshGate.Release(); }
    }

    /// <summary>
    /// Post-action path: the server must be re-read after EVERY action
    /// (success and failure alike) — this waits for any in-flight refresh,
    /// then runs, so the snapshot always lands.
    /// </summary>
    private async Task RefreshAfterActionAsync()
    {
        await _refreshGate.WaitAsync();
        try
        {
            // Preserve the action notice (e.g. "no longer waiting for review")
            // through THIS refresh — the next refresh auto-clears it.
            await RefreshCoreAsync(silent: true, preserveNotice: !string.IsNullOrEmpty(ActionError));
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "CloudQueue post-action refresh failed (non-fatal)");
        }
        finally { _refreshGate.Release(); }
    }

    /// <summary>
    /// Fetch the queue snapshot + the jobs enrichment and rebuild the view.
    /// All failures are handled here (never thrown to the callers).
    /// </summary>
    private async Task RefreshCoreAsync(bool silent, bool preserveNotice)
    {
        try
        {
            if (!_backend.IsAuthenticated)
            {
                // Background session restore gets the same 2s grace the
                // Overview page uses — but only ONCE per VM lifetime so the
                // 10s poll doesn't burn 2s per tick while signed out.
                if (!_sessionRestoreWaited)
                {
                    _sessionRestoreWaited = true;
                    await Task.Delay(2000);
                }
                if (!_backend.IsAuthenticated)
                {
                    // No shopkeeper session: the shop/queue operator routes
                    // need the shopkeeper JWT. A paired device alone can
                    // print, but it cannot manage the queue.
                    IsUnauthenticated = true;
                    ErrorMessage = null;
                    ActionError = null;
                    return;
                }
            }

            IsUnauthenticated = false;
            if (!silent) IsLoading = true;

            var snapshot = await _backend.GetCloudQueueAsync();
            _snapshot = snapshot.Tasks;

            // Enrichment (non-authoritative): attempts + last error from the
            // jobs list, joined by job id. Failure is tolerated — the queue
            // snapshot still renders (attempts column shows "—").
            try
            {
                var jobs = await _backend.ListJobsAsync();
                _jobsById = jobs.Jobs.ToDictionary(j => j.JobId, StringComparer.Ordinal);
            }
            catch (Exception ex)
            {
                _jobsById = new Dictionary<string, ShopJobSummary>();
                Serilog.Log.Warning(ex, "CloudQueue jobs enrichment failed (non-fatal)");
            }

            RebuildPrinters();
            Rebuild();

            ErrorMessage = null;
            if (!preserveNotice) ActionError = null;
        }
        catch (PrintShopApiException ex)
        {
            if (ex.ErrorCode == "UNAUTHORIZED")
            {
                IsUnauthenticated = true;
                ErrorMessage = null;
                ActionError = null;
            }
            else
            {
                HandleRefreshError($"Could not load the shop queue: {ex.Message}", ex);
            }
        }
        catch (Exception ex)
        {
            HandleRefreshError($"Could not load the shop queue: {ex.Message}", ex);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void HandleRefreshError(string message, Exception ex)
    {
        if (HasSnapshotTasks && Tasks.Count > 0)
        {
            // Data is still on screen — a background refresh hiccup must not
            // blank the board; the transient strip carries the failure.
            ActionError = message;
        }
        else
        {
            ErrorMessage = message;
        }
        Serilog.Log.Warning(ex, "CloudQueue refresh failed");
    }

    // ── Filter / search / sort (client-side only) ─────────────────────────

    [RelayCommand]
    private void SetFilter(string? filter)
    {
        if (!string.IsNullOrEmpty(filter) && FilterOptions.Contains(filter))
            SelectedFilter = filter;
    }

    [RelayCommand]
    private void SetSort(string? mode)
    {
        if (!string.IsNullOrEmpty(mode) && SortOptions.Contains(mode))
            SortMode = mode;
    }

    /// <summary>Dismiss the transient action-error strip manually.</summary>
    [RelayCommand]
    private void DismissActionError() => ActionError = null;

    partial void OnSelectedFilterChanged(string value) => Rebuild();
    partial void OnSortModeChanged(string value) => Rebuild();
    partial void OnSearchTextChanged(string value) => Rebuild();
    partial void OnSelectedPrinterChanged(string value) => Rebuild();

    // ShowContent is derived from three flags — re-announce it whenever any
    // of them moves (the generator's partial change hooks, same pattern as
    // the filter hooks above).
    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(ShowContent));
    partial void OnIsUnauthenticatedChanged(bool value) => OnPropertyChanged(nameof(ShowContent));
    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(ShowContent));

    /// <summary>Printer filter options: "Any printer" + the distinct printer
    /// ids in the current snapshot (order-preserving).</summary>
    private void RebuildPrinters()
    {
        var ids = _snapshot
            .Where(t => !string.IsNullOrEmpty(t.PrinterId))
            .Select(t => t.PrinterId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var previous = SelectedPrinter;
        var options = new ObservableCollection<string> { AnyPrinter };
        foreach (var id in ids) options.Add(id);
        PrinterOptions = options;

        if (previous != AnyPrinter && !ids.Contains(previous))
            SelectedPrinter = AnyPrinter; // vanished from the snapshot → reset
    }

    /// <summary>
    /// Filter + search + printer + sort the snapshot into the visible rows.
    /// Never reorders anything server-side — "Urgent first" is a stable
    /// client-side sort over the server's composite order.
    /// </summary>
    private void Rebuild()
    {
        IEnumerable<CloudQueueTask> rows = _snapshot;

        rows = SelectedFilter switch
        {
            "Held" => rows.Where(t => t.IsHeld),
            "In flight" => rows.Where(t => CloudQueueStatuses.IsInFlight(t.Status)),
            "Needs review" => rows.Where(t => CloudQueueStatuses.IsReview(t.Status)),
            "Completed" => rows.Where(t => CloudQueueStatuses.IsDone(t.Status)),
            "Failed" => rows.Where(t => t.Status == "failed"),
            "Cancelled" => rows.Where(t => t.Status == "cancelled"),
            _ => rows,
        };

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            // Matches id prefix, executor label, set label and kind.
            var q = SearchText.Trim();
            rows = rows.Where(t =>
                t.Id.StartsWith(q, StringComparison.OrdinalIgnoreCase)
                || Contains(t.ExecutorLabel, q)
                || Contains(t.SetLabel, q)
                || Contains(t.Kind, q));
        }

        if (!string.IsNullOrEmpty(SelectedPrinter) && SelectedPrinter != AnyPrinter)
            rows = rows.Where(t => string.Equals(t.PrinterId, SelectedPrinter, StringComparison.Ordinal));

        var list = rows.ToList();
        if (SortMode == "Urgent first")
        {
            // Stable sort: urgent tasks first, server order preserved within
            // each group. Display-only — the server keeps its own ordering.
            list = list.OrderByDescending(t => t.Priority).ToList();
        }

        // Customer reference from the live orders snapshot in the store.
        var ordersById = new Dictionary<string, OrderRecord>(StringComparer.Ordinal);
        foreach (var o in _store.Orders)
            if (!ordersById.ContainsKey(o.Id)) ordersById[o.Id] = o;

        Tasks = new ObservableCollection<CloudTaskRow>(
            list.Select(t => new CloudTaskRow(
                t,
                _jobsById.GetValueOrDefault(t.Id),
                t.OrderId is not null && ordersById.TryGetValue(t.OrderId, out var order)
                    ? order.CustomerPhone ?? order.TokenNumber
                    : null)));

        OnPropertyChanged(nameof(AllCount));
        OnPropertyChanged(nameof(WaitingCount));
        OnPropertyChanged(nameof(HeldCount));
        OnPropertyChanged(nameof(PrintingCount));
        OnPropertyChanged(nameof(NeedsReviewCount));
        OnPropertyChanged(nameof(DoneTodayCount));
        OnPropertyChanged(nameof(HasSnapshotTasks));
        OnPropertyChanged(nameof(TasksCountText));
    }

    private static bool Contains(string? haystack, string needle) =>
        haystack?.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

    // ── Row actions (optimistic disabled state → server call → re-fetch) ──

    [RelayCommand]
    private Task HoldAsync(CloudTaskRow? row) =>
        RunRowActionAsync(row, r => _backend.QueueActionAsync(r.Id, QueueAction.Hold));

    [RelayCommand]
    private Task ReleaseAsync(CloudTaskRow? row) =>
        RunRowActionAsync(row, r => _backend.QueueActionAsync(r.Id, QueueAction.Release));

    /// <summary>Priority toggle: urgent → normal (0), normal → urgent (10).
    /// The server 400s any other value — only 0/10 are ever sent.</summary>
    [RelayCommand]
    private Task TogglePriorityAsync(CloudTaskRow? row) =>
        RunRowActionAsync(row, r => _backend.QueueActionAsync(
            r.Id, QueueAction.Priority, priority: r.IsUrgent ? 0 : 10));

    [RelayCommand]
    private Task ToTopAsync(CloudTaskRow? row) =>
        RunRowActionAsync(row, r => _backend.QueueActionAsync(r.Id, QueueAction.ToTop));

    /// <summary>Reprint a terminal task — the view confirms first ("Server
    /// will re-queue this for a new physical attempt. Continue?").</summary>
    [RelayCommand]
    private Task ReprintAsync(CloudTaskRow? row) =>
        RunRowActionAsync(row, r => _backend.QueueActionAsync(r.Id, QueueAction.Reprint));

    [RelayCommand]
    private Task ResolveCompletedAsync(CloudTaskRow? row) =>
        RunRowActionAsync(row, r => _backend.ResolveJobAsync(r.Id, "completed"));

    [RelayCommand]
    private Task ResolveFailedAsync(CloudTaskRow? row) =>
        RunRowActionAsync(row, r => _backend.ResolveJobAsync(r.Id, "failed"));

    /// <summary>
    /// The one action pipeline: disable the row's buttons optimistically,
    /// call the server, then ALWAYS re-fetch the snapshot (success and
    /// failure — the server state is the truth, rows are never patched
    /// locally). Failures surface in the transient strip under the header
    /// and auto-clear on the next successful refresh.
    /// </summary>
    private async Task RunRowActionAsync(CloudTaskRow? row, Func<CloudTaskRow, Task> action)
    {
        if (row is null || row.IsBusy) return;
        row.IsBusy = true;
        ActionError = null; // a new action supersedes the previous notice
        try
        {
            await action(row);
        }
        catch (JobNotInReviewException)
        {
            // The job left needs_review/uncertain between the refresh and the
            // tap (another operator, a terminal agent report, or the server's
            // stale-recovery worker). Friendly message + refresh, no error.
            ActionError = "This job is no longer waiting for review — refreshing.";
        }
        catch (PrintShopApiException ex)
        {
            ActionError = ex.ErrorCode == "UNAUTHORIZED"
                ? "Your session has expired — sign in again to manage the queue."
                : ex.Message;
        }
        catch (Exception ex)
        {
            ActionError = ex.Message;
        }
        finally
        {
            await RefreshAfterActionAsync();
            // If the re-fetch failed (network down), the rebuild never ran and
            // this stale row would stay disabled forever — re-enable it so the
            // operator can retry; the strip explains the failure. On a
            // successful refresh this is a detached row and the set is a no-op.
            row.IsBusy = false;
        }
    }
}

/// <summary>
/// One row on the cloud queue board. Wraps the server's <see cref="CloudQueueTask"/>
/// plus the joined job enrichment (attempts/last error) and the customer
/// reference from the local orders snapshot. Rows are rebuilt from scratch on
/// every refresh — only <see cref="IsBusy"/> (the optimistic action state)
/// ever changes in place.
/// </summary>
public sealed partial class CloudTaskRow : ObservableObject
{
    public CloudTaskRow(CloudQueueTask task, ShopJobSummary? job, string? customerRef)
    {
        Task = task;
        Job = job;
        CustomerRef = customerRef;
    }

    public CloudQueueTask Task { get; }
    public ShopJobSummary? Job { get; }
    public string? CustomerRef { get; }

    // ── Straight passthrough / display projections ──

    public string Id => Task.Id;
    public string ShortId => Task.Id.Length <= 8 ? Task.Id : Task.Id[..8];
    public string Status => Task.Status;
    public string StatusLabel => CloudQueueStatuses.Label(Task.Status);
    public string ExecutorLabel => Task.ExecutorLabel;
    public string ExecutorMode => Task.ExecutorMode;
    public DateTimeOffset CreatedAt => Task.CreatedAt;
    public string? OrderId => Task.OrderId;

    public string ShortOrderId => string.IsNullOrEmpty(Task.OrderId)
        ? "—"
        : Task.OrderId.Length <= 8 ? Task.OrderId : Task.OrderId[..8];

    public bool IsUrgent => Task.Priority == 10;
    public bool IsHeld => Task.IsHeld;
    public bool IsPrinting => Task.Status == "printing";
    public bool IsTerminal => CloudQueueStatuses.IsTerminal(Task.Status);
    public bool NeedsReview => CloudQueueStatuses.IsReview(Task.Status);

    /// <summary>Document (compact): kind + set label + copies + color mode.</summary>
    public string DocumentTitle
    {
        get
        {
            var title = Task.Kind switch
            {
                "full" => "Full document",
                "color_set" => "Color set",
                "bw_set" => "B&W set",
                null or "" => "Print task",
                _ => Task.Kind,
            };
            return string.IsNullOrEmpty(Task.SetLabel) ? title : $"{title} {Task.SetLabel}";
        }
    }

    public string DocumentDetails
    {
        get
        {
            var parts = new List<string>(2);
            if (Task.Copies is int copies)
                parts.Add(copies == 1 ? "1 copy" : $"{copies} copies");
            if (Task.ColorMode is "color" or "bw")
                parts.Add(Task.ColorMode);
            return string.Join(" · ", parts);
        }
    }

    // ── Joined job enrichment (attempts + last error) ──

    public string AttemptsText => Job is null ? "—" : Job.Attempts.ToString();
    public string? LastError => Job?.LastError;

    // ── Action applicability (visibility) and enabled state ──

    /// <summary>Hold shows for non-held, non-terminal tasks.</summary>
    public bool ShowHold => !IsHeld && !IsTerminal;
    public bool ShowRelease => IsHeld;
    /// <summary>To top is meaningful only for tasks still moving through the queue.</summary>
    public bool ShowToTop => !IsTerminal && !NeedsReview;
    public bool ShowReprint => IsTerminal;
    public bool ShowResolve => NeedsReview;

    /// <summary>Generic enable for row buttons — cleared while an action is
    /// in flight (the optimistic disabled state).</summary>
    public bool CanAct => !IsBusy;

    /// <summary>The server 400s a hold on a printing job — disable + tooltip.</summary>
    public bool HoldEnabled => !IsBusy && !IsPrinting;
    public string? HoldTooltip => IsPrinting ? "Cannot hold a printing job" : null;

    /// <summary>Urgent rows offer "Normal", normal rows offer "Urgent".</summary>
    public string PriorityActionLabel => IsUrgent ? "Normal" : "Urgent";

    [ObservableProperty] private bool _isBusy;

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanAct));
        OnPropertyChanged(nameof(HoldEnabled));
    }
}

/// <summary>
/// The 12 queue statuses as wire strings (kept as strings — forward-compatible
/// with statuses added server-side) + the groupings the board's filters,
/// chips and pill colors key off.
/// </summary>
internal static class CloudQueueStatuses
{
    public static readonly HashSet<string> Waiting = new(StringComparer.Ordinal) { "queued", "assigned" };
    public static readonly HashSet<string> InFlight = new(StringComparer.Ordinal) { "dispatched", "received", "printing", "spooled" };
    public static readonly HashSet<string> Review = new(StringComparer.Ordinal) { "needs_review", "uncertain" };
    public static readonly HashSet<string> Done = new(StringComparer.Ordinal) { "completed", "printed" };
    public static readonly HashSet<string> Terminal = new(StringComparer.Ordinal) { "completed", "printed", "failed", "cancelled" };

    public static bool IsWaiting(string s) => Waiting.Contains(s);
    public static bool IsInFlight(string s) => InFlight.Contains(s);
    public static bool IsReview(string s) => Review.Contains(s);
    public static bool IsDone(string s) => Done.Contains(s);
    public static bool IsTerminal(string s) => Terminal.Contains(s);

    /// <summary>Friendly label for the status pill (unknown statuses pass through verbatim).</summary>
    public static string Label(string s) => s switch
    {
        "queued" => "Queued",
        "assigned" => "Assigned",
        "dispatched" => "Dispatched",
        "received" => "Received",
        "printing" => "Printing",
        "spooled" => "Spooled",
        "completed" => "Completed",
        "printed" => "Printed",
        "uncertain" => "Uncertain",
        "needs_review" => "Needs review",
        "failed" => "Failed",
        "cancelled" => "Cancelled",
        _ => s,
    };
}
