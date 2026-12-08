namespace PrintShopCompanion.Infrastructure.Queue;

using Microsoft.Extensions.Logging;
using PrintShopCompanion.Core.Contracts;

/// <summary>
/// Keeps the SaaS claim lease alive while a job is actively printing
/// (item H — print reliability).
///
/// <para>The backend's atomic claim (<c>status:"printing"</c>) sets a
/// 60-second lease (see the SaaS <c>claim-service</c>); when it expires the
/// job looks abandoned and can be re-claimed by ANOTHER agent — which prints
/// the same document a second time on real paper. A physical print plus
/// spooler confirmation routinely exceeds 60s, so <see cref="JobProcessor"/>
/// starts one renewer right after a successful claim and disposes it when the
/// job reaches any outcome. Renewals run every 20 seconds — comfortably
/// inside the 60s TTL even when one call is slow (each call also gets its own
/// 15s deadline so a hung request cannot silently eat the lease window).</para>
///
/// <para>Failure policy: renewal failures are LOGGED, never fatal — the print
/// is already physically committed and aborting it cannot un-print anything.
/// Repeated failures escalate to a warning (the backend may re-claim the job
/// if they continue). A <c>stale</c> response (the job's state moved on, or a
/// newer state write won the version race) simply stops the loop — that is a
/// benign no-op, not an error.</para>
/// </summary>
internal sealed class JobLeaseRenewer : IDisposable
{
    private static readonly TimeSpan RenewInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RenewCallTimeout = TimeSpan.FromSeconds(15);

    private readonly IPrintShopBackend _backend;
    private readonly string _jobId;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts;
    private readonly Task _loop;
    private int _consecutiveFailures;

    private JobLeaseRenewer(IPrintShopBackend backend, string jobId, ILogger logger, CancellationToken ct)
    {
        _backend = backend;
        _jobId = jobId;
        _logger = logger;
        // Linked to the job's own token: shutdown cancels the renewer together
        // with the job it protects — no leaked timers, no orphan renewals.
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    /// <summary>Starts the renewal loop for a freshly claimed job.</summary>
    public static JobLeaseRenewer Start(IPrintShopBackend backend, string jobId, ILogger logger, CancellationToken ct)
        => new(backend, jobId, logger, ct);

    private async Task RunAsync(CancellationToken ct)
    {
        // Delay-first: the claim itself just set the lease to now+60s, so the
        // first renewal is due ~20s in. A job that finishes inside the
        // interval never renews — the lease is irrelevant once the outcome is
        // reported.
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(RenewInterval, ct); }
            catch (OperationCanceledException) { break; }

            try
            {
                using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                callCts.CancelAfter(RenewCallTimeout);
                var result = await _backend.RenewJobLeaseAsync(_jobId, callCts.Token);
                if (_consecutiveFailures > 0)
                    _logger.LogInformation("Job {JobId} lease renewal recovered after {Failures} failure(s)", _jobId, _consecutiveFailures);
                _consecutiveFailures = 0;
                if (result.Stale)
                {
                    // The backend says the lease is no longer renewable (the
                    // job's state moved on or a newer write won the version
                    // race) — stop renewing, this is not an error.
                    _logger.LogDebug("Job {JobId} lease no longer renewable ({Reason}) — stopping renewals", _jobId, result.Reason);
                    break;
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                // Never abort the print — it is physically committed. A single
                // blip is noise; escalate to a warning once failures stack up.
                _consecutiveFailures++;
                if (_consecutiveFailures >= 3)
                    _logger.LogWarning(ex,
                        "Job {JobId} lease renewal failed {Failures} times in a row — if this continues the backend may re-claim the job (print continues; it is already committed)",
                        _jobId, _consecutiveFailures);
                else
                    _logger.LogDebug(ex, "Job {JobId} lease renewal failed (attempt {Failures}) — will retry", _jobId, _consecutiveFailures);
            }
        }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { /* already cancelled/disposed */ }
        try
        {
            // Bounded wait: a wedged renewal call must not stall the job loop
            // (the linked token cancels it anyway; this is the safety bound).
            _loop.Wait(TimeSpan.FromSeconds(2));
        }
        catch { /* loop finished faulted or was already done — shutdown proceeds */ }
        _cts.Dispose();
    }
}
