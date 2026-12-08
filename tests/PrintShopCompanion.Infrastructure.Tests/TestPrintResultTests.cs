namespace PrintShopCompanion.Infrastructure.Tests;

using FluentAssertions;
using PrintShopCompanion.Core.Models;
using Xunit;

/// <summary>
/// TestPrintResult classification (item D): the pure mapping from a
/// renderer-returned spooler job id to the honest outcome. A renderer exit
/// success is NOT physical-print confirmation — a missing spooler id must
/// classify as "submitted but unconfirmed", never as confirmed.
/// </summary>
public class TestPrintResultTests
{
    [Fact]
    public void Positive_spooler_job_id_is_confirmed()
    {
        var result = TestPrintResult.FromSpoolerJobId(1234, TimeSpan.FromSeconds(2));

        result.Success.Should().BeTrue();
        result.SpoolerConfirmed.Should().BeTrue("the spooler reported a job id — the submission provably arrived");
        result.SpoolerJobId.Should().Be(1234);
        result.Duration.Should().Be(TimeSpan.FromSeconds(2));
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void Zero_spooler_job_id_is_submitted_but_unconfirmed()
    {
        // The renderer exited 0 but reported no SPOOLER_JOB_ID line: the
        // command was accepted, yet nothing proves the test page reached the
        // spooler. The UI must be able to say "submitted, could not confirm"
        // instead of implying the page printed.
        var result = TestPrintResult.FromSpoolerJobId(0, TimeSpan.FromSeconds(2));

        result.Success.Should().BeTrue("the print command itself was submitted");
        result.SpoolerConfirmed.Should().BeFalse("no spooler job id was recovered");
        result.SpoolerJobId.Should().BeNull("0 is the 'no id' sentinel, not a real spooler job id");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Non_positive_spooler_job_ids_are_never_reported_as_confirmed(int spoolerJobId)
    {
        var result = TestPrintResult.FromSpoolerJobId(spoolerJobId, TimeSpan.Zero);

        result.SpoolerConfirmed.Should().BeFalse();
        result.SpoolerJobId.Should().BeNull();
    }
}
