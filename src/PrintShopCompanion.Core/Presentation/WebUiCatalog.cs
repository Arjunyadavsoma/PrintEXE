namespace PrintShopCompanion.Core.Presentation;

using System.Globalization;
using PrintShopCompanion.Core.Models;

/// <summary>
/// Web-parity presentation layer. Mirrors printshop-saas's design system so
/// the Windows app and the shopkeeper webpage look and read the same:
///
///   - <see cref="StatusPresentation"/>  ≙ web's ORDER_STATUS_CONFIG
///     (src/components/shared/status-indicator.tsx): same labels, same
///     semantic colors (oklch tokens converted to sRGB hex).
///   - <see cref="Rupees"/>              ≙ web's formatINRFromPaise.
///   - <see cref="RelativeTime"/>        ≙ web's timeAgo.
///
/// Colors mirror the web's SKYLEARn tokens in src/app/globals.css:
///   brand   #1D4ED8 (Sky Deep — WCAG AA with white at any size)
///   info    #1D4ED8 (Paid renders the sky in-flight family, web-parity
///           with StatusPill's paid→printing bucket)
///   success #16A34A (Leaf Deep) on #DCFCE7 (Leaf Soft)
///   warning #92400E on #FEF3C7 (Sun Deep on sun soft)
///   danger  #B91C1C on #FEE2E2 (deep coral on Coral Soft)
/// </summary>
public static class StatusPresentation
{
    public sealed record StatusStyle(string Label, string Foreground, string Background, string Border);

    public static readonly StatusStyle Brand    = new("Printing",          "#1D4ED8", "#DBEAFE", "#93C5FD");
    public static readonly StatusStyle Info     = new("Paid",              "#1D4ED8", "#DBEAFE", "#93C5FD");
    public static readonly StatusStyle Success  = new("Ready for pickup",  "#16A34A", "#DCFCE7", "#86EFAC");
    public static readonly StatusStyle SuccessDone = new("Completed",      "#16A34A", "#DCFCE7", "#86EFAC");
    public static readonly StatusStyle Warning  = new("Awaiting payment",  "#92400E", "#FEF3C7", "#FCD34D");
    public static readonly StatusStyle Danger   = new("Cancelled",         "#B91C1C", "#FEE2E2", "#FCA5A5");
    public static readonly StatusStyle Neutral  = new("Refunded",          "#475569", "#F1F5F9", "#CBD5E1");

    /// <summary>Map an order status to its web-identical presentation.</summary>
    public static StatusStyle For(OrderStatus status) => status switch
    {
        OrderStatus.AwaitingPayment => Warning,
        OrderStatus.Paid            => Info,
        OrderStatus.Printing        => Brand,
        OrderStatus.Ready           => Success,
        OrderStatus.Collected       => SuccessDone,
        OrderStatus.Cancelled       => Danger,
        _                           => Neutral,
    };

    /// <summary>Best-effort mapping for arbitrary/unknown status strings (API drift).
    /// Mirrors the web's fallback: the raw status string in a neutral pill.</summary>
    public static StatusStyle ForString(string? status)
    {
        if (Enum.TryParse<OrderStatus>(status, ignoreCase: true, out var s)) return For(s);
        return new StatusStyle(status ?? "Unknown", Neutral.Foreground, Neutral.Background, Neutral.Border);
    }

    /// <summary>Convert "#RRGGBB" to a System.Drawing-style hex used by WPF (same format).</summary>
    public static string Hex(string hex) => hex;
}

/// <summary>₹ formatting identical to the web's formatINRFromPaise (INR, grouping, 2 decimals).</summary>
public static class Rupees
{
    public static string Format(long paise)
    {
        var rupees = paise / 100m;
        return "₹" + rupees.ToString("N2", CultureInfo.GetCultureInfo("en-IN"));
    }

    public static string FormatNullable(long? paise) => paise is null ? "—" : Format(paise.Value);
}

/// <summary>Compact relative time identical to the web's timeAgo helper.</summary>
public static class RelativeTime
{
    public static string From(DateTimeOffset utc)
    {
        var ago = DateTimeOffset.UtcNow - utc;
        if (ago.TotalSeconds < 5) return "just now";
        if (ago.TotalSeconds < 60) return $"{(int)ago.TotalSeconds}s ago";
        if (ago.TotalMinutes < 60) return ago.TotalMinutes < 2 ? "1m ago" : $"{(int)ago.TotalMinutes}m ago";
        if (ago.TotalHours < 24) return ago.TotalHours < 2 ? "1h ago" : $"{(int)ago.TotalHours}h ago";
        if (ago.TotalDays < 7) return ago.TotalDays < 2 ? "1d ago" : $"{(int)ago.TotalDays}d ago";
        return utc.ToLocalTime().ToString("dd MMM yyyy", CultureInfo.InvariantCulture);
    }
}
