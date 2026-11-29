namespace PrintShopCompanion.Core.Contracts;

/// <summary>
/// v1.0.0 — cleans a pasted pairing secret (ticket or device token).
///
/// <para><b>Why (field report 2026-11-29, third wave):</b> the shopkeeper
/// pasted a PERFECTLY VALID 64-hex pairing code — the characters visible in
/// the field were exactly 64 hex — yet the app rejected it with "must be
/// exactly 64 hex characters". The paste carried extra invisible characters:
/// a newline IN THE MIDDLE (copied from a website that renders the code
/// wrapped across two lines — selecting rendered text copies the line break
/// as a real '\n'), a trailing '\r\n', zero-width characters, or a BOM.
/// <see cref="string.Trim()"/> strips only LEADING/TRAILING whitespace, so a
/// mid-string newline survived and broke the length check.</para>
///
/// <para><b>Scope — deliberate (CI regression):</b> only definite copy noise
/// is removed: Unicode whitespace, the zero-width family, the BOM and the
/// soft hyphen. Characters that merely "don't look like hex" are KEPT — a
/// future token format that is not hex-and-dashes must pass through
/// uncorrupted (the first v1.0.0 draft stripped non-hex chars and corrupted
/// a test fixture token "fresh-device-token-unit-test" caught by CI).</para>
/// </summary>
public static class PairingSecretSanitizer
{
    /// <summary>Invisible characters that ride along in copy/paste.</summary>
    private const string NoiseChars = "\u200B\u200C\u200D\uFEFF\u00AD";

    /// <summary>
    /// Remove all copy noise from a pasted secret, wherever it sits
    /// (leading, trailing, or in the middle).
    /// </summary>
    public static string Clean(string input)
    {
        var s = input ?? "";
        if (!ContainsNoise(s))
        {
            // Fast path: nothing to strip.
            return s;
        }
        return string.Concat(s.Where(c => !IsNoise(c)));
    }

    internal static bool ContainsNoise(string s)
    {
        foreach (var c in s)
        {
            if (IsNoise(c)) return true;
        }
        return false;
    }

    private static bool IsNoise(char c) =>
        char.IsWhiteSpace(c) || NoiseChars.Contains(c);
}
