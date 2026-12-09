namespace PrintShopCompanion.App.ViewModels;

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Infrastructure.Connection;

/// <summary>
/// Queue page: the local durable queue with the honest operator actions —
/// an UncertainSpooled/OutcomeUnknown job is NEVER auto-retried; the operator
/// verifies the paper and resolves it (mark printed) or retries it once.
/// </summary>
public sealed partial class QueueViewModel : ObservableObject
{
    private readonly IJobQueue _queue;
    private readonly CloudLink _link;

    /// <summary>One row of the queue list: the record + the display-shaped fields.</summary>
    public sealed record QueueItem(
        PrintJobRecord Record,
        string Badge,
        bool ShowResolve,
        bool ShowRetry,
        bool ShowCancel)
    {
        public string JobId => Record.JobId;
        public string Title => Record.Title;
        public string? LastError => Record.LastError;
        public DateTimeOffset QueuedAt => Record.QueuedAt;
    }

    public ObservableCollection<QueueItem> Jobs { get; } = new();
    [ObservableProperty] private bool _busy;

    public QueueViewModel(IJobQueue queue, CloudLink link)
    {
        _queue = queue;
        _link = link;
        link.JobEnqueued += _ => { var ignored = ReloadAsync(); };
        _ = ReloadAsync();
    }

    public async Task ReloadAsync()
    {
        var jobs = await _queue.ListAsync();
        Jobs.Clear();
        foreach (var job in jobs)
            Jobs.Add(new QueueItem(job, StatusBadge(job.Status), NeedsOperator(job.Status), CanRetry(job.Status), CanCancel(job.Status)));
        OnPropertyChanged(nameof(Jobs));
    }

    /// <summary>Operator verified the paper — mark resolved (never automatic).</summary>
    public async Task ResolveAsync(QueueItem item)
    {
        Busy = true;
        try
        {
            await _queue.MarkResolvedByOperatorAsync(item.Record.JobId);
            await ReloadAsync();
        }
        finally { Busy = false; }
    }

    /// <summary>Operator chose to print it once more — release back to Pending (attempt count is kept).</summary>
    public async Task RetryAsync(QueueItem item)
    {
        Busy = true;
        try
        {
            await _queue.ReleaseAsync(item.Record.JobId);
            await ReloadAsync();
        }
        finally { Busy = false; }
    }

    public async Task CancelAsync(QueueItem item)
    {
        Busy = true;
        try
        {
            await _queue.CancelAsync(item.Record.JobId);
            await ReloadAsync();
        }
        finally { Busy = false; }
    }

    public static string StatusBadge(JobStatus status) => status switch
    {
        JobStatus.Pending => "queued",
        JobStatus.Downloading => "downloading",
        JobStatus.Rendering => "rendering",
        JobStatus.Spooled => "spooled",
        JobStatus.Printed => "printed",
        JobStatus.ReportedPrinted => "reported",
        JobStatus.Failed => "failed",
        JobStatus.Cancelled => "cancelled",
        JobStatus.UncertainSpooled => "needs review",
        JobStatus.OutcomeUnknown => "needs review",
        _ => status.ToString().ToLowerInvariant(),
    };

    public static bool NeedsOperator(JobStatus status) =>
        status is JobStatus.UncertainSpooled or JobStatus.OutcomeUnknown;
    public static bool CanRetry(JobStatus status) => status is JobStatus.Failed or JobStatus.UncertainSpooled or JobStatus.OutcomeUnknown;
    public static bool CanCancel(JobStatus status) => status is JobStatus.Pending or JobStatus.Downloading;
}
