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
/// - Phase C (contract v1.3) remote-management types: rename_device,
///   rename_printer, set_default_printer, enable/disable_printer,
///   apply_printer_settings (incl. the config-ack loop), restart_sync,
///   refresh_cloud_connection, restart_application (confirm guard +
///   in-flight-print guard + scheduled relaunch seam).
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
        out FakeQueueController queueController)
        => Make(out queue, out printers, out backend, out queueController, out _);

    /// <summary>
    /// Phase C — full factory: also hands back the (per-test unique, temp-root)
    /// layout so tests can assert on the local stores the Phase C handlers
    /// write (device pairing metadata + cloud printer prefs).
    /// </summary>
    private static CommandExecutor Make(
        out FakeQueue queue,
        out FakePrinter printers,
        out FakeBackend backend,
        out FakeQueueController queueController,
        out PrintShopCompanion.Infrastructure.Storage.LocalStorageLayout layout)
    {
        queue = new FakeQueue();
        printers = new FakePrinter();
        backend = new FakeBackend();
        queueController = new FakeQueueController();
        var logger = new Microsoft.Extensions.Logging.Abstractions.NullLogger<CommandExecutor>();
        var printerOpts = new FakeOptionsMonitor(new PrinterOptions());
        // Per-test unique root (the old fixed root let tests share state), with
        // the device-token path PINNED into it — the pairing-metadata and
        // printer-prefs stores derive their location from the token path /
        // layout root, and an unpinned layout points at the REAL
        // %AppData%\PrintEXE (the same isolation discipline as the other
        // layout-using suites).
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cmdexec-tests", Guid.NewGuid().ToString("N"));
        layout = new PrintShopCompanion.Infrastructure.Storage.LocalStorageLayout(
            Microsoft.Extensions.Options.Options.Create(
                new PrintShopCompanion.Core.Options.StorageOptions
                {
                    DeviceTokenPath = System.IO.Path.Combine(root, "Security", "device.dat"),
                }),
            rootOverride: root);
        return new CommandExecutor(printers, queue, backend, queueController, printerOpts, layout, logger);
    }

    /// <summary>
    /// Phase C — executor around CALLER-SUPPLIED dependencies. restart_sync
    /// needs the SyncEngine and the IPrintShopBackend to share the same fake
    /// instance (the engine's SyncNowAsync is observed through the backend's
    /// snapshot counter), which the out-param factory cannot express in one
    /// statement.
    /// </summary>
    private static CommandExecutor MakeWith(
        FakeBackend backend,
        PrintShopCompanion.Infrastructure.Sync.SyncEngine? syncEngine = null,
        PrintShopCompanion.Infrastructure.Backend.SocketIoRealtimeClient? realtime = null)
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cmdexec-tests", Guid.NewGuid().ToString("N"));
        var layout = new PrintShopCompanion.Infrastructure.Storage.LocalStorageLayout(
            Microsoft.Extensions.Options.Options.Create(
                new PrintShopCompanion.Core.Options.StorageOptions
                {
                    DeviceTokenPath = System.IO.Path.Combine(root, "Security", "device.dat"),
                }),
            rootOverride: root);
        return new CommandExecutor(
            new FakePrinter(), new FakeQueue(), backend, new FakeQueueController(),
            new FakeOptionsMonitor(new PrinterOptions()), layout,
            new Microsoft.Extensions.Logging.Abstractions.NullLogger<CommandExecutor>(),
            syncEngine: syncEngine, realtime: realtime);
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
        // Release audit M4: an unsupported TYPE is a contract-level refusal —
        // reported as 'rejected' (the SaaS status for exactly this), not 'failed'.
        result.Status.Should().Be(CommandStatus.Rejected);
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

    // ─── Phase C: rename_device ───────────────────────────────────────────

    [Fact]
    public async Task RenameDevice_updates_local_device_label_and_heartbeats()
    {
        var exec = Make(out _, out _, out var backend, out _, out var layout);
        var result = await exec.ExecuteAsync(
            Cmd("c-rd", CommandType.RenameDevice, """{"name":"Front-desk PC"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        // The device's local label lives in the non-secret pairing metadata —
        // the store the Diagnostics screen reads.
        PrintShopCompanion.Infrastructure.Storage.DevicePairingMetadataStore.Load(layout)!.DeviceName
            .Should().Be("Front-desk PC");
        backend.Heartbeats.Should().Be(1, "rename_device fires a best-effort heartbeat right after the local rename");
        using var doc = JsonDocument.Parse(result.ResultJson!);
        doc.RootElement.GetProperty("name").GetString().Should().Be("Front-desk PC");
    }

    [Fact]
    public async Task RenameDevice_rejects_unknown_payload_field()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("c-rd2", CommandType.RenameDevice, """{"name":"Front PC","extra":1}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Rejected);
        result.Error.Should().Contain("unknown field 'extra'");
    }

    [Fact]
    public async Task RenameDevice_rejects_missing_name()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(Cmd("c-rd3", CommandType.RenameDevice), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Rejected);
        result.Error.Should().Contain("missing 'name'");
    }

    [Theory]
    [InlineData("""{"name":"x"}""")]              // 1 char — under the zod min(2)
    [InlineData("""{"name":""}""")]               // empty
    public async Task RenameDevice_rejects_out_of_bounds_name(string payload)
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(Cmd("c-rd4", CommandType.RenameDevice, payload), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Rejected);
        result.Error.Should().Contain("2-120 characters");
    }

    // ─── Phase C: rename_printer ──────────────────────────────────────────

    [Fact]
    public async Task RenamePrinter_stores_local_display_name_override()
    {
        var exec = Make(out _, out _, out _, out _, out var layout);
        var result = await exec.ExecuteAsync(
            Cmd("c-rp", CommandType.RenamePrinter,
                """{"printerId":"prt-1","displayName":"Front Color","systemName":"HP LaserJet","agentId":"agent-1"}"""), // wire shape incl. SaaS envelope fields
            CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        var prefs = PrintShopCompanion.Infrastructure.Commands.CloudPrinterPrefsStore.Load(layout);
        prefs.DisplayNameOverrides["prt-1"].Should().Be("Front Color");
        using var doc = JsonDocument.Parse(result.ResultJson!);
        // The result documents that the Windows printer itself was NOT renamed.
        doc.RootElement.GetProperty("note").GetString().Should().Contain("NOT renamed");
    }

    [Fact]
    public async Task RenamePrinter_rejects_unknown_payload_field()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("c-rp2", CommandType.RenamePrinter,
                """{"printerId":"prt-1","displayName":"Front Color","printerName":"evil"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Rejected);
        result.Error.Should().Contain("unknown field 'printerName'");
    }

    [Fact]
    public async Task RenamePrinter_rejects_missing_display_name()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("c-rp3", CommandType.RenamePrinter, """{"printerId":"prt-1"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Rejected);
        result.Error.Should().Contain("missing 'displayName'");
    }

    // ─── Phase C: set_default_printer ─────────────────────────────────────

    [Fact]
    public async Task SetDefaultPrinter_stores_purpose_mapping_and_applies_selection_when_none_selected()
    {
        var exec = Make(out _, out var printers, out _, out _, out var layout);
        printers.SelectedPrinter = null;   // no printer selected → the cloud default applies
        var result = await exec.ExecuteAsync(
            Cmd("c-sdp", CommandType.SetDefaultPrinter,
                """{"purpose":"color","printerId":"prt-1","systemName":"HP LaserJet","scope":"COLOR"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        var prefs = PrintShopCompanion.Infrastructure.Commands.CloudPrinterPrefsStore.Load(layout);
        prefs.PreferredPrinters["color"].PrinterId.Should().Be("prt-1");
        printers.SelectCalls.Should().Be(1, "with no printer selected, the cloud default is applied through the existing selection path");
        printers.LastSelectedPrinter.Should().Be("HP LaserJet");
        using var doc = JsonDocument.Parse(result.ResultJson!);
        doc.RootElement.GetProperty("appliedSelection").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task SetDefaultPrinter_keeps_an_explicit_local_selection()
    {
        var exec = Make(out _, out var printers, out _, out _, out _);
        // FakePrinter starts with a printer selected — the explicit local
        // selection outranks the cloud default; only the mapping is stored.
        var result = await exec.ExecuteAsync(
            Cmd("c-sdp2", CommandType.SetDefaultPrinter,
                """{"purpose":"bw","printerId":"prt-2","systemName":"Canon MF"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        printers.SelectCalls.Should().Be(0, "an explicit local selection wins — the mapping is consulted at routing time");
        using var doc = JsonDocument.Parse(result.ResultJson!);
        doc.RootElement.GetProperty("appliedSelection").GetBoolean().Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"printerId":"prt-1","purpose":"colour"}""", "purpose")]   // invalid enum value
    [InlineData("""{"purpose":"color"}""", "printerId")]                      // missing printerId
    [InlineData("""{"purpose":"color","printerId":"prt-1","force":true}""", "unknown field 'force'")]
    public async Task SetDefaultPrinter_rejects_invalid_payloads(string payload, string expectedErrorPart)
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(Cmd("c-sdp3", CommandType.SetDefaultPrinter, payload), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Rejected);
        result.Error.Should().Contain(expectedErrorPart);
    }

    // ─── Phase C: enable_printer / disable_printer ────────────────────────

    [Theory]
    [InlineData(CommandType.EnablePrinter, true)]
    [InlineData(CommandType.DisablePrinter, false)]
    public async Task EnableDisablePrinter_flips_local_routing_flag_idempotently(string type, bool enabled)
    {
        var exec = Make(out _, out _, out _, out _, out var layout);
        var payload = """{"printerId":"prt-1","systemName":"HP LaserJet"}""";
        var first = await exec.ExecuteAsync(Cmd("c-en1", type, payload), CancellationToken.None);
        first.Status.Should().Be(CommandStatus.Succeeded);
        var prefs = PrintShopCompanion.Infrastructure.Commands.CloudPrinterPrefsStore.Load(layout);
        prefs.DisabledPrinters.Contains("prt-1").Should().Be(!enabled);

        // Idempotent: re-sending the same state succeeds with changed=false.
        var second = await exec.ExecuteAsync(Cmd("c-en2", type, payload), CancellationToken.None);
        second.Status.Should().Be(CommandStatus.Succeeded);
        using var doc = JsonDocument.Parse(second.ResultJson!);
        doc.RootElement.GetProperty("changed").GetBoolean().Should().BeFalse("the flag already had the desired state");
    }

    [Theory]
    [InlineData(CommandType.EnablePrinter)]
    [InlineData(CommandType.DisablePrinter)]
    public async Task EnableDisablePrinter_rejects_unknown_payload_field(string type)
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("c-en3", type, """{"printerId":"prt-1","purgeJobs":true}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Rejected);
        result.Error.Should().Contain("unknown field 'purgeJobs'");
    }

    [Theory]
    [InlineData(CommandType.EnablePrinter)]
    [InlineData(CommandType.DisablePrinter)]
    public async Task EnableDisablePrinter_rejects_missing_printerId(string type)
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(Cmd("c-en4", type), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Rejected);
        result.Error.Should().Contain("missing 'printerId'");
    }

    // ─── Phase C: apply_printer_settings (+ config-ack loop) ──────────────

    private const string SettingsWithPiggyback =
        """{"printerId":"prt-1","settings":{"defaultDuplex":"single","defaultPaperSize":"A4"},"systemName":"HP LaserJet","printerConfig":{"systemName":"HP LaserJet","desiredConfig":{"defaultDuplex":"single","defaultPaperSize":"A4"},"desiredConfigRev":3,"configAckRev":2}}""";

    [Fact]
    public async Task ApplyPrinterSettings_applies_settings_and_acks_the_revision()
    {
        var exec = Make(out _, out _, out var backend, out _, out var layout);
        var result = await exec.ExecuteAsync(
            Cmd("c-aps", CommandType.ApplyPrinterSettings, SettingsWithPiggyback), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        // The settings blob is persisted verbatim to the local defaults store.
        var prefs = PrintShopCompanion.Infrastructure.Commands.CloudPrinterPrefsStore.Load(layout);
        prefs.PrinterSettings["prt-1"].Should().Contain("defaultDuplex");
        prefs.PrinterSettings["prt-1"].Should().Contain("A4");
        // The config ack — with the piggyback's desiredConfigRev, applied:true, no error.
        backend.ConfigAcks.Should().HaveCount(1);
        var ack = backend.ConfigAcks[0];
        ack.PrinterId.Should().Be("prt-1");
        ack.AckRev.Should().Be(3, "the ack carries the printerConfig.desiredConfigRev, never a fabricated revision");
        ack.Applied.Should().BeTrue();
        ack.Error.Should().BeNull();
        using var doc = JsonDocument.Parse(result.ResultJson!);
        doc.RootElement.GetProperty("ackRev").GetInt32().Should().Be(3);
        doc.RootElement.GetProperty("ackSent").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task ApplyPrinterSettings_without_printerConfig_piggyback_fails_without_ack()
    {
        var exec = Make(out _, out _, out var backend, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("c-aps2", CommandType.ApplyPrinterSettings,
                """{"printerId":"prt-1","settings":{"defaultDuplex":"single"}}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("printerConfig");
        backend.ConfigAcks.Should().BeEmpty(
            "the ackRev is unknown without the piggyback — an ack with a fabricated revision is never sent");
    }

    [Fact]
    public async Task ApplyPrinterSettings_ack_on_apply_failure_carries_the_error()
    {
        var exec = Make(out _, out _, out var backend, out _, out var layout);
        // Block the local prefs store: make SecurityDir a FILE so the store's
        // directory create fails — the handler must ack applied:false with the
        // error (never claim success the device did not report).
        System.IO.Directory.CreateDirectory(layout.Root);
        System.IO.File.WriteAllText(layout.SecurityDir, "not a directory");

        var result = await exec.ExecuteAsync(
            Cmd("c-aps3", CommandType.ApplyPrinterSettings, SettingsWithPiggyback), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("Failed to persist printer settings");
        backend.ConfigAcks.Should().HaveCount(1);
        var ack = backend.ConfigAcks[0];
        ack.PrinterId.Should().Be("prt-1");
        ack.AckRev.Should().Be(3);
        ack.Applied.Should().BeFalse();
        ack.Error.Should().NotBeNullOrEmpty("applied:false REQUIRES the error — the SaaS zod rejects a failure ack without a reason");
    }

    [Fact]
    public async Task ApplyPrinterSettings_rejects_unknown_payload_field()
    {
        var exec = Make(out _, out _, out var backend, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("c-aps4", CommandType.ApplyPrinterSettings,
                """{"printerId":"prt-1","settings":{},"dryRun":true}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Rejected);
        result.Error.Should().Contain("unknown field 'dryRun'");
        backend.ConfigAcks.Should().BeEmpty("a rejected payload never reaches the ack loop");
    }

    [Fact]
    public async Task ApplyPrinterSettings_rejects_missing_settings()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("c-aps5", CommandType.ApplyPrinterSettings, """{"printerId":"prt-1"}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Rejected);
        result.Error.Should().Contain("missing 'settings'");
    }

    // ─── Phase C: restart_sync ────────────────────────────────────────────

    [Fact]
    public async Task RestartSync_triggers_a_sync_now_pass()
    {
        var backend = new FakeBackend();
        var exec = MakeWith(backend, syncEngine: NewSyncEngine(backend));
        var result = await exec.ExecuteAsync(Cmd("c-rs", CommandType.RestartSync), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        // The SyncEngine has no in-place restart entry point — the executor
        // triggers the existing SyncNowAsync pass (the fake shop backend is
        // unauthenticated, so the device snapshot path runs and hits the fake).
        backend.SnapshotCalls.Should().Be(1, "restart_sync triggers the SyncEngine's existing SyncNowAsync pass");
        using var doc = JsonDocument.Parse(result.ResultJson!);
        doc.RootElement.GetProperty("syncTriggered").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task RestartSync_rejects_any_payload_field()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("c-rs2", CommandType.RestartSync, """{"force":true}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Rejected);
        result.Error.Should().Contain("no payload fields");
    }

    /// <summary>Phase C — a REAL SyncEngine over fakes (the engine's SyncNowAsync is what restart_sync triggers).</summary>
    private static PrintShopCompanion.Infrastructure.Sync.SyncEngine NewSyncEngine(FakeBackend printBackend) =>
        new(
            new FakeShopBackend(),
            printBackend,
            new FakePendingOpsQueue(),
            new PrintShopCompanion.Core.Services.ShopDataStore(_ => { }),
            new Microsoft.Extensions.Logging.Abstractions.NullLogger<PrintShopCompanion.Infrastructure.Sync.SyncEngine>());

    // ─── Phase C: refresh_cloud_connection ────────────────────────────────

    [Fact]
    public async Task RefreshCloudConnection_sends_an_immediate_heartbeat()
    {
        var exec = Make(out _, out _, out var backend, out _, out _);
        var result = await exec.ExecuteAsync(Cmd("c-rcc", CommandType.RefreshCloudConnection), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        backend.Heartbeats.Should().Be(1, "refresh_cloud_connection sends a heartbeat NOW so the cloud sees the device again");
        using var doc = JsonDocument.Parse(result.ResultJson!);
        doc.RootElement.GetProperty("heartbeatSent").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task RefreshCloudConnection_rejects_any_payload_field()
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("c-rcc2", CommandType.RefreshCloudConnection, """{"resetBackoff":true}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Rejected);
        result.Error.Should().Contain("no payload fields");
    }

    // ─── Phase C: restart_application ─────────────────────────────────────

    [Theory]
    [InlineData("{}")]                       // missing confirm
    [InlineData("""{"confirm":false}""")]    // explicit false
    [InlineData("""{"confirm":"true"}""")]   // string, not the literal boolean
    [InlineData("""{"confirm":1}""")]        // number, not the literal boolean
    [InlineData("""{"confirmed":true}""")]   // wrong field name
    public async Task RestartApplication_rejects_without_literal_confirm_true(string payload)
    {
        var exec = Make(out _, out _, out _, out _);
        var result = await exec.ExecuteAsync(
            Cmd("c-ra", CommandType.RestartApplication, payload), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Rejected);
        result.Error.Should().Contain("confirm");
    }

    [Fact]
    public async Task RestartApplication_fails_while_a_print_is_in_flight()
    {
        var exec = Make(out var queue, out _, out _, out _, out _);
        queue.Jobs["job-busy"] = MakeJob("job-busy", JobStatus.Rendering);
        queue.Jobs["job-idle"] = MakeJob("job-idle", JobStatus.Pending);   // queued ≠ in-flight
        var restarts = new System.Collections.Concurrent.ConcurrentBag<string>();
        exec.RestartAction = (exePath, ct) => { restarts.Add(exePath); return Task.CompletedTask; };

        var result = await exec.ExecuteAsync(
            Cmd("c-ra2", CommandType.RestartApplication, """{"confirm":true}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Failed);
        result.Error.Should().Contain("active print in progress");
        restarts.Should().BeEmpty("a physical print is never interrupted by a restart");
    }

    [Fact]
    public async Task RestartApplication_schedules_relaunch_when_queue_is_idle()
    {
        var exec = Make(out var queue, out _, out _, out _, out _);
        queue.Jobs["job-done"] = MakeJob("job-done", JobStatus.Printed);    // terminal — queue is idle
        var restartLaunched = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        exec.RestartAction = (exePath, ct) => { restartLaunched.TrySetResult(exePath); return Task.CompletedTask; };

        var result = await exec.ExecuteAsync(
            Cmd("c-ra3", CommandType.RestartApplication, """{"confirm":true}"""), CancellationToken.None);
        result.Status.Should().Be(CommandStatus.Succeeded);
        var exePath = await restartLaunched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        exePath.Should().NotBeNullOrEmpty("the restart was scheduled with the current executable path");
        // The result documents that the definitive success signal is the
        // post-restart heartbeat (the device cannot report after it exits).
        using var doc = JsonDocument.Parse(result.ResultJson!);
        doc.RootElement.GetProperty("note").GetString().Should().Contain("post-restart heartbeat");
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
        /// <summary>Phase C — records SelectPrinterAsync calls (the existing selection path set_default_printer applies through).</summary>
        public int SelectCalls;
        public string? LastSelectedPrinter;
        /// <summary>Phase F — set to null to simulate "no printer selected" (test_print should reject).</summary>
        public PrinterInfo? SelectedPrinter;

        public FakePrinter() { SelectedPrinter = Printers[0]; }

        public IReadOnlyList<PrinterInfo> DiscoverPrinters() { DiscoverCalls++; return Printers; }
        public PrinterInfo? GetSelectedPrinter() => SelectedPrinter;
        public Task SelectPrinterAsync(string printerFullName, CancellationToken ct = default)
        {
            SelectCalls++;
            LastSelectedPrinter = printerFullName;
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

    /// <summary>Phase C — one recorded config-ack call (printerId, ackRev, applied, error).</summary>
    public sealed record ConfigAckCall(string PrinterId, int AckRev, bool Applied, string? Error);

    private sealed class FakeBackend : IPrintShopBackend
    {
        public Task<PrintShopCompanion.Core.Models.ShopSnapshot> GetShopSnapshotAsync(CancellationToken cancellationToken = default)
        {
            SnapshotCalls++;
            throw new PrintShopCompanion.Core.Contracts.DeviceTokenRejectedException("no device in fake");
        }
        public bool IsAuthenticated => true;
        public ShopInfo? CurrentShop => new() { Id = "shop", Name = "Shop", Slug = "s", BaseUrl = new Uri("https://x"), ApiBasePath = "/api/v1" };
        public DeviceRegistration? CurrentDevice => new() { DeviceId = "dev", ShopId = "shop", Hostname = "h", OperatingSystem = "os", AppVersion = "0", RegisteredAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow, Revoked = false };
        public int Heartbeats;
        /// <summary>Phase C — counts GetShopSnapshotAsync calls (the SyncEngine fake's SyncNowAsync lands here).</summary>
        public int SnapshotCalls;
        /// <summary>Phase C — every ReportConfigAckAsync call, in order.</summary>
        public readonly List<ConfigAckCall> ConfigAcks = new();
        public Task PairWithDeviceTokenAsync(string deviceToken, CancellationToken ct = default) => Task.CompletedTask;
        public Task<PairResult> PairWithTicketAsync(string ticket, string deviceName, string? version, string? os, string? printerName, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<IReadOnlyList<PendingCommand>> FetchPendingCommandsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PendingCommand>>(new List<PendingCommand>());
        public Task<CommandReportResult> ReportCommandStatusAsync(string commandId, string status, string? resultJson, CancellationToken ct = default)
            => Task.FromResult(new CommandReportResult(CommandId: "test", Status: "succeeded", UpdatedAt: DateTimeOffset.UtcNow));
        /// <summary>Phase C (contract v1.3) — records the config ack instead of the interface's throwing default.</summary>
        public Task<ConfigAckResult> ReportConfigAckAsync(string printerId, int ackRev, bool applied, string? error = null, CancellationToken ct = default)
        {
            ConfigAcks.Add(new ConfigAckCall(printerId, ackRev, applied, error));
            return Task.FromResult(new ConfigAckResult(
                PrinterId: printerId, AckRev: ackRev, Applied: applied,
                ConfigAckRev: applied ? ackRev : null, DesiredConfigRev: ackRev,
                Error: error, IdempotentReplay: false));
        }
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

    /// <summary>
    /// Phase C — minimal IShopBackend for the REAL SyncEngine fake: never
    /// authenticated, so SyncNowAsync takes the paired-agent device-snapshot
    /// path (which is observable through FakeBackend.SnapshotCalls).
    /// </summary>
    private sealed class FakeShopBackend : IShopBackend
    {
        public bool IsAuthenticated => false;
        public ShopkeeperUser? CurrentUser => null;
        public ShopInfo? CurrentShop => null;
        public Task<ShopSession> LoginAsync(string email, string password, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ShopSession> RefreshAsync(string refreshToken, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ShopkeeperUser> GetCurrentUserAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ShopInfo> GetShopAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ShopInfo> UpdateShopAsync(IDictionary<string, object?> patch, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<(IReadOnlyList<OrderRecord> Orders, int Total)> ListOrdersAsync(OrderStatus? status = null, int limit = 50, int offset = 0, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<OrderRecord> GetOrderAsync(string orderId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<OrderRecord> UpdateOrderNotesAsync(string orderId, string? notes, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<OrderRecord> StartOrderAsync(string orderId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<OrderRecord> CompleteOrderAsync(string orderId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<OrderRecord> CancelOrderAsync(string orderId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Stream> DownloadFileAsync(string orderId, string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ShopAnalytics> GetAnalyticsAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<DailyReportRow>> GetDailyReportsAsync(DateOnly from, DateOnly to, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<DeviceToken> RegisterDeviceAsync(string name, string? os = null, string? version = null, string? printerName = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<DeviceRegistration>> ListDevicesAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task SetDeviceEnabledAsync(string deviceId, bool isEnabled, CancellationToken ct = default) => throw new NotImplementedException();
        public Task SignOutAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>Phase C — empty pending-ops queue for the REAL SyncEngine fake.</summary>
    private sealed class FakePendingOpsQueue : PrintShopCompanion.Infrastructure.Sync.IPendingOpsQueue
    {
        public int GetPendingCount() => 0;
        public IReadOnlyList<PrintShopCompanion.Infrastructure.Sync.PendingOp> GetPendingOps(int limit = 10) => new List<PrintShopCompanion.Infrastructure.Sync.PendingOp>();
        public IReadOnlyList<PrintShopCompanion.Infrastructure.Sync.PendingOp> GetAllOps(int limit = 100) => new List<PrintShopCompanion.Infrastructure.Sync.PendingOp>();
        public void Enqueue(string operationType, string targetId, object? payload = null) { }
        public void MarkInFlight(string opId) { }
        public void MarkCompleted(string opId) { }
        public void MarkFailed(string opId, string error) { }
        public void MarkRetry(string opId, string error) { }
    }
}
