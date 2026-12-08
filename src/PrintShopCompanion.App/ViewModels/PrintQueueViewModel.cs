namespace PrintShopCompanion.App.ViewModels;

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.App.Services;
using PrintShopCompanion.Infrastructure.Backend;

/// <summary>
/// Print Queue page — LIVE. Two refresh sources feed it:
///   1. The shared <see cref="ShopDataStore"/>'s QueueRevision (bumped when a
///      Socket.IO job.dispatch arrives or a job event is seen).
///   2. A 3s DispatcherTimer matching the command-poll cadence — covers local
///      JobProcessor transitions (downloading → printing → printed/failed).
/// Previously the page ONLY refreshed when reopened, so the shopkeeper saw
/// stale queue state that disagreed with both the webpage and reality.
/// </summary>
public partial class PrintQueueViewModel : ObservableObject
{
    private readonly IJobQueue _queue;
    private readonly ShopDataStore _store;
    private readonly IShopBackend _backend;
    private readonly DispatcherTimer _poll;

    [ObservableProperty]
    private ObservableCollection<PrintJobRecord> _jobs = new();

    [ObservableProperty]
    private JobStatus? _statusFilter;

    [ObservableProperty]
    private PrintJobRecord? _selected;

    /// <summary>
    /// v1.1 wave 1: transient operator feedback (cloud-resolution outcomes —
    /// e.g. "the cloud no longer lists this job as needing review").
    /// </summary>
    [ObservableProperty]
    private string? _statusMessage;

    // Summary counts for the header chips (web print-jobs parity).
    public int PendingCount => CountOf(JobStatus.Pending);
    public int ActiveCount => CountOf(JobStatus.Downloading) + CountOf(JobStatus.Rendering)
                            + CountOf(JobStatus.Spooled) + CountOf(JobStatus.UncertainSpooled)
                            + CountOf(JobStatus.OutcomeUnknown);
    public int PrintedCount => CountOf(JobStatus.Printed) + CountOf(JobStatus.ReportedPrinted);
    public int FailedCount => CountOf(JobStatus.Failed);

    public PrintQueueViewModel(IJobQueue queue, ShopDataStore store, IShopBackend backend)
    {
        _queue = queue;
        _store = store;
        _backend = backend;
        _store.PropertyChanged += OnStoreChanged;
        Refresh();

        // 3s cadence = same as the command poll; cheap SQLite reads.
        _poll = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3) };
        _poll.Tick += async (_, _) => await RefreshSilentlyAsync();
        _poll.Start();
    }

    /// <summary>Phase 11 (P1 leak): stop the 3s poll and detach from the
    /// singleton store when the view unloads. Transient view models used to
    /// accumulate one timer + subscription PER navigation, so every visit to
    /// the Print Queue page added another UI-thread DB query forever.</summary>
    public void Detach()
    {
        _poll.Stop();
        _store.PropertyChanged -= OnStoreChanged;
    }

    private void OnStoreChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShopDataStore.QueueRevision)) _ = RefreshSilentlyAsync();
    }

    private int CountOf(JobStatus s) => Jobs.Count(j => j.Status == s);

    private void NotifyCounts()
    {
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(ActiveCount));
        OnPropertyChanged(nameof(PrintedCount));
        OnPropertyChanged(nameof(FailedCount));
    }

    private int _refreshing;

    /// <summary>Refresh without clobbering the user's selection. Phase 11:
    /// the DB read no longer blocks the UI thread (a .GetAwaiter().GetResult()
    /// sat inside the 3s DispatcherTimer tick - one refactor away from a hard
    /// deadlock), overlapping ticks are collapsed, and failures are logged
    /// instead of crashing the timer.</summary>
    private async Task RefreshSilentlyAsync()
    {
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) == 1) return;
        try
        {
            var selectedId = Selected?.JobId;
            var filter = StatusFilter;
            var all = await _queue.ListAsync(filter);
            Jobs = new ObservableCollection<PrintJobRecord>(all);
            Selected = selectedId is null ? null : Jobs.FirstOrDefault(j => j.JobId == selectedId);
            NotifyCounts();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "PrintQueue refresh failed (non-fatal)");
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
        }
    }

    [RelayCommand]
    public void Refresh()
    {
        _ = RefreshSilentlyAsync();
    }

    partial void OnStatusFilterChanged(JobStatus? value) => _ = RefreshSilentlyAsync();

    [RelayCommand]
    public void SetFilter(string? filter)
    {
        StatusFilter = filter switch
        {
            "Pending" => JobStatus.Pending,
            "Active" => null,   // active statuses are listed on the page; All shows everything
            "Printed" => JobStatus.Printed,
            "Failed" => JobStatus.Failed,
            _ => null,
        };
        if (filter == "Active") { /* filter via predicate below */ }
    }

    [RelayCommand]
    private async Task RetryAsync()
    {
        if (Selected is null) return;
        // Phase 11: uncertain outcomes require the explicit Reprint/reconcile
        // decision (possible duplicate physical print) - never a plain retry.
        if (Selected.Status is JobStatus.UncertainSpooled or JobStatus.OutcomeUnknown)
            return;
        await _queue.ReleaseAsync(Selected.JobId);
        _ = RefreshSilentlyAsync();
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (Selected is null) return;
        await _queue.CancelAsync(Selected.JobId);
        _ = RefreshSilentlyAsync();
    }

    [RelayCommand]
    private async Task ClearFailedAsync()
    {
        // Drop all terminal-failed jobs from the queue (operator-only).
        foreach (var j in await _queue.ListAsync(JobStatus.Failed))
            await _queue.CancelAsync(j.JobId);
        _ = RefreshSilentlyAsync();
    }

    /// <summary>
    /// Operator-driven reconciliation — v1.1 wave 1: CLOUD-CONFIRMED. The
    /// verdict is sent to Printelyx Cloud FIRST
    /// (<c>POST /shops/me/jobs/{jobId}/resolve</c>); the local
    /// <see cref="IJobQueue.MarkResolvedByOperatorAsync"/> mark (uncertain →
    /// printed, clearing the retry loop) is applied only after the cloud
    /// accepts it. Only enabled for jobs in <see cref="JobStatus.UncertainSpooled"/>
    /// or <see cref="JobStatus.OutcomeUnknown"/>. <b>Never automatic.</b>
    /// <para>On <see cref="JobNotInReviewException"/> the cloud is AHEAD of
    /// us (another operator resolved it, the agent reported a terminal
    /// status, or the stale-recovery worker moved it on) — apply locally and
    /// refresh. On any other cloud failure the local mark is SKIPPED: the
    /// cloud is the authoritative record, so a local-only resolution would
    /// lie to the operator console.</para>
    /// </summary>
    [RelayCommand]
    private async Task ResolveAsync(string? outcome)
    {
        if (Selected is null) return;
        if (outcome is not ("completed" or "failed")) return;
        if (Selected.Status is not (JobStatus.UncertainSpooled or JobStatus.OutcomeUnknown))
            return;

        var job = Selected;
        StatusMessage = null;
        try
        {
            // Cloud FIRST — the operator console's queue is the authority.
            await _backend.ResolveJobAsync(job.JobId, outcome, note: null);
            // Cloud accepted → apply the local reconciliation mark. The local
            // queue's only operator-reconciliation primitive is
            // MarkResolvedByOperatorAsync (uncertain → printed, ends the
            // local retry loop); the outcome itself lives in the cloud.
            await _queue.MarkResolvedByOperatorAsync(job.JobId);
        }
        catch (JobNotInReviewException)
        {
            StatusMessage = "The cloud no longer lists this job as needing review — applying locally and refreshing.";
            await _queue.MarkResolvedByOperatorAsync(job.JobId);
        }
        catch (Exception ex)
        {
            // Real failure (network, rate limit, UNAUTHORIZED…): do NOT mark
            // locally — surface it; the cloud stays authoritative.
            StatusMessage = $"Could not confirm the resolution with Printelyx Cloud — the job was NOT marked locally. ({ex.Message})";
            Serilog.Log.Warning(ex, "Cloud resolve failed for job {JobId} ({Outcome}) — local mark skipped",
                job.JobId, outcome);
            await RefreshSilentlyAsync();
            return;
        }
        await RefreshSilentlyAsync();
    }

    /// <summary>
    /// Operator-driven reprint. Only enabled for jobs in <see cref="JobStatus.UncertainSpooled"/>
    /// or <see cref="JobStatus.OutcomeUnknown"/> — explicitly tells the queue to retry the
    /// job from the beginning. v1.1 wave 1: LOCAL semantics only — this
    /// re-queues this device's print of a cloud-known job (the cloud-side
    /// re-queue lives on the Print Queue board's Reprint action).
    /// </summary>
    [RelayCommand]
    private async Task ReprintAsync()
    {
        if (Selected is null) return;
        if (Selected.Status is not (JobStatus.UncertainSpooled or JobStatus.OutcomeUnknown))
            return;
        Serilog.Log.Information("Reprint requested for cloud-known job {JobId} — local re-queue only",
            Selected.JobId);
        await _queue.ReleaseAsync(Selected.JobId);
        _ = RefreshSilentlyAsync();
    }
}
