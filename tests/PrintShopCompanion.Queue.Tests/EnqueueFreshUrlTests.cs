namespace PrintShopCompanion.Queue.Tests;

using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Queue;
using PrintShopCompanion.Infrastructure.Storage;
using Xunit;

/// <summary>
/// Guide §8.2 conformance: presigned download URLs expire after 900 s and a
/// fresh URL is generated on every poll — so a re-sighting of the same job
/// must REFRESH the stored download coordinates instead of keeping the first
/// (stale) URL forever. The upsert only touches rows still Pending; jobs past
/// Pending (printing/spooled) keep their locally-owned metadata.
/// </summary>
public class EnqueueFreshUrlTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "printex-url-" + Guid.NewGuid().ToString("N")[..8]);
    private string DbPath => Path.Combine(_root, "Database", "queue.db");

    public EnqueueFreshUrlTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private SqliteJobQueue NewQueue() => new(
        Options.Create(new StorageOptions { QueueDbPath = DbPath }),
        new LocalStorageLayout(Options.Create(new StorageOptions()), rootOverride: _root),
        keyStore: null,
        NullLogger<SqliteJobQueue>.Instance);

    private static PrintJobRecord MakeJob(string jobId, string url, string? sha, JobStatus status = JobStatus.Pending) => new()
    {
        JobId = jobId,
        ShopId = "shop-test",
        DeviceId = "device-test",
        Title = $"Test job {jobId}",
        Status = status,
        PdfUrl = new Uri(url),
        PdfSha256 = sha,
        QueuedAt = DateTimeOffset.UtcNow,
    };

    private sealed record Row(string? PdfUrl, string? PdfSha256, int Status, int Count);

    private async Task<Row> ReadRowAsync(string jobId)
    {
        await using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DbPath};Mode=ReadOnly");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT pdf_url, pdf_sha256, status FROM jobs WHERE job_id = @id";
        cmd.Parameters.AddWithValue("@id", jobId);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return new Row(null, null, -1, 0);
        return new Row(r.IsDBNull(0) ? null : r.GetString(0),
            r.IsDBNull(1) ? null : r.GetString(1),
            r.GetInt32(2), 1);
    }

    [Fact]
    public async Task Re_poll_refreshes_the_stale_download_url()
    {
        var queue = NewQueue();
        await queue.EnqueueAsync(MakeJob("job-url-1", "https://storage/presigned?sig=first", "aa-first"));

        // 15 minutes later the poller re-sees the job with a FRESH presigned URL.
        await queue.EnqueueAsync(MakeJob("job-url-1", "https://storage/presigned?sig=fresh", "bb-fresh"));

        var row = await ReadRowAsync("job-url-1");
        Assert.Equal(1, row.Count);
        Assert.Contains("sig=fresh", row.PdfUrl, StringComparison.Ordinal);
        Assert.Equal("bb-fresh", row.PdfSha256);
        // Still exactly one row — refreshed, not duplicated.
        Assert.Equal(1, await CountRowsAsync());
    }

    [Fact]
    public async Task Re_poll_omitted_fields_keep_their_stored_values()
    {
        var queue = NewQueue();
        await queue.EnqueueAsync(MakeJob("job-url-2", "https://storage/presigned?sig=a", "sha-a"));
        // A sighting with no sha (partial dispatch payload) must not null out
        // what we already have — COALESCE keeps the stored value.
        await queue.EnqueueAsync(MakeJob("job-url-2", "https://storage/presigned?sig=b", null));

        var row = await ReadRowAsync("job-url-2");
        Assert.Equal(1, row.Count);
        Assert.Contains("sig=b", row.PdfUrl, StringComparison.Ordinal);
        Assert.Equal("sha-a", row.PdfSha256);
    }

    [Fact]
    public async Task Jobs_past_pending_are_not_touched_by_a_re_sighting()
    {
        var queue = NewQueue();
        // Spooled = the local pipeline owns this job now.
        await queue.EnqueueAsync(MakeJob("job-url-3", "https://storage/presigned?sig=claimed", "sha-1",
            status: JobStatus.Spooled));

        // The same job re-polled while we spool it: the sighting is discarded.
        await queue.EnqueueAsync(MakeJob("job-url-3", "https://storage/presigned?sig=new", "sha-2"));

        var row = await ReadRowAsync("job-url-3");
        Assert.Equal(1, row.Count);
        Assert.Contains("sig=claimed", row.PdfUrl, StringComparison.Ordinal);
        Assert.Equal((int)JobStatus.Spooled, row.Status);
        Assert.Equal(1, await CountRowsAsync());
    }

    [Fact]
    public async Task Duplicate_enqueue_with_identical_url_is_still_idempotent()
    {
        var queue = NewQueue();
        await queue.EnqueueAsync(MakeJob("job-url-4", "https://storage/presigned?sig=same", "sha-same"));
        await queue.EnqueueAsync(MakeJob("job-url-4", "https://storage/presigned?sig=same", "sha-same"));

        Assert.Equal(1, await CountRowsAsync());
        var row = await ReadRowAsync("job-url-4");
        Assert.Equal(1, row.Count);
        Assert.Equal("sha-same", row.PdfSha256);
    }

    private async Task<int> CountRowsAsync()
    {
        await using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DbPath};Mode=ReadOnly");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM jobs";
        return Convert.ToInt32(cmd.ExecuteScalar()!, CultureInfo.InvariantCulture);
    }
}
