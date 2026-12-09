namespace PrintShopCompanion.Infrastructure.Connection;

using Microsoft.Extensions.Logging;
using PrintShopCompanion.Core.Contracts;
using PrintShopCompanion.Core.Models;

/// <summary>
/// Pairing flows of the v2.0 rebuild (replaces MagicLinkPairingService +
/// LinkingService's registration paths). Three ways to pair, one outcome:
/// a DPAPI-persisted device token + a live CloudLink.
///
/// <list type="bullet">
///  <item><b>URI scheme</b> (QR on the web): the site mints a ticket and the
///  dashboard QR encodes <c>printshopcompanion://pair?ticket=…&amp;shop=…</c>;
///  Windows launches us, the App feeds the ticket here.</item>
///  <item><b>Paste token</b> (contract §15c): the shopkeeper mints a token on
///  the web and pastes it into the Link page; it is validated live via
///  /agents/me before anything is persisted.</item>
///  <item><b>Re-pair after revoke</b>: clearing the local credential is
///  local-only; the server side is the shopkeeper's action.</item>
/// </list>
/// </summary>
public sealed class PairingService
{
    private readonly ICloudClient _cloud;
    private readonly CloudLink _link;
    private readonly ILogger<PairingService> _logger;

    public PairingService(ICloudClient cloud, CloudLink link, ILogger<PairingService> logger)
    {
        _cloud = cloud;
        _link = link;
        _logger = logger;
    }

    /// <summary>Pair via a web-issued ticket (64 hex chars, 5-minute TTL, single use).</summary>
    public async Task<PairResult> PairWithTicketAsync(string ticket, CancellationToken ct = default)
    {
        ticket = ticket.Trim();
        if (ticket.Length != 64 || !ticket.All(c => char.IsAsciiHexDigit(c)))
            throw new InvalidOperationException("The ticket must be exactly 64 hex characters — re-scan the QR on the dashboard.");

        var deviceName = BuildDeviceName();
        var result = await _cloud.PairWithTicketAsync(
            ticket, deviceName, version: null, os: null, printerName: SelectedPrinterOrNull(), ct);
        _logger.LogInformation("Paired via ticket as {AgentId} for {Shop}", result.AgentId, result.ShopName);
        await _link.ActivateFreshlyPairedAsync(ct);
        return result;
    }

    /// <summary>Pair via a pasted device token (contract §15c). Validated live before persisting.</summary>
    public async Task<PairResult> PairWithPastedTokenAsync(string pastedToken, CancellationToken ct = default)
    {
        pastedToken = (pastedToken ?? "").Trim();
        if (pastedToken.Length != 64 || !pastedToken.All(c => char.IsAsciiHexDigit(c)))
            throw new InvalidOperationException("The token must be exactly 64 hex characters — copy it again from the dashboard.");

        var deviceName = BuildDeviceName();
        var result = await _cloud.PairWithDeviceTokenAsync(pastedToken, deviceName, version: null, os: null, ct);
        _logger.LogInformation("Paired via pasted token as {AgentId} for {Shop}", result.AgentId, result.ShopName);
        await _link.ActivateFreshlyPairedAsync(ct);
        return result;
    }

    /// <summary>User-initiated local unpair (Settings). Server-side revocation is the shopkeeper's action.</summary>
    public async Task UnpairLocalAsync(CancellationToken ct = default)
    {
        await _cloud.RevokeDeviceAsync(ct);
        _link.MarkLocalUnpaired();
        _logger.LogInformation("Local unpair — the Link page is shown; the web dashboard may still list this device until revoked there");
    }

    private static string BuildDeviceName() =>
        $"{Environment.MachineName} (PrintEXE)";

    private static string? SelectedPrinterOrNull()
    {
        try
        {
            // The pairing payload's printerName is advisory metadata only; the
            // shopkeeper's dashboard shows it. No printer selection exists yet at
            // pairing time (first run) — null is honest.
            return null;
        }
        catch { return null; }
    }
}
