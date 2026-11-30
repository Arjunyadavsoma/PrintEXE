namespace PrintShopCompanion.Queue.Tests;

using FluentAssertions;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Storage;
using Xunit;

/// <summary>
/// Phase 7 (Stage 4) — file storage coverage that runs on BOTH target
/// frameworks (neutral net10.0 AND net10.0-windows), unlike the DI-composition
/// suite which is windows-leg only.
///
/// <para>Covers: <see cref="LocalStorageLayout.EnsureDirectories"/> must create
/// every documented directory (Security/, Database/, Jobs/{incoming,queued,
/// printing,completed}, Temp/transfers/, Logs/), must be IDEMPOTENT (the app
/// calls it on every startup), and the Security directory must be writable for
/// the device token (file create + delete round trip).</para>
/// </summary>
public class StorageLayoutTests
{
    private static LocalStorageLayout NewLayout(string root) =>
        new(Options.Create(new StorageOptions()), rootOverride: root);

    [Fact]
    public void EnsureDirectories_creates_every_documented_directory()
    {
        var temp = Path.Combine(Path.GetTempPath(), "PrintShopLayoutTests", Guid.NewGuid().ToString("N"));
        try
        {
            var layout = NewLayout(temp);
            layout.Root.Should().Be(temp);

            layout.EnsureDirectories();

            foreach (var dir in new[]
                     {
                         layout.SecurityDir, layout.DatabaseDir,
                         layout.JobsIncomingDir, layout.JobsQueuedDir,
                         layout.JobsPrintingDir, layout.JobsCompletedDir,
                         layout.TempTransfersDir, layout.LogsDir,
                     })
            {
                Directory.Exists(dir).Should().BeTrue($"EnsureDirectories must create {dir}");
            }
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void EnsureDirectories_is_idempotent()
    {
        var temp = Path.Combine(Path.GetTempPath(), "PrintShopLayoutTests", Guid.NewGuid().ToString("N"));
        try
        {
            var layout = NewLayout(temp);
            layout.EnsureDirectories();

            // The app calls EnsureDirectories on EVERY startup — a second call
            // over existing directories must not throw.
            var act = () => layout.EnsureDirectories();
            act.Should().NotThrow();
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void SecurityDir_accepts_the_device_token_file()
    {
        var temp = Path.Combine(Path.GetTempPath(), "PrintShopLayoutTests", Guid.NewGuid().ToString("N"));
        try
        {
            var layout = NewLayout(temp);
            layout.EnsureDirectories();

            // The device token lives here (DPAPI-protected on Windows) — the
            // directory must accept create + overwrite + delete.
            var probe = Path.Combine(layout.SecurityDir, "probe.dat");
            File.WriteAllText(probe, "0123456789abcdef");
            File.WriteAllText(probe, "fedcba9876543210");
            File.ReadAllText(probe).Should().Be("fedcba9876543210");
            File.Delete(probe);
            File.Exists(probe).Should().BeFalse();
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Phase 11 hardening — job-id traversal gate. Job ids (and the
    // command ids inside synthetic test-print ids) are SERVER-CONTROLLED;
    // GetPdfPath / GetIncomingTempPath must refuse to build a path for any
    // id that could escape the state directory.
    // ─────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("..")]
    [InlineData("../evil")]
    [InlineData("..\\evil")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("job.pdf")]
    [InlineData("job id with spaces")]
    [InlineData("job:id")]
    [InlineData("job*id")]
    [InlineData(".")]
    [InlineData("")]
    public void GetPdfPath_rejects_unsafe_job_ids(string jobId)
    {
        var temp = Path.Combine(Path.GetTempPath(), "PrintShopLayoutTests", Guid.NewGuid().ToString("N"));
        try
        {
            var layout = NewLayout(temp);
            layout.EnsureDirectories();

            var act = () => layout.GetPdfPath(jobId, "queued");
            act.Should().Throw<InvalidOperationException>(
                $"jobId '{jobId}' must never reach Path.Combine");
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../evil")]
    [InlineData("..\\evil")]
    [InlineData("a/b")]
    [InlineData("job.pdf")]
    public void GetIncomingTempPath_rejects_unsafe_job_ids(string jobId)
    {
        var temp = Path.Combine(Path.GetTempPath(), "PrintShopLayoutTests", Guid.NewGuid().ToString("N"));
        try
        {
            var layout = NewLayout(temp);
            layout.EnsureDirectories();

            var act = () => layout.GetIncomingTempPath(jobId);
            act.Should().Throw<InvalidOperationException>(
                $"jobId '{jobId}' must never reach Path.Combine");
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Theory]
    [InlineData("3f2504e0-4f89-11d3-9a0c-0305e82c3301")]           // GUID job id (contract shape)
    [InlineData("test-print-c1f4c8e0-0000-4000-8000-000000000000")] // synthetic test-print id
    [InlineData("job_42")]
    [InlineData("A")]
    public void GetPdfPath_accepts_safe_job_ids(string jobId)
    {
        var temp = Path.Combine(Path.GetTempPath(), "PrintShopLayoutTests", Guid.NewGuid().ToString("N"));
        try
        {
            var layout = NewLayout(temp);
            layout.EnsureDirectories();

            var path = layout.GetPdfPath(jobId, "queued");
            // The resolved path must stay inside the queued state directory.
            Path.GetFullPath(path).StartsWith(Path.GetFullPath(layout.JobsQueuedDir), StringComparison.OrdinalIgnoreCase)
                .Should().BeTrue("safe ids must resolve inside Jobs/queued");
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
