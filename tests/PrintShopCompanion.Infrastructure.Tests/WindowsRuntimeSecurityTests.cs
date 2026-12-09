using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PrintShopCompanion.Core.Options;
using PrintShopCompanion.Infrastructure.Connection;
using PrintShopCompanion.Infrastructure.Queue;
using PrintShopCompanion.Infrastructure.Storage;
using PrintShopCompanion.Core.Services;
using Xunit;

namespace PrintShopCompanion.Infrastructure.Tests;

/// <summary>
/// Phase 2 §3/§8 — Windows-runtime security and lifecycle validation.
///
/// These tests COMPILE on every OS (Directory.Build.props sets
/// EnableWindowsTargeting). Tests that exercise Windows-only APIs (DPAPI)
/// guard with OperatingSystem.IsWindows() so they no-op on Linux and run for
/// real on the windows-latest CI workflow. SQLite and installer-contract
/// tests are genuinely cross-platform and run locally too.
/// </summary>
public sealed class WindowsRuntimeSecurityTests
{
    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "psh-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// Fully hermetic layout: rootOverride (named — the second positional
    /// parameter is legacyRootOverride, the v0.7.1 footgun) AND DeviceTokenPath
    /// explicitly pinned into the temp root AND the legacy root isolated too
    /// (migration reads/writes stay inside the test dir). Without the pins,
    /// LocalStorageLayout defaults the token path to the v1 CONTRACT path
    /// (%AppData%/PrintEXE/device-token.dat) and the legacy path to the REAL
    /// %AppData%/PrintShop/Companion/ — machine-global — so the DPAPI
    /// round-trip tests below wrote the REAL runner profile (polluting every
    /// concurrently-running test that checks credential presence; Windows CI
    /// runs 319/320 caught exactly that race).
    /// </summary>
    private static LocalStorageLayout NewLayout(string root) =>
        new(
            Options.Create(new StorageOptions
            {
                DeviceTokenPath = Path.Combine(root, "Security", "device.dat"),
            }),
            legacyRootOverride: Path.Combine(root, "legacy"),
            rootOverride: root);

    private static CloudClient NewBackend(HttpClient http, LocalStorageLayout layout, PrinterOptions? printer = null) =>
        new(http,
            new StubOptionsMonitor<BackendOptions>(new BackendOptions { BaseUrl = "http://unit.test" }),
            new AuthSessionState(),  // 2026-12-04 fix: shared state ctor param (isolated per backend here)
            new PrintShopCompanion.Infrastructure.Storage.DeviceTokenStore(
                layout, NullLogger<PrintShopCompanion.Infrastructure.Storage.DeviceTokenStore>.Instance),
            layout,
            NullLogger<CloudClient>.Instance,
            "0.0.0-test");

    private sealed class StubOptionsMonitor<T> : IOptionsMonitor<T>
    {
        public StubOptionsMonitor(T value) => CurrentValue = value;
        public T CurrentValue { get; }
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    /// <summary>HTTP stub that serves canned envelopes and records requests.</summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> _routes = new();
        public readonly List<(string Path, string? Auth)> Requests = new();

        public void On(string pathContains, Func<HttpRequestMessage, HttpResponseMessage> responder) =>
            _routes[pathContains] = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Requests.Add((req.RequestUri?.AbsolutePath ?? "", req.Headers.Authorization?.ToString()));
            foreach (var (contains, responder) in _routes)
            {
                if ((req.RequestUri?.AbsolutePath ?? "").Contains(contains, StringComparison.Ordinal))
                    return Task.FromResult(responder(req));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = JsonContent.Create(new { success = false, error = new { code = "NOT_STUBBED", message = "no route" } }),
            });
        }
    }

    private static HttpResponseMessage OkEnvelope(object data) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { success = true, data }),
    };

    // ── 1. DPAPI credential round trip (Windows-only) ──────────────────
    // Phase 7 (Stage 4): guards became SKIPS — an unexecuted test must never
    // show up as "passed" in the neutral net10.0 leg.

    /// <summary>
    /// v0.8.1 isolation gate (Windows CI run 47423211536): every credential
    /// path the layout resolves must stay inside the per-test root. The
    /// invariant whose absence let pinned-bundle tests write the RAW token
    /// to the real %AppData% — polluting every parallel fail-closed test.
    /// </summary>
    private static void AssertIsolated(LocalStorageLayout layout, string root)
    {
        var fullRoot = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        Assert.StartsWith(fullRoot, Path.GetFullPath(layout.DeviceTokenPath), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(fullRoot, Path.GetFullPath(layout.RawDeviceTokenPath), StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(layout.DeviceTokenPath, layout.RawDeviceTokenPath);
    }

    // ── 2. Rotation persists the new credential (Windows-only) ─────────

    // ── 3. Revocation deletes the local credential (Windows-only) ──────

    // ── 4. SQLite pragmas: WAL + busy_timeout (cross-platform, real) ───
    [Fact]
    public async Task Sqlite_Pragmas_Activate_Wal_And_BusyTimeout()
    {
        var root = NewTempDir();
        var dbPath = Path.Combine(root, "queue.db");
        await using var conn = new SqliteConnection($"Data Source={dbPath}");
        await conn.OpenAsync();
        await SqliteConnectionPragmas.ApplyToAsync(conn, CancellationToken.None);

        var mode = await FetchPragma(conn, "PRAGMA journal_mode;");
        Assert.Equal("wal", mode, ignoreCase: true);
        var busy = await FetchPragma(conn, "PRAGMA busy_timeout;");
        Assert.Equal("5000", busy);
        var fk = await FetchPragma(conn, "PRAGMA foreign_keys;");
        Assert.Equal("1", fk);
    }

    private static async Task<string> FetchPragma(SqliteConnection conn, string pragma)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = pragma;
        var result = await cmd.ExecuteScalarAsync();
        return result?.ToString() ?? "";
    }

    // ── 5. Installer registers both URI schemes (cross-platform) ───────
    [Fact]
    public void Installer_Registers_Primary_And_Legacy_Uri_Schemes()
    {
        var wxs = FindRepoFile("installer/PrintShopCompanion.Installer.wxs");
        var xml = File.ReadAllText(wxs);
        Assert.Contains(UriActivatorSchemes.Primary, xml);
        Assert.Contains(UriActivatorSchemes.Legacy, xml);
        Assert.Contains("shell\\open\\command", xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("%1", xml, StringComparison.Ordinal);
    }

    private static string FindRepoFile(string relative)
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8; i++)
        {
            var candidate = Path.Combine(dir, relative);
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir)!;
        }
        throw new FileNotFoundException($"Could not locate {relative} above {AppContext.BaseDirectory}");
    }

    private static class UriActivatorSchemes
    {
        public const string Primary = "printshop://";
        public const string Legacy = "printshopcompanion://";
    }
}

internal static class RepeatExtensions
{
    public static string Repeat(this string s, int n) => string.Concat(System.Linq.Enumerable.Repeat(s, n));
}

