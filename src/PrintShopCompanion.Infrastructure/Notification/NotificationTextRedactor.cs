namespace PrintShopCompanion.Infrastructure.Notification;

using System.Text.RegularExpressions;

/// <summary>
/// Redaction of token-like strings from notification titles and bodies.
///
/// <para>Notification text is DERIVED FROM SERVER DATA — job titles come from
/// the customer's upload, error strings from the backend. A hostile or buggy
/// backend could inject credential-shaped strings into a balloon. The same
/// non-negotiable as the log enricher
/// (<see cref="PrintShopCompanion.Infrastructure.Logging.DeviceTokenRedactor"/>):
/// device credentials must never appear in any user-visible surface.</para>
///
/// <para>The log enricher works on Serilog property NAMES, which does not fit
/// free-form notification text, so this redactor matches the VALUES:</para>
/// <list type="bullet">
///   <item>JWTs (three dot-separated base64url segments starting <c>eyJ</c>)</item>
///   <item>32+ consecutive hex characters (SHA-256 digests, 64-hex device tokens)</item>
///   <item>40+ character opaque tokens (supabase-style keys, rotated device tokens)</item>
/// </list>
/// </summary>
public static class NotificationTextRedactor
{
    /// <summary>Replacement for anything redacted. Same literal the log enricher uses.</summary>
    public const string Mask = "***";

    // JWT: header.payload.signature — base64url chars only. Matched FIRST so
    // the generic long-token rule below cannot mangle it into a half-redaction.
    private static readonly Regex JwtPattern = new(
        @"eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+",
        RegexOptions.Compiled);

    // 32+ hex chars: sha256 digests ("sha256:<hex>" payloads), 64-hex device
    // tokens, transaction hashes. \b keeps the match from starting/ending
    // inside a longer non-hex word.
    private static readonly Regex HexTokenPattern = new(
        @"\b[0-9a-fA-F]{32,}\b",
        RegexOptions.Compiled);

    // 40+ chars of token alphabet with no spaces: supabase anon/service keys,
    // rotated opaque device tokens, GitHub PATs. Ordinary words never reach
    // 40 characters without a space or punctuation.
    private static readonly Regex LongTokenPattern = new(
        @"[A-Za-z0-9_-]{40,}",
        RegexOptions.Compiled);

    /// <summary>
    /// Return <paramref name="text"/> with every token-looking run replaced by
    /// <c>***</c>. Null-safe; normal prose passes through untouched.
    /// </summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text ?? string.Empty;

        var result = text;
        result = JwtPattern.Replace(result, Mask);
        result = HexTokenPattern.Replace(result, Mask);
        result = LongTokenPattern.Replace(result, Mask);
        return result;
    }
}
