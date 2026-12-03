namespace PrintShopCompanion.Infrastructure.Tests;

using System.Net.Http;
using PrintShopCompanion.Core.Models;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

/// <summary>
/// A REAL HTTP server implementing the SaaS device-linking contract that
/// PrintEXE's account-login → explicit Device Link journey depends on
/// (docs/device-linking/API-CONTRACTS.md §1–§6, mirrored from the production
/// routes in printshop-saas src/app/api/v1):
///
/// <list type="bullet">
///   <item>POST /api/v1/auth/login — account email/password → session tokens.</item>
///   <item>POST /api/v1/auth/refresh — refresh-token rotation.</item>
///   <item>POST /api/v1/agents/register — ACCOUNT-authed device registration:
///         machineId dedupe → 409 DEVICE_ALREADY_LINKED, entitlement → 403
///         ENTITLEMENT_REQUIRED, dead session → 401 UNAUTHORIZED, token
///         returned exactly once.</item>
///   <item>POST /api/v1/agents/heartbeat — DEVICE-token-authed presence.</item>
///   <item>GET  /api/v1/agents/me — DEVICE-token-authed current-device
///         status (the linking validation + revocation self-discovery path);
///         401 DEVICE_TOKEN_INVALID for revoked rows, 403 DEVICE_DISABLED.</item>
///   <item>DELETE /api/v1/agents/{id} — ACCOUNT-authed revocation.</item>
/// </list>
///
/// Every response uses the production envelope {success, data | error:{code,
/// message, details}}. The server records requests so tests can assert the
/// exact wire payloads PrintEXE sends (machineId, platform, appVersion…).
/// </summary>
public sealed class FakeLinkServer : IDisposable
{
    // ── Recorded wire state (for assertions) ─────────────────────────
    public sealed record RegisterBody(string? Name, string? MachineId, string? Platform, string? AppVersion, string? Kind, string? Os);

    public sealed record AgentRow(
        string AgentId, string DeviceToken, string MachineId, string Name,
        bool IsEnabled, DateTimeOffset RegisteredAt, DateTimeOffset? LastSeenAt);

    /// <summary>Unified-shopkeeper M2: a notification row (the SaaS Notification wire shape).</summary>
    public sealed record FakeNotificationRow(
        string Id, string Kind, string? OrderId, object? Payload,
        DateTimeOffset? ReadAt, DateTimeOffset CreatedAt);

    private readonly List<FakeNotificationRow> _notifications = new();

    private readonly Dictionary<string, AgentRow> _agentsByToken = new();
    private readonly List<AgentRow> _agents = new();
    private readonly object _lock = new();
    private readonly WebApplication _app;

    public string BaseUrl { get; private set; } = "";
    public List<RegisterBody> RegisterBodies { get; } = new();
    public List<string> HeartbeatTokens { get; } = new();
    public List<string> RevokedAgentIds { get; } = new();
    public int RegisterSuccessCount { get; private set; }

    /// <summary>Account sessions issued by /auth/login. Keyed by access token.</summary>
    private readonly Dictionary<string, (string Email, string ShopId, string ShopName)> _accountTokens = new();
    /// <summary>Live refresh tokens (rotation is single-use, like the SaaS).</summary>
    private readonly HashSet<string> _refreshTokens = new();

    public const string TestEmail = "owner@printelyx.test";
    public const string TestPassword = "correct-horse-battery";
    public const string TestShopId = "shop-link-1";
    public const string TestShopName = "Printelyx Test Shop";

    public FakeLinkServer()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0"); // OS-assigned port
        _app = builder.Build();

        // ── helpers ──────────────────────────────────────────────────
        static IResult Envelope(object data) =>
            Results.Json(new { success = true, data });
        static IResult Err(int code, string errCode, string message, object? details = null) =>
            Results.Json(new { success = false, error = new { code = errCode, message, details } }, statusCode: code);

        bool AccountOk(HttpRequest req, out string shopId, out string shopName)
        {
            shopId = TestShopId; shopName = TestShopName;
            var bearer = req.Headers.Authorization.ToString();
            if (!bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
            var token = bearer["Bearer ".Length..].Trim();
            lock (_lock)
            {
                if (_accountTokens.TryGetValue(token, out var s))
                {
                    shopId = s.ShopId; shopName = s.ShopName;
                    return true;
                }
            }
            return false;
        }

        AgentRow? DeviceByToken(HttpRequest req)
        {
            var bearer = req.Headers.Authorization.ToString();
            if (!bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
            var token = bearer["Bearer ".Length..].Trim();
            lock (_lock) return _agentsByToken.TryGetValue(token, out var a) ? a : null;
        }

        // ── POST /api/v1/auth/login (account email/password) ─────────
        _app.MapPost("/api/v1/auth/login", async (HttpRequest req) =>
        {
            using var doc = await JsonDocument.ParseAsync(req.Body);
            var email = doc.RootElement.TryGetProperty("email", out var e) ? e.GetString() : null;
            var password = doc.RootElement.TryGetProperty("password", out var p) ? p.GetString() : null;
            if (email != TestEmail || password != TestPassword)
                return Err(401, "INVALID_CREDENTIALS", "Invalid email or password");

            var access = $"account-jwt-{Guid.NewGuid():N}";
            var refresh = $"refresh-{Guid.NewGuid():N}";
            lock (_lock)
            {
                _accountTokens[access] = (TestEmail, TestShopId, TestShopName);
                _refreshTokens.Add(refresh);
            }
            return Envelope(new
            {
                accessToken = access,
                refreshToken = refresh,
                expiresIn = 900,
                user = new { id = "user-1", email = TestEmail, role = "owner", shopId = TestShopId },
            });
        });

        // ── POST /api/v1/auth/refresh (single-use rotation) ──────────
        _app.MapPost("/api/v1/auth/refresh", async (HttpRequest req) =>
        {
            using var doc = await JsonDocument.ParseAsync(req.Body);
            var refresh = doc.RootElement.TryGetProperty("refreshToken", out var r) ? r.GetString() : null;
            lock (_lock)
            {
                if (refresh is null || !_refreshTokens.Remove(refresh))
                    return Err(401, "DEVICE_REFRESH_INVALID", "Refresh token is invalid, expired, or already used");
            }
            var access = $"account-jwt-{Guid.NewGuid():N}";
            var next = $"refresh-{Guid.NewGuid():N}";
            lock (_lock)
            {
                _accountTokens[access] = (TestEmail, TestShopId, TestShopName);
                _refreshTokens.Add(next);
            }
            return Envelope(new { accessToken = access, refreshToken = next });
        });

        // ── POST /api/v1/agents/register (ACCOUNT-authed) ────────────
        _app.MapPost("/api/v1/agents/register", async (HttpRequest req) =>
        {
            if (!AccountOk(req, out var shopId, out var shopName))
                return Err(401, "UNAUTHORIZED", "Not signed in");

            using var doc = await JsonDocument.ParseAsync(req.Body);
            string? Get(string prop) =>
                doc.RootElement.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            var name = Get("name");
            var machineId = Get("machineId");
            var platform = Get("platform");
            var appVersion = Get("appVersion");
            var kind = Get("kind");
            var os = Get("os");
            lock (_lock) RegisterBodies.Add(new RegisterBody(name, machineId, platform, appVersion, kind, os));

            if (string.IsNullOrWhiteSpace(name))
                return Err(400, "VALIDATION_ERROR", "name is required");

            lock (_lock)
            {
                // machineId dedupe — an ENABLED row for the same (shop, machine)
                // answers 409 with the existing row in details (SaaS Phase 2).
                if (machineId is not null)
                {
                    var existing = _agents.FirstOrDefault(a => a.MachineId == machineId && a.IsEnabled);
                    if (existing is not null)
                    {
                        return Err(409, "DEVICE_ALREADY_LINKED",
                            "This computer is already linked to this shop. Use \"Re-link this device\" to replace the existing link.",
                            new { existingAgentId = existing.AgentId, existingName = existing.Name });
                    }
                }

                // Entitlement: one enabled device without multi_device (SaaS parity).
                if (_agents.Count(a => a.IsEnabled) >= 1 && !MultiDeviceEntitled)
                {
                    return Err(403, "ENTITLEMENT_REQUIRED",
                        "ENTITLEMENT_REQUIRED: multi_device — your current plan supports one paired Windows device.");
                }

                var agentId = $"agent-{Guid.NewGuid():N}";
                var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                var row = new AgentRow(agentId, token, machineId ?? "", name!, true, DateTimeOffset.UtcNow, null);
                _agents.Add(row);
                _agentsByToken[token] = row;
                RegisterSuccessCount++;

                return Envelope(new
                {
                    agentId,
                    deviceToken = token, // returned ONCE
                    shopId,
                    shopName,
                    kind = kind ?? "PC",
                    warning = "Save this token — it is shown only once.",
                });
            }
        });

        // ── POST /api/v1/agents/heartbeat (DEVICE-token-authed) ──────
        _app.MapPost("/api/v1/agents/heartbeat", (HttpRequest req) =>
        {
            var agent = DeviceByToken(req);
            if (agent is null)
            {
                lock (_lock) HeartbeatTokens.Add("(invalid)");
                return Err(401, "DEVICE_TOKEN_INVALID", "Unknown device token");
            }
            if (!agent.IsEnabled)
                return Err(403, "DEVICE_DISABLED", "DEVICE_DISABLED: This device has been disabled by the shopkeeper.");

            lock (_lock)
            {
                HeartbeatTokens.Add(agent.DeviceToken);
                var idx = _agents.FindIndex(x => x.AgentId == agent.AgentId);
                if (idx >= 0) _agents[idx] = _agents[idx] with { LastSeenAt = DateTimeOffset.UtcNow };
            }
            return Envelope(new { agentId = agent.AgentId, online = true, ts = DateTimeOffset.UtcNow });
        });

        // ── GET /api/v1/agents/me (DEVICE-token-authed) ──────────────
        _app.MapGet("/api/v1/agents/me", (HttpRequest req) =>
        {
            var agent = DeviceByToken(req);
            if (agent is null)
                return Err(401, "DEVICE_TOKEN_INVALID", "Unknown device token");
            if (!agent.IsEnabled)
                return Err(403, "DEVICE_DISABLED", "DEVICE_DISABLED: This device has been disabled by the shopkeeper.");

            lock (_lock)
            {
                var live = _agents.FirstOrDefault(a => a.AgentId == agent.AgentId) ?? agent;
                var age = live.LastSeenAt is { } seen ? DateTimeOffset.UtcNow - seen : (TimeSpan?)null;
                var presence = age is null ? "offline" : age < TimeSpan.FromSeconds(45) ? "fresh" : age < TimeSpan.FromMinutes(5) ? "stale" : "offline";
                return Envelope(new
                {
                    agentId = live.AgentId,
                    name = live.Name,
                    kind = "PC",
                    machineId = live.MachineId,
                    shopId = TestShopId,
                    shopName = TestShopName,
                    isEnabled = live.IsEnabled,
                    presence,
                    lastSeenAt = live.LastSeenAt,
                    registeredAt = live.RegisteredAt,
                    appVersion = "1.0.3",
                    os = "win32",
                    platform = "windows",
                    serverTime = DateTimeOffset.UtcNow,
                });
            }
        });

        // ── DELETE /api/v1/agents/{id} (ACCOUNT-authed revocation) ───
        _app.MapDelete("/api/v1/agents/{id}", (string id, HttpRequest req) =>
        {
            if (!AccountOk(req, out _, out _))
                return Err(401, "UNAUTHORIZED", "Not signed in");

            lock (_lock)
            {
                var idx = _agents.FindIndex(a => a.AgentId == id);
                if (idx < 0) return Err(404, "NOT_FOUND", "Print agent not found in your shop.");
                var row = _agents[idx];
                _agents.RemoveAt(idx);
                _agentsByToken.Remove(row.DeviceToken);
                RevokedAgentIds.Add(id);
                return Envelope(new { agentId = id, agentName = row.Name, revoked = true, cancelledJobs = 0 });
            }
        });

        // ── GET /api/v1/companion/notifications (DEVICE-token, read-only) ─
        // Unified-shopkeeper M2: mirrors the production SaaS route — same
        // envelope, same camelCase wire shape, unread+recent merged stream.
        _app.MapGet("/api/v1/companion/notifications", (HttpRequest req) =>
        {
            var agent = DeviceByToken(req);
            if (agent is null)
                return Err(401, "DEVICE_TOKEN_INVALID", "Unknown device token");
            if (!agent.IsEnabled)
                return Err(403, "DEVICE_DISABLED", "DEVICE_DISABLED: This device has been disabled by the shopkeeper.");

            lock (_lock)
            {
                return Envelope(new
                {
                    notifications = _notifications
                        .OrderByDescending(n => n.CreatedAt)
                        .Select(n => new
                        {
                            id = n.Id,
                            kind = n.Kind,
                            orderId = n.OrderId,
                            payload = n.Payload,
                            readAt = n.ReadAt,
                            createdAt = n.CreatedAt,
                        })
                        .ToList(),
                    unreadCount = _notifications.Count(n => n.ReadAt is null),
                });
            }
        });

        // ── GET /api/v1/companion/devices (DEVICE-token, read-only) ───
        // Unified-shopkeeper M4: the shop's fleet — same wire shape as the
        // shopkeeper /shops/me/devices route, minus credential material.
        _app.MapGet("/api/v1/companion/devices", (HttpRequest req) =>
        {
            var agent = DeviceByToken(req);
            if (agent is null)
                return Err(401, "DEVICE_TOKEN_INVALID", "Unknown device token");
            if (!agent.IsEnabled)
                return Err(403, "DEVICE_DISABLED", "DEVICE_DISABLED: This device has been disabled by the shopkeeper.");

            lock (_lock)
            {
                return Envelope(new
                {
                    devices = _agents.OrderBy(a => a.RegisteredAt).Select(a => new
                    {
                        id = a.AgentId,
                        name = a.Name,
                        isOnline = a.LastSeenAt is { } seen && DateTimeOffset.UtcNow - seen < TimeSpan.FromSeconds(45),
                        isEnabled = a.IsEnabled,
                        connectedToControl = a.LastSeenAt is { } seen2 && DateTimeOffset.UtcNow - seen2 < TimeSpan.FromSeconds(45),
                        lastSeenAt = a.LastSeenAt,
                        version = "1.0.3",
                        createdAt = a.RegisteredAt,
                    }).ToList(),
                });
            }
        });

        // ── GET /api/v1/companion/reports/daily (DEVICE-token, M5) ─────
        // Mirrors the production SaaS route: entitlement-gated to report:null
        // (the snapshot's analytics precedent — never an error).
        _app.MapGet("/api/v1/companion/reports/daily", (HttpRequest req) =>
        {
            var agent = DeviceByToken(req);
            if (agent is null)
                return Err(401, "DEVICE_TOKEN_INVALID", "Unknown device token");
            if (!agent.IsEnabled)
                return Err(403, "DEVICE_DISABLED", "DEVICE_DISABLED: This device has been disabled by the shopkeeper.");

            lock (_lock)
            {
                if (!ReportsEntitled)
                    return Envelope(new { report = (object?)null, reason = "ENTITLEMENT_REQUIRED" });

                return Envelope(new
                {
                    report = new
                    {
                        date = SampleReportDate,
                        timezone = "Asia/Kolkata",
                        summary = new
                        {
                            totalOrders = 3,
                            verifiedPayments = 1,
                            pendingPayments = 1,
                            cancelledOrders = 1,
                            byStatus = new Dictionary<string, int> { ["paid"] = 1, ["awaiting_payment"] = 1, ["cancelled"] = 1 },
                        },
                        totals = new
                        {
                            totalOrderValue = "₹170.00",
                            verifiedCollections = "₹100.00",
                            outstanding = "₹50.00",
                            cancelledValue = "₹20.00",
                            totalOrderValuePaise = 17000L,
                            verifiedCollectionsPaise = 10000L,
                            outstandingPaise = 5000L,
                            cancelledValuePaise = 2000L,
                        },
                        orders = new object[]
                        {
                            new { id = "o-1", tokenNumber = "12", status = "paid", totalAmount = "₹100.00", totalAmountPaise = 10000L, paymentVerified = true, paymentUtr = (string?)null, paidAt = (DateTimeOffset?)DateTimeOffset.UtcNow, createdAt = DateTimeOffset.UtcNow },
                            new { id = "o-2", tokenNumber = "13", status = "awaiting_payment", totalAmount = "₹50.00", totalAmountPaise = 5000L, paymentVerified = false, paymentUtr = (string?)"UTR777", paidAt = (DateTimeOffset?)null, createdAt = DateTimeOffset.UtcNow },
                            new { id = "o-3", tokenNumber = "14", status = "cancelled", totalAmount = "₹20.00", totalAmountPaise = 2000L, paymentVerified = false, paymentUtr = (string?)null, paidAt = (DateTimeOffset?)null, createdAt = DateTimeOffset.UtcNow },
                        },
                    },
                });
            }
        });

        // ── GET /api/v1/companion/pricing (DEVICE-token, M5) ───────────
        // ACTIVE rules + addons only (the production route filters the same way).
        _app.MapGet("/api/v1/companion/pricing", (HttpRequest req) =>
        {
            var agent = DeviceByToken(req);
            if (agent is null)
                return Err(401, "DEVICE_TOKEN_INVALID", "Unknown device token");
            if (!agent.IsEnabled)
                return Err(403, "DEVICE_DISABLED", "DEVICE_DISABLED: This device has been disabled by the shopkeeper.");

            lock (_lock)
            {
                return Envelope(new
                {
                    pricing = new
                    {
                        rules = new object[]
                        {
                            new
                            {
                                id = "rule-1", paperSize = "A4", paperType = "PLAIN",
                                colorMode = "BW", sides = "SINGLE",
                                slabs = new object[] { new { minPages = 1, perPagePaise = 200L } },
                                effectiveFrom = DateTimeOffset.UtcNow,
                            },
                        },
                        addons = new object[]
                        {
                            new { id = "addon-1", kind = "staple", label = "Staple", pricePaise = 500L, pricingUnit = "PER_ORDER" },
                        },
                    },
                });
            }
        });
    }

    /// <summary>Toggle the 'reports' entitlement (default ON; the not-entitled path returns report:null).</summary>
    public bool ReportsEntitled { get; set; } = true;

    /// <summary>The date the sample report aggregate is stamped with.</summary>
    public const string SampleReportDate = "2026-12-03";

    /// <summary>Unified-shopkeeper M2: seed a notification row (tests control the stream).</summary>
    public void AddNotification(string id, string kind, string? orderId, object? payload, DateTimeOffset? readAt, DateTimeOffset createdAt)
    {
        lock (_lock) _notifications.Add(new FakeNotificationRow(id, kind, orderId, payload, readAt, createdAt));
    }

    /// <summary>Toggle the multi_device entitlement (default OFF = one device).</summary>
    public bool MultiDeviceEntitled { get; set; }

    /// <summary>Sign in over HTTP (what LoginViewModel does) and return the session.</summary>
    public async Task<ShopSession> SignInAccountAsync(HttpClient http)
    {
        using var resp = await http.PostAsJsonAsync($"{BaseUrl}/api/v1/auth/login", new { email = TestEmail, password = TestPassword });
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var d = body.GetProperty("data");
        return new ShopSession
        {
            AccessToken = d.GetProperty("accessToken").GetString()!,
            RefreshToken = d.GetProperty("refreshToken").GetString()!,
            ExpiresIn = d.GetProperty("expiresIn").GetInt64(),
            AccessExpiresAt = DateTimeOffset.UtcNow.AddSeconds(900),
            IssuedAt = DateTimeOffset.UtcNow,
            User = new ShopkeeperUser { Id = "user-1", Email = TestEmail, Role = "owner", ShopId = TestShopId },
        };
    }

    /// <summary>Kill every issued account session (refresh tokens included) —
    /// simulates server-side session revocation mid-link.</summary>
    public void KillAllAccountSessions()
    {
        lock (_lock)
        {
            _accountTokens.Clear();
            _refreshTokens.Clear();
        }
    }

    /// <summary>Admin-disable an agent row (the dashboard action).</summary>
    public void DisableAgent(string agentId)
    {
        lock (_lock)
        {
            var idx = _agents.FindIndex(a => a.AgentId == agentId);
            if (idx >= 0)
            {
                var row = _agents[idx];
                _agents[idx] = row with { IsEnabled = false };
                _agentsByToken[row.DeviceToken] = _agents[idx];
            }
        }
    }

    /// <summary>All current agent rows (for assertions).</summary>
    public IReadOnlyList<AgentRow> Agents
    {
        get { lock (_lock) return _agents.ToList(); }
    }

    public async Task StartAsync()
    {
        await _app.StartAsync();
        BaseUrl = _app.Urls.First(u => u.StartsWith("http://"));
    }

    public void Dispose() => _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
}
