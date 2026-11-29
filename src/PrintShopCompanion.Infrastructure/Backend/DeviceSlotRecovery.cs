namespace PrintShopCompanion.Infrastructure.Backend;

using PrintShopCompanion.Core.Contracts;

/// <summary>
/// v0.7.21 — frees the shop's single device slot so re-pairing can succeed.
///
/// <para><b>Why this exists (field report 2026-11-29):</b> the free tier
/// allows ONE enabled Windows device. A shop whose old pairing died (token
/// revoked / DB reset / reinstall) still has the old row ENABLED, and the
/// server then refuses every new pairing with
/// <c>403 ENTITLEMENT_REQUIRED: multi_device</c> — verified live: both
/// <c>POST /agents/register</c> and <c>POST /companion/pairing/begin</c>
/// return it while an enabled row exists, and succeed seconds after the row
/// is disabled. The v0.7.18 auto-repair only disabled rows whose name equalled
/// <c>Environment.MachineName</c>, but the row's name is whatever the
/// shopkeeper typed on the website ("Front desk PC"), so the sweep usually
/// disabled nothing and registration still 403'd.</para>
///
/// <para><b>Policy (two passes):</b> pass 1 (conservative) disables only
/// OFFLINE rows named like this machine. If registration still returns
/// ENTITLEMENT_REQUIRED, pass 2 disables every OFFLINE row regardless of
/// name. ONLINE rows are NEVER touched in either pass — an online row
/// belongs to a live, heartbeating device. A disabled row loses its token
/// authority server-side, which is exactly the semantics the dashboard's
/// own toggle uses (PATCH /shops/me/devices/{id} {isEnabled:false}).</para>
/// </summary>
public static class DeviceSlotRecovery
{
    /// <summary>
    /// Disable stale device rows. Returns the number of rows disabled.
    /// </summary>
    /// <param name="shop">The shopkeeper-session backend (owner authority).</param>
    /// <param name="machineName">Pass 1: this machine's name — only rows with
    /// a matching name are considered. Pass 2 (null): every offline row.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<int> DisableOfflineRowsAsync(
        IShopBackend shop,
        string? machineName,
        CancellationToken ct = default)
    {
        var devices = await shop.ListDevicesAsync(ct);
        var disabled = 0;
        foreach (var row in devices)
        {
            if (machineName is not null &&
                !string.Equals(row.Name, machineName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (row.IsOnline)
                continue; // a live device — never touch it, whatever its name
            if (row.DeviceId is not { Length: > 0 })
                continue;
            await shop.SetDeviceEnabledAsync(row.DeviceId, isEnabled: false, ct);
            disabled++;
        }
        return disabled;
    }
}
