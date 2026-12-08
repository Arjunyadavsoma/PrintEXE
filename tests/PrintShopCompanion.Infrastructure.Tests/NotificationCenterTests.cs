namespace PrintShopCompanion.Infrastructure.Tests;

using FluentAssertions;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Notification;
using PrintShopCompanion.Infrastructure.Storage;
using Xunit;

// ─────────────────────────────────────────────────────────────────────────────
// Notification center coverage. PLACEMENT NOTE: the notification logic lives
// in PrintShopCompanion.Infrastructure/Notification (NOT App/Services) because
// the test projects reference Core/Infrastructure/Shared only — the App
// project (WinExe WPF, net10.0-windows) is referenced by no test project.
// The App-side NotificationService is a thin event-wiring shell around this
// pipeline; everything testable is here.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Pipeline tests: dedup window, prefs gating, ring buffer, redaction-at-
/// publish, unread counting.
/// </summary>
public sealed class NotificationCenterTests : IDisposable
{
    private readonly string _dir;

    public NotificationCenterTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "printexe-notif-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private NotificationPreferencesStore NewStore() =>
        new(Path.Combine(_dir, "notifications-" + Guid.NewGuid().ToString("N") + ".json"));

    /// <summary>Synthetic clock base (2026-01-01T12:00:00Z) + seconds offset.</summary>
    private static DateTimeOffset T(int seconds) =>
        new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero).AddSeconds(seconds);

    // ── dedup window ──

    [Fact]
    public void Dedup_identical_key_within_window_is_suppressed()
    {
        var now = T(0);
        var center = new NotificationCenter(NewStore(), clock: () => now);

        var first = center.Publish(
            NotificationCategory.NewJob, "job-1", "New print job", "'Boarding passes' is ready to print.",
            NotificationSeverity.Info);
        first.Recorded.Should().BeTrue();
        first.ShowBalloon.Should().BeTrue();

        now = T(30); // same category:entityId, inside the 60 s window
        var dup = center.Publish(
            NotificationCategory.NewJob, "job-1", "New print job", "'Boarding passes' is ready to print.",
            NotificationSeverity.Info);
        dup.Recorded.Should().BeFalse("an identical key within the window is dropped entirely");
        dup.ShowBalloon.Should().BeFalse();
        dup.Record.Should().BeNull();

        center.History.Items.Count.Should().Be(1, "the duplicate added no history entry");
    }

    [Fact]
    public void Dedup_different_key_passes_within_window()
    {
        var now = T(0);
        var center = new NotificationCenter(NewStore(), clock: () => now);

        center.Publish(NotificationCategory.NewJob, "job-1", "New print job", "one", NotificationSeverity.Info)
            .Recorded.Should().BeTrue();
        now = T(10);
        center.Publish(NotificationCategory.NewJob, "job-2", "New print job", "two", NotificationSeverity.Info)
            .Recorded.Should().BeTrue("a different entity is a different key — never suppressed");
        now = T(20);
        center.Publish(NotificationCategory.JobFailed, "job-1", "Print job failed", "three", NotificationSeverity.Error)
            .Recorded.Should().BeTrue("a different category is a different key too");

        center.History.Items.Count.Should().Be(3);
    }

    [Fact]
    public void Dedup_same_key_passes_once_window_elapses()
    {
        var now = T(0);
        var center = new NotificationCenter(NewStore(), clock: () => now);
        center.Publish(NotificationCategory.SyncFailure, "sync-offline", "Sync problem", "offline", NotificationSeverity.Warning);

        now = T(59); // still inside
        center.Publish(NotificationCategory.SyncFailure, "sync-offline", "Sync problem", "offline", NotificationSeverity.Warning)
            .Recorded.Should().BeFalse("59 s is within the 60 s window");

        now = T(60); // exactly one window later — no longer "within"
        center.Publish(NotificationCategory.SyncFailure, "sync-offline", "Sync problem", "offline", NotificationSeverity.Warning)
            .Recorded.Should().BeTrue("at 60 s the key may notify again");

        center.History.Items.Count.Should().Be(2);
    }

    [Fact]
    public void Dedup_suppressed_arrival_does_not_extend_the_window()
    {
        var now = T(0);
        var center = new NotificationCenter(NewStore(), clock: () => now);
        center.Publish(NotificationCategory.NewJob, "job-1", "New print job", "x", NotificationSeverity.Info);

        // A storm of suppressed arrivals between t=10..t=50 — none may refresh
        // the window, otherwise a continuous source would notify forever.
        for (var s = 10; s <= 50; s += 10)
        {
            now = T(s);
            center.Publish(NotificationCategory.NewJob, "job-1", "New print job", "x", NotificationSeverity.Info)
                .Recorded.Should().BeFalse();
        }

        now = T(65); // 65 s after the ACCEPTED one (not after the last suppressed)
        center.Publish(NotificationCategory.NewJob, "job-1", "New print job", "x", NotificationSeverity.Info)
            .Recorded.Should().BeTrue("the window is measured from the last ACCEPTED key");
    }

    // ── prefs gating ──

    [Fact]
    public void Disabled_category_records_history_but_suppresses_balloon()
    {
        var center = new NotificationCenter(NewStore());
        center.Preferences.NewJob = false; // category muted, global mute OFF

        var result = center.Publish(
            NotificationCategory.NewJob, "job-9", "New print job", "'Menus' is ready to print.",
            NotificationSeverity.Info);

        result.Recorded.Should().BeTrue("a disabled category still shows in the center");
        result.ShowBalloon.Should().BeFalse("but never pops a balloon");
        center.History.Items.Count.Should().Be(1);
        center.History.Items[0].Title.Should().Be("New print job");
    }

    [Fact]
    public void Global_mute_drops_notification_entirely()
    {
        var center = new NotificationCenter(NewStore());
        center.Preferences.MuteAll = true; // global kill switch

        var result = center.Publish(
            NotificationCategory.JobFailed, "job-9", "Print job failed", "paper jam", NotificationSeverity.Error);

        result.Recorded.Should().BeFalse("mute-all means no history entry either");
        result.ShowBalloon.Should().BeFalse();
        result.Record.Should().BeNull();
        center.History.Items.Count.Should().Be(0);
        center.History.UnreadCount.Should().Be(0);
    }

    [Fact]
    public void Enabled_category_shows_balloon_and_records()
    {
        var center = new NotificationCenter(NewStore());

        var result = center.Publish(
            NotificationCategory.JobCompleted, "job-4", "Print job completed", "'Menus' finished printing.",
            NotificationSeverity.Success);

        result.Recorded.Should().BeTrue();
        result.ShowBalloon.Should().BeTrue();
        result.Record.Should().NotBeNull();
        center.History.Items.Count.Should().Be(1);
        center.History.UnreadCount.Should().Be(1);
    }

    // ── ring buffer (retention for the center) ──

    [Fact]
    public void History_is_ring_buffered_at_MaxItems()
    {
        var store = NewStore();
        store.Save(new NotificationPreferences { MaxItems = 3 });
        var center = new NotificationCenter(store);
        center.History.MaxItems.Should().Be(3, "the loaded prefs cap is applied to the history");

        for (var i = 1; i <= 5; i++)
            center.Publish(
                NotificationCategory.JobCompleted, $"job-{i}", $"Job {i}", "done", NotificationSeverity.Success);

        center.History.Items.Count.Should().Be(3, "the cap evicts the oldest rows");
        center.History.Items[0].Title.Should().Be("Job 5", "newest first");
        center.History.Items[1].Title.Should().Be("Job 4");
        center.History.Items[2].Title.Should().Be("Job 3");
        center.History.Items.Should().NotContain(r => r.Title == "Job 1" || r.Title == "Job 2");
        center.History.UnreadCount.Should().Be(3, "evicted unread rows stop counting");
    }

    // ── unread counting ──

    [Fact]
    public void UnreadCount_tracks_adds_and_MarkAllRead()
    {
        var center = new NotificationCenter(NewStore());
        center.Publish(NotificationCategory.NewJob, "job-a", "New print job", "a", NotificationSeverity.Info);
        center.Publish(NotificationCategory.JobFailed, "job-b", "Print job failed", "b", NotificationSeverity.Error);

        center.History.UnreadCount.Should().Be(2);
        center.History.Items[0].IsRead.Should().BeFalse();

        center.History.MarkAllRead();

        center.History.UnreadCount.Should().Be(0);
        center.History.Items.Should().OnlyContain(r => r.IsRead);

        center.Publish(NotificationCategory.NewJob, "job-c", "New print job", "c", NotificationSeverity.Info);
        center.History.UnreadCount.Should().Be(1, "new records count as unread again");
    }

    // ── redaction at publish ──

    [Fact]
    public void Publish_redacts_token_like_strings_from_title_and_body()
    {
        var center = new NotificationCenter(NewStore());
        // sha256("") — a realistic 64-hex digest.
        var hex = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";
        var jwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c";

        var result = center.Publish(
            NotificationCategory.JobFailed, "job-x",
            $"Job {hex} failed",
            $"auth rejected for {jwt} after retry {hex}",
            NotificationSeverity.Error);

        result.Record.Should().NotBeNull();
        result.Record!.Title.Should().NotContain(hex);
        result.Record.Title.Should().Contain("***");
        result.Record.Body.Should().NotContain(jwt);
        result.Record.Body.Should().NotContain(hex);
        result.Record.Body.Should().Contain("***");
    }
}

/// <summary>Direct tests for the text redactor (the notification-surface
/// counterpart of the log enricher policy).</summary>
public sealed class NotificationRedactionTests
{
    // sha256("") — realistic 64-hex digest.
    private const string Hex64 = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";

    private const string Jwt =
        "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c";

    [Fact]
    public void Redact_scrubs_jwt()
    {
        var text = $"Session {Jwt} expired for device.";
        var redacted = NotificationTextRedactor.Redact(text);
        redacted.Should().NotContain("eyJ");
        redacted.Should().Contain("***");
    }

    [Fact]
    public void Redact_scrubs_32plus_hex_tokens()
    {
        var redacted = NotificationTextRedactor.Redact($"checksum sha256:{Hex64} mismatch");
        redacted.Should().NotContain(Hex64);
        redacted.Should().Be("checksum sha256:*** mismatch");
    }

    [Fact]
    public void Redact_scrubs_long_opaque_tokens()
    {
        var longToken = "sbp_9fA2cxQ7vLm4RtY8uK1wZe6hN3jP5qD0xS2gH4bC6"; // 45 chars, no spaces
        var redacted = NotificationTextRedactor.Redact($"rejected key {longToken} (401)");
        redacted.Should().NotContain(longToken);
        redacted.Should().Be("rejected key *** (401)");
    }

    [Fact]
    public void Redact_leaves_plain_prose_untouched()
    {
        var prose = "New print job 'Boarding passes' (2 copies) for HP LaserJet 1022 — ready to print.";
        NotificationTextRedactor.Redact(prose).Should().Be(prose);
    }

    [Fact]
    public void Redact_null_and_empty_are_safe()
    {
        NotificationTextRedactor.Redact(null).Should().BeEmpty();
        NotificationTextRedactor.Redact(string.Empty).Should().BeEmpty();
        NotificationTextRedactor.Redact("   ").Should().BeEmpty();
    }
}

/// <summary>Tests for the 60-second connection outage rule (state machine).</summary>
public sealed class ConnectionOutageMonitorTests
{
    private static DateTimeOffset T(int seconds) =>
        new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero).AddSeconds(seconds);

    [Fact]
    public void Blip_under_threshold_is_silent()
    {
        var monitor = new ConnectionOutageMonitor(TimeSpan.FromSeconds(60));
        monitor.OnDisconnected(T(0));

        monitor.Poll(T(10)).Should().Be(OutageEventKind.None, "10 s is a blip, not an outage");
        monitor.IsTracking.Should().BeTrue();

        var evt = monitor.OnReconnected(T(20));
        evt.Kind.Should().Be(OutageEventKind.None, "a blip announces neither lost nor restored");
        monitor.IsTracking.Should().BeFalse();
    }

    [Fact]
    public void Poll_fires_Lost_once_at_the_threshold()
    {
        var monitor = new ConnectionOutageMonitor(TimeSpan.FromSeconds(60));
        monitor.OnDisconnected(T(0));

        monitor.Poll(T(59)).Should().Be(OutageEventKind.None);
        monitor.Poll(T(61)).Should().Be(OutageEventKind.Lost);
        monitor.Poll(T(90)).Should().Be(OutageEventKind.None, "Lost fires exactly once per outage");
    }

    [Fact]
    public void Poll_at_exactly_the_threshold_fires_Lost()
    {
        var monitor = new ConnectionOutageMonitor(TimeSpan.FromSeconds(60));
        monitor.OnDisconnected(T(0));
        monitor.Poll(T(60)).Should().Be(OutageEventKind.Lost, ">= threshold is a real outage");
    }

    [Fact]
    public void Reconnect_after_real_outage_fires_Restored_with_duration()
    {
        var monitor = new ConnectionOutageMonitor(TimeSpan.FromSeconds(60));
        monitor.OnDisconnected(T(0));
        monitor.Poll(T(61)).Should().Be(OutageEventKind.Lost);

        var evt = monitor.OnReconnected(T(120));
        evt.Kind.Should().Be(OutageEventKind.Restored);
        evt.Duration.Should().Be(TimeSpan.FromSeconds(120));
        monitor.IsTracking.Should().BeFalse();
    }

    [Fact]
    public void Reconnect_before_threshold_then_new_outage_starts_fresh()
    {
        var monitor = new ConnectionOutageMonitor(TimeSpan.FromSeconds(60));
        monitor.OnDisconnected(T(0));
        monitor.OnReconnected(T(30)).Kind.Should().Be(OutageEventKind.None);

        monitor.OnDisconnected(T(100));
        monitor.Poll(T(161)).Should().Be(OutageEventKind.Lost,
            "the second outage is measured from its own start — the first blip must not suppress it");
    }

    [Fact]
    public void Repeated_disconnect_keeps_the_earliest_start()
    {
        var monitor = new ConnectionOutageMonitor(TimeSpan.FromSeconds(60));
        monitor.OnDisconnected(T(0));
        monitor.OnDisconnected(T(30)); // duplicate event while already down — must not reset the clock

        monitor.Poll(T(61)).Should().Be(OutageEventKind.Lost,
            "measured from the FIRST disconnect (61 s), not the second (31 s)");
    }

    [Fact]
    public void Duplicate_disconnect_after_Lost_does_not_reannounce()
    {
        var monitor = new ConnectionOutageMonitor(TimeSpan.FromSeconds(60));
        monitor.OnDisconnected(T(0));
        monitor.Poll(T(61)).Should().Be(OutageEventKind.Lost);

        monitor.OnDisconnected(T(70)); // duplicate event while still down
        monitor.Poll(T(75)).Should().Be(OutageEventKind.None,
            "a duplicate disconnect must not re-arm the Lost announcement");
    }

    [Fact]
    public void Reconnect_without_disconnect_is_a_noop()
    {
        var monitor = new ConnectionOutageMonitor(TimeSpan.FromSeconds(60));
        monitor.OnReconnected(T(0)).Kind.Should().Be(OutageEventKind.None);
        monitor.IsTracking.Should().BeFalse();
    }
}

/// <summary>Tests for the JSON prefs store (atomic writes, defaults, corrupt files).</summary>
public sealed class NotificationPreferencesStoreTests : IDisposable
{
    private readonly string _dir;

    public NotificationPreferencesStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "printexe-notif-prefs-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private string NewPath() => Path.Combine(_dir, "notifications-" + Guid.NewGuid().ToString("N") + ".json");

    [Fact]
    public void Save_then_Load_round_trips()
    {
        var path = NewPath();
        var store = new NotificationPreferencesStore(path);
        store.Save(new NotificationPreferences
        {
            MuteAll = true,
            NewJob = false,
            JobFailed = false,
            MaxItems = 150,
        });

        var loaded = new NotificationPreferencesStore(path).Load();
        loaded.MuteAll.Should().BeTrue();
        loaded.NewJob.Should().BeFalse();
        loaded.JobFailed.Should().BeFalse();
        loaded.JobCompleted.Should().BeTrue("untouched categories keep their value");
        loaded.MaxItems.Should().Be(150);
    }

    [Fact]
    public void Load_missing_file_returns_defaults()
    {
        var loaded = new NotificationPreferencesStore(NewPath()).Load();
        loaded.MuteAll.Should().BeFalse();
        loaded.NewJob.Should().BeTrue();
        loaded.JobCompleted.Should().BeTrue();
        loaded.JobFailed.Should().BeTrue();
        loaded.JobNeedsReview.Should().BeTrue();
        loaded.PrinterOffline.Should().BeTrue();
        loaded.DeviceDisconnected.Should().BeTrue();
        loaded.SyncFailure.Should().BeTrue();
        loaded.AuthExpiration.Should().BeTrue();
        loaded.UpdateAvailable.Should().BeTrue();
        loaded.MaxItems.Should().Be(NotificationPreferences.DefaultMaxItems);
    }

    [Fact]
    public void Load_corrupt_file_returns_defaults_and_keeps_a_backup()
    {
        var path = NewPath();
        File.WriteAllText(path, "{ this is not json");

        var loaded = new NotificationPreferencesStore(path).Load();
        loaded.MuteAll.Should().BeFalse();
        loaded.NewJob.Should().BeTrue();

        Directory.GetFiles(_dir, "*.corrupt-*")
            .Should().NotBeEmpty("the corrupt file is preserved for diagnosis, never crashes startup");
    }

    [Fact]
    public void Load_clamps_out_of_range_MaxItems()
    {
        var path = NewPath();
        var store = new NotificationPreferencesStore(path);
        store.Save(new NotificationPreferences { MaxItems = 0 }); // hand-edited JSON defense

        new NotificationPreferencesStore(path).Load().MaxItems
            .Should().Be(NotificationPreferences.DefaultMaxItems, "0 would trim the history to nothing");
    }

    [Fact]
    public void Save_is_atomic_and_leaves_no_tmp_file()
    {
        var path = NewPath();
        var store = new NotificationPreferencesStore(path);
        store.Save(new NotificationPreferences { MaxItems = 120 });
        store.Save(new NotificationPreferences { MaxItems = 121 }); // overwrite path

        File.Exists(path).Should().BeTrue();
        File.Exists(path + ".tmp").Should().BeFalse("the .tmp is moved away, never left behind");
        new NotificationPreferencesStore(path).Load().MaxItems.Should().Be(121);
    }

    [Fact]
    public void Store_path_derives_from_the_LocalStorageLayout_root()
    {
        var layout = new LocalStorageLayout(
            Options.Create(new StorageOptions()),
            rootOverride: _dir);

        new NotificationPreferencesStore(layout).FilePath
            .Should().Be(Path.Combine(_dir, "notifications.json"));
    }
}
