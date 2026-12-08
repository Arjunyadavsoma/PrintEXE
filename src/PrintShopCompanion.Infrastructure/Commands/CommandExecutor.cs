namespace PrintShopCompanion.Infrastructure.Commands;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Backend;  // ThisApp + SocketIoRealtimeClient (same assembly)
using PrintShopCompanion.Infrastructure.Pdf;
using PrintShopCompanion.Infrastructure.Storage;
using PrintShopCompanion.Infrastructure.Sync;

/// <summary>
/// v1 contract §4 + §8 + Phase F (brief §D) — validates and executes a single
/// remote command against the companion's local application services. This
/// class is the <b>execution</b> half of the command lifecycle; the
/// <see cref="CommandPoller"/> handles fetch/ack/result-reporting.
///
/// <para><b>Security invariants (contract §8 Phase 8 + Phase F §D):</b></para>
/// <list type="bullet">
///   <item>Only the 16 allowlisted command types are accepted (see <see cref="CommandType"/>
///   — 7 shipped core + 9 Phase C remote-management types). Unsupported types
///   are rejected with a structured error — never executed.</item>
///   <item>Command payloads are parsed as JSON but NEVER shell-executed, NEVER
///   treated as a file path, NEVER treated as a URL. <c>cancel_job</c> and
///   <c>retry_job</c> extract a <c>jobId</c> (UUID string) and pass it to the
///   queue; they do not touch the filesystem or spooler directly.</item>
///   <item>Payload size is capped (default 64 KiB) — oversized payloads are
///   rejected without execution.</item>
///   <item>Expired commands (<see cref="PendingCommand.IsExpired"/>) are rejected
///   without execution and reported as failed with reason "expired".</item>
///   <item>Printing commands (<c>test_print</c>) require EXPLICIT OPERATOR
///   AUTHORIZATION — they never silently print paper. The payload must carry
///   an <c>authorizedBy</c> field naming the operator who confirmed; the
///   shopkeeper confirms on the web dashboard before issuing the command.</item>
/// </list>
///
/// <para><b>Per-command retry-safety classification</b> (Phase F §A):</para>
/// <list type="bullet">
///   <item><c>refresh_printers</c> — retryable (no side effect).</item>
///   <item><c>diagnostics</c> — retryable (read-only, redacted).</item>
///   <item><c>pause</c> / <c>resume</c> — idempotent desired-state operations.</item>
///   <item><c>cancel_job</c> — verify current job state before retrying (a job
///   already printing is NOT cancelled; a job already terminal is a no-op).</item>
///   <item><c>retry_job</c> — NEVER auto-retry a job whose previous print
///   attempt has an uncertain physical outcome (<c>UncertainSpooled</c> /
///   <c>OutcomeUnknown</c>). The shopkeeper must resolve those manually.</item>
///   <item><c>test_print</c> — NEVER auto-repeat after uncertain execution
///   (the synthetic test job is durable; if it ends in an uncertain state,
///   a duplicate <c>test_print</c> command is a no-op, not a reprint).</item>
/// </list>
///
/// <para><b>Per-command retry-safety classification</b> (Phase C, contract v1.3):</para>
/// <list type="bullet">
///   <item><c>rename_device</c> / <c>rename_printer</c> / <c>set_default_printer</c> /
///   <c>enable_printer</c> / <c>disable_printer</c> — idempotent desired-state
///   operations on LOCAL stores (cloud display labels, per-purpose defaults,
///   a local routing flag); a replay converges to the same state.</item>
///   <item><c>apply_printer_settings</c> — last-writer-wins per revision; the
///   command row is NOT the success signal, the POST agents/config/ack loop
///   is (a server-accepted command never implies applied config). Payloads
///   without the <c>printerConfig</c> piggyback fail without acking a
///   fabricated revision.</item>
///   <item><c>restart_sync</c> / <c>refresh_cloud_connection</c> — self-healing
///   and retryable (worst case the loop/backoff retries anyway).</item>
///   <item><c>restart_application</c> — guarded TWICE: the payload must carry
///   literal <c>confirm:true</c>, and the queue must be idle (never interrupt
///   a physical print). The definitive success signal is the post-restart
///   heartbeat, not the command row.</item>
/// </list>
/// </summary>
public sealed class CommandExecutor
{
    private readonly IPrinterService _printers;
    private readonly IJobQueue _queue;
    private readonly IPrintShopBackend _backend;
    private readonly IQueueController _queueController;   // Phase 3: pause/resume
    private readonly Printers.PrinterSyncService? _printerSync; // Phase 12: §4.4 inventory push
    private readonly SyncEngine? _syncEngine;             // Phase C: restart_sync
    private readonly SocketIoRealtimeClient? _realtime;  // Phase C: refresh_cloud_connection
    private readonly IOptionsMonitor<PrinterOptions> _printerOpts;
    private readonly LocalStorageLayout _layout;
    private readonly ILogger<CommandExecutor> _logger;

    /// <summary>
    /// Phase F (brief §D) — maximum payload size accepted for any command.
    /// 64 KiB is generous for the largest legitimate payload (a list of
    /// printer names, a diagnostics snapshot) and blocks abuse. The SaaS
    /// does not impose a payload-size cap at the API edge, so this is the
    /// companion's defense.
    /// </summary>
    private const int MaxPayloadBytes = 64 * 1024;

    public CommandExecutor(
        IPrinterService printers,
        IJobQueue queue,
        IPrintShopBackend backend,
        IQueueController queueController,
        IOptionsMonitor<PrinterOptions> printerOpts,
        LocalStorageLayout layout,
        ILogger<CommandExecutor> logger,
        Printers.PrinterSyncService? printerSync = null,
        SyncEngine? syncEngine = null,
        SocketIoRealtimeClient? realtime = null)
    {
        _printers = printers;
        _queue = queue;
        _backend = backend;
        _queueController = queueController;
        _printerOpts = printerOpts;
        _layout = layout;
        _logger = logger;
        _printerSync = printerSync;
        // Phase C (constructor DI): both are registered singletons in
        // InfrastructureModule, so production always resolves them; optional
        // so unit-test fakes and lean hosts keep compiling.
        _syncEngine = syncEngine;
        _realtime = realtime;
    }

    /// <summary>
    /// Validate + execute a pending command. Returns a structured result that
    /// the poller forwards to the backend via
    /// <see cref="IPrintShopBackend.ReportCommandStatusAsync"/> with status
    /// <c>succeeded</c>, <c>failed</c>, or <c>outcome_unknown</c>.
    /// </summary>
    public async Task<CommandExecutionResult> ExecuteAsync(PendingCommand command, CancellationToken ct = default)
    {
        // 1. Validate type against the allowlist (contract §8 Phase 8).
        if (!CommandType.IsAllowed(command.CommandType))
        {
            _logger.LogWarning("Rejecting unsupported command {CommandId} type={Type}", command.Id, command.CommandType);
            // P2 fix (release audit M4): an unsupported TYPE is a contract-level
            // refusal, not an execution failure — the SaaS 'rejected' status
            // exists for exactly this (dashboard shows the right lifecycle).
            return Rejected(command.Id, $"Unsupported command type '{command.CommandType}'. The companion supports: {string.Join(", ", CommandType.All)}.");
        }

        // 2. Validate expiry (defense in depth — the backend already filters).
        if (command.IsExpired)
        {
            _logger.LogInformation("Rejecting expired command {CommandId} type={Type} expiredAt={ExpiresAt}",
                command.Id, command.CommandType, command.ExpiresAt);
            return Failed(command.Id, $"Command expired at {command.ExpiresAt:O} (now is {DateTimeOffset.UtcNow:O}).");
        }

        // 3. Phase F (brief §D) — payload size cap. Applies to all commands.
        if (command.PayloadJson is { Length: > MaxPayloadBytes })
        {
            _logger.LogWarning("Rejecting oversized command {CommandId} type={Type} payloadBytes={Bytes} (max {Max})",
                command.Id, command.CommandType, command.PayloadJson.Length, MaxPayloadBytes);
            return Failed(command.Id, $"Payload exceeds the {MaxPayloadBytes}-byte limit.");
        }

        // 4. Dispatch to the per-type handler. Any exception → structured failure.
        try
        {
            return command.CommandType.ToLowerInvariant() switch
            {
                var t when t == CommandType.RefreshPrinters => await RefreshPrintersAsync(command, ct),
                var t when t == CommandType.Pause => await PauseAsync(command, ct),
                var t when t == CommandType.Resume => await ResumeAsync(command, ct),
                var t when t == CommandType.CancelJob => await CancelJobAsync(command, ct),
                var t when t == CommandType.RetryJob => await RetryJobAsync(command, ct),
                var t when t == CommandType.TestPrint => await TestPrintAsync(command, ct),
                var t when t == CommandType.Diagnostics => await DiagnosticsAsync(command, ct),
                // ── Phase C remote-management types (contract v1.3) ──
                var t when t == CommandType.RenameDevice => await RenameDeviceAsync(command, ct),
                var t when t == CommandType.RenamePrinter => await RenamePrinterAsync(command, ct),
                var t when t == CommandType.SetDefaultPrinter => await SetDefaultPrinterAsync(command, ct),
                var t when t == CommandType.EnablePrinter => await SetPrinterEnabledAsync(command, ct, enabled: true),
                var t when t == CommandType.DisablePrinter => await SetPrinterEnabledAsync(command, ct, enabled: false),
                var t when t == CommandType.ApplyPrinterSettings => await ApplyPrinterSettingsAsync(command, ct),
                var t when t == CommandType.RestartSync => await RestartSyncAsync(command, ct),
                var t when t == CommandType.RefreshCloudConnection => await RefreshCloudConnectionAsync(command, ct),
                var t when t == CommandType.RestartApplication => await RestartApplicationAsync(command, ct),
                _ => Rejected(command.Id, $"Unmapped command type '{command.CommandType}' (allowlist passed but no handler)."),
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Command {CommandId} ({Type}) threw during execution", command.Id, command.CommandType);
            return Failed(command.Id, $"Execution threw: {ex.Message}");
        }
    }

    // ────────────────────────── per-type handlers ──────────────────────────

    /// <summary>refresh_printers — re-enumerate Windows printers + push via heartbeat. Retryable (no side effect).</summary>
    private async Task<CommandExecutionResult> RefreshPrintersAsync(PendingCommand command, CancellationToken ct)
    {
        var printers = _printers.DiscoverPrinters();
        var selected = _printers.GetSelectedPrinter();
        var names = printers.Select(p => p.FullName).ToList();
        var result = new
        {
            printers = names,
            defaultPrinter = selected?.FullName,
            count = names.Count,
        };
        // Phase 12 (guide §4.4): the dedicated inventory endpoint EXISTS now —
        // POST /shop/printers/sync with the full WINDOWS_QUEUE path inventory.
        // This is what feeds the dispatcher gate, so refresh_printers must
        // re-push it. The heartbeat still carries the selected printerName.
        var inventorySynced = false;
        if (_printerSync is not null)
        {
            try
            {
                await _printerSync.SyncNowAsync(ct);
                inventorySynced = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Printer inventory sync after refresh_printers failed (non-fatal)");
            }
        }
        try
        {
            await _backend.HeartbeatAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Heartbeat after refresh_printers failed (non-fatal — printers still returned)");
        }
        _logger.LogInformation("refresh_printers: discovered {Count} printers, default={Default}, inventorySynced={Synced}",
            names.Count, selected?.FullName, inventorySynced);
        var resultWithSync = new
        {
            result.printers,
            result.defaultPrinter,
            result.count,
            inventorySynced,
        };
        return Succeeded(command.Id, JsonSerializer.Serialize(resultWithSync));
    }

    /// <summary>
    /// pause — Phase 3 (brief §7): cooperatively pause the JobProcessor's
    /// dequeue loop. An in-flight job (if any) finishes cleanly; subsequent
    /// dequeues block until <c>resume</c>. Idempotent desired-state operation.
    /// The pause is NOT persisted across restart (the contract treats pause
    /// as a transient shopkeeper action).
    /// </summary>
    private async Task<CommandExecutionResult> PauseAsync(PendingCommand command, CancellationToken ct)
    {
        var wasAlreadyPaused = _queueController.IsPaused;
        await _queueController.PauseAsync(ct);
        var result = new { paused = true, wasAlreadyPaused };
        _logger.LogInformation("pause command {CommandId}: queue paused (wasAlreadyPaused={WasAlreadyPaused})", command.Id, wasAlreadyPaused);
        return Succeeded(command.Id, JsonSerializer.Serialize(result));
    }

    /// <summary>resume — Phase 3 (brief §7): resume the JobProcessor's dequeue loop after a pause. Idempotent desired-state operation.</summary>
    private async Task<CommandExecutionResult> ResumeAsync(PendingCommand command, CancellationToken ct)
    {
        var wasPaused = _queueController.IsPaused;
        await _queueController.ResumeAsync(ct);
        var result = new { resumed = true, wasPaused };
        _logger.LogInformation("resume command {CommandId}: queue resumed (wasPaused={WasPaused})", command.Id, wasPaused);
        return Succeeded(command.Id, JsonSerializer.Serialize(result));
    }

    /// <summary>
    /// cancel_job — Phase F (brief §D): verify job state before cancelling.
    /// Only <c>Pending</c> + <c>Downloading</c> + <c>Rendering</c> jobs are
    /// safe to cancel (they haven't reached the spooler). A <c>Spooled</c> /
    /// <c>Printing</c> job is already in the Windows spooler — cancelling the
    /// local row would not stop the physical print; reject with the reason.
    /// Terminal jobs (<c>Printed</c> / <c>ReportedPrinted</c> / <c>Failed</c>
    /// / <c>Cancelled</c>) are a no-op (idempotent). Uncertain jobs
    /// (<c>UncertainSpooled</c> / <c>OutcomeUnknown</c>) require operator
    /// resolution, NOT a remote cancel.
    /// </summary>
    private async Task<CommandExecutionResult> CancelJobAsync(PendingCommand command, CancellationToken ct)
    {
        var (jobId, parseError) = ParseJobId(command.PayloadJson);
        if (parseError is not null)
            return Failed(command.Id, parseError);
        try
        {
            var jobs = await _queue.ListAsync(cancellationToken: ct);
            var job = jobs.FirstOrDefault(j => j.JobId == jobId);
            if (job is null)
                return Failed(command.Id, $"Job {jobId} not found in the local queue (it may have been purged or never assigned to this device).");

            // Verify the job is in a safe-to-cancel state. Spooled = already
            // submitted to the Windows spooler (the only "in spooler" state
            // besides UncertainSpooled, which is handled separately below).
            if (job.Status is JobStatus.Spooled)
            {
                _logger.LogWarning("cancel_job {CommandId}: rejected — job {JobId} is already in the Windows spooler ({Status}); cancelling the local row would not stop the physical print.",
                    command.Id, jobId, job.Status);
                return Failed(command.Id,
                    $"Job {jobId} is already in the Windows spooler ({job.Status}). Cancelling the local queue row would NOT stop the physical print. Resolve the spooler job manually on the printer.");
            }
            if (job.Status is JobStatus.UncertainSpooled or JobStatus.OutcomeUnknown)
            {
                _logger.LogWarning("cancel_job {CommandId}: rejected — job {JobId} has an uncertain physical outcome ({Status}); requires operator resolution, not a remote cancel.",
                    command.Id, jobId, job.Status);
                return Failed(command.Id,
                    $"Job {jobId} has an uncertain physical outcome ({job.Status}). An operator must resolve it manually (verify the paper, then mark Resolved or Reprint) — a remote cancel cannot safely resolve an uncertain outcome.");
            }
            if (job.Status is JobStatus.Printed or JobStatus.ReportedPrinted or JobStatus.Failed or JobStatus.Cancelled)
            {
                // Terminal — idempotent no-op.
                _logger.LogInformation("cancel_job {CommandId}: job {JobId} already terminal ({Status}) — no-op", command.Id, jobId, job.Status);
                return Succeeded(command.Id, JsonSerializer.Serialize(new { jobId, cancelled = false, reason = $"Job is already {job.Status} (terminal).", status = job.Status.ToString() }));
            }

            // Safe to cancel (Pending / Downloading / Rendering).
            await _queue.CancelAsync(jobId!, ct);
            _logger.LogInformation("cancel_job {CommandId}: cancelled job {JobId} (was {Status})", command.Id, jobId, job.Status);
            return Succeeded(command.Id, JsonSerializer.Serialize(new { jobId, cancelled = true, previousStatus = job.Status.ToString() }));
        }
        catch (Exception ex)
        {
            return Failed(command.Id, $"cancel_job failed for {jobId}: {ex.Message}");
        }
    }

    /// <summary>
    /// retry_job — Phase F (brief §A + §D): NEVER auto-retry a job whose
    /// previous print attempt has an uncertain physical outcome. Only
    /// <c>Failed</c> jobs (a confirmed failure BEFORE the spooler accepted
    /// the job) may be retried. <c>UncertainSpooled</c> / <c>OutcomeUnknown</c>
    /// jobs require explicit operator resolution — a remote retry could
    /// duplicate the physical print.
    /// </summary>
    private async Task<CommandExecutionResult> RetryJobAsync(PendingCommand command, CancellationToken ct)
    {
        var (jobId, parseError) = ParseJobId(command.PayloadJson);
        if (parseError is not null)
            return Failed(command.Id, parseError);
        try
        {
            var jobs = await _queue.ListAsync(cancellationToken: ct);
            var job = jobs.FirstOrDefault(j => j.JobId == jobId);
            if (job is null)
                return Failed(command.Id, $"Job {jobId} not found in the local queue (it may have been purged or never assigned to this device).");

            // Phase F §A: reject uncertain outcomes — NEVER auto-retry.
            if (job.Status is JobStatus.UncertainSpooled or JobStatus.OutcomeUnknown)
            {
                _logger.LogWarning("retry_job {CommandId}: rejected — job {JobId} has an uncertain physical outcome ({Status}); an operator must resolve it (verify the paper, then mark Resolved or Reprint).",
                    command.Id, jobId, job.Status);
                return Failed(command.Id,
                    $"Job {jobId} has an uncertain physical outcome ({job.Status}). A remote retry could DUPLICATE the physical print. An operator must resolve it manually (verify the paper on the printer, then mark Resolved if it printed or Reprint if it did not).");
            }
            // Only Failed jobs (confirmed failure, pre-spooler) can be retried.
            if (job.Status != JobStatus.Failed)
            {
                return Failed(command.Id, $"Job {jobId} is in state {job.Status} — only Failed jobs can be retried (UncertainSpooled/OutcomeUnknown require operator resolution).");
            }
            // Mutate the settable Status.
            job.Status = JobStatus.Pending;
            job.LastError = null;
            job.AttemptCount = 0;
            await _queue.UpdateAsync(job, ct);
            _logger.LogInformation("retry_job {CommandId}: re-queued job {JobId}", command.Id, jobId);
            return Succeeded(command.Id, JsonSerializer.Serialize(new { jobId, retried = true, newStatus = "Pending" }));
        }
        catch (Exception ex)
        {
            return Failed(command.Id, $"retry_job failed for {jobId}: {ex.Message}");
        }
    }

    /// <summary>
    /// test_print — Phase F (brief §D): print a test page. Requires EXPLICIT
    /// OPERATOR AUTHORIZATION — never silently prints paper.
    ///
    /// <para><b>Authorization flow</b>: the web dashboard tells the shopkeeper
    /// "this will print a single test page on the selected printer; confirm
    /// you are at the printer" before issuing the command. The command
    /// payload MUST include an <c>authorizedBy</c> field naming the operator
    /// who confirmed (the SaaS sets this from the shopkeeper's user id). A
    /// <c>test_print</c> without <c>authorizedBy</c> is rejected — the
    /// companion never assumes authorization.</para>
    ///
    /// <para><b>No duplicate execution</b>: the synthetic test job uses a
    /// stable id <c>test-print-{commandId}</c>, so a duplicate
    /// <c>test_print</c> command (idempotency-key replay on the SaaS, or a
    /// redelivery to the companion) is a no-op on the queue
    /// (<c>EnqueueAsync</c> is idempotent on JobId). If a previous
    /// <c>test_print</c> for the same command ended in an uncertain state,
    /// this command does NOT re-enqueue (the operator must resolve the
    /// uncertain job manually — see retry_job's rejection).</para>
    /// </summary>
    private async Task<CommandExecutionResult> TestPrintAsync(PendingCommand command, CancellationToken ct)
    {
        // 1. Parse + require explicit operator authorization.
        var (authorizedBy, authError) = ParseAuthorizedBy(command.PayloadJson);
        if (authError is not null)
        {
            _logger.LogWarning("test_print {CommandId}: rejected — no operator authorization ({Error})", command.Id, authError);
            return Failed(command.Id, authError);
        }

        var selected = _printers.GetSelectedPrinter();
        if (selected is null)
        {
            _logger.LogWarning("test_print {CommandId}: rejected — no selected printer", command.Id);
            return Failed(command.Id, "No printer is selected on this device. Select a printer first (Settings → Printers).");
        }

        // 2. Idempotency: if a test job for this command already exists in a
        // terminal OR uncertain state, do NOT re-enqueue (no duplicate print).
        var testJobId = "test-print-" + command.Id;
        try
        {
            var jobs = await _queue.ListAsync(cancellationToken: ct);
            var existing = jobs.FirstOrDefault(j => j.JobId == testJobId);
            if (existing is not null)
            {
                if (existing.Status is JobStatus.UncertainSpooled or JobStatus.OutcomeUnknown)
                {
                    _logger.LogWarning("test_print {CommandId}: a previous test print for this command has an uncertain outcome ({Status}) — NOT re-enqueuing (operator must resolve).",
                        command.Id, existing.Status);
                    return Failed(command.Id,
                        $"A previous test print for this command (job {testJobId}) has an uncertain physical outcome ({existing.Status}). An operator must resolve it manually before another test print can be issued.");
                }
                if (existing.Status is not (JobStatus.Pending or JobStatus.Downloading or JobStatus.Rendering))
                {
                    // Already in flight or terminal — idempotent no-op.
                    _logger.LogInformation("test_print {CommandId}: job {JobId} already exists in state {Status} — no-op", command.Id, testJobId, existing.Status);
                    return Succeeded(command.Id, JsonSerializer.Serialize(new
                    {
                        jobId = testJobId,
                        printer = selected.FullName,
                        queued = false,
                        reason = $"Test job already in state {existing.Status} (idempotent — no duplicate print).",
                        authorizedBy,
                    }));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "test_print {CommandId}: could not check existing test job — proceeding with enqueue (queue idempotency will dedup)", command.Id);
        }

        // 3. Enqueue the synthetic test job (durable; the JobProcessor submits
        // it to the spooler with the same safety invariants as ordinary jobs).
        // Phase 11: generate the real test page and attach it - the job used to
        // be enqueued with PdfUrl=null and the JobProcessor permanently fails
        // null-URL jobs, so every remote test_print reported failure.
        System.IO.Directory.CreateDirectory(_layout.JobsQueuedDir);
        // Phase 11: build the path via GetPdfPath so the server-controlled
        // command id inside testJobId goes through the traversal-safe
        // validation gate (a direct Path.Combine would bypass it).
        var testPdfPath = _layout.GetPdfPath(testJobId, "queued");
        await TestPagePdf.WriteAsync(testPdfPath, ct);
        var record = new PrintJobRecord
        {
            JobId = testJobId,                       // stable id → idempotent on duplicate test_print commands
            ShopId = "",
            DeviceId = "",
            Title = "PrintShop Companion — Test Print",
            LocalPdfPath = testPdfPath,
            PrinterName = selected.FullName,
            Copies = 1,
            Status = JobStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            QueuedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        await _queue.EnqueueAsync(record, ct);
        _logger.LogInformation("test_print {CommandId}: enqueued test job {JobId} on printer {Printer} (authorizedBy={Operator})",
            command.Id, record.JobId, record.PrinterName, authorizedBy);
        return Succeeded(command.Id, JsonSerializer.Serialize(new
        {
            jobId = record.JobId,
            printer = record.PrinterName,
            queued = true,
            authorizedBy,
            note = "Test job queued — the JobProcessor will submit it to the Windows spooler. Verify the paper at the printer.",
        }));
    }

    /// <summary>
    /// diagnostics — Phase F (brief §D): return SANITIZED operational metadata
    /// only. Includes app version, device id, OS, machine name, selected
    /// printer, queue summary. Excludes: file contents, customer documents,
    /// PDF paths, PII, credentials, tokens, spooler job IDs of real jobs.
    /// </summary>
    private async Task<CommandExecutionResult> DiagnosticsAsync(PendingCommand command, CancellationToken ct)
    {
        var selected = _printers.GetSelectedPrinter();
        var jobs = await _queue.ListAsync(cancellationToken: ct);
        var result = new
        {
            companionVersion = ThisApp.Version,
            deviceId = ThisApp.DeviceId.ToString("N"),
            os = Environment.OSVersion.VersionString,
            machineName = Environment.MachineName,
            selectedPrinter = selected?.FullName,
            // Queue summary: status → count only (NO job ids, NO filenames,
            // NO customer data — just aggregate health).
            queueSummary = jobs.GroupBy(j => j.Status.ToString()).ToDictionary(g => g.Key, g => g.Count()),
            queueDepth = jobs.Count,
            timestamp = DateTimeOffset.UtcNow,
        };
        _logger.LogInformation("diagnostics {CommandId}: collected {JobCount} jobs, printer={Printer}",
            command.Id, jobs.Count, selected?.FullName);
        return Succeeded(command.Id, JsonSerializer.Serialize(result));
    }

    // ────────────────────────── Phase C handlers (contract v1.3) ──────────────────────────

    /// <summary>
    /// rename_device — Phase C.1: update the device's LOCAL label. The cloud
    /// is the source of truth (PrintAgent.agentName was already updated at
    /// EMISSION); this mirrors the new name into the non-secret last-known
    /// pairing metadata (<see cref="DevicePairingMetadataStore.DeviceName"/>)
    /// that the Diagnostics screen reads, then fires a best-effort heartbeat
    /// so the cloud's agent row sees the device promptly. Idempotent (a
    /// rename to the same value is a no-op).
    /// </summary>
    private async Task<CommandExecutionResult> RenameDeviceAsync(PendingCommand command, CancellationToken ct)
    {
        var (name, parseError) = ParseDeviceName(command.PayloadJson);
        if (parseError is not null)
        {
            _logger.LogWarning("rename_device {CommandId}: rejected — {Error}", command.Id, parseError);
            return Rejected(command.Id, parseError);
        }

        var existing = DevicePairingMetadataStore.Load(_layout);
        var previousName = existing?.DeviceName ?? Environment.MachineName;
        DevicePairingMetadataStore.Save(_layout, (existing ?? new DevicePairingMetadata()) with
        {
            DeviceName = name,
        });
        _logger.LogInformation("rename_device {CommandId}: local device label '{Before}' → '{After}'",
            command.Id, previousName, name);

        // Best-effort heartbeat (non-fatal): the cloud renamed the agent row at
        // emission; the heartbeat only refreshes presence so the dashboard
        // reflects the change promptly.
        var heartbeatSent = false;
        try
        {
            await _backend.HeartbeatAsync(ct);
            heartbeatSent = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Heartbeat after rename_device failed (non-fatal — the local label is already updated)");
        }

        return Succeeded(command.Id, JsonSerializer.Serialize(new
        {
            name,
            previousName,
            heartbeatSent,
        }));
    }

    /// <summary>
    /// rename_printer — Phase C.1: store a LOCAL display-name override for
    /// the printer (SaaS printerId → cloud label) in
    /// <see cref="CloudPrinterPrefsStore"/>. The Windows printer itself is
    /// NOT renamed (that requires driver-level changes and would break
    /// spooler matching by queue name) — this is the cloud-facing display
    /// label only. Idempotent.
    /// </summary>
    private Task<CommandExecutionResult> RenamePrinterAsync(PendingCommand command, CancellationToken ct)
    {
        var (parsed, parseError) = ParsePrinterRename(command.PayloadJson);
        if (parseError is not null)
        {
            _logger.LogWarning("rename_printer {CommandId}: rejected — {Error}", command.Id, parseError);
            return Task.FromResult(Rejected(command.Id, parseError));
        }

        var prefs = CloudPrinterPrefsStore.Load(_layout);
        var previous = prefs.DisplayNameOverrides.TryGetValue(parsed.PrinterId, out var old) ? old : null;
        prefs.DisplayNameOverrides[parsed.PrinterId] = parsed.DisplayName;
        CloudPrinterPrefsStore.Save(_layout, prefs);
        _logger.LogInformation("rename_printer {CommandId}: printer {PrinterId} ({SystemName}) display label '{Before}' → '{After}'",
            command.Id, parsed.PrinterId, parsed.SystemName, previous ?? "(none)", parsed.DisplayName);

        return Task.FromResult(Succeeded(command.Id, JsonSerializer.Serialize(new
        {
            printerId = parsed.PrinterId,
            systemName = parsed.SystemName,
            displayName = parsed.DisplayName,
            previousDisplayName = previous,
            note = "Cloud-facing display label stored locally. The Windows printer itself was NOT renamed (that requires driver-level changes); the local inventory keeps matching by Windows queue name.",
        })));
    }

    /// <summary>
    /// set_default_printer — Phase C.1: persist the per-purpose ("color"/"bw")
    /// preferred printer mapping locally. If the device currently has NO
    /// selected printer, the new default is applied through the existing
    /// selection path (<see cref="IPrinterService.SelectPrinterAsync"/> —
    /// same path the Settings UI uses, including its persistence); when a
    /// printer is already selected the operator's explicit selection wins and
    /// the mapping is consulted by routing at selection time. Idempotent.
    /// </summary>
    private async Task<CommandExecutionResult> SetDefaultPrinterAsync(PendingCommand command, CancellationToken ct)
    {
        var (parsed, parseError) = ParseDefaultPrinter(command.PayloadJson);
        if (parseError is not null)
        {
            _logger.LogWarning("set_default_printer {CommandId}: rejected — {Error}", command.Id, parseError);
            return Rejected(command.Id, parseError);
        }

        var prefs = CloudPrinterPrefsStore.Load(_layout);
        var previous = prefs.PreferredPrinters.TryGetValue(parsed.Purpose, out var old) ? old.PrinterId : null;
        prefs.PreferredPrinters[parsed.Purpose] = new CloudPreferredPrinter(parsed.PrinterId, parsed.SystemName);
        CloudPrinterPrefsStore.Save(_layout, prefs);
        _logger.LogInformation("set_default_printer {CommandId}: default {Purpose} printer {PrinterId} ({SystemName}) stored locally (was {Previous})",
            command.Id, parsed.Purpose, parsed.PrinterId, parsed.SystemName, previous ?? "(none)");

        // Apply through the existing selection path ONLY when no printer is
        // currently selected (an explicit local selection outranks the cloud
        // default; the mapping is the routing input at selection time).
        var appliedSelection = false;
        if (_printers.GetSelectedPrinter() is null && !string.IsNullOrWhiteSpace(parsed.SystemName))
        {
            await _printers.SelectPrinterAsync(parsed.SystemName, ct);
            appliedSelection = true;
            _logger.LogInformation("set_default_printer {CommandId}: no printer was selected — applied {SystemName} via the selection path",
                command.Id, parsed.SystemName);
        }

        return Succeeded(command.Id, JsonSerializer.Serialize(new
        {
            purpose = parsed.Purpose,
            printerId = parsed.PrinterId,
            systemName = parsed.SystemName,
            previousPrinterId = previous,
            appliedSelection,
            note = "Per-purpose preferred printer stored locally; job routing consults this mapping at printer-selection time.",
        }));
    }

    /// <summary>
    /// enable_printer / disable_printer — Phase C.1: flip the LOCAL routing
    /// flag for the printer (a locally-persisted enabled/disabled map in
    /// <see cref="CloudPrinterPrefsStore"/>). Idempotent (re-sending the same
    /// state converges; <c>changed</c> reports whether the flag moved). The
    /// Windows queue itself is never touched — routing enforcement happens at
    /// printer-selection time (the selection path consults the map); no new
    /// execution path is invented here.
    /// </summary>
    private Task<CommandExecutionResult> SetPrinterEnabledAsync(PendingCommand command, CancellationToken ct, bool enabled)
    {
        var (parsed, parseError) = ParsePrinterScoped(command.PayloadJson);
        if (parseError is not null)
        {
            _logger.LogWarning("{Type} {CommandId}: rejected — {Error}", command.CommandType, command.Id, parseError);
            return Task.FromResult(Rejected(command.Id, parseError));
        }

        var prefs = CloudPrinterPrefsStore.Load(_layout);
        var changed = enabled
            ? prefs.DisabledPrinters.Remove(parsed.PrinterId)
            : prefs.DisabledPrinters.Add(parsed.PrinterId);
        CloudPrinterPrefsStore.Save(_layout, prefs);
        _logger.LogInformation("{Type} {CommandId}: printer {PrinterId} ({SystemName}) local routing flag → {State} (changed={Changed})",
            command.CommandType, command.Id, parsed.PrinterId, parsed.SystemName, enabled ? "enabled" : "disabled", changed);

        return Task.FromResult(Succeeded(command.Id, JsonSerializer.Serialize(new
        {
            printerId = parsed.PrinterId,
            systemName = parsed.SystemName,
            enabled,
            changed,
            note = "Local routing flag persisted; enforcement happens at printer-selection time (the selection path consults the locally-disabled map).",
        })));
    }

    /// <summary>
    /// apply_printer_settings — Phase C.2: apply the desired-config blob to
    /// the LOCAL printer-defaults store (paper size / duplex / copies
    /// defaults — whatever keys arrive are persisted verbatim; Windows driver
    /// defaults are NOT modified globally), then acknowledge via
    /// POST /api/v1/agents/config/ack. A server-ACCEPTED command NEVER
    /// implies applied configuration — the ack is the truth. The payload
    /// carries a piggyback <c>printerConfig</c> block
    /// (<c>{ systemName, desiredConfig, desiredConfigRev, configAckRev }</c>)
    /// attached by the SaaS at POLL time; without it the revision to
    /// acknowledge is UNKNOWN, so the command fails and NO ack is sent (a
    /// fabricated revision is never reported).
    /// </summary>
    private async Task<CommandExecutionResult> ApplyPrinterSettingsAsync(PendingCommand command, CancellationToken ct)
    {
        var (parsed, parseError) = ParsePrinterSettings(command.PayloadJson);
        if (parseError is not null)
        {
            _logger.LogWarning("apply_printer_settings {CommandId}: rejected — {Error}", command.Id, parseError);
            return Rejected(command.Id, parseError);
        }

        if (parsed.AckRev is not { } ackRev)
        {
            // Missing or malformed piggyback → ackRev unknown. Fail WITHOUT
            // acking (the SaaS's desired/ack loop reconciles via the next
            // command pull or the snapshot printers array).
            _logger.LogWarning("apply_printer_settings {CommandId}: payload carries no usable printerConfig piggyback — the config revision to acknowledge is unknown; no ack sent",
                command.Id);
            return Failed(command.Id,
                parsed.HasPrinterConfig
                    ? "malformed printerConfig piggyback: the block carries no integer desiredConfigRev, so the config revision to acknowledge is unknown. No ack was sent (a fabricated revision is never reported)."
                    : "missing printerConfig piggyback: the command payload did not carry the printerConfig block (systemName/desiredConfig/desiredConfigRev/configAckRev), so the config revision to acknowledge is unknown. No ack was sent (a fabricated revision is never reported).");
        }

        // (a) Apply the settings blob to the local printer-defaults store.
        string applyError;
        try
        {
            var prefs = CloudPrinterPrefsStore.Load(_layout);
            prefs.PrinterSettings[parsed.PrinterId] = parsed.SettingsJson;
            CloudPrinterPrefsStore.Save(_layout, prefs);
            applyError = "";
        }
        catch (Exception ex)
        {
            applyError = $"Failed to persist printer settings locally: {ex.Message}";
            _logger.LogError(ex, "apply_printer_settings {CommandId}: applying settings for printer {PrinterId} (rev {Rev}) failed",
                command.Id, parsed.PrinterId, ackRev);
            // (c-first for the failure path) the ack MUST still be sent with
            // applied:false + the error — the cloud never claims success the
            // device did not report, and the desired config is kept for retry.
            var ack = await TryReportConfigAckAsync(command.Id, parsed.PrinterId, ackRev, applied: false, error: applyError, ct);
            return Failed(command.Id,
                $"{applyError} The config ack was sent with applied:false (ackSent={(ack is not null)}); the desired configuration is retained cloud-side for retry.");
        }

        _logger.LogInformation("apply_printer_settings {CommandId}: stored settings for printer {PrinterId} ({SystemName}) at desiredConfigRev {Rev} (keys: {Keys})",
            command.Id, parsed.PrinterId, parsed.SystemName, ackRev, string.Join(", ", parsed.SettingsKeys));

        // (c) The config ack — the truth for this revision. Non-fatal for the
        // command result: the SaaS's desired/ack loop reconciles on the next
        // command pull or snapshot if the transport failed.
        var result = await TryReportConfigAckAsync(command.Id, parsed.PrinterId, ackRev, applied: true, error: null, ct);

        // (b) Command success — with the ack outcome embedded so the
        // dashboard can show whether the revision was acknowledged.
        return Succeeded(command.Id, JsonSerializer.Serialize(new
        {
            printerId = parsed.PrinterId,
            systemName = parsed.SystemName,
            applied = true,
            settingsKeys = parsed.SettingsKeys,
            ackRev,
            ackSent = result is not null,
            configAckRev = result?.ConfigAckRev,
            idempotentReplay = result?.IdempotentReplay,
            skipped = result?.Skipped,
            note = "Settings persisted to the local printer-defaults store (Windows driver defaults were NOT modified). A server-accepted command never implies applied config — the config ack is the truth.",
        }));
    }

    /// <summary>
    /// restart_sync — Phase C.1: restart the SyncEngine loop in place. The
    /// engine has no in-place RestartAsync entry point (its lifecycle is
    /// Start/StopAsync, and restarting the loop from inside a command the
    /// poller executes would risk deadlocking the sync it triggers), so this
    /// triggers the existing <see cref="SyncEngine.SyncNowAsync"/> pass
    /// instead — a full push+pull cycle that re-establishes the loop's state.
    /// The 15s background loop continues as-is.
    /// </summary>
    private async Task<CommandExecutionResult> RestartSyncAsync(PendingCommand command, CancellationToken ct)
    {
        var parseError = ParseEmptyPayload(command.PayloadJson, CommandType.RestartSync);
        if (parseError is not null)
            return Rejected(command.Id, parseError);

        var syncTriggered = false;
        if (_syncEngine is not null)
        {
            await _syncEngine.SyncNowAsync(ct);
            syncTriggered = true;
            _logger.LogInformation("restart_sync {CommandId}: triggered a full SyncNowAsync pass (no in-place restart entry point exists; the 15s loop continues)",
                command.Id);
        }
        else
        {
            _logger.LogInformation("restart_sync {CommandId}: no SyncEngine wired into this executor — nothing to restart", command.Id);
        }

        return Succeeded(command.Id, JsonSerializer.Serialize(new
        {
            restarted = false,
            syncTriggered,
            note = "SyncEngine has no in-place restart entry point; a full sync-now pass (push pending ops + pull updates) was triggered instead. The periodic sync loop was never stopped.",
        }));
    }

    /// <summary>
    /// refresh_cloud_connection — Phase C.1: force the realtime socket to
    /// reconnect (<see cref="SocketIoRealtimeClient.ForceReconnectAsync"/> —
    /// recovers from a half-open TCP/NAT timeout faster than the engine's
    /// backoff) and send a heartbeat NOW. If the heartbeat throws (network
    /// down / credential rejected) the command fails with that reason — a
    /// "refresh" that could not confirm any server contact did not succeed.
    /// </summary>
    private async Task<CommandExecutionResult> RefreshCloudConnectionAsync(PendingCommand command, CancellationToken ct)
    {
        var parseError = ParseEmptyPayload(command.PayloadJson, CommandType.RefreshCloudConnection);
        if (parseError is not null)
            return Rejected(command.Id, parseError);

        var realtimeForced = false;
        if (_realtime is not null)
        {
            // ForceReconnectAsync swallows its own transport errors (the
            // socket client's reconnect backoff retries) — it never throws.
            await _realtime.ForceReconnectAsync();
            realtimeForced = true;
            _logger.LogInformation("refresh_cloud_connection {CommandId}: realtime socket force-reconnected", command.Id);
        }
        else
        {
            _logger.LogInformation("refresh_cloud_connection {CommandId}: no realtime client wired into this executor — heartbeat only",
                command.Id);
        }

        try
        {
            await _backend.HeartbeatAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "refresh_cloud_connection {CommandId}: immediate heartbeat failed", command.Id);
            return Failed(command.Id,
                $"refresh_cloud_connection could not confirm server contact: the immediate heartbeat failed ({ex.Message}). Realtime socket force-reconnect: {(realtimeForced ? "forced (its own backoff retries in the background)" : "not wired")}.");
        }

        return Succeeded(command.Id, JsonSerializer.Serialize(new
        {
            realtimeForced,
            heartbeatSent = true,
        }));
    }

    /// <summary>
    /// restart_application — Phase C.1, HIGH RISK: PrintEXE restarts ITSELF
    /// (never the OS, never another process). Guarded TWICE client-side:
    /// (1) the payload must carry literal <c>confirm:true</c> (missing/false/
    /// any other value → rejected — the companion never assumes a restart was
    /// authorized); (2) the local queue must be idle — a job in
    /// Downloading/Rendering/Spooled (the same in-flight definition the
    /// queue's crash-recovery replay uses) fails the command rather than
    /// interrupting a physical print. When both guards pass the restart is
    /// SCHEDULED (1s grace so the poller's terminal-status report can flush)
    /// and the command reports success — but this device cannot report AFTER
    /// it exits: the definitive success signal is the post-restart heartbeat,
    /// not this command row (the SaaS row expires server-side).
    /// </summary>
    private async Task<CommandExecutionResult> RestartApplicationAsync(PendingCommand command, CancellationToken ct)
    {
        // Guard 1: explicit confirmation (literal boolean true).
        var (confirmed, parseError) = ParseRestartConfirm(command.PayloadJson);
        if (parseError is not null || !confirmed)
        {
            _logger.LogWarning("restart_application {CommandId}: rejected — {Error}", command.Id, parseError);
            return Rejected(command.Id, parseError ?? "Payload 'confirm' must be the literal boolean true.");
        }

        // Guard 2: never interrupt a physical print.
        IReadOnlyList<PrintJobRecord> jobs;
        try
        {
            jobs = await _queue.ListAsync(cancellationToken: ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "restart_application {CommandId}: could not inspect the local queue — refusing to restart blind", command.Id);
            return Failed(command.Id, $"restart_application could not inspect the local queue for in-flight jobs ({ex.Message}) — refusing to restart without confirming the queue is idle.");
        }
        var inFlight = jobs.Where(j => j.Status is JobStatus.Downloading or JobStatus.Rendering or JobStatus.Spooled).ToList();
        if (inFlight.Count > 0)
        {
            _logger.LogWarning("restart_application {CommandId}: refused — {Count} job(s) in flight ({Jobs})",
                command.Id, inFlight.Count, string.Join(", ", inFlight.Select(j => $"{j.JobId}={j.Status}")));
            return Failed(command.Id,
                $"active print in progress — retry after it completes ({inFlight.Count} job(s) in flight: {string.Join(", ", inFlight.Select(j => $"{j.JobId} ({j.Status})"))}). The companion never interrupts a physical print.");
        }

        // Both guards passed: schedule the relaunch + exit. Fire-and-forget
        // (the result below must reach the poller first — the 1s grace inside
        // the action lets the terminal-status report flush).
        var exePath = ResolveExecutablePath();
        _logger.LogWarning("restart_application {CommandId}: restart scheduled (exe={Exe}, inFlight=0) — the definitive success signal is the post-restart heartbeat",
            command.Id, exePath);
        _ = Task.Run(() => RestartAction(exePath, CancellationToken.None));

        return Succeeded(command.Id, JsonSerializer.Serialize(new
        {
            restarted = true,
            exePath,
            inFlightJobs = 0,
            note = "Application restart scheduled with a 1s grace so the terminal-status report can flush. This device cannot report a terminal status AFTER it exits — the definitive success signal is the post-restart heartbeat, not this command row (the SaaS row expires server-side).",
        }));
    }

    /// <summary>
    /// Phase C (restart_application) — resolve the current executable path
    /// for the relaunch. Prefers <see cref="Environment.ProcessPath"/> (the
    /// actual running exe, single-file-publish aware); falls back to the
    /// assembly location (empty for single-file publishes — the defensive
    /// default restart action then refuses to exit, which is safer than
    /// killing the app with no way back). Unit tests never reach here — they
    /// substitute <see cref="RestartAction"/>.
    /// </summary>
    private static string ResolveExecutablePath() =>
        Environment.ProcessPath
        ?? System.Reflection.Assembly.GetExecutingAssembly().Location;

    /// <summary>
    /// Phase C (restart_application) — the actual relaunch+exit action,
    /// isolated as an instance field so unit tests can substitute a recorder
    /// (a real <see cref="Environment.Exit(int)"/> would kill the test host).
    /// The default waits 1s (the poller's terminal-status report flushes),
    /// then launches a DETACHED <c>cmd.exe /c timeout … &amp; start …</c>
    /// helper so the new process starts only AFTER this one has exited — the
    /// App's single-instance mutex would otherwise make the fresh instance
    /// exit immediately (it cannot acquire the mutex the old process still
    /// holds for the last second of its life) — and finally exits with code 0.
    /// If the helper cannot be launched the process does NOT exit: a restart
    /// that never comes back is worse than no restart (the SaaS row expires
    /// and the shopkeeper retries).
    /// </summary>
    internal Func<string, CancellationToken, Task> RestartAction = DefaultRestartAsync;

    private static async Task DefaultRestartAsync(string exePath, CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(1), ct);   // let the terminal-status report flush
        try
        {
            if (string.IsNullOrWhiteSpace(exePath))
                return;   // no resolvable exe path — do NOT exit without a relaunch
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                // 2s after this process exits, start the app fresh (quoted —
                // install paths contain spaces).
                Arguments = $"/c timeout /t 2 /nobreak >nul & start \"\" \"{exePath}\"",
                UseShellExecute = true,
                CreateNoWindow = true,
            });
        }
        catch
        {
            // The relaunch helper could not be scheduled (path/shell failure).
            // Deliberately do NOT exit — see the doc comment above.
            return;
        }
        Environment.Exit(0);
    }

    /// <summary>
    /// Phase C.2 — best-effort config ack. Never throws: an ack transport
    /// failure is logged and reflected in the command result (the SaaS's
    /// desired/ack loop reconciles on the next command pull or snapshot), but
    /// it must not fail an otherwise-applied settings command. Returns null
    /// when the ack could not be delivered.
    /// </summary>
    private async Task<ConfigAckResult?> TryReportConfigAckAsync(
        string commandId, string printerId, int ackRev, bool applied, string? error, CancellationToken ct)
    {
        try
        {
            var ack = await _backend.ReportConfigAckAsync(printerId, ackRev, applied, error, ct);
            _logger.LogInformation(
                "config ack {CommandId}: printerId={PrinterId} ackRev={AckRev} applied={Applied} configAckRev={ConfigAckRev} idempotentReplay={IdempotentReplay} skipped={Skipped}",
                commandId, printerId, ackRev, applied, ack.ConfigAckRev, ack.IdempotentReplay, ack.Skipped);
            return ack;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "config ack {CommandId} for printer {PrinterId} rev {AckRev} failed (the desired/ack loop reconciles on the next pull)",
                commandId, printerId, ackRev);
            return null;
        }
    }

    // ────────────────────────── helpers ──────────────────────────

    /// <summary>
    /// Parse the <c>{"jobId":"uuid"}</c> payload for cancel_job/retry_job.
    /// Returns (jobId, null) on success or (null, errorMessage) on parse failure.
    /// Never throws — a malformed payload is a structured failure, not an exception.
    /// </summary>
    private static (string? JobId, string? Error) ParseJobId(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) payloadJson = "{}";
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (!doc.RootElement.TryGetProperty("jobId", out var jobEl) || jobEl.ValueKind != JsonValueKind.String)
                return (null, "Payload missing 'jobId' string field.");
            var jobId = jobEl.GetString();
            if (string.IsNullOrWhiteSpace(jobId))
                return (null, "Payload 'jobId' is empty.");
            return (jobId, null);
        }
        catch (Exception ex)
        {
            return (null, $"Payload is not valid JSON: {ex.Message}");
        }
    }

    /// <summary>
    /// Phase F (brief §D) — parse the <c>authorizedBy</c> field from a
    /// test_print payload. The SaaS sets this from the shopkeeper's user id
    /// when the operator confirms the test print on the web dashboard. A
    /// test_print without it is REJECTED — the companion never assumes
    /// authorization. Also rejects if the payload contains unknown fields
    /// (the test_print schema is <c>{authorizedBy: string}</c> only).
    /// </summary>
    private static (string? AuthorizedBy, string? Error) ParseAuthorizedBy(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) payloadJson = "{}";
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            // Reject unknown fields — the test_print schema is exactly {authorizedBy}.
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name != "authorizedBy")
                    return (null, $"Payload has unknown field '{prop.Name}'. The test_print schema accepts only {{\"authorizedBy\":\"<operator name>\"}}.");
            }
            if (!doc.RootElement.TryGetProperty("authorizedBy", out var authEl) || authEl.ValueKind != JsonValueKind.String)
                return (null, "Payload missing 'authorizedBy' string field. The web dashboard must confirm the test print before issuing the command; this field records the operator who confirmed.");
            var authorizedBy = authEl.GetString();
            if (string.IsNullOrWhiteSpace(authorizedBy))
                return (null, "Payload 'authorizedBy' is empty. The web dashboard must name the operator who confirmed the test print.");
            return (authorizedBy, null);
        }
        catch (Exception ex)
        {
            return (null, $"Payload is not valid JSON: {ex.Message}");
        }
    }

    // ────────────────────────── Phase C payload parsers (contract v1.3) ──────────────────────────
    //
    // The SaaS validates every Phase C payload against a `.strict()` zod schema
    // at EMISSION (src/lib/commands/catalogue.ts); the companion re-validates
    // with the SAME strictness at execution (defense in depth — the payload may
    // have been stored/redelivered in between). Unknown fields are REJECTED,
    // never silently ignored.
    //
    // PRINTER-SCOPED ENVELOPE: the SaaS enriches printer-scoped commands with
    // stable machine identifiers at emission (enrichPrinterCommandPayload:
    // systemName + agentId, plus the legacy `scope` alias for
    // set_default_printer) and attaches the desired-config piggyback block at
    // POLL time (companion/commands: printerConfig). Those envelope fields are
    // allowed IN ADDITION to each type's strict schema fields.

    /// <summary>
    /// The payload envelope fields the SaaS adds to printer-scoped Phase C
    /// commands (emission-time enrichment + the poll-time desired-config
    /// piggyback). Allowed alongside each type's strict schema fields; never
    /// executed and never persisted.
    /// </summary>
    private static readonly string[] PrinterEnvelopeFields = { "systemName", "agentId", "printerConfig" };

    /// <summary>
    /// Phase C — reject any payload field outside <paramref name="allowed"/>
    /// (the client-side mirror of the SaaS's `.strict()` zod schemas). Returns
    /// the error message, or null when every field is known.
    /// </summary>
    private static string? CheckUnknownFields(JsonDocument doc, params string[] allowed)
    {
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (!allowed.Contains(prop.Name, StringComparer.Ordinal))
                return $"Payload has unknown field '{prop.Name}'. The accepted fields are: {string.Join(", ", allowed)}.";
        }
        return null;
    }

    /// <summary>Common part of a printer-scoped Phase C payload (strict-validated).</summary>
    private sealed record PrinterScopedPayload(string PrinterId, string? SystemName);

    /// <summary>
    /// Phase C — parse and strictly validate a printer-scoped payload's
    /// common part against a CALLER-OWNED document (the caller keeps the
    /// JsonDocument alive): the required <c>printerId</c> plus the optional
    /// envelope <c>systemName</c> (<c>agentId</c>/<c>printerConfig</c> are
    /// allowed but not extracted here). <paramref name="extraFields"/> names
    /// the type's own strict schema fields (e.g. <c>displayName</c> for
    /// rename_printer).
    /// </summary>
    private static (PrinterScopedPayload? Parsed, string? Error) ParsePrinterScopedDoc(JsonDocument doc, params string[] extraFields)
    {
        var allowed = new[] { "printerId" }.Concat(PrinterEnvelopeFields).Concat(extraFields).ToArray();
        var unknown = CheckUnknownFields(doc, allowed);
        if (unknown is not null)
            return (null, unknown);

        if (!doc.RootElement.TryGetProperty("printerId", out var idEl) || idEl.ValueKind != JsonValueKind.String)
            return (null, "Payload missing 'printerId' string field (the SaaS printer the command addresses).");
        var printerId = idEl.GetString();
        if (string.IsNullOrWhiteSpace(printerId))
            return (null, "Payload 'printerId' is empty.");

        string? systemName = null;
        if (doc.RootElement.TryGetProperty("systemName", out var snEl))
        {
            if (snEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(snEl.GetString()))
                return (null, "Payload 'systemName' must be a non-empty string (the Windows queue name).");
            systemName = snEl.GetString();
        }

        return (new PrinterScopedPayload(printerId, systemName), null);
    }

    /// <summary>String-payload wrapper around <see cref="ParsePrinterScopedDoc"/> (parses + disposes its own document).</summary>
    private static (PrinterScopedPayload? Parsed, string? Error) ParsePrinterScoped(string payloadJson, params string[] extraFields)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) payloadJson = "{}";
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return ParsePrinterScopedDoc(doc, extraFields);
        }
        catch (Exception ex)
        {
            return (null, $"Payload is not valid JSON: {ex.Message}");
        }
    }

    /// <summary>
    /// rename_device: <c>{ name: string, 2-120 chars (after trim) }</c> strict.
    /// </summary>
    private static (string? Name, string? Error) ParseDeviceName(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) payloadJson = "{}";
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var unknown = CheckUnknownFields(doc, "name");
            if (unknown is not null)
                return (null, unknown);
            if (!doc.RootElement.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                return (null, "Payload missing 'name' string field (the new device label, 2-120 characters).");
            var name = nameEl.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length < 2 || name.Length > 120)
                return (null, "Payload 'name' must be 2-120 characters after trimming (the SaaS zod enforces the same bound).");
            return (name, null);
        }
        catch (Exception ex)
        {
            return (null, $"Payload is not valid JSON: {ex.Message}");
        }
    }

    /// <summary>rename_printer payload (printer-scoped + the new cloud-facing display label).</summary>
    private sealed record PrinterRenamePayload(string PrinterId, string? SystemName, string DisplayName);

    /// <summary>
    /// rename_printer: <c>{ printerId: string, displayName: string 2-200 }</c>
    /// strict (+ the printer-scoped envelope).
    /// </summary>
    private static (PrinterRenamePayload? Parsed, string? Error) ParsePrinterRename(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) payloadJson = "{}";
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var (scoped, error) = ParsePrinterScopedDoc(doc, "displayName");
            if (error is not null || scoped is null)
                return (null, error);

            if (!doc.RootElement.TryGetProperty("displayName", out var dnEl) || dnEl.ValueKind != JsonValueKind.String)
                return (null, "Payload missing 'displayName' string field (the printer's new cloud-facing label, 2-200 characters).");
            var displayName = dnEl.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(displayName) || displayName.Length < 2 || displayName.Length > 200)
                return (null, "Payload 'displayName' must be 2-200 characters after trimming (the SaaS zod enforces the same bound).");
            return (new PrinterRenamePayload(scoped.PrinterId, scoped.SystemName, displayName), null);
        }
        catch (Exception ex)
        {
            return (null, $"Payload is not valid JSON: {ex.Message}");
        }
    }

    /// <summary>set_default_printer payload (printer-scoped + the routing purpose).</summary>
    private sealed record PrinterDefaultPayload(string PrinterId, string? SystemName, string Purpose);

    /// <summary>
    /// set_default_printer: <c>{ purpose: "color"|"bw", printerId: string }</c>
    /// strict (+ the legacy <c>scope</c> alias and the printer-scoped envelope).
    /// </summary>
    private static (PrinterDefaultPayload? Parsed, string? Error) ParseDefaultPrinter(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) payloadJson = "{}";
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var (scoped, error) = ParsePrinterScopedDoc(doc, "purpose", "scope");
            if (error is not null || scoped is null)
                return (null, error);

            if (!doc.RootElement.TryGetProperty("purpose", out var purposeEl) || purposeEl.ValueKind != JsonValueKind.String)
                return (null, "Payload missing 'purpose' string field (\"color\" or \"bw\").");
            var purpose = purposeEl.GetString();
            if (purpose != "color" && purpose != "bw")
                return (null, $"Payload 'purpose' must be exactly \"color\" or \"bw\" (got '{purpose}').");
            return (new PrinterDefaultPayload(scoped.PrinterId, scoped.SystemName, purpose), null);
        }
        catch (Exception ex)
        {
            return (null, $"Payload is not valid JSON: {ex.Message}");
        }
    }

    /// <summary>apply_printer_settings payload (strict-validated, Phase C.2).</summary>
    private sealed record PrinterSettingsPayload(
        string PrinterId,
        string? SystemName,
        string SettingsJson,
        IReadOnlyList<string> SettingsKeys,
        int? AckRev,
        int? ServerConfigAckRev,
        bool HasPrinterConfig);

    /// <summary>
    /// apply_printer_settings: <c>{ printerId: string, settings: object ≤16KB }</c>
    /// strict (+ the printer-scoped envelope, whose <c>printerConfig</c> block
    /// carries the revision the ack loop needs — see
    /// <see cref="ApplyPrinterSettingsAsync"/>).
    /// </summary>
    private static (PrinterSettingsPayload? Parsed, string? Error) ParsePrinterSettings(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) payloadJson = "{}";
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var (scoped, error) = ParsePrinterScopedDoc(doc, "settings");
            if (error is not null || scoped is null)
                return (null, error);

            if (!doc.RootElement.TryGetProperty("settings", out var settingsEl) || settingsEl.ValueKind != JsonValueKind.Object)
                return (null, "Payload missing 'settings' object field (the desired printer defaults; at most 16 KB serialized).");
            var settingsJson = settingsEl.GetRawText();
            // Same bound as the SaaS zod refine (16384 bytes UTF-8) — enforced
            // at emission server-side and re-checked here.
            if (Encoding.UTF8.GetByteCount(settingsJson) > 16 * 1024)
                return (null, "Payload 'settings' must serialize to at most 16 KB (the SaaS zod enforces the same bound).");
            var settingsKeys = settingsEl.EnumerateObject().Select(p => p.Name).ToList();

            // The piggyback block: printerConfig { systemName, desiredConfig,
            // desiredConfigRev, configAckRev }. Only desiredConfigRev is
            // load-bearing for the ack; the rest is informational.
            int? ackRev = null;
            int? serverAckRev = null;
            var hasPrinterConfig = doc.RootElement.TryGetProperty("printerConfig", out var cfgEl);
            if (hasPrinterConfig)
            {
                if (cfgEl.ValueKind != JsonValueKind.Object)
                    return (null, "Payload 'printerConfig' must be an object (the desired-config piggyback block).");
                if (cfgEl.TryGetProperty("desiredConfigRev", out var revEl))
                {
                    if (revEl.ValueKind != JsonValueKind.Number || !revEl.TryGetInt32(out var rev) || rev < 1)
                        return (null, "Payload 'printerConfig.desiredConfigRev' must be a positive integer (the config revision to acknowledge).");
                    ackRev = rev;
                }
                if (cfgEl.TryGetProperty("configAckRev", out var ackRevEl) && ackRevEl.ValueKind == JsonValueKind.Number && ackRevEl.TryGetInt32(out var sar))
                    serverAckRev = sar;
            }

            return (new PrinterSettingsPayload(
                scoped.PrinterId,
                scoped.SystemName,
                settingsJson,
                settingsKeys,
                ackRev,
                serverAckRev,
                hasPrinterConfig), null);
        }
        catch (Exception ex)
        {
            return (null, $"Payload is not valid JSON: {ex.Message}");
        }
    }

    /// <summary>
    /// restart_sync / refresh_cloud_connection: <c>{ }</c> strict — no payload
    /// fields at all. Any field is rejected (both types are pure device-side
    /// self-healing with no parameters).
    /// </summary>
    private static string? ParseEmptyPayload(string payloadJson, string commandType)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) payloadJson = "{}";
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                return $"Payload has unknown field '{prop.Name}'. The {commandType} schema takes no payload fields ({{}}).";
            }
            return null;
        }
        catch (Exception ex)
        {
            return $"Payload is not valid JSON: {ex.Message}";
        }
    }

    /// <summary>
    /// restart_application: <c>{ confirm: true }</c> strict — the literal
    /// boolean true and NOTHING else. Missing/false/string "true"/1 → rejected
    /// (the companion never assumes a restart was authorized; this is the
    /// client-side half of the twice-guarded confirmation).
    /// </summary>
    private static (bool Confirmed, string? Error) ParseRestartConfirm(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) payloadJson = "{}";
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var unknown = CheckUnknownFields(doc, "confirm");
            if (unknown is not null)
                return (false, unknown);
            if (!doc.RootElement.TryGetProperty("confirm", out var confirmEl))
                return (false, "Payload missing 'confirm'. restart_application requires an explicit {\"confirm\":true} — the companion never assumes a restart was authorized.");
            if (confirmEl.ValueKind != JsonValueKind.True)
                return (false, "Payload 'confirm' must be the literal boolean true. restart_application is refused without an explicit confirmation (false, missing or any other value).");
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"Payload is not valid JSON: {ex.Message}");
        }
    }

    private static CommandExecutionResult Succeeded(string commandId, string resultJson) =>
        new(commandId, CommandStatus.Succeeded, resultJson, null);

    private static CommandExecutionResult Failed(string commandId, string error) =>
        new(commandId, CommandStatus.Failed, null, error);

    /// <summary>
    /// P2 fix (release audit M4): contract-level refusal (unsupported command
    /// type) — terminal like failed, but reported as 'rejected' so the
    /// dashboard shows the correct lifecycle state.
    /// </summary>
    private static CommandExecutionResult Rejected(string commandId, string error) =>
        new(commandId, CommandStatus.Rejected, null, error);
}

/// <summary>
/// Structured result of executing one command. The poller forwards this to
/// the backend via <see cref="IPrintShopBackend.ReportCommandStatusAsync"/>:
/// <see cref="Status"/> is <c>succeeded</c> or <c>failed</c>;
/// <see cref="ResultJson"/> is the structured payload on success;
/// <see cref="Error"/> is the failure reason on failure.
/// </summary>
public sealed record CommandExecutionResult(
    string CommandId,
    string Status,
    string? ResultJson,
    string? Error);

// ────────────────────────── Phase C local printer preferences ──────────────────────────

/// <summary>
/// The per-purpose preferred printer for <c>set_default_printer</c> (Phase C.1):
/// the SaaS printerId plus the Windows queue name the local selection path
/// needs (the payload's enriched <c>systemName</c>).
/// </summary>
public sealed record CloudPreferredPrinter(string PrinterId, string? SystemName);

/// <summary>
/// Phase C (contract v1.3) — the cloud-driven LOCAL printer preferences the
/// remote-management commands maintain. Everything the shopkeeper can drive
/// from the web dashboard that affects this device's local behaviour, in one
/// atomically-persisted file (see <see cref="CloudPrinterPrefsStore"/>):
/// <list type="bullet">
///   <item><see cref="DisplayNameOverrides"/> — <c>rename_printer</c>: the
///   cloud-facing display label per SaaS printerId. The Windows printer
///   itself is NEVER renamed (driver-level change); the local inventory
///   keeps matching by Windows queue name and this map layers the cloud
///   label on top.</item>
///   <item><see cref="PreferredPrinters"/> — <c>set_default_printer</c>: the
///   per-purpose ("color"/"bw") preferred printer. Consulted by routing at
///   printer-selection time; when no printer is explicitly selected the
///   executor applies the mapping through the existing selection path.</item>
///   <item><see cref="DisabledPrinters"/> — <c>disable_printer</c> /
///   <c>enable_printer</c>: the local routing flag. Enforcement happens at
///   printer-selection time (the selection path consults this set); the
///   Windows queue itself is never touched.</item>
///   <item><see cref="PrinterSettings"/> — <c>apply_printer_settings</c>: the
///   applied desired-config blob per printerId (paper size / duplex / copies
///   defaults — whatever keys arrive, persisted verbatim). Windows driver
///   defaults are NEVER modified globally; these are the companion's
///   defaults for jobs routed to that printer.</item>
/// </list>
/// </summary>
public sealed record CloudPrinterPrefs
{
    /// <summary>SaaS printerId → cloud display label (rename_printer). Never changes the Windows queue name.</summary>
    public Dictionary<string, string> DisplayNameOverrides { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Purpose ("color"/"bw") → the preferred printer for that purpose (set_default_printer).</summary>
    public Dictionary<string, CloudPreferredPrinter> PreferredPrinters { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>SaaS printerIds locally disabled for routing (disable_printer adds, enable_printer removes).</summary>
    public HashSet<string> DisabledPrinters { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>SaaS printerId → the raw applied settings JSON (apply_printer_settings), persisted verbatim.</summary>
    public Dictionary<string, string> PrinterSettings { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Atomic JSON persistence for <see cref="CloudPrinterPrefs"/> under the
/// <see cref="LocalStorageLayout"/> root (Security/cloud-printer-prefs.json)
/// — the same load-never-throws / save-is-atomic discipline as
/// <see cref="DevicePairingMetadataStore"/>. Honours the layout's test/portable
/// root override, so nothing ever writes a machine-global path from a test.
/// </summary>
public static class CloudPrinterPrefsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    /// <summary>The prefs file lives in the layout's Security directory (root-honouring, test-isolated).</summary>
    public static string PathFor(LocalStorageLayout layout) =>
        Path.Combine(layout.SecurityDir, "cloud-printer-prefs.json");

    /// <summary>
    /// Load the current prefs, or a fresh empty record when absent/unreadable
    /// (never throws — corrupt prefs degrade to defaults rather than breaking
    /// command execution; the next save overwrites the corrupt file).
    /// </summary>
    public static CloudPrinterPrefs Load(LocalStorageLayout layout)
    {
        try
        {
            var path = PathFor(layout);
            if (!File.Exists(path)) return new CloudPrinterPrefs();
            return JsonSerializer.Deserialize<CloudPrinterPrefs>(File.ReadAllText(path), JsonOpts)
                ?? new CloudPrinterPrefs();
        }
        catch
        {
            return new CloudPrinterPrefs();
        }
    }

    /// <summary>Atomically persist (tmp + move). Throws on I/O failure so the command executor can report applied:false honestly.</summary>
    public static void Save(LocalStorageLayout layout, CloudPrinterPrefs prefs)
    {
        var path = PathFor(layout);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(prefs, JsonOpts));
        File.Move(tmp, path, overwrite: true);
    }
}
