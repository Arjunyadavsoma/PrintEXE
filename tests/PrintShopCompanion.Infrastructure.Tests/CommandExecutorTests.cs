namespace PrintShopCompanion.Infrastructure.Tests;

using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Commands;
using Xunit;

/// <summary>
/// v1 contract §4 + §8 — tests for the remote-command executor. Covers:
/// - Allowlist validation (reject unsupported command types).
/// - Expiry validation (reject expired commands).
/// - Per-type dispatch: refresh_printers, pause, resume, cancel_job, retry_job,
///   test_print, diagnostics.
/// - Payload parsing for cancel_job/retry_job (jobId from JSON; reject malformed).
/// - Idempotent test_print job id (test-print-&lt;commandId&gt;).
/// - Structured failure results (never throws; returns failed + error message).
/// These are contract-independent unit tests — Linux-buildable test bodies
/// (the project TFM is net10.0-windows but the test bodies use only fakes).
/// </summary>
public class CommandExecutorTests
{
    private static PendingCommand Cmd(string id, string type, string payload = "{}", DateTimeOffset? expiresAt = null) =>
        new()
        {
            Id = id,
            CommandType = type,
            PayloadJson = payload,
            ExpiresAt = expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(5),
        };

    private static CommandExecutor Make(
        out FakeQueue queue,
        out FakePrinter printers,
        out FakeBackend backend,
        out FakeQueueController queueController,
        PrintShopCompanion.Core.Services.RemoteControlHooks? hooks = null)
    {
        queue = new FakeQueue();
        printers = new FakePrinter();
        backend = new FakeBackend();
        queueController = new FakeQueueController();
        var logger = new Microsoft.Extensions.Logging.Abstractions.NullLogger<CommandExecutor>();
        var printerOpts = new FakeOptionsMonitor(new PrinterOptions());
        var layout = new PrintShopCompanion.Infrastructure.Storage.LocalStorageLayout(
            Microsoft.Extensions.Options.Options.Create(
                new PrintShopCompanion.Core.Options.StorageOptions()),
            rootOverride: System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cmdexec-tests"));
        return new CommandExecutor(printers, queue, backend, queueController, printerOpts, layout, logger, hooks: hooks);
    }


    // ─── Unified device control (commands.v2) ────────────────────────────

    [Fact]
    public async Task V2_allowlist_includes_all_new_types()
    {
        // The extended allowlist must recognize every commands.v2 type; the
        // executor no longer rejects them as unsupported.
        string[] v2 =
        [
            CommandType.GetDeviceStatus, CommandType.GetPrinterInventory, CommandType.GetPrinterStatus,
            CommandType.GetQueueSummary, CommandType.GetApplicationVersion, CommandType.RenameDevice,
            CommandType.RenamePrinter, CommandType.SetDefaultPrinter, CommandType.EnablePrinter,
            CommandType.DisablePrinter, CommandType.ApplyPrinterConfiguration, CommandType.RefreshConfiguration,
            CommandType.RestartCloudConnection, CommandType.RequestSafeSync, CommandType.RequestApplicationRestart,
            CommandType.RequestQueueRefresh,
        ];
        foreach (var t in v2)
        {
            CommandType.IsAllowed(t).Should().BeTrue($"type {t} must be allowlisted");
        }
    }

    [Fact]
    public async Task GetApplicationVersion_reports_version_metadata()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(Cmd("v1", CommandType.GetApplicationVersion), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        result.ResultJson.Should().Contain("appVersion");
    }

    [Fact]
    public async Task GetQueueSummary_reports_counts_by_status()
    {
        var exec = Make(out var queue, out _, out _, out _);
        queue.Jobs["j1"] = new PrintJobRecord { JobId = "j1", ShopId = "s", DeviceId = "d", Status = JobStatus.Pending };
        queue.Jobs["j2"] = new PrintJobRecord { JobId = "j2", ShopId = "s", DeviceId = "d", Status = JobStatus.Printed };
        var result = await exec.ExecuteAsync(Cmd("q1", CommandType.GetQueueSummary), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        using var doc = JsonDocument.Parse(result.ResultJson!);
        doc.RootElement.GetProperty("queue").GetProperty("total").GetInt32().Should().Be(2);
        doc.RootElement.GetProperty("queue").GetProperty("pending").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("queue").GetProperty("terminal").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task GetPrinterStatus_reports_all_printers_when_no_name_given()
    {
        var exec = Make(out _, out var printers, out _, out _);
        var result = await exec.ExecuteAsync(Cmd("ps1", CommandType.GetPrinterStatus), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        using var doc = JsonDocument.Parse(result.ResultJson!);
        doc.RootElement.GetProperty("count").GetInt32().Should().Be(printers.Printers.Count);
    }

    [Fact]
    public async Task GetPrinterStatus_fails_for_a_printer_not_on_this_machine()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("ps2", CommandType.GetPrinterStatus, """{"systemName":"Ghost Printer"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("not present on this machine");
    }

    [Fact]
    public async Task SetDefaultPrinter_selects_the_named_printer()
    {
        var exec = Make(out _, out var printers, out _, out _);
        var payload = """{"printerId":"abc12345","systemName":"HP LaserJet"}""";
        var result = await exec.ExecuteAsync(Cmd("sd1", CommandType.SetDefaultPrinter, payload), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        printers.LastSelected.Should().Be("HP LaserJet");
    }

    [Fact]
    public async Task SetDefaultPrinter_fails_without_a_printer_name()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("sd2", CommandType.SetDefaultPrinter, """{"printerId":"abc12345"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("systemName");
    }

    [Fact]
    public async Task ApplyPrinterConfiguration_applies_local_defaults()
    {
        var exec = Make(out _, out _, out _, out _);
        var opts = new PrinterOptions();
        var payload = """{"printerId":"abc12345","systemName":"HP LaserJet","colorMode":"monochrome","paperSize":"a4"}""";
        // Rebuild the executor with visible options.
        var queue = new FakeQueue(); var printers = new FakePrinter(); var backend = new FakeBackend();
        var qc = new FakeQueueController();
        var monitor = new FakeOptionsMonitor(opts);
        var layout = new PrintShopCompanion.Infrastructure.Storage.LocalStorageLayout(
            Microsoft.Extensions.Options.Options.Create(new PrintShopCompanion.Core.Options.StorageOptions()),
            rootOverride: System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cmdexec-tests"));
        exec = new CommandExecutor(printers, queue, backend, qc, monitor, layout,
            new Microsoft.Extensions.Logging.Abstractions.NullLogger<CommandExecutor>());
        var result = await exec.ExecuteAsync(Cmd("ap1", CommandType.ApplyPrinterConfiguration, payload), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        monitor.CurrentValue.DefaultColorMode.Should().Be("monochrome");
        monitor.CurrentValue.DefaultPaperSize.Should().Be("a4");
    }

    [Fact]
    public async Task RestartCloudConnection_fails_honestly_when_not_wired()
    {
        // No hooks wired in the unit-test executor → honest failure, never a fake success.
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(Cmd("rc1", CommandType.RestartCloudConnection), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("not wired");
    }

    [Fact]
    public async Task RequestApplicationRestart_fails_honestly_when_not_wired()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(Cmd("rr1", CommandType.RequestApplicationRestart), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("not wired");
    }

    [Fact]
    public async Task RequestApplicationRestart_succeeds_and_reports_the_hook_detail_when_wired()
    {
        // The WPF App wires this hook (App.xaml.cs, ADR-14.4 safe restart);
        // this test proves the executor honors a wired hook and surfaces its
        // human-readable detail — including the App's honest 'deferred'
        // outcome when a print job is in flight (the hook itself performs
        // the in-flight check; the executor is transport, not policy).
        var hooks = new PrintShopCompanion.Core.Services.RemoteControlHooks
        {
            RequestApplicationRestart = _ => Task.FromResult("restart scheduled: no print job in flight"),
        };
        var exec = Make(out _, out _, out _, out _, hooks);
        var result = await exec.ExecuteAsync(Cmd("rr2", CommandType.RequestApplicationRestart), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        result.ResultJson.Should().Contain("restart scheduled");
    }

    [Fact]
    public async Task Server_owned_state_commands_acknowledge()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("rn1", CommandType.RenamePrinter, """{"printerId":"abc12345","systemName":"X","displayName":"Counter"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        result.ResultJson.Should().Contain("server");
    }

    /// <summary>Phase 3 — fake IQueueController for pause/resume command tests.</summary>
    private sealed class FakeQueueController : IQueueController
    {
        public bool IsPaused { get; private set; }
        public int PauseCalls { get; private set; }
        public int ResumeCalls { get; private set; }
        public Task PauseAsync(CancellationToken ct = default) { PauseCalls++; IsPaused = true; return Task.CompletedTask; }
        public Task ResumeAsync(CancellationToken ct = default) { ResumeCalls++; IsPaused = false; return Task.CompletedTask; }
    }

    // ─── allowlist + expiry ───────────────────────────────────────────────

    [Fact]
    public async Task Rejects_unsupported_command_type()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(Cmd("c1", "run_shell"), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("Unsupported command type 'run_shell'");
    }

    [Fact]
    public async Task Rejects_expired_command()
    {
        var exec = Make(out _, out _, out _, out _);
        var expired = Cmd("c2", CommandType.RefreshPrinters,
            expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1));
        var result = await exec.ExecuteAsync(expired, CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("Command expired");
    }

    // ─── refresh_printers ─────────────────────────────────────────────────

    [Fact]
    public async Task RefreshPrinters_returns_discovered_printers_and_pushes_heartbeat()
    {
        var exec = Make(out _, out var printers, out var backend, out _);
        var result = await exec.ExecuteAsync(Cmd("c3", CommandType.RefreshPrinters), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        backend.Heartbeats.Should().Be(1, "refresh_printers pushes printerName via heartbeat");
        printers.DiscoverCalls.Should().Be(1);
        using var doc = JsonDocument.Parse(result.ResultJson!);
        doc.RootElement.GetProperty("count").GetInt32().Should().Be(printers.Printers.Count);
    }

    // ─── pause / resume (wiring pending — recorded as succeeded with a note) ─

    [Theory]
    [InlineData(CommandType.Pause)]
    [InlineData(CommandType.Resume)]
    public async Task Pause_and_Resume_drive_the_queue_controller_Phase3(string type)
    {
        // Phase 3 (brief §7): pause/resume now ACTUALLY call the JobProcessor
        // (via IQueueController) instead of returning a "wiring pending" stub.
        var exec = Make(out _, out _, out _, out var queueController);
        var result = await exec.ExecuteAsync(Cmd("c4", type), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        using var doc = JsonDocument.Parse(result.ResultJson!);
        if (type == CommandType.Pause)
        {
            doc.RootElement.GetProperty("paused").GetBoolean().Should().BeTrue();
            queueController!.PauseCalls.Should().Be(1);
            queueController.IsPaused.Should().BeTrue();
        }
        else
        {
            doc.RootElement.GetProperty("resumed").GetBoolean().Should().BeTrue();
            queueController!.ResumeCalls.Should().Be(1);
            queueController.IsPaused.Should().BeFalse();
        }
    }

    // ─── cancel_job / retry_job ───────────────────────────────────────────

    [Fact]
    public async Task CancelJob_cancels_the_named_job()
    {
        var exec = Make(out var queue, out _, out _, out _);
        queue.Jobs["job-xyz"] = MakeJob("job-xyz", JobStatus.Pending);
        var result = await exec.ExecuteAsync(
            Cmd("c5", CommandType.CancelJob, """{"jobId":"job-xyz"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        queue.Jobs["job-xyz"].Status.Should().Be(JobStatus.Cancelled);
    }

    [Fact]
    public async Task CancelJob_rejects_payload_missing_jobId()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("c6", CommandType.CancelJob, "{}"), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("missing 'jobId'");
    }

    [Fact]
    public async Task CancelJob_rejects_malformed_json_payload()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("c7", CommandType.CancelJob, "not-json"), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("not valid JSON");
    }

    [Fact]
    public async Task CancelJob_rejects_a_job_already_in_the_spooler_PhaseF()
    {
        // Phase F §D: a job in Spooled/Printing is already in the Windows
        // spooler — cancelling the local row would NOT stop the physical print.
        var exec = Make(out var queue, out _, out _, out _);
        queue.Jobs["job-sp"] = MakeJob("job-sp", JobStatus.Spooled);
        var result = await exec.ExecuteAsync(
            Cmd("c-sp", CommandType.CancelJob, """{"jobId":"job-sp"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("already in the Windows spooler");
        queue.Jobs["job-sp"].Status.Should().Be(JobStatus.Spooled, "the local row was NOT cancelled");
    }

    [Fact]
    public async Task CancelJob_rejects_an_uncertain_job_PhaseF()
    {
        // Phase F §D: an uncertain-outcome job requires operator resolution,
        // not a remote cancel.
        var exec = Make(out var queue, out _, out _, out _);
        queue.Jobs["job-u"] = MakeJob("job-u", JobStatus.UncertainSpooled);
        var result = await exec.ExecuteAsync(
            Cmd("c-u", CommandType.CancelJob, """{"jobId":"job-u"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("uncertain physical outcome");
    }

    [Fact]
    public async Task CancelJob_is_a_no_op_for_terminal_jobs()
    {
        var exec = Make(out var queue, out _, out _, out _);
        queue.Jobs["job-done"] = MakeJob("job-done", JobStatus.Printed);
        var result = await exec.ExecuteAsync(
            Cmd("c-done", CommandType.CancelJob, """{"jobId":"job-done"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        using var doc = JsonDocument.Parse(result.ResultJson!);
        doc.RootElement.GetProperty("cancelled").GetBoolean().Should().BeFalse("a terminal job is a no-op");
    }

    [Fact]
    public async Task RetryJob_requeues_failed_job_to_Pending()
    {
        var exec = Make(out var queue, out _, out _, out _);
        queue.Jobs["job-f"] = MakeJob("job-f", JobStatus.Failed);
        var result = await exec.ExecuteAsync(
            Cmd("c8", CommandType.RetryJob, """{"jobId":"job-f"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        queue.Jobs["job-f"].Status.Should().Be(JobStatus.Pending,
            "retry_job resets a Failed job to Pending so the JobProcessor can re-attempt");
        queue.Jobs["job-f"].AttemptCount.Should().Be(0, "attempt count is reset on retry");
        queue.Jobs["job-f"].LastError.Should().BeNull();
    }

    [Fact]
    public async Task RetryJob_rejects_non_Failed_job()
    {
        var exec = Make(out var queue, out _, out _, out _);
        queue.Jobs["job-p"] = MakeJob("job-p", JobStatus.Printed);
        var result = await exec.ExecuteAsync(
            Cmd("c9", CommandType.RetryJob, """{"jobId":"job-p"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("only Failed jobs can be retried");
    }

    [Fact]
    public async Task RetryJob_reports_failed_for_unknown_job()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("c10", CommandType.RetryJob, """{"jobId":"missing"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("not found");
    }

    [Theory]
    [InlineData(JobStatus.UncertainSpooled)]
    [InlineData(JobStatus.OutcomeUnknown)]
    public async Task RetryJob_NEVER_retries_an_uncertain_outcome_job_PhaseF(JobStatus uncertain)
    {
        // Phase F §A acceptance criterion #9: "Existing print-job recovery does
        // not turn uncertain outcomes into automatic reprints." A remote
        // retry_job for an uncertain job is rejected — the shopkeeper must
        // resolve manually (verify the paper, then mark Resolved or Reprint).
        var exec = Make(out var queue, out _, out _, out _);
        queue.Jobs["job-u"] = MakeJob("job-u", uncertain);
        var result = await exec.ExecuteAsync(
            Cmd("c-u", CommandType.RetryJob, """{"jobId":"job-u"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("uncertain physical outcome");
        result.Error.Should().Contain("DUPLICATE");
        queue.Jobs["job-u"].Status.Should().Be(uncertain, "the uncertain job was NOT reset to Pending");
    }

    // ─── test_print (must enqueue a durable job, NOT call the spooler directly) ─

    [Fact]
    public async Task TestPrint_enqueues_durable_job_with_stable_idempotent_id_when_authorized()
    {
        var exec = Make(out var queue, out var printers, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("c11", CommandType.TestPrint, """{"authorizedBy":"alice@shop"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        using var doc = JsonDocument.Parse(result.ResultJson!);
        var jobId = doc.RootElement.GetProperty("jobId").GetString()!;
        jobId.Should().Be("test-print-c11",
            "the test-print JobId is derived from the command id so a duplicate test_print command is idempotent");
        queue.Jobs.Should().ContainKey(jobId);
        queue.Jobs[jobId].Status.Should().Be(JobStatus.Pending);
        queue.Jobs[jobId].Title.Should().Contain("Test Print");
        // Phase 11 regression: the job must carry a REAL generated test page -
        // PdfUrl=null + no LocalPdfPath used to be permanently failed by the
        // JobProcessor ("Job has no PDF URL"), so remote test_print never printed.
        queue.Jobs[jobId].LocalPdfPath.Should().NotBeNullOrEmpty(
            "the test_print job must carry the generated test page");
        File.Exists(queue.Jobs[jobId].LocalPdfPath).Should().BeTrue(
            "the generated test page must exist on disk for the processor to reuse");
        doc.RootElement.GetProperty("authorizedBy").GetString().Should().Be("alice@shop");
        printers.SubmitCalls.Should().Be(0, "test_print MUST NOT call the spooler directly — it enqueues a durable job");
    }

    [Fact]
    public async Task TestPrint_rejects_without_explicit_operator_authorization_PhaseF()
    {
        // Phase F §D: test_print never silently prints paper. The payload MUST
        // carry an `authorizedBy` field naming the operator who confirmed on
        // the web dashboard.
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(Cmd("c-tp", CommandType.TestPrint), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("authorizedBy");
    }

    [Fact]
    public async Task TestPrint_rejects_unknown_payload_fields_PhaseF()
    {
        // Phase F §D: the test_print schema is exactly {authorizedBy}; unknown
        // fields are rejected (no shell/file/URL injection surface).
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("c-tp2", CommandType.TestPrint, """{"authorizedBy":"alice","printer":"/tmp/x.ps"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("unknown field");
    }

    [Fact]
    public async Task TestPrint_rejects_when_no_printer_selected_PhaseF()
    {
        var exec = Make(out _, out var printers, out _, out _);
        printers.SelectedPrinter = null;   // no printer selected
        var result = await exec.ExecuteAsync(
            Cmd("c-tp3", CommandType.TestPrint, """{"authorizedBy":"alice"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("No printer is selected");
    }

    // ─── diagnostics ──────────────────────────────────────────────────────

    [Fact]
    public async Task Diagnostics_returns_companion_version_and_queue_summary()
    {
        var exec = Make(out var queue, out _, out _, out _);
        queue.Jobs["j1"] = MakeJob("j1", JobStatus.Pending);
        queue.Jobs["j2"] = MakeJob("j2", JobStatus.Printed);
        var result = await exec.ExecuteAsync(Cmd("c12", CommandType.Diagnostics), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        using var doc = JsonDocument.Parse(result.ResultJson!);
        doc.RootElement.GetProperty("companionVersion").GetString().Should().NotBeNullOrEmpty();
        doc.RootElement.GetProperty("queueSummary").GetProperty("Pending").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("queueSummary").GetProperty("Printed").GetInt32().Should().Be(1);
    }

    // ─── fakes ────────────────────────────────────────────────────────────

    private static PrintJobRecord MakeJob(string id, JobStatus status) => new()
    {
        JobId = id,
        ShopId = "shop",
        DeviceId = "dev",
        Title = id,
        Status = status,
        CreatedAt = DateTimeOffset.UtcNow,
        QueuedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private sealed class FakeQueue : IJobQueue
    {
        public readonly Dictionary<string, PrintJobRecord> Jobs = new();
        public Task<PrintJobRecord> EnqueueAsync(PrintJobRecord job, CancellationToken ct = default)
        {
            if (!Jobs.ContainsKey(job.JobId)) Jobs[job.JobId] = job;
            return Task.FromResult(Jobs[job.JobId]);
        }
        public Task<PrintJobRecord?> DequeueAsync(CancellationToken ct = default) => Task.FromResult<PrintJobRecord?>(null);
        public Task UpdateAsync(PrintJobRecord job, CancellationToken ct = default) { Jobs[job.JobId] = job; return Task.CompletedTask; }
        public Task MarkPrintedAsync(string jobId, DateTimeOffset printedAt, int spoolerJobId, CancellationToken ct = default) => Task.CompletedTask;
        public Task MarkReportedPrintedAsync(string jobId, CancellationToken ct = default) => Task.CompletedTask;
        public Task MarkFailedAsync(string jobId, string error, bool permanent, CancellationToken ct = default) => Task.CompletedTask;
        public Task ReleaseAsync(string jobId, CancellationToken ct = default) => Task.CompletedTask;
        public Task CancelAsync(string jobId, CancellationToken ct = default)
        {
            if (Jobs.TryGetValue(jobId, out var j)) j.Status = JobStatus.Cancelled;
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<PrintJobRecord>> ListAsync(JobStatus? filterStatus = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PrintJobRecord>>(Jobs.Values.ToList());
        public Task ReplayInFlightAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PurgeTerminalAsync(TimeSpan olderThan, CancellationToken ct = default) => Task.CompletedTask;
        public Task MarkUncertainAsync(string jobId, string reason, CancellationToken ct = default) => Task.CompletedTask;
        public Task MarkOutcomeUnknownAsync(string jobId, string reason, CancellationToken ct = default) => Task.CompletedTask;
        public Task MarkResolvedByOperatorAsync(string jobId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakePrinter : IPrinterService
    {
        public readonly List<PrinterInfo> Printers = new()
        {
            new() { FullName = "HP LaserJet", DisplayName = "HP LaserJet" },
            new() { FullName = "Canon MF", DisplayName = "Canon MF" },
        };
        public int DiscoverCalls;
        public int SubmitCalls;
        /// <summary>Phase F — set to null to simulate "no printer selected" (test_print should reject).</summary>
        public PrinterInfo? SelectedPrinter;

        public FakePrinter() { SelectedPrinter = Printers[0]; }

        public IReadOnlyList<PrinterInfo> DiscoverPrinters() { DiscoverCalls++; return Printers; }
        public PrinterInfo? GetSelectedPrinter() => SelectedPrinter;
        public string? LastSelected;
        public Task SelectPrinterAsync(string printerFullName, CancellationToken ct = default)
        {
            LastSelected = printerFullName;
            SelectedPrinter = Printers.FirstOrDefault(p => string.Equals(p.FullName, printerFullName, StringComparison.OrdinalIgnoreCase)) ?? SelectedPrinter;
            return Task.CompletedTask;
        }
        public Task<SpoolSubmission> SubmitAsync(PrintJobRecord job, CancellationToken ct = default)
        {
            SubmitCalls++;
            return Task.FromResult(new SpoolSubmission(1, job.PrinterName ?? "x", DateTimeOffset.UtcNow));
        }
        public Task<bool> HasPrintedAsync(int spoolerJobId, CancellationToken ct = default) => Task.FromResult(true);
        public Task<TestPrintResult> TestPrintAsync(string printerFullName, CancellationToken ct = default)
            => Task.FromResult(new TestPrintResult { Success = true, SpoolerJobId = 1 });
    }

    private sealed class FakeBackend : IPrintShopBackend
    {
        public Task<PrintShopCompanion.Core.Models.ShopSnapshot> GetShopSnapshotAsync(CancellationToken cancellationToken = default) => throw new PrintShopCompanion.Core.Contracts.DeviceTokenRejectedException("no device in fake");
        public bool IsAuthenticated => true;
        public ShopInfo? CurrentShop => new() { Id = "shop", Name = "Shop", Slug = "s", BaseUrl = new Uri("https://x"), ApiBasePath = "/api/v1" };
        public DeviceRegistration? CurrentDevice => new() { DeviceId = "dev", ShopId = "shop", Hostname = "h", OperatingSystem = "os", AppVersion = "0", RegisteredAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow, Revoked = false };
        public int Heartbeats;
        public Task PairWithDeviceTokenAsync(string deviceToken, CancellationToken ct = default) => Task.CompletedTask;
        public Task<PairResult> PairWithTicketAsync(string ticket, string deviceName, string? version, string? os, string? printerName, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<IReadOnlyList<PendingCommand>> FetchPendingCommandsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PendingCommand>>(new List<PendingCommand>());
        public Task<CommandReportResult> ReportCommandStatusAsync(string commandId, string status, string? resultJson, CancellationToken ct = default)
            => Task.FromResult(new CommandReportResult(CommandId: "test", Status: "succeeded", UpdatedAt: DateTimeOffset.UtcNow));
        public Task<string> ExchangeDeviceTokenForJwtAsync(CancellationToken ct = default) => Task.FromResult("jwt");
        public Task<bool> IsReachableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<HeartbeatResult> HeartbeatAsync(CancellationToken ct = default, string? printerName = null)
        {
            Heartbeats++;
            return Task.FromResult(new HeartbeatResult(DateTimeOffset.UtcNow, true, null));
        }
        public Task<TokenRotationResult> RotateDeviceTokenAsync(CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<IReadOnlyList<PrintJobRecord>> FetchPendingJobsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PrintJobRecord>>(new List<PrintJobRecord>());
        public Task SyncPrintersAsync(System.Collections.Generic.IReadOnlyList<PrintShopCompanion.Core.Models.PrinterInventoryEntry> printers, CancellationToken ct = default) => Task.CompletedTask;

        public Task<JobStatusReport> ReportJobStatusAsync(string jobId, string status, string? printerName, string? errorMessage, int? attempt = null, CancellationToken ct = default)
            => Task.FromResult(new JobStatusReport(jobId, status, true, false, null));
        public Task<DownloadedPdf> DownloadPdfAsync(string jobId, Uri pdfUrl, string? expectedSha256, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task RevokeDeviceAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<SyncPullResult> SyncPullAsync(string? cursor, int limit, CancellationToken ct = default)
            => Task.FromResult(new SyncPullResult(new List<SyncChange>(), null, false));
        public Task<SyncPushResult> SyncPushAsync(object changes, CancellationToken ct = default)
            => Task.FromResult(new SyncPushResult(new List<SyncPushResultItem>()));
        public Task<SyncStatusResult> SyncStatusAsync(CancellationToken ct = default)
            => Task.FromResult(new SyncStatusResult("dev", "shop", null, null, null, true));
        public Task<ReceiptAcknowledgement> MarkJobReceivedAsync(string jobId, string checksum, long fileSize, DateTimeOffset receivedAt, CancellationToken ct = default)
            => Task.FromResult(new ReceiptAcknowledgement(jobId, "received", "local_verified", DateTimeOffset.UtcNow, false, null));
    }

    private sealed class FakeOptionsMonitor : Microsoft.Extensions.Options.IOptionsMonitor<PrinterOptions>
    {
        private readonly PrinterOptions _current;
        public FakeOptionsMonitor(PrinterOptions current) => _current = current;
        public PrinterOptions CurrentValue => _current;
        public PrinterOptions Get(string? name) => _current;
        public IDisposable? OnChange(Action<PrinterOptions, string?> listener) => null!;
    }
}
