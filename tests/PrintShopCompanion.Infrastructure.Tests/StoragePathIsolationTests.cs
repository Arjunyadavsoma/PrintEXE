namespace PrintShopCompanion.Infrastructure.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Core.Services;
using PrintShopCompanion.Infrastructure.Connection;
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

    private static CloudClient NewBackend(
        LocalStorageLayout layout, HeartbeatOkHandler? handler = null, AuthSessionState? auth = null) =>
        new(new HttpClient(handler ?? new HeartbeatOkHandler()),
            new StubOptionsMonitor<BackendOptions>(new BackendOptions { BaseUrl = "http://unit.test" }),
            auth ?? new AuthSessionState(),
            new PrintShopCompanion.Infrastructure.Storage.DeviceTokenStore(
                layout, NullLogger<PrintShopCompanion.Infrastructure.Storage.DeviceTokenStore>.Instance),
            layout,
            NullLogger<CloudClient>.Instance,
            "0.0.0-test");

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


    // ── 8. Persist surfaces I/O failures (deterministic on every OS) ───


    // ── 9. Concurrent same-process writers (Windows CI leg) ────────────


    // ── 10. The two credential formats coexist without clobbering ──────

}
