namespace PrintShopCompanion.Core.Models;

/// <summary>
/// The shopkeeper's session, mirroring the real <c>POST /api/v1/auth/login</c>
/// response. The access token is short-lived (~15 min); the refresh token is
/// long-lived (~7 days). Both are stored DPAPI-encrypted at
/// <c>%AppData%\PrintShop\Companion\device.dat</c> alongside the device token.
/// </summary>
public sealed record ShopSession
{
    /// <summary>JWT access token — sent as <c>Authorization: Bearer ...</c> on every shopkeeper API call.</summary>
    public required string AccessToken { get; init; }

    /// <summary>JWT refresh token — used to mint a new access token when it expires.</summary>
    public required string RefreshToken { get; init; }

    /// <summary>Access token lifetime in seconds (from the JWT exp claim).</summary>
    public required long ExpiresIn { get; init; }

    /// <summary>UTC instant the access token expires (computed from ExpiresIn).</summary>
    public required DateTimeOffset AccessExpiresAt { get; init; }

    /// <summary>The shopkeeper's user record.</summary>
    public required ShopkeeperUser User { get; init; }

    /// <summary>UTC instant the session was issued.</summary>
    public DateTimeOffset IssuedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>The shopkeeper's user record, from <c>POST /auth/login</c> or <c>GET /me</c>.</summary>
public sealed record ShopkeeperUser
{
    public required string Id { get; init; }
    public required string Email { get; init; }
    public required string Role { get; init; }  // "owner" | "admin"
    public string? ShopId { get; init; }        // null for admin
}

/// <summary>
/// The shop profile, from <c>GET /api/v1/shops/me</c>. The shopkeeper's own
/// shop. Used by the Dashboard header and the Settings → Shop Management screen.
/// </summary>
public sealed record ShopInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Slug { get; init; }
    public string? UpiId { get; init; }
    public string? PaymentProvider { get; init; }
    public string? PricingConfig { get; init; }
    public string? Address { get; init; }
    public string? Phone { get; init; }
    public string? Timezone { get; init; } = "Asia/Kolkata";
    public bool IsActive { get; init; } = true;
    public string? SubscriptionTier { get; init; } = "free";
    public DateTimeOffset? SubscriptionExpiresAt { get; init; }
    public string? Description { get; init; }
    public string? BusinessHours { get; init; }
    public string? LogoUrl { get; init; }
    public string? ServicesJson { get; init; }
    public string? PaymentPhone { get; init; }
    public string? PaymentInstructions { get; init; }
    public bool CashOnPickup { get; init; }

    // ── Compatibility aliases for the print-agent backend (HttpPrintShopBackend) ──
    // The old companion-specific ShopInfo had ShopId/ShopName/BaseUrl/ApiBasePath.
    // These forward to the new backend-derived fields so old code keeps working.
    public string ShopId => Id;
    public string ShopName => Name;
    public Uri? BaseUrl { get; set; }
    public string ApiBasePath { get; set; } = "/api/v1";
}

/// <summary>
/// Long-lived device token issued by <c>POST /api/v1/companion/pair</c> (v1
/// contract, ticket exchange) or the legacy <c>POST /api/v1/agents/register</c>
/// (paste-token). Used by the background print engine to authenticate
/// job-related calls (heartbeat, pending jobs, status reports). Stored
/// DPAPI-encrypted at <c>%AppData%\PrintEXE\device-token.dat</c> (v1 contract,
/// Appendix C) alongside the shop session.
/// </summary>
public sealed record DeviceToken
{
    public required string AgentId { get; init; }
    public required string ShopId { get; init; }
    public required string Token { get; init; }
    public DateTimeOffset IssuedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Device linking (Phase 2/3): the shop name resolved server-side at
    /// registration. Used by the Device Link UI; null for tokens restored
    /// from older bundles that predate the field.
    /// </summary>
    public string? ShopName { get; init; }

    /// <summary>
    /// The companion API protocol version returned by the backend during
    /// pairing (contract §16: protocolVersion=1 for this contract). The
    /// companion stores it and refuses to operate against a backend that
    /// returns a higher version it does not support (forward-compat gate).
    /// </summary>
    public int ProtocolVersion { get; init; } = 1;

    // Compatibility alias for the old print-agent backend.
    public string DeviceId => AgentId;
}

/// <summary>
/// Device registration record from the old companion v0.1 flow. Kept for
/// backward compat with <c>HttpPrintShopBackend.RestoreAsync</c> which constructs
/// this type. The new shopkeeper app uses the positional record in
/// <c>Core.Contracts.IShopBackend</c> instead.
/// </summary>
public sealed class DeviceRegistration
{
    public required string DeviceId { get; init; }
    public required string ShopId { get; init; }
    public required string Hostname { get; init; }
    public required string OperatingSystem { get; init; }
    public required string AppVersion { get; init; }
    public DateTimeOffset RegisteredAt { get; init; }
    public DateTimeOffset LastSeenAt { get; init; }
    public bool Revoked { get; init; }
    // New fields from the real backend
    public string? Name { get; init; }
    public bool IsOnline { get; init; }
    public string? PrinterName { get; init; }
    public string? Version { get; init; }
    public string? Os { get; init; }
}

/// <summary>Combined persisted credential bundle. Stored DPAPI-encrypted on disk.</summary>
public sealed record StoredCredentials
{
    public ShopSession? Session { get; init; }
    public DeviceToken? DeviceToken { get; init; }

    /// <summary>
    /// Device linking (Phase 3): a stable client-generated GUID identifying
    /// the physical machine. NON-SECRET by design — a dedupe/re-link/audit
    /// hint sent to the server at registration so it can answer 409
    /// DEVICE_ALREADY_LINKED instead of minting a second row for the same PC.
    /// Generated once on first "Link this device" and reused for every
    /// re-link. Null for credential bundles that predate the device-linking
    /// program (legacy installs).
    /// </summary>
    public string? MachineId { get; init; }
}

/// <summary>
/// Device linking (Phase 3): the server-validated current-device status
/// returned by <c>GET /api/v1/agents/me</c>. NON-SECRET — no token material,
/// no hashes. Used by the Device Link page (link validation, startup
/// resolution, Refresh-connection action) and as the reliable revocation
/// self-discovery path when Socket.IO is down.
/// </summary>
public sealed record DeviceLinkStatus
{
    public required string AgentId { get; init; }
    public required string Name { get; init; }
    public string? MachineId { get; init; }
    public required string ShopId { get; init; }
    public string? ShopName { get; init; }
    public required bool IsEnabled { get; init; }

    /// <summary>"fresh" | "stale" | "offline" — derived from lastSeenAt vs the server clock.</summary>
    public required string Presence { get; init; }

    public DateTimeOffset? LastSeenAt { get; init; }
    public DateTimeOffset? RegisteredAt { get; init; }
    public string? AppVersion { get; init; }
    public string? Os { get; init; }
}
