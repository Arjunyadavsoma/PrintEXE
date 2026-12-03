# Phase 0 — Repository and Production Baseline Audit (PrintEXE)

**Program:** PRINTELYX — Unified Multi-Device Control, Windows Print Agent, Printer Management, Synchronization and Production Release
**Phase:** 0 (baseline audit — no production changes made in this phase)
**Audit date:** 2026-12-02
**Canonical cross-repo baseline:** `printshop-saas/docs/device-control/BASELINE-AUDIT.md` (this document covers the Windows-side specifics and cites the same evidence base).

---

## 1. Repository state

| Item | Value |
|---|---|
| Remote main HEAD | `4503e1c` — `docs(device-linking): align with canonical doc renames + complete the index` |
| This program's branch | `feat/unified-device-control` (from `origin/main`) |
| PR #4 | MERGED 2026-12-01T21:48:16Z (squash `6fd6cc1` — "authenticated account login → explicit Device Link, Phases 0–8") |
| CI on main HEAD | `build-windows.yml` run `46758559951` — **success**; `msi-validation.yml` present |
| Working tree | clean |
| Latest release | `v1.0.1` — **portable zip** (`PrintEXE-v1.0.1-win-x64.zip`, self-contained win-x64) + SHA256SUMS; NOT the MSI; unsigned |
| Tags | `v1.0.0`, `v1.0.1` (+ v0.7.x series) |

## 2. Solution structure (verified)

`PrintShopCompanion.sln` — 6 product + 3 test projects:

| Project | Purpose |
|---|---|
| `src/PrintShopCompanion.Core` | Models, contracts (`IShopBackend`, `IPrintShopBackend`, `IJobQueue`), options |
| `src/PrintShopCompanion.Shared` | Wire DTOs, `Constants/CompanionProtocol.cs` |
| `src/PrintShopCompanion.Infrastructure` | Backends, linking, DPAPI storage, SQLCipher queue, printers, sync, commands, diagnostics, update |
| `src/PrintShopCompanion.App` | WPF MVVM UI (CommunityToolkit.Mvvm, Serilog, tray, single-instance) |
| `src/PrintShopCompanion.Worker` | Headless Windows Service host |
| `src/PrintShopCompanion.Backend` | Local ASP.NET mock backend for tests |
| tests | `Queue.Tests`, `Infrastructure.Tests`, `Integration.Tests` (xUnit) |

Target: `net10.0;net10.0-windows` multi-target (`WINDOWS` define; Windows-only files compile only on the windows TFM; `EnableWindowsTargeting=true` allows Linux CI build of the non-windows TFM, but Windows CI runs both).

## 3. Device identity and linking (verified)

- **machineId:** `LinkingService.EnsureMachineIdAsync` — `Guid.NewGuid().ToString("N")`, non-secret dedupe hint, DPAPI-persisted, merge semantics never wipe it.
- **Credential storage:** `DeviceTokenStore : ICredentialStore` — whole `StoredCredentials` bundle (session + device token + machineId) JSON-serialized, **DPAPI `CurrentUser`-encrypted** at `%LocalAppData%\PrintShop\Companion\Security\device.dat`; atomic write (temp → `.bak` → same-volume rename → round-trip verify → restore on failure).
- **Known wrinkle:** `HttpPrintShopBackend.TryRestoreTokenFromDiskSync` (line ~1227) reads a legacy **raw-token format** from the same path written by `PairWithDeviceTokenAsync`; the JSON bundle is the coherent merge target used at restart. Two formats coexist on one path — a cleanup/consolidation candidate.
- **Linking flow:** ensure machineId → `POST agents/register` (account JWT) → `PairWithDeviceTokenAsync` (heartbeat-validated) → `GET agents/me` confirm → merge into bundle. 409 `DEVICE_ALREADY_LINKED` → `LinkOutcome.AlreadyLinked` ("use Re-link"); 403 `ENTITLEMENT_REQUIRED` → slot-freeing prompt; 401 → `SessionExpired`; network → `NetworkError` (credentials preserved). Single-flight `_linkGate`.
- **Relink:** revoke old row first (DELETE `agents/{id}`); if the revoke fails on network, only proceed when the old token is **confirmed dead server-side**. **Unlink:** server-side revoke first, then clear local device credential (session/machineId/queue preserved).
- **State machine:** `DeviceLinkState` — 10 states (`SignedOut, Authenticating, AuthenticatedUnlinked, LinkingDevice, Linked, Reconnecting, SessionExpired, DeviceRejected, DeviceDisabled, NetworkUnavailable`); transitions driven by startup restore, 401/403 circuit breakers (`HandleDeviceCredentialRejected`/`HandleDeviceDisabled`), socket revocation events, disabled-recovery watch (60s heartbeat probe, auto-resume on re-enable). Tests T1–T22.
- **Target-state gap:** the program brief enumerates 17 target states (NotInstalled…Updating…Unlinking) — current 10 cover the link/auth lifecycle but not `Updating`, `Offline` as distinct from `Reconnecting`, or `RecoveryRequired`.

## 4. HTTP backend and auth (verified)

- Two typed clients: `HttpShopBackend` (account JWT: `auth/*`, `shops/me/*`, `agents/register`, `agents/{id}`) and `HttpPrintShopBackend` (device token: `agents/heartbeat`, `agents/token`, `agents/jobs/*`, `shop/printers/sync`, `companion/commands`, `companion/token/rotate`, `agents/me`).
- `EnsureAuthenticated()` throws when no account session — the Incident B call chain; now guarded upstream by `LinkingService` outcome mapping.
- **Single-flight refresh** (`_refreshFlight`, flight registered in-progress inside the lock) + **confirmed-401 revocation** (only a 401 from `/auth/refresh` kills the session; network/5xx never do). Rotated refresh tokens persisted via `SessionChanged` event.
- Device-side error classification: `EnsureNotDisabledAsync` (403 → `DeviceDisabledException`, credential kept) → 401 → `DeviceTokenRejectedAsync` embedding stable codes (`DEVICE_TOKEN_MISSING|INVALID|TOKEN_OVERLAP_READ_ONLY`), null code on pre-code servers → treated as INVALID; `AUTH_CONFIGURATION_ERROR` (500) → `BackendConfigurationException`; network errors never produce credential verdicts. `IsReachableAsync`: any HTTP status = reachable; only transport failure = false.
- Heartbeat: `System.Threading.Timer`, default **15s** (`BackendOptions.HeartbeatInterval`), immediate first beat; server recommends 30s; server marks offline after 90s sweep.

## 5. Background services and startup (verified)

- DI in `InfrastructureModule` + `App.xaml.cs` — full registration set (see SaaS baseline §3.8 reference). **No `AddHostedService`** — manual lifecycle.
- Startup: restore device token (heartbeat-validated) or session → drive `DeviceLinkState` → navigate → `StartLocalPipelineAsync()` (queue replay, JobProcessor, SpoolerChangeWatcher, PrinterSyncService, SyncEngine, FileRetentionManager — **runs regardless of link state by design: local queue is the local authority**) → **only if Linked** → `StartCloudConnectionAsync()` (Socket.IO, CommandPoller, interrupted-command recovery) + 30-day rotation check.
- **Incident C residual (OPEN):** after device rejection, lazy disk-restore keeps `IsAuthenticated` true → `PrinterSyncService` retries 401s every 5 min and `SyncEngine` retries the device snapshot every 15s. Logged and surfaced, but not breaker-gated. This is the remaining cloud-traffic leak to close.

## 6. Printer integration (verified)

- **Discovery:** `WindowsPrinterService` — `System.Printing` `LocalPrintServer.GetPrintQueues` (Local+Connections) + `GetPrintCapabilities()` → paper sizes, duplexing, color, real status (`PrinterStatusMapper`: Offline>Error>Busy>Ready), network detection, default/selected. winspool P/Invoke lives in `RawGdiPrinter` (raw mode) and `SpoolerChangeWatcher` (`WinspoolClosePrinter`→`ClosePrinter` export fix, commit `6832701`).
- **Inventory sync:** `PrinterInventoryMapper.Map` → wire contract (≤50, systemName ≤200, ISOA4→a4 normalization, `Paths:[{kind:"WINDOWS_QUEUE",uri:"windows:"+sanitized}]`); `PrinterSyncService` pushes on startup / spooler-change (5s debounce) / `refresh_printers` command / 5-min periodic via `POST shop/printers/sync`.
- **Execution:** `JobProcessor.ProcessOneAsync` — skips terminal + `UncertainSpooled`/`OutcomeUnknown`; `PdfDocumentInspector`; download with checksum/disk-fill guards; atomic `printing` claim; `CompositePdfRenderer` → `SumatraPdfPrinter` (primary: silent, `-print-settings` single comma list, `-print-stat` spooler confirmation, 5-min deadline → `SpoolerOutcomeUncertainException`, argument-injection hardening) or `RawGdiPrinter` (PDFium/PDFtoImage + SkiaSharp rasterize, GDI or raw ESC/POS winspool).
- **Duplicate-print protection:** queue idempotent on `job_id` (`ON CONFLICT DO NOTHING`); terminal-state redelivery acked not reprinted; `retry_job` never auto-retries uncertain jobs. **Uncertain outcomes:** `SpoolerOutcomeTracker` tri-state (Printed/PurgedAfterSeen/never-seen); confirm-loop timeout parks as `UncertainSpooled` + reports `needs_review`; jobs left "printing" across sessions park as `OutcomeUnknown`. `ReportedPrinted` only after spooler-confirmed physical print.
- **Local queue:** `SqliteJobQueue` — SQLCipher encrypted at rest (key from DPAPI-protected `QueueKeyStore`; plain-SQLite fallback), schema v3, transactional transitions, exponential retry with jitter, `ReplayInFlightAsync` crash recovery (Downloading→Pending), `DatabaseRecovery` classify→quarantine→recreate with JSONL journal. `FileRetentionManager` deletes terminal PDFs after 60 min.
- **Target-state gap:** no per-printer configuration application (default printer set, color/paper/duplex policy), no printer rename, no enable/disable-for-Printelyx, no desired-vs-applied config model.

## 7. Realtime/sync client (verified)

- `SocketIoRealtimeClient` → `Backend:SocketIoUrl` (`https://printelyx.cc.cd/?XTransformPort=3003`), WebSocket transport, device JWT (from `POST agents/token`); handles `auth-ok/auth-error`, `device.kicked`, `job.dispatch` (→ queue), `order.paid/ready`, `job.printing/completed/failed/needs_review`, `agent.revoked`, `sync.pushed`, `device.command.issued` (→ immediate `CommandPoller.TickOnceAsync`). Infinite reconnect, capped jittered backoff (500ms→30s). `HttpFallbackPoller` (2–3s) covers socket-down.
- `SyncEngine`: 15s loop; with account session → push `SqlitePendingOpsQueue` (start/complete/cancel/notes ops, 5-attempt cap) + pull full shop/orders/analytics/devices; session-less but device-authed → read-only shop snapshot. **Full snapshot every tick — no cursor/delta use even though the server outbox supports it** (efficiency gap, not correctness).
- Command channel: `CommandPoller` (2–3s poll) + `DurableCommandStore` (crash-safe state machine; 'executing' at crash → `outcome_unknown`, never re-executed) + `CommandDedupStore` (in-memory LRU fast path) + `CommandExecutor` (7-type allowlist, expiry, 64KiB cap, `authorizedBy` for `test_print`, retry-safety classification).

## 8. Diagnostics, updater, installer (verified)

- `DiagnosticsService` (DI registration fixed in `a01d395`): independent reachability/auth/registration checks, last-known pairing identity (`DevicePairingMetadataStore`), sync observability, DB recovery state, queue counts, log-zip export with `DeviceTokenRedactor`.
- `GitHubUpdateService`: checks `releases/latest`, compares `IsNewer(latest, CurrentVersion)`, downloads `PrintShopCompanion-portable.zip`, verifies SHA-256 against GitHub asset digest, extracts, backup-then-xcopy `.bat`, rollback on failed start. Current version from entry-assembly version.
- Installer: **WiX v5** MSI (`installer/PrintShopCompanion.Installer.wxs`) — perMachine, stable UpgradeCode `A6F0B7D2-1A7C-4C9E-9B47-7C0F3B6A7D2E`, MajorUpgrade with downgrade protection, `printshopcompanion://` URL protocol, autostart custom actions, 1606-error preflight guard; `Bundle.wxs` chains .NET 10 Desktop Runtime + MSI into Setup.exe. `msi-validation.ps1` runs install matrix A–J in CI. **MSI never shipped as a release artifact; releases ship the portable zip; nothing is signed.**

## 9. Versioning — Incident D (mechanism confirmed)

`build-windows.yml`: tag `v*` → `BUILD_VERSION` = tag (`1.0.1`); **other refs → `0.0.$(github.run_number)`** → `0.0.326.0` = CI run #326 from a non-tag ref. `Directory.Build.props`: `<Version>=$(BUILD_VERSION)` else `1.0.2`; `AssemblyVersion/FileVersion = $(Version).0`. Updater compares against `releases/latest` tag. **Fix needed:** guard distribution artifacts to tagged refs (or a distinct pre-release scheme) so run-numbered builds are never shippable and never produce false "update available".

## 10. Incident status summary

| Incident | Status | Evidence |
|---|---|---|
| A — unknown device token (heartbeat 401) | **Server root causes fixed** (RC1 DB-backed refresh store `56fdd95`; RC3 single-flight `e4c3456`); RC2 data condition requires production DB read (gated, open) | `docs/DEVICE-AUTH-INCIDENT-2026-12-01.md` (SaaS repo); stable codes in `HttpPrintShopBackend.DeviceTokenRejectedAsync` |
| B — relink "Not signed in" | **Fixed** — outcome mapping, server-side-dead verification before replace, single-flight refresh, independent credential persistence | `LinkingService.cs`; `LinkingServiceTests`, `RefreshSingleFlightTests` |
| C — services after rejection | **Partially fixed** — cloud services gated on Linked + breakers; PrinterSync/SyncEngine retries remain un-gated (open defect) | `App.xaml.cs:515`, `StartLocalPipelineAsync` |
| D — version discrepancy | **Partially fixed** — tag builds correct; non-tag builds still `0.0.N` (open defect) | `build-windows.yml`, `Directory.Build.props` |

## 11. Test baseline

3 xUnit projects; key suites: `LinkingServiceTests` (link/relink/unlink matrix vs `FakeLinkServer`), `DeviceLinkStateTests` (T1–T22), `RefreshSingleFlightTests`, `JobProcessorIdempotencyTests` (never print twice), `SqliteJobQueueTests` (durability/crash/retry), `CorruptionRecoveryTests`, `CommandExecutorTests` (allowlist/expiry/cap/uncertain-refusal), `DurableCommandStoreTests` (crash state machine), `PrinterInventoryMapperTests` (wire bounds), `DiagnosticsServiceTests`, `AgentContractTests`/`PrinterSyncContractTests` vs `FakePrintelyxBackend`. CI runs the whole solution on both TFMs with no continue-on-error, plus real-WPF `--ci-smoke` startup, UIA probe, fatal-path fail-closed, checksum round-trip.

## 12. Known limitations and open items (Windows side)

1. PrinterSync/SyncEngine un-gated cloud retries after rejection (Incident C residual).
2. Run-numbered version builds distributable (Incident D residual).
3. No per-printer remote management commands (rename, set-default, enable/disable-for-Printelyx, apply-configuration) — neither client handlers nor server command types.
4. No desired-vs-applied configuration model or config versioning.
5. Full-snapshot sync every 15s (no delta cursors client-side).
6. MSI validated in CI but not the shipped artifact; no code signing; updater trust = GitHub digest only.
7. Legacy raw-token format coexists with JSON bundle on the same path (`TryRestoreTokenFromDiskSync`).
8. Worker `appsettings.json` historically pointed at the mock backend (per NOT-VERIFIED.md) — verify before service deployments.
9. End-to-end flows (pairing/heartbeat/dispatch) never exercised against the live production backend — contract conformance is source-verified only (NOT-VERIFIED.md).
10. Physical-print confirmation heuristics (Sumatra `-print-stat`, spooler tri-state) and ESC/POS raw mode unverified on real hardware.

## 13. What Phase 0 did NOT change

No application code, installer, workflow, or release state was modified. This document is the Phase 0 deliverable for the Windows repository, committed to `feat/unified-device-control`.
