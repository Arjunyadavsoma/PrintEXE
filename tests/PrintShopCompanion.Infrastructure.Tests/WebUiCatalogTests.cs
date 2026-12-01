namespace PrintShopCompanion.Infrastructure.Tests;

using FluentAssertions;
using PrintShopCompanion.Core.Models;
using PrintShopCompanion.Core.Presentation;
using Xunit;

/// <summary>
/// Web-parity presentation catalog. These tests pin the Windows app's status
/// labels, colors and ₹ formatting to the EXACT values the shopkeeper webpage
/// renders (printshop-saas ORDER_STATUS_CONFIG + formatINRFromPaise), so a
/// future drift in either direction fails CI instead of silently mismatching.
/// </summary>
public class WebUiCatalogTests
{
    [Theory]
    [InlineData(OrderStatus.AwaitingPayment, "Awaiting payment")]
    [InlineData(OrderStatus.Paid, "Paid")]
    [InlineData(OrderStatus.Printing, "Printing")]
    [InlineData(OrderStatus.Ready, "Ready for pickup")]
    [InlineData(OrderStatus.Collected, "Completed")]
    [InlineData(OrderStatus.Cancelled, "Cancelled")]
    public void Status_labels_match_the_web(OrderStatus status, string expectedLabel)
    {
        StatusPresentation.For(status).Label.Should().Be(expectedLabel);
    }

    [Fact]
    public void Printing_uses_the_sky_deep_brand()
    {
        var s = StatusPresentation.For(OrderStatus.Printing);
        // SKYLEARn web-parity: --accent #1D4ED8 (Sky Deep, WCAG AA with
        // white at any size) on --accent-tint #DBEAFE (Sky Soft).
        s.Foreground.Should().Be("#1D4ED8");
        s.Background.Should().Be("#DBEAFE");
    }

    [Theory]
    // SKYLEARn web-parity foregrounds: Awaiting payment = deep sun text on
    // the sun-soft pill; Paid joins the sky in-flight family (web StatusPill
    // maps paid → the printing bucket); success = Leaf Deep; danger = deep
    // coral on Coral Soft. All pairs >= 4.5:1 (WCAG AA).
    [InlineData(OrderStatus.AwaitingPayment, "#92400E")]
    [InlineData(OrderStatus.Paid, "#1D4ED8")]
    [InlineData(OrderStatus.Ready, "#16A34A")]
    [InlineData(OrderStatus.Collected, "#16A34A")]
    [InlineData(OrderStatus.Cancelled, "#B91C1C")]
    public void Status_foregrounds_match_web_semantic_tokens(OrderStatus status, string expectedHex)
    {
        StatusPresentation.For(status).Foreground.Should().Be(expectedHex);
    }

    [Fact]
    public void AwaitingPayment_pill_uses_warning_soft_background()
    {
        StatusPresentation.For(OrderStatus.AwaitingPayment).Background.Should().Be("#FEF3C7");   // sun-soft
    }

    [Fact]
    public void Unknown_status_strings_fall_back_to_neutral_with_raw_label()
    {
        var s = StatusPresentation.ForString("mystery_status");
        s.Label.Should().Be("mystery_status");   // web fallback: raw status in a neutral pill
        s.Foreground.Should().Be("#475569");   // Ink Muted
    }

    [Theory]
    [InlineData(0, "₹0.00")]
    [InlineData(12500, "₹125.00")]
    [InlineData(123456789, "₹12,34,567.89")]   // en-IN grouping (lakh/crore), same as web
    [InlineData(-500, "₹-5.00")]
    public void Rupee_formatting_matches_formatINRFromPaise(long paise, string expected)
    {
        Rupees.Format(paise).Should().Be(expected);
    }

    [Fact]
    public void RelativeTime_buckets()
    {
        var now = DateTimeOffset.UtcNow;
        RelativeTime.From(now.AddSeconds(-5)).Should().Be("5s ago");
        RelativeTime.From(now.AddMinutes(-3)).Should().Be("3m ago");
        RelativeTime.From(now.AddHours(-2)).Should().Be("2h ago");
    }
}
