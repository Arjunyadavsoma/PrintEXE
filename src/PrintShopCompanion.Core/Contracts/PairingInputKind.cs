namespace PrintShopCompanion.Core.Contracts;

/// <summary>
/// The kind of pairing secret the shopkeeper pasted into a pairing field.
/// v0.7.21: the website's Printer Setup page issues a 64-hex PAIRING CODE
/// (v1 contract §2 ticket), while the older register-agent flow issues a
/// 73-character uuid-uuid DEVICE TOKEN. The login screen has a field for
/// each, and pasting the code into the token field sent it as a Bearer
/// credential — a guaranteed 401 "Unknown device token" that surfaced as
/// the unhelpful "Device token validation failed". This classifier lets
/// the login view route a pasted secret to the flow it actually belongs to.
/// </summary>
public enum PairingInputKind
{
    /// <summary>The 73-char uuid-uuid long-lived device token (paste-token flow).</summary>
    DeviceToken,

    /// <summary>The 64-hex single-use pairing code, 5-minute TTL (ticket flow).</summary>
    PairingTicket,
}

public static class PairingInputClassifier
{
    private const string HexChars = "0123456789abcdefABCDEF";

    /// <summary>
    /// Classify a pasted pairing secret. Whitespace is tolerated (copy artifacts).
    /// Anything that is exactly 64 hex characters is a pairing ticket; everything
    /// else — including the 73-char uuid-uuid token — is treated as a device token,
    /// which is the legacy default and the safer fallback (the token path validates
    /// server-side with a clear 401, and a 73-char uuid-uuid can never be mistaken
    /// for a 64-hex ticket).
    /// </summary>
    public static PairingInputKind Classify(string input)
    {
        // v1.0.0: sanitize FIRST — a valid code wrapped with copy noise
        // (mid-string newline, zero-width chars, BOM) must still classify
        // as a ticket, not fall through to the device-token path.
        var t = PairingSecretSanitizer.Clean(input);
        if (t.Length == 64 && t.All(c => HexChars.Contains(c)))
            return PairingInputKind.PairingTicket;
        return PairingInputKind.DeviceToken;
    }
}
