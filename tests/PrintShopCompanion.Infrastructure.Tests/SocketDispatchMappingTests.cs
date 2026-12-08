namespace PrintShopCompanion.Infrastructure.Tests;

using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Shared.Dto;
using Xunit;

/// <summary>
/// Phase 11 regression: the Socket.IO dispatch mapper. The P0 defect was that
/// <see cref="SocketIoRealtimeClient.MapDtoToRecord"/> hardcoded
/// <c>PdfSha256 = null</c>, which disabled SHA-256 verification for every
/// socket-delivered job (the HTTP poll path mapped the hash correctly), so an
/// unverified PDF could reach the printer. The hash must flow through.
///
/// <para>B-1 (contract v1.2 parity, task 2-a): the socket mapper must also map
/// the task-aware fields exactly like the HTTP poll path
/// (<c>HttpPrintShopBackend.MapToRecord</c>) — task settings are the TRUTH,
/// <c>taskDownloadUrl</c> wins over the legacy downloadUrl, and the checksum
/// target switches to <c>taskPdfSha256</c> when the task PDF is used.</para>
/// </summary>
public class SocketDispatchMappingTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static PrintJobDto MakeDto(string? sha) => new()
    {
        JobId = "job-1",
        FileId = "file-1",
        OrderId = "order-1",
        Filename = "receipt.pdf",
        DownloadUrl = "https://backend.example/presigned",
        Copies = 2,
        ColorMode = "color",
        Duplex = true,
        PaperSize = "a4",
        PageRange = "1-3",
        PdfSha256 = sha,
    };

    [Fact]
    public void Socket_dispatch_carries_the_backend_expected_sha256()
    {
        var record = SocketIoRealtimeClient.MapDtoToRecord(
            MakeDto("deadbeef" + new string('0', 56)), knownShopId: "shop-1", knownDeviceId: "dev-1");

        record.PdfSha256.Should().StartWith("deadbeef",
            "the socket path must carry the expected hash - a null here silently disabled download verification");
        record.JobId.Should().Be("job-1");
        record.Copies.Should().Be(2);
        record.Color.Should().BeTrue();
        record.Duplex.Should().BeTrue();
        record.PageRange.Should().Be("1-3");
        record.PaperSize.Should().Be("a4");
        record.PdfUrl!.ToString().Should().StartWith("https://backend.example/presigned");
    }

    [Fact]
    public void Socket_dispatch_without_sha256_maps_null_and_still_downloads()
    {
        var record = SocketIoRealtimeClient.MapDtoToRecord(
            MakeDto(null), knownShopId: null, knownDeviceId: null);

        record.PdfSha256.Should().BeNull();
        record.ShopId.Should().BeEmpty();
        record.DeviceId.Should().BeEmpty();
        record.Status.Should().Be(PrintShopCompanion.Core.Models.JobStatus.Pending);
    }

    [Fact]
    public void Socket_dispatch_maps_v1_2_task_aware_payload_like_the_http_path()
    {
        // Verbatim job.dispatch payload shape (contract v1.2/v1.3): a
        // planner-built task carries the TRUTHFUL settings in `task` plus the
        // imposed task PDF's presigned URL and its own SHA-256; the file-level
        // fields stay at their legacy values. deliveryAttemptId is accepted
        // but unmapped (System.Text.Json skips unknown members by default).
        var dispatchJson = """
        {
          "jobId": "job-uuid-0300",
          "fileId": "file-uuid-0300",
          "orderId": "order-uuid-0300",
          "filename": "photo-print.pdf",
          "downloadUrl": "https://storage.example.com/signed/original?sig=x",
          "copies": 1,
          "colorMode": "bw",
          "duplex": false,
          "paperSize": "a4",
          "pageRange": null,
          "pdfSha256": "a1b2c3d4e5f6a7b8a1b2c3d4e5f6a7b8a1b2c3d4e5f6a7b8a1b2c3d4e5f6a7b8",
          "task": {
            "kind": "color_set",
            "copies": 2,
            "colorMode": "color",
            "paperSize": "a3",
            "duplex": true,
            "sheetCount": 3,
            "pagesPerSheet": 1,
            "setLabel": "Color pages",
            "pageRange": "1-2,5"
          },
          "taskDownloadUrl": "https://storage.example.com/signed/task?sig=y",
          "taskPdfSha256": "b2c3d4e5f6a7b8a9b2c3d4e5f6a7b8a9b2c3d4e5f6a7b8a9b2c3d4e5f6a7b8a9",
          "deliveryAttemptId": "attempt-uuid-0300"
        }
        """;

        var dto = JsonSerializer.Deserialize<PrintJobDto>(dispatchJson, WebJson);
        dto.Should().NotBeNull("the socket serializer (System.Text.Json) must accept the dispatch payload");

        var record = SocketIoRealtimeClient.MapDtoToRecord(dto!, knownShopId: null, knownDeviceId: null);

        // Task settings are the TRUTH (contract v1.2); the file-level fields
        // (copies 1 / bw / duplex false / a4 / no pageRange) are the fallback.
        record.Copies.Should().Be(2, "task.copies wins over the file-level copies=1");
        record.ColorMode.Should().Be("color", "task.colorMode wins over the file-level bw");
        record.Color.Should().BeTrue();
        record.Duplex.Should().BeTrue("task.duplex wins over the file-level duplex=false");
        record.PaperSize.Should().Be("a3", "task.paperSize wins over the file-level a4");
        record.PageRange.Should().Be("1-2,5", "task.pageRange wins over the file-level null");

        // The imposed task PDF is the download target...
        record.PdfUrl!.ToString().Should().Be("https://storage.example.com/signed/task?sig=y",
            "taskDownloadUrl wins over the legacy downloadUrl");
        // ...so the integrity gate must verify taskPdfSha256 — pdfSha256
        // hashes the ORIGINAL bytes and would never match the task PDF.
        record.PdfSha256.Should().Be("b2c3d4e5f6a7b8a9b2c3d4e5f6a7b8a9b2c3d4e5f6a7b8a9b2c3d4e5f6a7b8a9",
            "the checksum target switches to taskPdfSha256 when the task PDF is used");

        // Hard parity with the HTTP poll path: the same DTO through
        // HttpPrintShopBackend.MapToRecord must produce identical semantics
        // (field-by-field; the three UtcNow timestamps are excluded — they
        // are not comparable between two mapper invocations).
        var httpRecord = HttpPathMapToRecord(dto!);
        record.JobId.Should().Be(httpRecord.JobId);
        record.ShopId.Should().Be(httpRecord.ShopId);
        record.DeviceId.Should().Be(httpRecord.DeviceId);
        record.Title.Should().Be(httpRecord.Title);
        record.PrinterName.Should().Be(httpRecord.PrinterName);
        record.Copies.Should().Be(httpRecord.Copies);
        record.PageRange.Should().Be(httpRecord.PageRange);
        record.PaperSize.Should().Be(httpRecord.PaperSize);
        record.ColorMode.Should().Be(httpRecord.ColorMode);
        record.Color.Should().Be(httpRecord.Color);
        record.Duplex.Should().Be(httpRecord.Duplex);
        record.PdfUrl.Should().Be(httpRecord.PdfUrl);
        record.PdfSha256.Should().Be(httpRecord.PdfSha256);
        record.Status.Should().Be(httpRecord.Status);
        record.AttemptCount.Should().Be(httpRecord.AttemptCount);
    }

    [Fact]
    public void Socket_dispatch_with_task_but_no_task_pdf_verifies_the_original_sha()
    {
        // Subtle parity case: the checksum target switches on taskDownloadUrl
        // (NOT on task). A task object without its own PDF download falls back
        // to the original downloadUrl — and then the original pdfSha256 is the
        // CORRECT verification target (taskPdfSha256 would hash bytes we never
        // download).
        var dto = new PrintJobDto
        {
            JobId = "job-2",
            FileId = "file-2",
            OrderId = "order-2",
            Filename = "mixed.pdf",
            DownloadUrl = "https://backend.example/presigned",
            Copies = 1,
            ColorMode = "bw",
            Duplex = false,
            PaperSize = "a4",
            PdfSha256 = "original-sha",
            Task = new PrintJobTaskDto
            {
                Kind = "full",
                Copies = 5,
                ColorMode = "bw",
                PaperSize = "letter",
                Duplex = false,
            },
            TaskDownloadUrl = null,
            TaskPdfSha256 = "task-sha-that-must-not-be-used",
        };

        var record = SocketIoRealtimeClient.MapDtoToRecord(dto, knownShopId: null, knownDeviceId: null);

        record.Copies.Should().Be(5, "task settings still win even without a task PDF");
        record.PaperSize.Should().Be("letter");
        record.PdfUrl!.ToString().Should().StartWith("https://backend.example/presigned",
            "no taskDownloadUrl → the original downloadUrl is used");
        record.PdfSha256.Should().Be("original-sha",
            "no taskDownloadUrl → the original pdfSha256 remains the verification target");
    }

    /// <summary>
    /// Invoke the HTTP poll path's private mapper
    /// (<see cref="HttpPrintShopBackend"/>.MapToRecord) on a fresh, unpaired
    /// backend instance (shop/device null → "" stamps, matching the socket
    /// path's null known ids) so the two mapping semantics can be compared on
    /// the exact same DTO.
    /// </summary>
    private static PrintJobRecord HttpPathMapToRecord(PrintJobDto dto)
    {
        using var backend = new HttpPrintShopBackend(
            new HttpClient(),
            new FakeOptionsMonitor(new BackendOptions()),
            NullLogger<HttpPrintShopBackend>.Instance,
            new AuthSessionState());
        var method = typeof(HttpPrintShopBackend).GetMethod("MapToRecord",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        method.Should().NotBeNull("HttpPrintShopBackend.MapToRecord must stay a private instance mapper");
        return (PrintJobRecord)method!.Invoke(backend, new object?[] { dto })!;
    }

    private sealed class FakeOptionsMonitor : Microsoft.Extensions.Options.IOptionsMonitor<BackendOptions>
    {
        private readonly BackendOptions _current;
        public FakeOptionsMonitor(BackendOptions current) => _current = current;
        public BackendOptions CurrentValue => _current;
        public BackendOptions Get(string? name) => _current;
        public IDisposable? OnChange(Action<BackendOptions, string?> listener) => null!;
    }
}
