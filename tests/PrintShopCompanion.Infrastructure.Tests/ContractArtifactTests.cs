namespace PrintShopCompanion.Infrastructure.Tests;

using System.Text.Json;
using FluentAssertions;
using PrintShopCompanion.Core.Contracts;   // JobStatusReport
using PrintShopCompanion.Shared.Dto;
using Xunit;

/// <summary>
/// Cross-repository contract ARTIFACT tests — validate the machine artifact
/// (docs/contracts/companion-v1.schema.json, the byte-identical copy of the
/// SaaS repo's docs/integration/companion-v1.schema.json) against OUR client
/// DTOs. If the SaaS changes a wire field name or shape, one of these tests
/// breaks in OUR CI — catching drift before it reaches a shopkeeper's machine.
/// Regenerate + re-copy the artifact from the SaaS repo whenever it changes
/// (bun scripts/contracts/gen-schema.ts in printshop-saas).
/// </summary>
public class ContractArtifactTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static readonly string ArtifactJson = LoadArtifact();

    private static string LoadArtifact()
    {
        // Walk up from the test assembly to the repo root (the dir with the .sln).
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !dir.EnumerateFiles("*.sln").Any())
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir); // repo root (.sln) must be reachable from the test output dir
        var path = Path.Combine(dir!.FullName, "docs", "contracts", "companion-v1.schema.json");
        return File.ReadAllText(path);
    }

    /// <summary>Cloned example elements (safe after the document is disposed).</summary>
    private static List<JsonElement> Examples(string name)
    {
        using var doc = JsonDocument.Parse(ArtifactJson);
        return doc.RootElement
            .GetProperty("examples")
            .GetProperty(name)
            .EnumerateArray()
            .Select(e => e.Clone())
            .ToList();
    }

    [Fact]
    public void Artifact_declares_the_expected_contract_version()
    {
        using var doc = JsonDocument.Parse(ArtifactJson);
        doc.RootElement.GetProperty("contractVersion").GetString().Should().Be("1.2");
    }

    [Fact]
    public void PrintJob_examples_deserialize_into_PrintJobDto()
    {
        // Both wire variants must deserialize: pdfSha256 present (hex) and null.
        var sawHex = false;
        var sawNull = false;
        foreach (var ex in Examples("printJob"))
        {
            var dto = ex.Deserialize<PrintJobDto>(WebJson);
            dto.Should().NotBeNull();
            dto!.JobId.Should().NotBeNullOrEmpty();
            dto.FileId.Should().NotBeNullOrEmpty();
            dto.OrderId.Should().NotBeNullOrEmpty();
            dto.Filename.Should().NotBeNullOrEmpty();
            dto.DownloadUrl.Should().NotBeNullOrEmpty();
            dto.Copies.Should().BeGreaterThan(0);
            if (dto.PdfSha256 is null)
            {
                sawNull = true;
            }
            else
            {
                dto.PdfSha256.Should().MatchRegex("^[a-fA-F0-9]{64}$");
                sawHex = true;
            }
        }

        sawHex.Should().BeTrue("the artifact must carry a checksum example");
        sawNull.Should().BeTrue("the artifact must carry a null-checksum example (adapter cannot expose bytes)");
    }

    [Fact]
    public void FailedJob_examples_deserialize_into_FailedJobDto()
    {
        foreach (var ex in Examples("failedJob"))
        {
            var dto = ex.Deserialize<FailedJobDto>(WebJson);
            dto.Should().NotBeNull();
            dto!.JobId.Should().NotBeNullOrEmpty();
            dto.Code.Should().BeOneOf("DOCUMENT_MISSING", "JOB_INVALID", "STORAGE_UNAVAILABLE");
            dto.Message.Should().NotBeNullOrEmpty();
        }
    }

    [Fact]
    public void PendingJobsResponse_example_deserializes_into_PendingJobsEnvelopeDto()
    {
        // Verbatim route shape: jobs[] carry pdfSha256; failedJobs are
        // { jobId, fileId, code, message } records — NOT the job shape.
        var data = Examples("pendingJobsResponse").Single().GetProperty("data");
        var dto = data.Deserialize<PendingJobsEnvelopeDto>(WebJson);
        dto.Should().NotBeNull();
        dto!.AgentId.Should().NotBeNullOrEmpty();
        dto.Jobs.Should().NotBeEmpty();
        dto.Jobs[0].PdfSha256.Should().NotBeNullOrEmpty();
        dto.FailedJobs.Should().NotBeEmpty();
        dto.FailedJobs![0].Code.Should().Be("DOCUMENT_MISSING");
        dto.FailedJobs[0].FileId.Should().BeNull();
    }

    [Fact]
    public void JobStatusResponse_examples_cover_applied_skipped_and_duplicate()
    {
        // The status route returns three shapes — the client must handle all of them.
        var shapes = new HashSet<string>();
        foreach (var data in Examples("jobStatusResponse").Select(e => e.GetProperty("data")))
        {
            var dto = data.Deserialize<JobStatusReport>(WebJson);
            dto.Should().NotBeNull();
            dto!.JobId.Should().NotBeNullOrEmpty();
            if (dto.Applied)
            {
                shapes.Add("applied");
            }
            else if (dto.Skipped)
            {
                shapes.Add("skipped");
                dto.Reason.Should().NotBeNullOrEmpty();
            }
            else
            {
                data.TryGetProperty("idempotent", out var idem).Should().BeTrue();
                idem.GetBoolean().Should().BeTrue();
                shapes.Add("duplicate");
            }
        }

        shapes.Should().Contain(new[] { "applied", "skipped", "duplicate" },
            "the status route returns applied, skipped (race/crash), and duplicate (idempotency guard) — all three must deserialize");
    }

    [Fact]
    public void PairResponse_example_deserializes_into_PairTicketResponseDto()
    {
        var data = Examples("pairResponse").Single().GetProperty("data");
        var dto = data.Deserialize<PairTicketResponseDto>(WebJson);
        dto.Should().NotBeNull();
        dto!.AgentId.Should().NotBeNullOrEmpty();
        dto.DeviceToken.Should().HaveLength(64);
        dto.ShopId.Should().NotBeNullOrEmpty();
        dto.ShopName.Should().NotBeNullOrEmpty();
        dto.ProtocolVersion.Should().Be(1);
    }

    [Fact]
    public void HeartbeatResponse_example_deserializes_into_AgentHeartbeatResponseDto()
    {
        var data = Examples("heartbeatResponse").Single().GetProperty("data");
        var dto = data.Deserialize<AgentHeartbeatResponseDto>(WebJson);
        dto.Should().NotBeNull();
        dto!.AgentId.Should().NotBeNullOrEmpty();
        dto.Online.Should().BeTrue();
        dto.Ts.Should().NotBeNull();
    }

    [Fact]
    public void AgentTokenResponse_example_deserializes_into_AgentTokenResponseDto()
    {
        var data = Examples("agentTokenResponse").Single().GetProperty("data");
        var dto = data.Deserialize<AgentTokenResponseDto>(WebJson);
        dto.Should().NotBeNull();
        dto!.AccessToken.Should().NotBeNullOrEmpty();
        dto.ExpiresIn.Should().BeGreaterThan(0);
    }

    [Fact]
    public void TokenRotateResponse_example_deserializes_into_TokenRotationResponseDto()
    {
        var data = Examples("tokenRotateResponse").Single().GetProperty("data");
        var dto = data.Deserialize<TokenRotationResponseDto>(WebJson);
        dto.Should().NotBeNull();
        dto!.AgentId.Should().NotBeNullOrEmpty();
        dto.DeviceToken.Should().HaveLength(64);
        dto.RotatedAt.Should().NotBeNull();
        dto.OverlapExpiresAt.Should().NotBeNull();
        dto.OverlapExpiresAt.Should().BeAfter(dto.RotatedAt!.Value,
            "the overlap window (previous token read-only period) must outlast the rotation itself");
    }

    [Fact]
    public void JobReceivedResponse_example_deserializes_into_JobReceivedResponseDto()
    {
        foreach (var data in Examples("jobReceivedResponse").Select(e => e.GetProperty("data")))
        {
            var dto = data.Deserialize<JobReceivedResponseDto>(WebJson);
            dto.Should().NotBeNull();
            dto!.JobId.Should().NotBeNullOrEmpty();
            dto.Received.Should().BeTrue();
        }
    }

    [Fact]
    public void CommandsPendingResponse_example_deserializes_into_PendingCommandsEnvelopeDto()
    {
        var data = Examples("commandsPendingResponse").Single().GetProperty("data");
        var dto = data.Deserialize<PendingCommandsEnvelopeDto>(WebJson);
        dto.Should().NotBeNull();
        dto!.AgentId.Should().NotBeNullOrEmpty();
        dto.Commands.Should().NotBeEmpty();
        dto.Commands[0].CommandId.Should().NotBeNullOrEmpty();
        dto.Commands[0].CommandType.Should().Be("refresh_printers");
        dto.Commands[0].Payload.ValueKind.Should().Be(JsonValueKind.Object);
    }
}
