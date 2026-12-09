namespace PrintShopCompanion.Infrastructure.Connection;

using System.Text.Json;
using System.Text.Json.Serialization;
using PrintShopCompanion.Core.Models;

// ─── Wire DTOs (COMPANION_V1_CONTRACT v1.3, exact field names) ─────────────
// All shapes are pinned against the SaaS contract docs + route handlers; the
// contract tests in both repos fail CI on drift.

public sealed class ApiEnvelope<TData>
{
    [JsonPropertyName("success")] public bool Success { get; set; }
    [JsonPropertyName("data")] public TData? Data { get; set; }
    [JsonPropertyName("error")] public ApiError? Error { get; set; }
}

public sealed class ApiError
{
    [JsonPropertyName("code")] public string? Code { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("details")] public object? Details { get; set; }
}

public sealed class PairWireDto
{
    [JsonPropertyName("agentId")] public string? AgentId { get; set; }
    [JsonPropertyName("deviceToken")] public string? DeviceToken { get; set; }
    [JsonPropertyName("shopId")] public string? ShopId { get; set; }
    [JsonPropertyName("shopName")] public string? ShopName { get; set; }
    [JsonPropertyName("protocolVersion")] public int? ProtocolVersion { get; set; }
}

public sealed class RotateWireDto
{
    [JsonPropertyName("agentId")] public string? AgentId { get; set; }
    [JsonPropertyName("deviceToken")] public string? DeviceToken { get; set; }
    [JsonPropertyName("rotatedAt")] public DateTimeOffset? RotatedAt { get; set; }
}

public sealed class AgentMeWireDto
{
    [JsonPropertyName("agentId")] public string? AgentId { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("kind")] public string? Kind { get; set; }
    [JsonPropertyName("machineId")] public string? MachineId { get; set; }
    [JsonPropertyName("shopId")] public string? ShopId { get; set; }
    [JsonPropertyName("shopName")] public string? ShopName { get; set; }
    [JsonPropertyName("isEnabled")] public bool IsEnabled { get; set; } = true;
    [JsonPropertyName("presence")] public string? Presence { get; set; }
    [JsonPropertyName("lastSeenAt")] public DateTimeOffset? LastSeenAt { get; set; }
    [JsonPropertyName("registeredAt")] public DateTimeOffset? RegisteredAt { get; set; }
    [JsonPropertyName("appVersion")] public string? AppVersion { get; set; }
}

public sealed class HeartbeatWireDto
{
    [JsonPropertyName("agentId")] public string? AgentId { get; set; }
    [JsonPropertyName("online")] public bool Online { get; set; }
    [JsonPropertyName("ts")] public DateTimeOffset? Ts { get; set; }
}

public sealed class TokenWireDto
{
    [JsonPropertyName("accessToken")] public string? AccessToken { get; set; }
    [JsonPropertyName("expiresIn")] public int? ExpiresIn { get; set; }
    [JsonPropertyName("shopId")] public string? ShopId { get; set; }
}

/// <summary>A queued print job on the wire (contract §9 / §12 job.dispatch).</summary>
public sealed class WireJob
{
    [JsonPropertyName("jobId")] public string? JobId { get; set; }
    [JsonPropertyName("fileId")] public string? FileId { get; set; }
    [JsonPropertyName("orderId")] public string? OrderId { get; set; }
    [JsonPropertyName("filename")] public string? Filename { get; set; }
    [JsonPropertyName("downloadUrl")] public string? DownloadUrl { get; set; }
    [JsonPropertyName("taskDownloadUrl")] public string? TaskDownloadUrl { get; set; }
    [JsonPropertyName("pdfSha256")] public string? PdfSha256 { get; set; }
    [JsonPropertyName("taskPdfSha256")] public string? TaskPdfSha256 { get; set; }
    [JsonPropertyName("copies")] public int? Copies { get; set; }
    [JsonPropertyName("colorMode")] public string? ColorMode { get; set; }
    [JsonPropertyName("duplex")] public bool? Duplex { get; set; }
    [JsonPropertyName("paperSize")] public string? PaperSize { get; set; }
    [JsonPropertyName("pageRange")] public string? PageRange { get; set; }
    [JsonPropertyName("deliveryAttemptId")] public string? DeliveryAttemptId { get; set; }
    [JsonPropertyName("task")] public WireTask? Task { get; set; }
}

/// <summary>The v1.2 task block — TRUTHFUL settings for planner-built tasks (contract §9).</summary>
public sealed class WireTask
{
    [JsonPropertyName("kind")] public string? Kind { get; set; }
    [JsonPropertyName("copies")] public int? Copies { get; set; }
    [JsonPropertyName("colorMode")] public string? ColorMode { get; set; }
    [JsonPropertyName("paperSize")] public string? PaperSize { get; set; }
    [JsonPropertyName("duplex")] public bool? Duplex { get; set; }
    [JsonPropertyName("sheetCount")] public int? SheetCount { get; set; }
    [JsonPropertyName("pagesPerSheet")] public int? PagesPerSheet { get; set; }
    [JsonPropertyName("setLabel")] public string? SetLabel { get; set; }
    [JsonPropertyName("pageRange")] public string? PageRange { get; set; }
    [JsonPropertyName("sourcePages")] public object? SourcePages { get; set; }
}

public sealed class WireFailedJob
{
    [JsonPropertyName("jobId")] public string? JobId { get; set; }
    [JsonPropertyName("fileId")] public string? FileId { get; set; }
    [JsonPropertyName("code")] public string? Code { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
}

public sealed class PendingJobsWireEnvelope
{
    [JsonPropertyName("jobs")] public List<WireJob?>? Jobs { get; set; }
    [JsonPropertyName("failedJobs")] public List<WireFailedJob>? FailedJobs { get; set; }
    [JsonPropertyName("agentId")] public string? AgentId { get; set; }
}

public sealed class StatusWireDto
{
    [JsonPropertyName("jobId")] public string? JobId { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("applied")] public bool Applied { get; set; }
    [JsonPropertyName("skipped")] public bool Skipped { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("idempotent")] public bool Idempotent { get; set; }
}

public sealed class ReceivedWireDto
{
    [JsonPropertyName("jobId")] public string? JobId { get; set; }
    [JsonPropertyName("received")] public bool Received { get; set; }
    [JsonPropertyName("cleanupScheduled")] public bool CleanupScheduled { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("skipped")] public bool Skipped { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

public sealed class LeaseWireDto
{
    [JsonPropertyName("leaseExpiresAt")] public DateTimeOffset? LeaseExpiresAt { get; set; }
    [JsonPropertyName("stale")] public bool Stale { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

public sealed class WireCommand
{
    [JsonPropertyName("commandId")] public string? CommandId { get; set; }
    [JsonPropertyName("commandType")] public string? CommandType { get; set; }
    [JsonPropertyName("payload")] public object? Payload { get; set; }
    [JsonPropertyName("issuedAt")] public DateTimeOffset? IssuedAt { get; set; }
    [JsonPropertyName("expiresAt")] public DateTimeOffset? ExpiresAt { get; set; }
}

public sealed class CommandsWireEnvelope
{
    [JsonPropertyName("agentId")] public string? AgentId { get; set; }
    [JsonPropertyName("commands")] public List<WireCommand?>? Commands { get; set; }
}

public sealed class CommandReportWireDto
{
    [JsonPropertyName("commandId")] public string? CommandId { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("updatedAt")] public DateTimeOffset? UpdatedAt { get; set; }
}

public sealed class ConfigAckWireDto
{
    [JsonPropertyName("printerId")] public string? PrinterId { get; set; }
    [JsonPropertyName("ackRev")] public int? AckRev { get; set; }
    [JsonPropertyName("applied")] public bool? Applied { get; set; }
    [JsonPropertyName("configAckRev")] public int? ConfigAckRev { get; set; }
    [JsonPropertyName("desiredConfigRev")] public int? DesiredConfigRev { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("idempotentReplay")] public bool IdempotentReplay { get; set; }
    [JsonPropertyName("skipped")] public bool? Skipped { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

// ─── Job mapping (the single FromPrevious-to-v2 survivor of the dispatch paths) ──

/// <summary>
/// The ONE wire→domain job mapping (previously duplicated across
/// HttpPrintShopBackend.MapToRecord and SocketIoRealtimeClient.MapDtoToRecord).
/// v1.2 task-aware: task fields are the TRUTH; the file-level fields are the
/// legacy fallback. The imposed task PDF (duplex/n-up already applied) is
/// preferred, and the integrity hash must match the bytes we actually
/// download — the task PDF's own hash when using taskDownloadUrl.
/// </summary>
public static class JobMapping
{
    public static PrintJobRecord ToRecord(WireJob dto, string knownShopId, string knownDeviceId)
    {
        var colorMode = dto.Task?.ColorMode ?? dto.ColorMode;
        var useTaskPdf = dto.TaskDownloadUrl is not null;
        return new PrintJobRecord
        {
            JobId = dto.JobId ?? throw new InvalidOperationException("dispatch payload has no jobId"),
            ShopId = knownShopId,
            DeviceId = knownDeviceId,
            Title = dto.Filename ?? dto.JobId,
            PrinterName = null,
            Copies = dto.Task?.Copies ?? dto.Copies ?? 1,
            PageRange = dto.Task?.PageRange ?? dto.PageRange,
            PaperSize = dto.Task?.PaperSize ?? dto.PaperSize,
            ColorMode = colorMode,
            Color = string.Equals(colorMode, "color", StringComparison.OrdinalIgnoreCase),
            Duplex = dto.Task?.Duplex ?? dto.Duplex ?? false,
            PdfUrl = Uri.TryCreate(dto.TaskDownloadUrl ?? dto.DownloadUrl, UriKind.Absolute, out var u) ? u : null,
            PdfSha256 = useTaskPdf ? dto.TaskPdfSha256 : dto.PdfSha256,
            Status = JobStatus.Pending,
            AttemptCount = 0,
            CreatedAt = DateTimeOffset.UtcNow,
            QueuedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
    }
}

/// <summary>Transport-level failure after the §14 retry budget — the backend is unreachable or broken.</summary>
public sealed class BackendUnreachableException(string message, Exception? inner = null)
    : Exception(message, inner);
