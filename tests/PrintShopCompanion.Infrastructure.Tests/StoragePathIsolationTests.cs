namespace PrintShopCompanion.Infrastructure.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Backend;
using PrintShopCompanion.Infrastructure.Storage;
using Xunit;

/// <summary>
/// v0.8.1 storage-path ownership gates (Windows CI run 47423211536).
///
/// <para><b>LocalStorageLayout is the SINGLE owner of every device-credential
/// path.</b> These tests pin the resolution rules for the raw device-token
/// file introduced with the v0.8.0 format separation:</para>
/// <list type="number">
/// <item>default production resolution (pure computation — no disk access);</item>
/// <item>bundle-pin derivation (<c>&lt;DeviceTokenPath&gt;.raw.dat</c>);</item>
/// <item>explicit <c>Storage:RawDeviceTokenPath</c> override;</item>
/// <item>fail-fast collision guard (raw path == bundle path);</item>
/// <item>corrupted / unreadable raw files degrade to "no token", never crash;</item>
/// <item>persist surfaces I/O failures instead of silently succeeding;</item>
/// <item>concurrent same-process writers leave ONE consistent credential;</item>
/// <item>the two credential formats coexist without clobbering.</item>
/// </list>
///
/// <para>They also carry the CI SAFEGUARD the storage-path fix demands:
/// <see cref="Automated_tests_never_leave_a_raw_token_in_real_AppData"/>
/// proves that no automated test wrote the raw-format credential into the
/// real application-data profile. The file name
/// (<c>device-token.raw.dat</c>) has never shipped in a released build, so
/// its presence under the real <c>%AppData%\PrintEXE\</c> can only come
/// from a mis-isolated test.</para>
/// </summary>
public sealed class StoragePathIsolationTests
{
    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "psh-storage-iso-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Fully-pinned layout: bundle + raw + legacy all inside root.</summary>
    private static LocalStorageLayout Layout(string root, StorageOptions options) => new(
        Options.Create(options),
        legacyRootOverride: Path.Combine(root, "legacy"),
        rootOverride: root);

    private sealed class StubOptionsMonitor<T> : IOptionsMonitor<T>
    {
        public StubOptionsMonitor(T value) => CurrentValue = value;
        public T CurrentValue { get; }
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    /// <summary>Answers a 200 envelope to every request and records the bearer.</summary>
    private sealed class HeartbeatOkHandler : HttpMessageHandler
    {
        public string? LastBearer { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            LastBearer = req.Headers.Authorization?.Parameter;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { success = true, data = new { online = true, jobsCount = 0 } }),
            });
        }
    }

    private static HttpPrintShopBackend NewBackend(
        LocalStorageLayout layout, HeartbeatOkHandler? handler = null, AuthSessionState? auth = null) =>
        new(new HttpClient(handler ?? new HeartbeatOkHandler()),
            new StubOptionsMonitor<BackendOptions>(new BackendOptions { BaseUrl = "http://unit.test" }),
            NullLogger<HttpPrintShopBackend>.Instance,
            auth ?? new AuthSessionState(),
            layout,
            new StubOptionsMonitor<PrinterOptions>(new PrinterOptions()));

    private static void AssertInside(string root, string path)
    {
        Assert.StartsWith(
            Path.GetFullPath(root) + Path.DirectorySeparatorChar,
            Path.GetFullPath(path),
            StringComparison.OrdinalIgnoreCase);
    }

    // ── 1. Default production resolution (pure computation, no disk) ───

    [Fact]
    public void Default_paths_resolve_to_the_v1_contract_without_touching_disk()
    {
        var layout = new LocalStorageLayout(Options.Create(new StorageOptions()));
        var contractDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PrintEXE");
        Assert.Equal(Path.Combine(contractDir, "device-token.dat"), layout.DeviceTokenPath);
        Assert.Equal(Path.Combine(contractDir, "device-token.raw.dat"), layout.RawDeviceTokenPath);
        Assert.NotEqual(layout.DeviceTokenPath, layout.RawDeviceTokenPath);
    }

    // ── 2. Bundle pin derives the raw path (test isolation + portable) ─

    [Fact]
    public void DeviceTokenPath_override_derives_the_raw_path_inside_the_same_root()
    {
        var root = NewTempDir();
        var bundle = Path.Combine(root, "Security", "device-token.dat");
        var layout = Layout(root, new StorageOptions { DeviceTokenPath = bundle });

        Assert.Equal(bundle, layout.DeviceTokenPath);
        // xUnit v2 has no message overload for Equal — the derivation rule is
        // asserted by the value itself (see the class doc for the rule).
        Assert.Equal(bundle + ".raw.dat", layout.RawDeviceTokenPath);
        AssertInside(root, layout.DeviceTokenPath);
        AssertInside(root, layout.RawDeviceTokenPath);
    }

    // ── 3. Explicit raw override wins over derivation ──────────────────

    [Fact]
    public void Explicit_RawDeviceTokenPath_override_is_honoured_verbatim()
    {
        var root = NewTempDir();
        var raw = Path.Combine(root, "elsewhere", "custom.raw");
        var layout = Layout(root, new StorageOptions
        {
            DeviceTokenPath = Path.Combine(root, "Security", "device.dat"),
            RawDeviceTokenPath = raw,
        });

        Assert.Equal(raw, layout.RawDeviceTokenPath);
        Assert.NotEqual(layout.DeviceTokenPath, layout.RawDeviceTokenPath);
        AssertInside(root, layout.RawDeviceTokenPath);
    }

    // ── 4. Collision guard: the two formats must never share a file ────

    [Fact]
    public void Raw_path_equal_to_bundle_path_fails_fast_at_construction()
    {
        var root = NewTempDir();
        var same = Path.Combine(root, "device.dat");
        Assert.Throws<InvalidOperationException>(() => Layout(root, new StorageOptions
        {
            DeviceTokenPath = same,
            RawDeviceTokenPath = same,
        }));
    }

    // ── 5. rootOverride relocates the queue tree, not the contract token
    //       family (documents the v1 contract behaviour) ────────────────

    [Fact]
    public void RootOverride_relocates_the_queue_but_not_the_contract_token_paths()
    {
        var root = NewTempDir();
        var layout = new LocalStorageLayout(Options.Create(new StorageOptions()), rootOverride: root);

        AssertInside(root, layout.QueueDbPath);
        var contractDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PrintEXE");
        // The contract token family follows contract paths / explicit
        // overrides, never rootOverride (v1 contract behaviour):
        Assert.Equal(Path.Combine(contractDir, "device-token.dat"), layout.DeviceTokenPath);
        Assert.Equal(Path.Combine(contractDir, "device-token.raw.dat"), layout.RawDeviceTokenPath);
    }

    // ── 6. THE CI SAFEGUARD ────────────────────────────────────────────

    [Fact]
    public void Automated_tests_never_leave_a_raw_token_in_real_AppData()
    {
        var realRaw = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PrintEXE", "device-token.raw.dat");
        Assert.False(File.Exists(realRaw),
            $"A test wrote the RAW device token to the REAL machine profile ({realRaw}). "
            + "No released build ever writes this file — it can only come from a mis-isolated test. "
            + "Find the polluter and pin its StorageOptions.DeviceTokenPath (the raw path derives from it).");
    }

    // ── 7. Corrupted raw file → "no token", never a crash (any OS) ─────

    [Fact]
    public async Task Corrupted_raw_token_file_restores_false_without_throwing()
    {
        var root = NewTempDir();
        var layout = Layout(root, new StorageOptions
        {
            DeviceTokenPath = Path.Combine(root, "Security", "device-token.dat"),
        });
        Directory.CreateDirectory(Path.GetDirectoryName(layout.RawDeviceTokenPath)!);
        // Not DPAPI output: on Windows Unprotect throws CryptographicException,
        // on Linux PlatformNotSupportedException — both must degrade to "no
        // token" via the format-aware reader's fallback, never crash restore.
        await File.WriteAllBytesAsync(layout.RawDeviceTokenPath, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });

        var backend = NewBackend(layout);
        var restored = await backend.RestoreAsync();

        Assert.False(restored);
        Assert.False(backend.LastRestoreWasAuthRejection,
            "an unreadable file is a storage problem, not a server-side rejection — auto re-pair must not run");
    }

    // ── 8. Persist surfaces I/O failures (deterministic on every OS) ───

    [Fact]
    public async Task Persist_surfaces_the_error_when_the_raw_directory_cannot_be_created()
    {
        var root = NewTempDir();
        // A regular FILE occupies the path where the raw credential's parent
        // directory must be created — Directory.CreateDirectory fails with
        // IOException on Windows AND Linux (deterministic, no ACL games).
        var blocker = Path.Combine(root, "blocker");
        await File.WriteAllTextAsync(blocker, "occupies the path where a directory is required");

        var layout = Layout(root, new StorageOptions
        {
            DeviceTokenPath = Path.Combine(root, "Security", "device.dat"),
            RawDeviceTokenPath = Path.Combine(blocker, "device-token.raw.dat"),
        });
        var backend = NewBackend(layout);

        await Assert.ThrowsAnyAsync<Exception>(
            () => backend.PersistDeviceTokenAsync("t".Repeat(64), CancellationToken.None));

        // The failure must not have fallen back to any machine-global path.
        Assert.False(File.Exists(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PrintEXE", "device-token.raw.dat")));
    }

    // ── 9. Concurrent same-process writers (Windows CI leg) ────────────

    [SkippableFact]
    public async Task Concurrent_persist_writers_leave_one_consistent_credential()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI is Windows-only; executed on windows-latest CI");

        var root = NewTempDir();
        var layout = Layout(root, new StorageOptions
        {
            DeviceTokenPath = Path.Combine(root, "Security", "device.dat"),
        });
        var backend = NewBackend(layout);
        var tokens = Enumerable.Range(0, 4)
            .Select(i => ((char)('a' + i)).ToString().Repeat(64))
            .ToArray();

        await Task.WhenAll(tokens.Select(t =>
            Task.Run(() => backend.PersistDeviceTokenAsync(t, CancellationToken.None))));

        // Last writer wins — but the durable file is ALWAYS one complete,
        // verifiable credential, never a torn or orphaned staging file.
        Assert.True(File.Exists(layout.RawDeviceTokenPath));
        var durable = await File.ReadAllBytesAsync(layout.RawDeviceTokenPath);
        var plain = ProtectedData.Unprotect(durable, null, DataProtectionScope.CurrentUser);
        Assert.Contains(System.Text.Encoding.UTF8.GetString(plain), tokens);
        var rawDir = Path.GetDirectoryName(layout.RawDeviceTokenPath)!;
        Assert.Empty(Directory.GetFiles(rawDir, "*.tmp"));
    }

    // ── 10. The two credential formats coexist without clobbering ──────

    [SkippableFact]
    public async Task Bundle_and_raw_token_files_coexist_as_separate_formats()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI is Windows-only; executed on windows-latest CI");

        var root = NewTempDir();
        var layout = Layout(root, new StorageOptions
        {
            DeviceTokenPath = Path.Combine(root, "Security", "device-token.dat"),
        });
        var rawToken = "r".Repeat(64);
        var bundleToken = "b".Repeat(64);

        // 1. The raw writer (rotation / paste-pair persistence).
        var persistBackend = NewBackend(layout);
        await persistBackend.PersistDeviceTokenAsync(rawToken, CancellationToken.None);
        Assert.True(File.Exists(layout.RawDeviceTokenPath));
        Assert.False(File.Exists(layout.DeviceTokenPath),
            "the raw writer must never touch the JSON bundle path");

        // 2. The bundle writer (DeviceTokenStore's wire format — DPAPI(JSON)).
        //    Written directly (not via the store's ctor, which would run the
        //    real-machine v0.5 migration probe) using the exact wire shape the
        //    format-aware reader parses (camelCase Web defaults).
        Directory.CreateDirectory(Path.GetDirectoryName(layout.DeviceTokenPath)!);
        var bundleJson = System.Text.Json.JsonSerializer.Serialize(
            new { deviceToken = new { token = bundleToken } },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        await File.WriteAllBytesAsync(layout.DeviceTokenPath,
            ProtectedData.Protect(
                System.Text.Encoding.UTF8.GetBytes(bundleJson),
                null, DataProtectionScope.CurrentUser));

        // 3. Restore prefers the raw file and sends THE RAW TOKEN — the two
        //    formats can no longer clobber each other (the v0.8.0 collision).
        var handler = new HeartbeatOkHandler();
        var restoreBackend = NewBackend(layout, handler);
        var restored = await restoreBackend.RestoreAsync();

        Assert.True(restored);
        // Restore must prefer the raw-format file, not mis-parse the JSON
        // bundle as a token (the v0.8.0 collision):
        Assert.Equal(rawToken, handler.LastBearer);
        Assert.True(File.Exists(layout.RawDeviceTokenPath));
        Assert.True(File.Exists(layout.DeviceTokenPath),
            "both credential files must survive each other's writes");
        AssertInside(root, layout.RawDeviceTokenPath);
        AssertInside(root, layout.DeviceTokenPath);
    }
}
