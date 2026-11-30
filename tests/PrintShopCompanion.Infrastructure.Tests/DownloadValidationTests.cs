using FluentAssertions;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Infrastructure.Storage;
using Xunit;

namespace PrintShopCompanion.Infrastructure.Tests;

/// <summary>
/// Phase 11 hardening — the two server-controlled inputs to the PDF
/// download pipeline are validated before ANY file I/O:
/// <list type="number">
///   <item><see cref="LocalStorageLayout.ValidateJobId"/> — the job id
///   builds the local path; a traversal payload
///   (<c>..\..\evil</c>) must never reach Path.Combine.</item>
///   <item><see cref="HttpPrintShopBackend.ValidateDownloadUrl"/> — the
///   presigned URL rides in the dispatch payload; a hostile backend must
///   not be able to point the companion at <c>file:///</c>, <c>ftp://</c>,
///   <c>smb://</c> or relative URIs.</item>
/// </list>
/// <see cref="HttpPrintShopBackend.DownloadPdfAsync"/> calls both gates
/// first, so a rejected input fails before a single byte is written.
/// </summary>
public sealed class DownloadValidationTests
{
    // ── ValidateJobId ────────────────────────────────────────────────────

    [Theory]
    [InlineData("..")]
    [InlineData("../evil")]
    [InlineData("..\\evil")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("job.pdf")]
    [InlineData("job id")]
    [InlineData("job:id")]
    [InlineData("")]
    public void ValidateJobId_rejects_traversal_and_unsafe_ids(string jobId)
    {
        var act = () => LocalStorageLayout.ValidateJobId(jobId);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ValidateJobId_rejects_null()
    {
        var act = () => LocalStorageLayout.ValidateJobId(null!);
        act.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("3f2504e0-4f89-11d3-9a0c-0305e82c3301")]
    [InlineData("test-print-c1f4c8e0-0000-4000-8000-000000000000")]
    [InlineData("job_42")]
    public void ValidateJobId_accepts_contract_shaped_ids(string jobId)
    {
        var act = () => LocalStorageLayout.ValidateJobId(jobId);
        act.Should().NotThrow();
    }

    // ── ValidateDownloadUrl ──────────────────────────────────────────────

    [Theory]
    [InlineData("https://storage.example.com/pdf/abc.pdf?sig=1")]
    [InlineData("http://storage.example.com/pdf/abc.pdf?sig=1")]
    [InlineData("HTTP://STORAGE.EXAMPLE.COM/PDF/ABC.PDF")] // scheme case-insensitive
    [InlineData("http://127.0.0.1:3000/api/v1/files/abc")]  // dev/staging base URL
    public void ValidateDownloadUrl_accepts_http_and_https(string url)
    {
        var act = () => HttpPrintShopBackend.ValidateDownloadUrl(new Uri(url));
        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/config/systeminfo")] // local file read
    [InlineData("ftp://evil.example.com/payload.pdf")]
    [InlineData("smb://evil.example.com/share/payload.pdf")]       // UNC exfiltration
    [InlineData("file://localhost/etc/passwd")]
    public void ValidateDownloadUrl_rejects_non_http_schemes(string url)
    {
        var act = () => HttpPrintShopBackend.ValidateDownloadUrl(new Uri(url));
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*http or https*");
    }

    [Theory]
    [InlineData("/relative/path/only")]
    [InlineData("just-a-file-name.pdf")]
    public void ValidateDownloadUrl_rejects_relative_uris(string url)
    {
        var act = () => HttpPrintShopBackend.ValidateDownloadUrl(new Uri(url, UriKind.Relative));
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*not absolute*");
    }

    [Fact]
    public void ValidateDownloadUrl_rejects_null()
    {
        var act = () => HttpPrintShopBackend.ValidateDownloadUrl(null!);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*missing*");
    }
}
