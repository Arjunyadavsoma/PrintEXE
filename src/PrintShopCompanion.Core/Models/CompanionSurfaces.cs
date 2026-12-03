namespace PrintShopCompanion.Core.Models;

/// <summary>
/// Unified-shopkeeper M2: one row of the shop's notification stream, from
/// <c>GET /api/v1/companion/notifications</c> (device-token, read-only).
/// The SaaS order flow emits these rows (new_order, payment_submitted,
/// payment_confirmed, order_ready); the companion surfaces the same durable
/// stream the web Notifications page renders.
/// <para>Read state is SHOPKEEPER-owned: the device surface has no mark-read
/// path (an unattended paired PC must never clear notifications a human
/// hasn't seen). <see cref="IsUnread"/> is derived from <see cref="ReadAt"/>.</para>
/// </summary>
public sealed record DeviceNotification(
    string Id,
    string Kind,
    string? OrderId,
    string? PayloadJson,
    DateTimeOffset? ReadAt,
    DateTimeOffset CreatedAt)
{
    public bool IsUnread => ReadAt is null;

    /// <summary>XAML-friendly alias for <see cref="Describe"/> (records bind properties).</summary>
    public string Description => Describe();

    /// <summary>
    /// Short human label for the kind. Unknown kinds (forward compatibility)
    /// map to "Notification" — never throw on a newer server's vocabulary.
    /// </summary>
    public string KindLabel => Kind switch
    {
        "new_order" => "New order",
        "payment_submitted" => "Payment submitted",
        "payment_confirmed" => "Payment confirmed",
        "order_ready" => "Order ready",
        _ => "Notification",
    };

    /// <summary>
    /// Plain-language description built from the kind + payload JSON — the
    /// same text the web page shows (order number, amount, method, urgency).
    /// Defensive: payload may be null, malformed, or missing fields.
    /// </summary>
    public string Describe()
    {
        try
        {
            using var doc = PayloadJson is null
                ? null
                : System.Text.Json.JsonDocument.Parse(PayloadJson);
            var root = doc?.RootElement;
            string? Get(string prop) =>
                root is not null && root.Value.TryGetProperty(prop, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
                    ? v.GetString()
                    : null;
            long? GetNumber(string prop) =>
                root is not null && root.Value.TryGetProperty(prop, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number
                    ? v.GetInt64()
                    : null;

            return Kind switch
            {
                "new_order" => DescribeNewOrder(Get, GetNumber),
                "payment_submitted" => DescribePaymentSubmitted(Get, GetNumber),
                "payment_confirmed" => DescribePaymentConfirmed(Get, GetNumber),
                "order_ready" => "Order is ready for pickup",
                _ => "Shop notification",
            };
        }
        catch (System.Text.Json.JsonException)
        {
            return KindLabel;
        }
    }

    private string DescribeNewOrder(Func<string, string?> get, Func<string, long?> num)
    {
        var orderNumber = get("orderNumber");
        var totalPaise = num("totalPaise");
        var files = num("files");
        // The SaaS emits `urgent` as a JSON boolean; tolerate the string
        // form too (defensive against either wire shape).
        var urgent = IsTrue("urgent");
        var parts = new List<string>();
        if (orderNumber is not null) parts.Add($"#{orderNumber}");
        if (totalPaise is { } p) parts.Add(FormatInr(p));
        if (files is { } f) parts.Add($"{f} file{(f == 1 ? "" : "s")}");
        return $"{(parts.Count > 0 ? string.Join(" · ", parts) : "A new order was placed")}{(urgent ? " · urgent" : "")}";
    }

    /// <summary>True when the payload property is JSON true or the string "true".</summary>
    private bool IsTrue(string prop)
    {
        try
        {
            if (PayloadJson is null) return false;
            using var doc = System.Text.Json.JsonDocument.Parse(PayloadJson);
            return doc.RootElement.TryGetProperty(prop, out var v)
                && ((v.ValueKind == System.Text.Json.JsonValueKind.True)
                    || (v.ValueKind == System.Text.Json.JsonValueKind.String && string.Equals(v.GetString(), "true", StringComparison.OrdinalIgnoreCase)));
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private string DescribePaymentSubmitted(Func<string, string?> get, Func<string, long?> num)
    {
        var totalPaise = num("amountPaise");
        var method = get("method")?.Replace('_', ' ');
        var utr = get("utr");
        var head = totalPaise is { } p && method is not null
            ? $"{FormatInr(p)} via {method} submitted"
            : "A payment was submitted";
        return $"{head}{(string.IsNullOrEmpty(utr) ? "" : $" · UTR {utr}")} — needs verification";
    }

    private string DescribePaymentConfirmed(Func<string, string?> get, Func<string, long?> num)
    {
        var totalPaise = num("amountPaise");
        var method = get("method")?.Replace('_', ' ');
        return totalPaise is { } p && method is not null
            ? $"{FormatInr(p)} via {method} confirmed — queue cleared"
            : "Payment confirmed";
    }

    /// <summary>Indian-format rupees from paise (integer-safe).</summary>
    private static string FormatInr(long paise)
    {
        var rupees = paise / 100m;
        return $"₹{rupees:N2}";
    }
}

/// <summary>Response shape of the companion notifications surface.</summary>
public sealed record DeviceNotificationsResult(
    IReadOnlyList<DeviceNotification> Notifications,
    int UnreadCount);

/// <summary>
/// Unified-shopkeeper M4: one device of the shop's fleet, from
/// <c>GET /api/v1/companion/devices</c> (device-token, read-only). Sibling
/// devices are display-only for the companion — management actions on them
/// are shopkeeper-session actions on the web dashboard.
/// </summary>
public sealed record ShopDeviceEntry(
    string DeviceId,
    string Name,
    bool IsOnline,
    bool IsEnabled,
    bool ConnectedToControl,
    DateTimeOffset? LastSeenAt,
    string? Version,
    DateTimeOffset CreatedAt);

/// <summary>Response shape of the companion shop-devices surface.</summary>
public sealed record ShopDevicesResult(IReadOnlyList<ShopDeviceEntry> Devices);
