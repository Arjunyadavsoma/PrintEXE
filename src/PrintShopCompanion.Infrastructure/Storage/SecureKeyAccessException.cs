namespace PrintShopCompanion.Infrastructure.Storage;

/// <summary>
/// The DPAPI-protected SQLCipher key could not be loaded and the app MUST NOT
/// regenerate it (regeneration would permanently destroy access to the
/// existing encrypted queue). Phase 11: a dedicated type so the app can
/// classify this as a FATAL startup failure instead of laundering it as a
/// transient background error with a generic sign-in message.
/// </summary>
public sealed class SecureKeyAccessException : InvalidOperationException
{
    public SecureKeyAccessException(string message, Exception inner) : base(message, inner) { }
}
