namespace PrintShopCompanion.Infrastructure.Tests;

using System.Text.Json;
using FluentAssertions;
using PrintShopCompanion.Core.Contracts;   // JobStatusReport
using PrintShopCompanion.Core.Models;      // CommandType, ConfigAckResult (Phase C parity checks)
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
        // Contract v1.3 (Phase C): the 9 remote-management command types
        // (rename_device … restart_application) + the config-ack loop
        // (configAckRequest/configAckResponse definitions + examples).
        doc.RootElement.GetProperty("contractVersion").GetString().Should().Be("1.3");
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

    [Fact]
    public void CommandIssue_type_enum_exactly_matches_the_companion_allowlist()
    {
        // Contract v1.3 (Phase C.1): the SaaS command catalogue grew from 7
        // to 16 types. The artifact's commandIssueRequest.commandType enum is
        // generated from that catalogue — it must EXACTLY match the companion's
        // CommandType.All allowlist, or a command the cloud can issue would be
        // rejected by the device (or the device would accept a retired type).
        using var doc = JsonDocument.Parse(ArtifactJson);
        var saas = doc.RootElement
            .GetProperty("definitions")
            .GetProperty("commandIssueRequest")
            .GetProperty("properties")
            .GetProperty("commandType")
            .GetProperty("enum")
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .ToHashSet(StringComparer.Ordinal);
        var companion = new HashSet<string>(CommandType.All, StringComparer.Ordinal);
        saas.Count.Should().Be(16, "Phase C grew the catalogue from 7 to 16 command types");
        saas.SetEquals(companion).Should().BeTrue(
            $"the artifact's commandIssueTypes enum must exactly match the companion CommandType allowlist " +
            $"(SaaS-only: [{string.Join(", ", saas.Except(companion))}]; companion-only: [{string.Join(", ", companion.Except(saas))}])");
    }

    [Fact]
    public void CommandIssueRequest_examples_spanning_Phase_C_types_carry_valid_command_types()
    {
        // v1.3 example set: refresh_printers, cancel_job AND the Phase C types
        // (rename_device, set_default_printer, apply_printer_settings,
        // restart_application). Every example's commandType must be in the
        // companion allowlist — an example we cannot execute is catalogue drift.
        foreach (var ex in Examples("commandIssueRequest"))
        {
            var type = ex.GetProperty("commandType").GetString();
            CommandType.IsAllowed(type).Should().BeTrue(
                $"the artifact's commandIssueRequest example type '{type}' must be in the companion allowlist");
        }
    }

    [Fact]
    public void ConfigAckResponse_examples_deserialize_into_ConfigAckResult()
    {
        // Contract v1.3 (Phase C.2): both ack outcomes must deserialize — the
        // success ack (applied:true, configAckRev advanced) and the failure
        // ack (applied:false, error carried, configAckRev NOT advanced).
        var sawApplied = false;
        var sawFailed = false;
        foreach (var data in Examples("configAckResponse").Select(e => e.GetProperty("data")))
        {
            var dto = data.Deserialize<ConfigAckResult>(WebJson);
            dto.Should().NotBeNull();
            dto!.PrinterId.Should().NotBeNullOrEmpty();
            dto.AckRev.Should().BeGreaterThan(0);
            dto.IdempotentReplay.Should().BeFalse();
            if (dto.Applied)
            {
                sawApplied = true;
                dto.ConfigAckRev.Should().Be(dto.AckRev,
                    "a successful ack advances the acknowledged revision to the acked one");
                dto.Error.Should().BeNull();
            }
            else
            {
                sawFailed = true;
                dto.Error.Should().NotBeNullOrEmpty("a failed ack must carry the error");
                dto.DesiredConfigRev.Should().BeGreaterThan(dto.ConfigAckRev ?? 0,
                    "the desired config is retained (intent stands) while the acknowledged revision stays behind");
            }
        }
        sawApplied.Should().BeTrue("the artifact must carry an applied:true ack example");
        sawFailed.Should().BeTrue("the artifact must carry an applied:false ack example");
    }

    [Fact]
    public void ConfigAckRequest_examples_satisfy_the_applied_error_rule()
    {
        // The SaaS zod refine: error is required when applied:false and must be
        // omitted when applied:true — HttpPrintShopBackend.ReportConfigAckAsync
        // enforces the same rule client-side, so the artifact's request examples
        // must all satisfy it (drift here would 400 every real ack).
        foreach (var ex in Examples("configAckRequest"))
        {
            var applied = ex.GetProperty("applied").GetBoolean();
            var hasError = ex.TryGetProperty("error", out var errorEl) && errorEl.ValueKind != JsonValueKind.Null;
            if (applied)
            {
                hasError.Should().BeFalse("a success ack never carries an error");
            }
            else
            {
                hasError.Should().BeTrue("a failure ack must carry an error (≤1000 chars)");
                errorEl.GetString()!.Length.Should().BeLessThanOrEqualTo(1000);
            }
        }
    }
}
