namespace PrintShopCompanion.Infrastructure.Tests;

using FluentAssertions;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Shared.Dto;
using Xunit;

/// <summary>
/// Phase 11 regression: the Socket.IO dispatch mapper. The P0 defect was that
/// <see cref="SocketIoRealtimeClient.MapDtoToRecord"/> hardcoded
/// <c>PdfSha256 = null</c>, which disabled SHA-256 verification for every
/// socket-delivered job (the HTTP poll path mapped the hash correctly), so an
/// unverified PDF could reach the printer. The hash must flow through.
/// </summary>
public class SocketDispatchMappingTests
{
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
}
