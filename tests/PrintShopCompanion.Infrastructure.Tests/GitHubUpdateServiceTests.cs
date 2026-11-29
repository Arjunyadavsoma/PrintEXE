namespace PrintShopCompanion.Infrastructure.Tests;

using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Infrastructure.Update;
using Xunit;

/// <summary>
/// Tests for the auto-update pipeline. These tests exercise the
/// IsNewer() comparison and the SHA-256 verification path of
/// GitHubUpdateService.InstallUpdateAsync.
///
/// The tests stub the GitHub Releases API response with an in-memory
/// HttpMessageHandler so they don't make real network calls.
/// </summary>
public class GitHubUpdateServiceTests
{
    /// <summary>
    /// Verify that IsNewer correctly compares semantic versions.
    /// Note: IsNewer does NOT strip a 'v' prefix from the latest version —
    /// that's done by the LatestVersion property. IsNewer receives already-
    /// cleaned version strings and parses them with Version.TryParse.
    /// </summary>
    [Theory]
    [InlineData("0.4.3", "0.4.4", true)]   // patch bump → newer
    [InlineData("0.4.4", "0.4.3", false)]  // downgrade → not newer
    [InlineData("0.4.3", "0.4.3", false)]  // same → not newer
    [InlineData("0.4.3", "0.5.0", true)]   // minor bump → newer
    [InlineData("0.4.3", "1.0.0", true)]   // major bump → newer
    [InlineData("0.4.3", "invalid", false)] // unparseable latest → not newer
    [InlineData("0.4.3", "", false)]        // empty latest → not newer
    [InlineData("0.4.3", null, false)]      // null latest → not newer
    [InlineData("0.4.3", "0.4.4.0", true)]  // four-part version → newer
    public void IsNewer_compares_semver_correctly(string current, string? latest, bool expected)
    {
        // Reflection to call private static IsNewer — it's the heart of the
        // update detection logic and deserves direct test coverage. If the
        // method ever becomes public, change this to a direct call.
        var method = typeof(GitHubUpdateService).GetMethod("IsNewer",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        method.Should().NotBeNull("IsNewer must exist as a private static method");
        var result = (bool)method!.Invoke(null, new object?[] { latest, current })!;
        result.Should().Be(expected,
            $"current={current}, latest={latest}: expected IsNewer={expected}");
    }

    /// <summary>
    /// Phase 6 regression test: pin the updater's asset-name contract.
    /// GitHubUpdateService selects the download by the LITERAL asset name
    /// "PrintShopCompanion-portable.zip" (PortableZipName). The release
    /// pipeline (build-windows.yml) publishes the build under that exact
    /// name in addition to the tag-matched ZIP — if this constant ever
    /// changes, the pipeline's "Verify release assets" gate must change
    /// with it, or no release can ever be self-updated from.
    /// </summary>
    [Fact]
    public void PortableZipName_contract_pins_the_release_pipeline_asset()
    {
        var field = typeof(GitHubUpdateService).GetField("PortableZipName",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        field.Should().NotBeNull("PortableZipName pins the updater/pipeline contract");
        var value = field!.GetValue(null) as string;
        value.Should().Be("PrintShopCompanion-portable.zip",
            "the release pipeline publishes the updater asset under exactly this name");
    }

    /// <summary>
    /// Phase 6 regression test: DownloadUrl resolves ONLY when the release
    /// publishes the updater's exact asset name. A release that carries just
    /// the tag-matched ZIP (PrintEXE-vX.Y.Z-win-x64.zip) leaves DownloadUrl
    /// null — this is the Phase 6 review defect: the pipeline now publishes
    /// both names, and the workflow's post-release gate fails the run when
    /// the portable asset is missing.
    /// </summary>
    [Theory]
    [InlineData(true, "https://github.com/Arjunyadavsoma/PrintEXE/releases/download/v1.2.3/PrintShopCompanion-portable.zip")]
    [InlineData(false, null)]
    public async Task DownloadUrl_resolves_only_when_portable_asset_is_published(
        bool includePortableAsset, string? expectedUrl)
    {
        var portableAsset = """
            {
                "name": "PrintShopCompanion-portable.zip",
                "browser_download_url": "https://github.com/Arjunyadavsoma/PrintEXE/releases/download/v1.2.3/PrintShopCompanion-portable.zip",
                "size": 100,
                "digest": "sha256:deadbeef"
            }
            """;
        var versionedAsset = """
            {
                "name": "PrintEXE-v1.2.3-win-x64.zip",
                "browser_download_url": "https://github.com/Arjunyadavsoma/PrintEXE/releases/download/v1.2.3/PrintEXE-v1.2.3-win-x64.zip",
                "size": 100,
                "digest": "sha256:deadbeef"
            }
            """;
        var assets = includePortableAsset ? $"{portableAsset},{versionedAsset}" : versionedAsset;
        var json = $$"""
        {
            "tag_name": "v1.2.3",
            "name": "PrintEXE v1.2.3",
            "assets": [ {{assets}} ]
        }
        """;
        var handler = new StubHandler(json);
        var http = new HttpClient(handler);
        var svc = new GitHubUpdateService(http, NullLogger<GitHubUpdateService>.Instance);
        var newer = await svc.CheckForUpdatesAsync();
        newer.Should().BeTrue("v1.2.3 is newer than the current version");
        svc.DownloadUrl.Should().Be(expectedUrl,
            includePortableAsset
                ? "the portable updater asset must be selected by its literal name"
                : "without the portable asset the updater must degrade to null (and the pipeline gate must fail such a release)");
    }

    /// <summary>
    /// Verify that the v-prefix stripping happens at the LatestVersion
    /// property level (not inside IsNewer). This is the contract documented
    /// in the GitHubRelease class: TagName="v0.4.4" → LatestVersion="0.4.4".
    /// </summary>
    [Fact]
    public async Task LatestVersion_strips_v_prefix_from_tag_name()
    {
        var json = """
        {
            "tag_name": "v99.99.99",
            "name": "test",
            "body": "test notes",
            "assets": [
                {
                    "name": "PrintShopCompanion-portable.zip",
                    "browser_download_url": "https://example.com/zip",
                    "size": 100,
                    "digest": "sha256:deadbeef"
                }
            ]
        }
        """;
        var handler = new StubHandler(json);
        var http = new HttpClient(handler);
        var svc = new GitHubUpdateService(http, NullLogger<GitHubUpdateService>.Instance);
        await svc.CheckForUpdatesAsync();
        svc.LatestVersion.Should().Be("99.99.99",
            "the 'v' prefix is stripped by the LatestVersion property");
    }

    /// <summary>
    /// Verify that the SHA-256 computed from a downloaded byte stream
    /// matches the expected digest. This is the verification logic the
    /// updater uses — the test does it inline to validate the algorithm.
    /// </summary>
    [Fact]
    public async Task Sha256_of_streamed_bytes_matches_known_digest()
    {
        // Arrange: a known test string
        var testBytes = Encoding.UTF8.GetBytes("PrintShop Companion test payload for SHA-256 verification");
        var expectedSha = BitConverter.ToString(SHA256.HashData(testBytes))
            .Replace("-", "").ToLowerInvariant();

        // Act: stream the bytes through a CryptoStream (mirrors the updater's
        // approach of computing SHA-256 while writing to disk in a single pass).
        // IMPORTANT: CryptoStream must be DISPOSED (or FlushFinalBlock called)
        // before reading sha.Hash — the hash is only finalized when the
        // CryptoStream is closed.
        string actualSha;
        using (var sha = SHA256.Create())
        {
            using (var ms = new MemoryStream())
            using (var cryptoStream = new CryptoStream(ms, sha, CryptoStreamMode.Write))
            {
                await cryptoStream.WriteAsync(testBytes);
                await cryptoStream.FlushAsync();
                // Dispose the CryptoStream to finalize the hash.
                // (We can't read sha.Hash before this — it would throw
                // "Hash must be finalized before the hash value is retrieved".)
            }
            actualSha = BitConverter.ToString(sha.Hash!)
                .Replace("-", "").ToLowerInvariant();
        }

        // Assert
        actualSha.Should().Be(expectedSha,
            "the SHA-256 of the streamed bytes must match the SHA-256 of the original bytes");
    }

    /// <summary>
    /// Verify that two different byte streams produce different SHA-256
    /// hashes. This validates that the verifier can detect a corrupted
    /// download (the whole point of the SHA-256 check).
    /// </summary>
    [Fact]
    public void Sha256_distinguishes_different_byte_streams()
    {
        var bytesA = Encoding.UTF8.GetBytes("payload A");
        var bytesB = Encoding.UTF8.GetBytes("payload B");
        var shaA = BitConverter.ToString(SHA256.HashData(bytesA)).Replace("-", "").ToLowerInvariant();
        var shaB = BitConverter.ToString(SHA256.HashData(bytesB)).Replace("-", "").ToLowerInvariant();

        shaA.Should().NotBe(shaB, "different byte streams must produce different SHA-256 hashes");
    }

    /// <summary>
    /// Verify that a GitHub release JSON payload with a `digest` field on
    /// the asset deserializes correctly to expose the DownloadDigest
    /// property on GitHubUpdateService.
    /// </summary>
    [Fact]
    public void GitHubReleaseJson_with_digest_deserializes_correctly()
    {
        // Arrange: a sample GitHub release JSON that includes the digest field
        var json = """
        {
            "tag_name": "v0.4.4",
            "name": "PrintShop Companion v0.4.4",
            "html_url": "https://github.com/Arjunyadavsoma/PrintEXE/releases/tag/v0.4.4",
            "body": "Release notes here",
            "assets": [
                {
                    "name": "PrintShopCompanion-portable.zip",
                    "browser_download_url": "https://github.com/Arjunyadavsoma/PrintEXE/releases/download/v0.4.4/PrintShopCompanion-portable.zip",
                    "size": 629000,
                    "digest": "sha256:abc123def456"
                }
            ]
        }
        """;

        // Act
        var release = JsonSerializer.Deserialize<GitHubRelease>(json, new JsonSerializerOptions
        {
            PropertyNamingPolicy = null  // use the JsonPropertyName attributes
        });

        // Assert
        release.Should().NotBeNull();
        release!.TagName.Should().Be("v0.4.4");
        release.Assets.Should().NotBeNull();
        release.Assets!.Count.Should().Be(1);
        release.Assets[0].Digest.Should().Be("sha256:abc123def456");
        release.Assets[0].BrowserDownloadUrl.Should().Contain("PrintShopCompanion-portable.zip");
    }

    /// <summary>
    /// Verify that GitHubUpdateService.CheckForUpdatesAsync correctly
    /// parses a release JSON and exposes the digest through the
    /// DownloadDigest property.
    /// </summary>
    [Fact]
    public async Task CheckForUpdatesAsync_exposes_download_digest_from_github_response()
    {
        // Arrange: a fake GitHub API response with a digest
        var json = """
        {
            "tag_name": "v99.99.99",
            "name": "test",
            "body": "test notes",
            "assets": [
                {
                    "name": "PrintShopCompanion-portable.zip",
                    "browser_download_url": "https://example.com/zip",
                    "size": 100,
                    "digest": "sha256:deadbeef"
                }
            ]
        }
        """;

        var handler = new StubHandler(json);
        var http = new HttpClient(handler);
        var logger = NullLogger<GitHubUpdateService>.Instance;
        var svc = new GitHubUpdateService(http, logger);

        // Act
        var isNewer = await svc.CheckForUpdatesAsync();

        // Assert: v99.99.99 should be newer than the current assembly version
        // (whatever it is — it's much smaller than 99.99.99)
        isNewer.Should().BeTrue("v99.99.99 is greater than any reasonable current version");
        svc.DownloadDigest.Should().Be("sha256:deadbeef");
        svc.ReleaseNotes.Should().Be("test notes");
        svc.LatestVersion.Should().Be("99.99.99");
    }

    /// <summary>
    /// Verify that the UpdateState enum has all the expected values for the
    /// state machine documented in docs/UPDATE_SYSTEM.md.
    /// </summary>
    [Fact]
    public void UpdateState_enum_has_expected_values()
    {
        // Verify the state machine values exist with the expected names.
        // If anyone renames them, the UI banner's switch statement will break,
        // so this test is a guard against that.
        Enum.GetNames(typeof(UpdateState)).Should().Contain(new[]
        {
            "Idle", "Checking", "Available", "Downloading",
            "Verifying", "Extracting", "Installing", "Restarting",
            "UpToDate", "Failed"
        });
    }

    /// <summary>
    /// v1.0.0 regression gate for the "Update failed: Cannot access a closed
    /// file." dialog (field report 2026-11-29). The old download code read
    /// fs.Length AFTER the CryptoStream's disposal closed the underlying
    /// FileStream — ObjectDisposedException("Cannot access a closed file.")
    /// on EVERY update install, so users were stranded on old builds and
    /// could never receive fixes. This test runs the real download+verify+
    /// extract seam against an in-memory HTTP stub serving a genuine ZIP and
    /// its correct SHA-256 digest: it must complete without throwing.
    /// </summary>
    [Fact]
    public async Task DownloadAndExtract_completes_without_the_closed_file_crash()
    {
        // Build a genuine (tiny) portable ZIP: one entry, known bytes.
        var payload = "new app binary contents"u8.ToArray();
        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("PrintShopCompanion.exe");
                using (var es = entry.Open())
                    es.Write(payload, 0, payload.Length);
            }
            zipBytes = ms.ToArray();
        }
        var sha = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();

        var handler = new TwoRouteStubHandler(
            releasesJson: $$"""
            {
                "tag_name": "v99.0.0",
                "name": "PrintEXE v99.0.0",
                "assets": [
                    {
                        "name": "PrintShopCompanion-portable.zip",
                        "browser_download_url": "http://testhost/asset.zip",
                        "size": {{zipBytes.Length}},
                        "digest": "sha256:{{sha}}"
                    }
                ]
            }
            """,
            zipBytes: zipBytes);
        var svc = new GitHubUpdateService(new HttpClient(handler), NullLogger<GitHubUpdateService>.Instance);

        var newer = await svc.CheckForUpdatesAsync();
        newer.Should().BeTrue("v99.0.0 is newer than the test assembly's version");

        // The v1.0.0 fix: the size is read via FileInfo, NOT the disposed
        // FileStream. On the old code this exact call threw
        // ObjectDisposedException("Cannot access a closed file.").
        var (tempDir, extractDir) = await svc.DownloadAndExtractUpdateAsync(
            progress: null, ct: CancellationToken.None);

        Directory.EnumerateFileSystemEntries(extractDir).Should().NotBeEmpty("the ZIP must extract");
        File.Exists(Path.Combine(extractDir, "PrintShopCompanion.exe")).Should().BeTrue();
        try { Directory.Delete(tempDir, true); } catch { }
    }

    /// <summary>Serves the releases JSON for the API call and the ZIP bytes for the asset call.</summary>
    private sealed class TwoRouteStubHandler : HttpMessageHandler
    {
        private readonly string _releasesJson;
        private readonly byte[] _zipBytes;

        public TwoRouteStubHandler(string releasesJson, byte[] zipBytes)
        {
            _releasesJson = releasesJson;
            _zipBytes = zipBytes;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage resp;
            if (request.RequestUri!.AbsolutePath.EndsWith("/asset.zip"))
            {
                resp = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(_zipBytes)
                };
            }
            else
            {
                resp = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(_releasesJson, Encoding.UTF8, "application/json")
                };
            }
            return Task.FromResult(resp);
        }
    }
}

/// <summary>
/// Stub HttpMessageHandler that returns a fixed JSON response for any
/// request. Used by the tests to avoid real network calls.
/// </summary>
internal sealed class StubHandler : HttpMessageHandler
{
    private readonly string _response;

    public StubHandler(string response) => _response = response;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var content = new StringContent(_response, Encoding.UTF8, "application/json");
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = content
        });
    }
}
