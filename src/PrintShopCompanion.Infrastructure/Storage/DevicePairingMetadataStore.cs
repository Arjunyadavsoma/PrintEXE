namespace PrintShopCompanion.Infrastructure.Storage;

using System.Text.Json;

/// <summary>
/// v1.0.2 (incident follow-up): the LAST-KNOWN pairing identity — non-secret
/// identifiers only (server agent id, shop id/name, device name, timestamps).
/// Written next to the DPAPI device token on every successful pairing /
/// snapshot so the Diagnostics screen can answer "WHO was this machine paired
/// as?" even while the device token is being REJECTED (the incident's
/// screenshot showed Device ID / Shop ID empty with no way to tell which shop
/// the dead credential belonged to).
/// <para>NEVER contains token material, headers, or credentials — the same
/// data the web dashboard shows publicly (shop name, device name, ids).</para>
/// </summary>
public sealed record DevicePairingMetadata
{
    /// <summary>The server-assigned PrintAgent id (UUID) from pair/heartbeat responses.</summary>
    public string? AgentId { get; init; }

    /// <summary>The shop id this device was paired with.</summary>
    public string? ShopId { get; init; }

    /// <summary>The shop's display name (as of the last successful snapshot).</summary>
    public string? ShopName { get; init; }

    /// <summary>The device name the shopkeeper registered (hostname by default).</summary>
    public string? DeviceName { get; init; }

    /// <summary>When the current credential was last validated by the backend (pair/restore).</summary>
    public DateTimeOffset? PairedAtUtc { get; init; }

    /// <summary>When the backend last CONFIRMED the credential (successful heartbeat/snapshot path).</summary>
    public DateTimeOffset? LastVerifiedUtc { get; init; }
}

/// <summary>
/// Atomic JSON persistence for <see cref="DevicePairingMetadata"/> next to the
/// device token. Write failures are non-fatal by design (callers log and
/// continue) — the metadata is diagnostic, never security state.
/// </summary>
public static class DevicePairingMetadataStore
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    /// <summary>The metadata file lives in the same directory as the device token.</summary>
    public static string PathFor(LocalStorageLayout layout) =>
        Path.Combine(
            (Path.GetDirectoryName(layout.DeviceTokenPath) is { Length: > 0 } dir)
                ? dir
                : layout.SecurityDir,
            "device-meta.json");

    /// <summary>
    /// Load the last-known identity, or null when absent/unreadable (never
    /// throws — a corrupt metadata file must not break diagnostics).
    /// </summary>
    public static DevicePairingMetadata? Load(LocalStorageLayout? layout)
    {
        if (layout is null) return null;
        try
        {
            var path = PathFor(layout);
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<DevicePairingMetadata>(json, JsonOpts);
        }
        catch
        {
            return null; // unreadable metadata is a diagnostic dead end, not an error state
        }
    }

    /// <summary>
    /// Atomically persist (tmp + move). Throws on I/O failure so callers can
    /// log; callers decide whether that is fatal (it never is).
    /// </summary>
    public static void Save(LocalStorageLayout? layout, DevicePairingMetadata meta)
    {
        if (layout is null) return;
        var path = PathFor(layout);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(meta, JsonOpts));
        File.Move(tmp, path, overwrite: true);
    }
}
