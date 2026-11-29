namespace PrintShopCompanion.Core.Contracts;

/// <summary>
/// v1.0.0 — cleans a pasted pairing secret (ticket or device token).
///
/// <para><b>Why (field report 2026-11-29, second wave):</b> the shopkeeper
/// pasted a PERFECTLY VALID 64-hex pairing code — the characters visible in
/// the field were exactly 64 hex — yet the app rejected it with "must be
/// exactly 64 hex characters". The paste carried extra invisible characters:
/// a newline IN THE MIDDLE (copied from a website that renders the code
/// wrapped across two lines — selecting rendered text copies the line break
/// as a real '\n'), a trailing '\r\n', zero-width characters, or a BOM.
/// <see cref="string.Trim()"/> strips only LEADING/TRAILING whitespace, so a
/// mid-string newline survived and broke the length check. This sanitizer
/// removes every character that cannot legally appear in either secret
/// format: all Unicode whitespace, the zero-width family, and the BOM.</para>
///
/// <para>Applied at every entry point (login view, classifier, backend
/// pairing methods), a valid code now pairs no matter how messily it was
/// copied.</para>
/// </summary>
public static class PairingSecretSanitizer
{
    /// <summary>
    /// Characters that can legitimately appear in a pairing secret: hex
    /// digits (both cases) and the dash of the uuid-uuid device-token format.
    /// Everything else in a paste is copy noise.
    /// </summary>
    private const string LegalChars = "0123456789abcdefABCDEF-";

    /// <summary>Remove all copy noise from a pasted secret.</summary>
    public static string Clean(string input)
    {
        var s = input ?? "";
        if (s.All(c => LegalChars.Contains(c)))
        {
            // Fast path: every character is already legal — nothing to strip.
            return s;
        }
        return new string(s.Where(c => LegalChars.Contains(c)).ToArray());
    }
}
