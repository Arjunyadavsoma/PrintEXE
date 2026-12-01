namespace PrintShopCompanion.Infrastructure.Linking;

/// <summary>
/// Device linking (Phase 4/5): bounded reconnect backoff for the Device Link
/// page's Refresh-connection / Reconnect actions and the cloud-services
/// reconnect path.
///
/// <para>Quadratic growth with full jitter, capped at 60s — the pattern
/// validated in the open-source research (Tailscale <c>util/backoff</c>:
/// <c>d = min(n² * initial, max)</c> with 0.5–1.5× random jitter, reset on
/// success). A separate path honours HTTP 429 <c>Retry-After</c> verbatim.
/// Auth verdicts (401/403) are NEVER retried blindly — they are credential
/// states, not transient failures (MeshCentral triage).</para>
///
/// <para>Stateless between app restarts (the persisted credential + device
/// row are the durable state; the backoff counter is per-session). Thread-safe
/// via interlocked increment of the attempt counter.</para>
/// </summary>
public static class ReconnectBackoff
{
    /// <summary>Base delay for attempt n=1 (before jitter).</summary>
    private const double InitialSeconds = 2.0;
    /// <summary>Cap — never wait longer than this between attempts.</summary>
    private const double MaxSeconds = 60.0;

    /// <summary>
    /// Compute the delay for the given (1-based) attempt number, with full
    /// jitter: a uniform random multiplier in [0.5, 1.5] applied to the
    /// quadratic base, clamped to <see cref="MaxSeconds"/>.
    /// </summary>
    public static TimeSpan DelayFor(int attempt)
    {
        if (attempt <= 0) attempt = 1;
        var baseSeconds = Math.Min(attempt * attempt * InitialSeconds, MaxSeconds);
        // Full jitter: [0.5, 1.5]× the base. Random.Shared is thread-safe.
        var jitter = Random.Shared.NextDouble(); // [0, 1)
        var jittered = baseSeconds * (0.5 + jitter); // [0.5, 1.5)× base
        var clamped = Math.Min(jittered, MaxSeconds);
        return TimeSpan.FromSeconds(Math.Max(clamped, 0.5));
    }

    /// <summary>
    /// The delay to use when the server returned 429 with a <c>Retry-After</c>
    /// header (in seconds). Honoured verbatim (clamped to <see cref="MaxSeconds"/>
    /// so a hostile/misconfigured server can't stall the app indefinitely).
    /// Returns null when <paramref name="retryAfterSeconds"/> is null/≤0 — the
    /// caller falls back to <see cref="DelayFor"/>.
    /// </summary>
    public static TimeSpan? DelayFromRetryAfter(int? retryAfterSeconds)
    {
        if (retryAfterSeconds is null or <= 0) return null;
        return TimeSpan.FromSeconds(Math.Min(retryAfterSeconds.Value, MaxSeconds));
    }

    /// <summary>The maximum backoff cap (for callers that want to bound a loop).</summary>
    public static TimeSpan MaxDelay => TimeSpan.FromSeconds(MaxSeconds);
}
