# PRINTELYX Recovery — Baseline (Phase 0) — PrintEXE

> Generated 2026-12-04 during the two-repository recovery mission.
> Companion: SaaS `docs/recovery/BASELINE.md`.

## Repository state

| Item | Value (verified 2026-12-04) |
|---|---|
| Default branch | `main` |
| main HEAD | `4503e1c` — `docs(device-linking): align with canonical doc renames + complete the index` |
| Open PRs | #5 (draft) "Unified device control: commands.v2 handlers, Incident C gate, Incident D guard" — base `4503e1c` (= main), head `24c0501` |
| CI on PR #5 | windows-build + XAML static audit green; MSI build & release jobs skipped (tag-gated) |
| Solution | `PrintShopCompanion.sln` — App (WPF), Core, Backend, Shared, Infrastructure, Worker + 3 test projects |

## Build / versioning architecture

- `Directory.Build.props`: multi-target `net10.0;net10.0-windows` (tests run platform-neutral on Linux CI; WPF App single-TFM `net10.0-windows`); `EnableWindowsTargeting=true` for cross-compile; `WINDOWS` define gates Windows-only code.
- Version: `<Version Condition="'$(BUILD_VERSION)' == ''">1.0.2</Version>` — CI sets `BUILD_VERSION` from the git tag. Historical incident (v0.4.2 tag shipped 0.4.1 assembly → updater loop) is documented in the file; the CI override fixed it. Local builds report the hardcoded fallback.
- Workflows: `build-windows.yml` (build/test/package, win-x64, tag-gated MSI + release jobs), `msi-validation.yml`.

## Confirmed defects

### P0 — Transient typed-client auth state (the 2026-12-04 crash, still live on HEAD)

Stack (2026-12-04): `HttpShopBackend.EnsureAuthenticated()` → `SendAuthedAsync()` → `RegisterDeviceForLinkAsync()` → `LinkingService.LinkAsync()` → `DeviceLinkViewModel.LinkAsync()` — `System.InvalidOperationException: Not signed in`.

Evidence chain on HEAD:

1. `InfrastructureModule.cs:34` — `services.AddHttpClient<IShopBackend, HttpShopBackend>(…)` → typed clients are **transient**; every resolution constructs a new `HttpShopBackend`.
2. `HttpShopBackend.cs:31` — `private ShopSession? _session;` — session lives on the instance. `RestoreSession()` is called by the App on ONE startup instance only. There is **no lazy disk restore** (contrast: `HttpPrintShopBackend.TryRestoreTokenFromDiskSync`).
3. `App.xaml.cs:187-192` — `LinkingService` singleton receives factories `() => sp.GetService<IShopBackend>() as HttpShopBackend` → each `LinkAsync` call resolves a **fresh instance with `_session == null`**.
4. `HttpShopBackend.cs:470-472` — `EnsureAuthenticated()` throws `InvalidOperationException("Not signed in")`.

So: LoginViewModel logs in on instance A; the user clicks "Link device"; LinkingService gets instance B; instance B throws. Tests historically missed this by manually reusing one instance.

`HttpPrintShopBackend` (device token) has the same lifetime defect mitigated by a per-instance lazy DPAPI disk restore — a band-aid that still leaves token updates (rotation, unlink) invisible to other in-flight instances until they re-restore.

### Required architecture (mission Phase 5)

Single authoritative, thread-safe auth-state singleton (`AuthSessionState`): account session + device token + state-change notifications; consumed by `HttpShopBackend`, `HttpPrintShopBackend`, `LinkingService`, `JobProcessor`, `PrinterSyncService`, `SyncEngine`, Socket.IO client, command poller, heartbeat. HTTP transport stays transient (no unbounded singleton HttpClient); only the STATE is shared. Regression tests must use the real DI container (resolve two instances; login on one; the other must see the session).

### Additional audit notes

- Credential storage: `DeviceTokenStore` (DPAPI) + `QueueKeyStore` (SQLCipher) — singleton, correct.
- Queue: `SqliteJobQueue` singleton + `DatabaseRecoveryState` singleton (Phase 9 F-1).
- `DiagnosticsService` registration was missing until v1.0.2 (fixed).
- Serilog `DeviceTokenRedactor` enricher wired (D-06) — tokens must never reach logs.
- Linking is explicit (LinkingService) — no silent auto-repair; unlink revokes server-side first.

## Cross-repo contracts

- API base: SaaS `/api/v1` (auth/login, auth/refresh, agents/register, agents/me, agents/heartbeat, agents/jobs/*, companion/*, sync/*).
- Device auth: Bearer device token (hash-matched server-side, rotation grace 10 min, prev-token read-only allowlist).
- Command protocol: `commands.v2` (PR #5 adds handlers) + REST reconciliation.

## Issue register (this repo)

| ID | Severity | Status at baseline |
|---|---|---|
| X-001 | P0 | Transient `HttpShopBackend` session state → Dec 4 "Not signed in" crash (Phase 5) |
| X-002 | P1 | `HttpPrintShopBackend` device token state per-instance (band-aided; needs same AuthSessionState treatment) |
| X-003 | P2 | Local-build version fallback (1.0.2) can disagree with tag-built artifacts — CI-only mitigation |
