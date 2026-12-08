namespace PrintShopCompanion.Infrastructure.Notification;

using System.Text.Json;
using PrintShopCompanion.Infrastructure.Storage;

/// <summary>
/// Persistence for the notification center's user preferences — a small JSON
/// file, written atomically (same .tmp-then-move discipline as
/// <see cref="PrintShopCompanion.Infrastructure.Storage.LocalSettingsStore"/>:
/// a crash mid-write can never leave a half-written prefs file behind).
///
/// <para><b>Location:</b> the app's managed storage layout —
/// <c>&lt;LocalStorageLayout.Root&gt;\notifications.json</c> (i.e.
/// <c>%LocalAppData%\PrintShop\Companion\notifications.json</c> on a default
/// install). The App project references Infrastructure, so the store resolves
/// <see cref="LocalStorageLayout"/> from DI (registered by
/// AddPrintShopCompanionInfrastructure) and derives the path from it.</para>
///
/// <para>PLACEMENT NOTE: this class deliberately lives in Infrastructure (not
/// App/Services) — the test projects reference Core/Infrastructure/Shared only
/// (the App project is a WinExe WPF project referenced by NO test project), so
/// every piece of notification logic that needs test coverage lives here.</para>
/// </summary>
public sealed class NotificationPreferencesStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
    };

    private readonly string _path;

    /// <summary>DI constructor — resolves the path from the shared storage layout.</summary>
    public NotificationPreferencesStore(LocalStorageLayout layout)
        : this(Path.Combine(layout.Root, "notifications.json"))
    {
    }

    /// <summary>Direct constructor (tests / portable installs).</summary>
    public NotificationPreferencesStore(string filePath)
    {
        _path = filePath;
    }

    /// <summary>Absolute path of the prefs file.</summary>
    public string FilePath => _path;

    /// <summary>
    /// Load the preferences. Missing file → defaults (every category on,
    /// MuteAll off, MaxItems 200). Corrupt file → defaults plus a
    /// <c>.corrupt-&lt;ticks&gt;</c> backup kept for diagnosis (same policy as
    /// LocalSettingsStore: never crash startup over a prefs file).
    /// </summary>
    public NotificationPreferences Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<NotificationPreferences>(File.ReadAllText(_path));
                if (loaded is not null)
                {
                    // Hand-edited JSON defense: an out-of-range cap would either
                    // trim the history to nothing (0/1) or grow it without bound.
                    if (loaded.MaxItems is < 1 or > 5000)
                        loaded.MaxItems = NotificationPreferences.DefaultMaxItems;
                    return loaded;
                }
            }
        }
        catch (Exception)
        {
            try
            {
                if (File.Exists(_path))
                    File.Copy(_path, _path + ".corrupt-" + DateTimeOffset.UtcNow.Ticks, overwrite: true);
            }
            catch { /* best-effort backup */ }
        }

        return new NotificationPreferences();
    }

    /// <summary>
    /// Persist the preferences. Atomic: write to <c>&lt;path&gt;.tmp</c>, then
    /// move over the real file. Creates the parent directory as needed.
    /// </summary>
    public void Save(NotificationPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(preferences, JsonOpts));
        File.Move(tmp, _path, overwrite: true);
    }
}
