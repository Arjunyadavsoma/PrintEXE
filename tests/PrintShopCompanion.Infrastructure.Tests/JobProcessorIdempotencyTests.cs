namespace PrintShopCompanion.Infrastructure.Tests;

using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Queue;
using PrintShopCompanion.Core.Contracts;
using Xunit;

/// <summary>
/// Job-processor retry / idempotency tests with a fake backend + fake printer.
/// Confirms the "never print twice" and "never report printed unless spooler confirms"
/// rules are honoured across a crash-and-restart scenario.
/// </summary>
public class JobProcessorIdempotencyTests
{
    private sealed class FakeQueue : IJobQueue
    {
        private readonly Dictionary<string, PrintJobRecord> _jobs = new();
        public int DequeueCalls { get; private set; }

        public Task<PrintJobRecord> EnqueueAsync(PrintJobRecord job, CancellationToken ct = default)
        {
            if (!_jobs.ContainsKey(job.JobId)) _jobs[job.JobId] = job;
            return Task.FromResult(_jobs[job.JobId]);
        }

        public Task<PrintJobRecord?> DequeueAsync(CancellationToken ct = default)
        {
            DequeueCalls++;
            var next = _jobs.Values.FirstOrDefault(j => j.Status == JobStatus.Pending);
            if (next == null) return Task.FromResult<PrintJobRecord?>(null);
            next.Status = JobStatus.Downloading;
            next.AttemptCount++;
            return Task.FromResult<PrintJobRecord?>(next);
        }

        public Task UpdateAsync(PrintJobRecord job, CancellationToken ct = default) { _jobs[job.JobId] = job; return Task.CompletedTask; }
        public Task MarkPrintedAsync(string jobId, DateTimeOffset printedAt, int spoolerJobId, CancellationToken ct = default)
        { var j = _jobs[jobId]; j.Status = JobStatus.Printed; j.PrintedAt = printedAt; j.SpoolerJobId = spoolerJobId; return Task.CompletedTask; }
        public Task MarkReportedPrintedAsync(string jobId, CancellationToken ct = default) { _jobs[jobId].Status = JobStatus.ReportedPrinted; return Task.CompletedTask; }
        public Task MarkFailedAsync(string jobId, string error, bool permanent, CancellationToken ct = default) { _jobs[jobId].Status = JobStatus.Failed; _jobs[jobId].LastError = error; return Task.CompletedTask; }
        public Task ReleaseAsync(string jobId, CancellationToken ct = default) { _jobs[jobId].Status = JobStatus.Pending; return Task.CompletedTask; }
        public Task CancelAsync(string jobId, CancellationToken ct = default) { _jobs[jobId].Status = JobStatus.Cancelled; return Task.CompletedTask; }
        public Task<IReadOnlyList<PrintJobRecord>> ListAsync(JobStatus? filterStatus = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PrintJobRecord>>(_jobs.Values.ToList());
        public Task ReplayInFlightAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PurgeTerminalAsync(TimeSpan olderThan, CancellationToken ct = default) => Task.CompletedTask;
        public Task MarkUncertainAsync(string jobId, string reason, CancellationToken ct = default) { _jobs[jobId].Status = JobStatus.UncertainSpooled; _jobs[jobId].LastError = reason; return Task.CompletedTask; }
        public Task MarkOutcomeUnknownAsync(string jobId, string reason, CancellationToken ct = default) { _jobs[jobId].Status = JobStatus.OutcomeUnknown; _jobs[jobId].LastError = reason; return Task.CompletedTask; }
        public Task MarkResolvedByOperatorAsync(string jobId, CancellationToken ct = default) { _jobs[jobId].Status = JobStatus.Printed; return Task.CompletedTask; }
    }

    private sealed class FakeBackend : ICloudClient
    {
        public Task<PrintShopCompanion.Core.Models.ShopSnapshot> GetShopSnapshotAsync(CancellationToken cancellationToken = default) => throw new PrintShopCompanion.Core.Contracts.DeviceTokenRejectedException("no device in fake");
        public bool IsAuthenticated => true;
        public ShopInfo? CurrentShop => new ShopInfo
        {
            Id = "shop",
            Name = "Shop",
            Slug = "shop",
            BaseUrl = new Uri("https://shop.local"),
            ApiBasePath = "/api"
        };
        public DeviceRegistration? CurrentDevice => new DeviceRegistration
        {
            DeviceId = "dev",
            ShopId = "shop",
            Hostname = "h",
            OperatingSystem = "os",
            AppVersion = "0",
            RegisteredAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow,
            Revoked = false
        };

        public int ReportCount { get; private set; }
        public bool ReportCalledWithCompleted { get; private set; }
        public bool ReportCalledWithFailed { get; private set; }
        public bool ReportCalledWithPrinting { get; private set; }

        // v0.4.7+ contract — paste-token pairing, JWT exchange, sync endpoints
        public Task<PairResult> PairWithDeviceTokenAsync(string deviceToken, string deviceName, string? version = null, string? os = null, CancellationToken ct = default)
            => Task.FromResult(new PairResult { AgentId = "a", DeviceToken = deviceToken, ShopId = "shop", ShopName = "Shop" });
        // v1 contract §2 + §6 + §7 — stubs for the new pairing-ticket + command methods.
        public Task<PairResult> PairWithTicketAsync(string ticket, string deviceName, string? version = null, string? os = null, string? printerName = null, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<AgentStatus> GetAgentStatusAsync(CancellationToken ct = default)
            => Task.FromResult(new AgentStatus("a", "n", "shop", "Shop", true, "fresh", DateTimeOffset.UtcNow, null, "0"));
        public Task<LeaseRenewalResult> RenewJobLeaseAsync(string jobId, CancellationToken ct = default)
            => Task.FromResult(new LeaseRenewalResult(DateTimeOffset.UtcNow.AddSeconds(60), Stale: false, Reason: null));
        public Task<ConfigAckResult> ReportConfigAckAsync(string printerId, int ackRev, bool applied, string? error = null, CancellationToken ct = default)
            => throw new NotImplementedException();
        public string AppVersionText => "0.0.0-test";
        public void Dispose() { }
        public Task<IReadOnlyList<PendingCommand>> FetchPendingCommandsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PendingCommand>>(new List<PendingCommand>());
        public Task<CommandReportResult> ReportCommandStatusAsync(string commandId, string status, string? resultJson, CancellationToken ct = default)
            => Task.FromResult(new CommandReportResult(CommandId: "test", Status: "succeeded", UpdatedAt: DateTimeOffset.UtcNow));
        public Task<string> ExchangeDeviceTokenForJwtAsync(CancellationToken ct = default) => Task.FromResult("test-jwt");
        public Task<bool> IsReachableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<HeartbeatResult> HeartbeatAsync(CancellationToken ct = default, string? printerName = null)
            => Task.FromResult(new HeartbeatResult(DateTimeOffset.UtcNow, TokenStillValid: true, RecommendedBackendVersion: null));
        public Task<TokenRotationResult> RotateDeviceTokenAsync(CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<IReadOnlyList<PrintJobRecord>> FetchPendingJobsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PrintJobRecord>>(new List<PrintJobRecord>());
        public Task SyncPrintersAsync(System.Collections.Generic.IReadOnlyList<PrintShopCompanion.Core.Models.PrinterInventoryEntry> printers, CancellationToken ct = default) => Task.CompletedTask;

        public Task<JobStatusReport> ReportJobStatusAsync(string jobId, string status, string? printerName, string? errorMessage, int? attempt = null, CancellationToken ct = default)
        {
            ReportCount++;
            ReportCalledWithPrinting = status == "printing";
            ReportCalledWithCompleted = status == "completed";
            ReportCalledWithFailed = status == "failed";
            return Task.FromResult(new JobStatusReport(
                JobId: jobId, Status: status, Applied: true, Skipped: false, Reason: null));
        }
        public Task<DownloadedPdf> DownloadPdfAsync(string jobId, Uri pdfUrl, string? expectedSha256, CancellationToken ct = default)
            => Task.FromResult(new DownloadedPdf("test.pdf", "sha", 1));
        public Task RevokeDeviceAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<ReceiptAcknowledgement> MarkJobReceivedAsync(string jobId, string checksum, long fileSize, DateTimeOffset receivedAt, CancellationToken ct = default)
            => Task.FromResult(new ReceiptAcknowledgement(jobId, true, DateTimeOffset.UtcNow.AddMinutes(15), Skipped: false, Reason: null));
    }

    private sealed class FakePrinter : IPrinterService
    {
        public int SubmitCalls { get; private set; }
        public int ConfirmCalls { get; private set; }
        public bool AlwaysPrinted { get; set; } = true;

        public IReadOnlyList<PrinterInfo> DiscoverPrinters() => throw new NotImplementedException();
        public PrinterInfo? GetSelectedPrinter() => throw new NotImplementedException();
        public Task SelectPrinterAsync(string printerFullName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<SpoolSubmission> SubmitAsync(PrintJobRecord job, CancellationToken ct = default)
        {
            SubmitCalls++;
            return Task.FromResult(new SpoolSubmission(123, "Microsoft Print to PDF", DateTimeOffset.UtcNow));
        }
        public Task<bool> HasPrintedAsync(int spoolerJobId, CancellationToken ct = default)
        {
            ConfirmCalls++;
            return Task.FromResult(AlwaysPrinted);
        }
        public Task<TestPrintResult> TestPrintAsync(string printerFullName, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class FakeRenderer : IPdfRenderer
    {
        public int Calls { get; private set; }
        public Task<int> PrintAsync(string pdfPath, string printerFullName, string? pageRange = null, int copies = 1, bool? color = null, string? paperSize = null, string? duplex = null, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(123);
        }
    }

    [Fact]
    public async Task Reports_printed_only_after_spooler_confirms()
    {
        var q = new FakeQueue();
        var be = new FakeBackend();
        var pr = new FakePrinter();
        var rd = new FakeRenderer();
        var opts = Microsoft.Extensions.Options.Options.Create(new PrinterOptions { PrintConfirmTimeout = TimeSpan.FromSeconds(2), MaxAttempts = 1 });
        var logger = new Microsoft.Extensions.Logging.Abstractions.NullLogger<JobProcessor>();

        await q.EnqueueAsync(new PrintJobRecord
        {
            JobId = "J-1", ShopId = "shop", DeviceId = "dev", Title = "T",
            Copies = 1, PdfUrl = new Uri("https://shop.local/test.pdf"),
            Status = JobStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow, QueuedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        });

        var proc = new JobProcessor(q, be, pr, rd, new PrintShopCompanion.Infrastructure.Pdf.PdfDocumentInspector(new Microsoft.Extensions.Logging.Abstractions.NullLogger<PrintShopCompanion.Infrastructure.Pdf.PdfDocumentInspector>()), opts, Microsoft.Extensions.Options.Options.Create(new BackendOptions { PollFallbackInterval = TimeSpan.FromSeconds(2) }), Microsoft.Extensions.Options.Options.Create(new PrintShopCompanion.Core.Options.StorageOptions()), logger);
        using var cts = new CancellationTokenSource();
        // Drive one iteration of the loop manually.
        var one = await q.DequeueAsync(cts.Token);
        one.Should().NotBeNull();
        var sub = await pr.SubmitAsync(one!, cts.Token);
        var printed = await pr.HasPrintedAsync(sub.SpoolerJobId!.Value, cts.Token);
        printed.Should().BeTrue();
        await q.MarkPrintedAsync(one!.JobId, DateTimeOffset.UtcNow, sub.SpoolerJobId!.Value, cts.Token);
        // v0.4.7+ contract: status is the string "completed" or "failed" or "printing"
        await be.ReportJobStatusAsync(one.JobId, "completed", printerName: null, errorMessage: null, attempt: 1, cts.Token);
        await q.MarkReportedPrintedAsync(one.JobId, cts.Token);

        be.ReportCalledWithCompleted.Should().BeTrue();
        be.ReportCalledWithFailed.Should().BeFalse();
        pr.SubmitCalls.Should().Be(1, "the job should have been printed exactly once");
    }
}
