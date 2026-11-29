# Phase 11 — Stage 1: Architecture Audit

Basis: complete source sweep of `src/` (App, Shared, Core, Backend, Infrastructure, Worker),
`installer/`, `.github/workflows/`, `tests/`, `tools/PrintEXE.QueueHarness`. Method: full-file
reading of every component (three parallel audit passes), then **direct verification of every
P0/P1 finding against the code** before it was accepted or fixed. Static-analysis findings are
labeled [static]; findings proven by CI artifacts are labeled [evidence].

Status markers: **FIXED** (commit), **OPEN** (tracked for a later stage), **ACCEPTED** (deliberate,
documented). Severity: P0 critical security/data-loss · P1 production-blocking · P2 operational ·
P3 maintainability.

## 1. Architecture map (verified)

Startup chain (`App.xaml.cs`): global exception handlers → CLI args (`--ci-smoke`,
`--register-autostart`, …) → Serilog init (device-token redactor enricher) → single-instance mutex
(`PrintShop-Companion-Mutex-v4`) → shared CancellationTokenSource → DI host (appsettings.json
fail-closed + `appsettings.Local.json` AppData override; all Infrastructure services singleton;
**no IHostedService** — JobProcessor et al. are started explicitly) → Login navigation →
`MainWindow.Show()` → background startup task: device-token restore → legacy session restore →
auto re-pair → `StartLocalPipelineAsync()` (replay → JobProcessor → SyncEngine →
FileRetentionManager) → if paired: `StartCloudConnectionAsync()` (Socket.IO + heartbeat timer +
command-poll timer + command crash-recovery + credential rotation) → tray → autostart sync →
update check → `=== Startup complete ===`.

SQLCipher/DPAPI are initialized **lazily at the first queue operation** (`SqliteJobQueue` init
flag), not at startup — the startup "ready" signals (tray, window, log marker) intentionally do
not gate on the DB; degraded DB state surfaces via the 30s title watch and the diagnostics page.

Lifecycle (`PrintJobRecord`): `Pending → Downloading → Rendering → Spooled → Printed →
ReportedPrinted`, plus explicit `UncertainSpooled`, `OutcomeUnknown`, `Failed`, `Cancelled`.
Dispatch funnel: Socket.IO `job.dispatch` + HTTP poll fallback → ownership validation → idempotent
enqueue (`ON CONFLICT(job_id) DO NOTHING`) → atomic backend claim → presigned download →
SHA-256 verify (temp file, before rename) → structural PDF inspection → SumatraPDF spool →
spooler-outcome tri-state confirmation → `Printed` → completion report → `ReportedPrinted` on ack.

## 2. P0 findings (all FIXED in 2cdac2e unless noted)

| # | Finding | Location | Status |
|---|---|---|---|
| P0-1 | **Socket dispatch dropped the expected SHA-256** (`PdfSha256 = null` hardcoded) — download verification was silently disabled for every socket-delivered job; the HTTP poll path mapped the hash correctly. An unverified-by-hash PDF could reach the printer. Mitigations that remained: structural PDF inspection + local hash recording. | `Backend/SocketIoRealtimeClient.cs:313` [static, verified] | FIXED 2cdac2e (+ mapper regression tests) |
| P0-2 | **Fresh pairing/sign-in never started the pipeline** — the only service-start site was the startup-restore task; `PairWithTicketAsync`/`PairWithTokenAsync`/`SignInAsync` navigated to Overview with JobProcessor/SyncEngine/FileRetentionManager/Socket.IO stopped: a live-looking UI that processed nothing until restart. | `App.xaml.cs` (startup task only), `ViewModels/LoginViewModel.cs` [static, verified] | FIXED 2cdac2e (idempotent `StartLocalPipelineAsync`/`OnPairingSucceededAsync`) |
| P0-3 | **Operator Retry/Reprint were silent no-ops** — `ReleaseAsync` only matched `downloading/rendering/spooled`, so Failed (retry) and UncertainSpooled/OutcomeUnknown (explicit reprint) never matched. Widened to the full operator-actionable set; the VM keeps uncertain states out of plain Retry (duplicate-print safety: uncertain rows remain excluded from replay and auto-reprocessing). | `Queue/SqliteJobQueue.cs:1028`, `ViewModels/PrintQueueViewModel.cs:109,157` [static, verified] | FIXED 2cdac2e (+ 2 queue regressions) |

## 3. P1 findings

| # | Finding | Location | Status |
|---|---|---|---|
| P1-1 | **QueueHarness header read collided with its own SQLite pool** — `File.OpenRead` requests `FileShare.Read`, conflicting with the write access held by the process's own pooled connections on `queue.db`; deterministic sharing violation on every attempt. [evidence: run 46170287657 — lock survived all five 4/8/16/32s backoff attempts and always reproduced at the same raw `SafeFileHandle.CreateFile`; run 46167832208 — `dbExists=True, dbSize=32768`, zero companion processes, survived `ClearAllPools`. The earlier antivirus hypothesis is retracted.] | `tools/PrintEXE.QueueHarness/Program.cs:127` | FIXED c0fc700 (tolerant `FileShare.ReadWrite\|Delete`) |
| P1-2 | **msi-validation seed-success path read a proof JSON nothing wrote** — `sqlcipher-queue-proof.json` was read but never produced; the throw landed in a catch that **deleted the freshly seeded queue.db**, permanently preventing scenario F from ever verifying. [static, verified in script] | `installer/msi-validation.ps1:630` (file defined :74) | FIXED 2cdac2e (header read from the seed snapshot) |
| P1-3 | **Remote `test_print` could never print** — synthetic job enqueued with `PdfUrl=null`; the processor permanently fails null-URL jobs. Executor now generates the real test page and attaches `LocalPdfPath`; processor accepts pre-materialized files (still gated by structural inspection). | `Commands/CommandExecutor.cs:373-386` vs `Queue/JobProcessor.cs:319` [static, verified] | FIXED 2cdac2e (+ regression) |
| P1-4 | **Worker started only realtime+processor** — no CommandPoller (remote commands never executed), no FileRetentionManager (PDFs accumulate forever), no SyncEngine, no heartbeat (backend marks the device offline after 30s). | `Worker/Worker.cs:115-127` [static, verified] | FIXED 2cdac2e (full service parity + auth-failure timer stop) |
| P1-5 | **Startup failure laundering** — every startup exception became "non-fatal" with a generic sign-in message, including the fail-closed DPAPI key load (data-integrity stop). Now: `SecureKeyAccessException` (new typed exception) and `SqliteException` are FATAL with operator-visible reasons. | `App.xaml.cs` startup catch, `Storage/QueueKeyStore.cs:65` | FIXED f94291c |
| P1-6 | **Settings sign-out pretended to work** — fire-and-forget `SignOutAsync()` without clearing the persisted session; next launch auto-restored it. Mirrors `MainWindow.Logout_Click` (persisted session cleared, device pairing kept). | `Views/SettingsView.xaml.cs:39-45` [static, verified] | FIXED f94291c |
| P1-7 | **Blocking DB read on the UI thread every 3s** (`.GetAwaiter().GetResult()` inside a DispatcherTimer tick) + **transient VM leak** (timer + store subscription accumulated per navigation, forever). Refresh is now async/collapsed/logged; `Detach()` on Unload. | `ViewModels/PrintQueueViewModel.cs:53-55,77` [static, verified] | FIXED f94291c |
| P1-8 | **Malformed worker "service" registration** — HKLM Services key with `ImagePath`/`Start=2` but no `Type`/`ErrorControl`/`ObjectName` and no ServiceInstall element: SCM enumerates a broken auto-start service for the product's lifetime. | `installer/PrintShopCompanion.Installer.wxs:196-207` [static, verified] | OPEN — Stage 9 (decide: real ServiceInstall or remove stub; needs CI matrix scenario) |
| P1-9 | **Bundle.wxs references an undefined detect condition + bogus .NET redist URL** — the bootstrapper would abort on a fresh machine; the bundle is dormant (nothing builds it). | `installer/PrintShopCompanion.Bundle.wxs:50,55` [static, verified] | OPEN — Stage 9 (fix or delete; currently not shipped) |

## 4. P2 findings (ordered by operational impact)

| # | Finding | Location | Status |
|---|---|---|---|
| P2-1 | Unbounded SumatraPDF process wait — a hung renderer deadlocks the single-slot processor. | `Printers/SumatraPdfPrinter.cs:77` | OPEN — Stage 7 |
| P2-2 | HTTP fallback poller never stopped on reconnect → 2s polling forever alongside a healthy socket. | `Backend/SocketIoRealtimeClient.cs:280` | OPEN — Stage 5 |
| P2-3 | `PurgeTerminalAsync` treats UncertainSpooled/OutcomeUnknown as terminal → operator-pending jobs silently vanish after the 7-day TTL. | `Queue/SqliteJobQueue.cs:1136-1144` | OPEN — Stage 4 |
| P2-4 | Replay returns `Spooled → Pending`; duplicate-print-safe only while the backend still holds `'printing'` (backend state loss ⇒ reprint). Park as UncertainSpooled instead. | `Queue/SqliteJobQueue.cs:1097-1103` | OPEN — Stage 4 |
| P2-5 | Backend-supplied `jobId` unsanitized into file paths (`..`/`\` escape the Jobs dir; requires a malicious/compromised backend). | `Storage/LocalStorageLayout.cs:163-178` | OPEN — Stage 6 |
| P2-6 | Sumatra argument construction: manual quoting + raw backend `paperSize` into one `-print-settings` token (injection into print settings). | `Printers/SumatraPdfPrinter.cs:56-68,137` | OPEN — Stage 7 |
| P2-7 | Presigned URL: no scheme/host validation; size cap skipped when `Content-Length` is absent (unbounded stream write). | `Backend/HttpPrintShopBackend.cs:700-713` | OPEN — Stage 6 |
| P2-8 | One 5-min timeout shared by ALL REST calls (heartbeat inherits download timeout). | `InfrastructureModule.cs:43,58` | OPEN — Stage 5 |
| P2-9 | `IsConnected` reflects transport, not authentication — "Connected" pre-auth-ok is possible. | `SocketIoRealtimeClient.cs:56` | OPEN — Stage 5 |
| P2-10 | Lost claim response misclassified as crash-leftover → never-printed job parked OutcomeUnknown (availability, not safety). | `Queue/JobProcessor.cs:427-468` | OPEN — Stage 4 |
| P2-11 | `BypassTlsVerification` honored against any host (config-gated, default false, stderr-warned only). | `InfrastructureModule.cs:47-66` | OPEN — Stage 8 (loopback/dev-only guard) |
| P2-12 | Cross-thread brush creation in SyncCenter UI (thread-affinity exception swallowed → 30s backoff). | `SyncCenterViewModel.cs:98-110` | OPEN — Stage 15 |
| P2-13 | Second-instance deep-link loss (mutex-only single instance, no arg forwarding). | `Services/SingleInstance.cs:33-57` | OPEN — Stage 16 |
| P2-14 | Corrupt `appsettings.Local.json` bricks startup (no tolerant pre-parse). | `App.xaml.cs:151-156` | OPEN — Stage 2 |
| P2-15 | `CancelAsync` has no status guard (can cancel mid-flight rows; remote `cancel_job` IS state-guarded). | `Queue/SqliteJobQueue.cs:1048-1058` | OPEN — Stage 4 |
| P2-16 | No dependency-vulnerability scanning (no dependabot/CodeQL/`dotnet list package --vulnerable`). | `.github/` | OPEN — Stage 14 |
| P2-17 | No `global.json`/`nuget.config`/central package management; SDK drift already bit CI. | repo root | OPEN — Stage 14 |
| P2-18 | SumatraPDF download not checksum-verified; silent 3.5.1 fallback. | `build-windows.yml:264-268` | OPEN — Stage 14 |
| P2-19 | Same-version MSI reinstall hits 1638 (no `AllowSameVersionUpgrades`). | `PrintShopCompanion.Installer.wxs:27` | OPEN — Stage 9 |
| P2-20 | HKCU-only protocol registration: standard users who didn't run the installer get no deep-link handler. | `PrintShopCompanion.Installer.wxs:160-190` | OPEN — Stage 9 |
| P2-21 | Transient VM subscriptions without detach in Overview/Orders/SyncCenter (timers fixed; subscriptions remain until a later pass). | `OverviewViewModel.cs:33` et al. | OPEN — Stage 15 |
| P2-22 | `SilentlyContinue` around evidence-critical steps in the validation script (guarded by later asserts where present). | `installer/msi-validation.ps1:116-117` | OPEN — Stage 9 |
| P2-23 | Code-signing secrets declared but no signing step consumes them (hoisted to workflow env). | `build-windows.yml:52-53` | OPEN — Stage 17 (signing BLOCKED anyway; narrow or remove) |

## 5. P3 findings (tracked, not safety-relevant)

Sync-center tray/pause state drift; dead Dashboard/Setup view registrations; `NavigationService.CurrentParam` stale-param leak; EventLog sink dead config; duplicate inert `DeviceTokenRedactor`; JWT proactive renewal; `async void OnConnected` (fully caught); poller double registration; captured-transient HttpClient disposal; stale `%APPDATA%` diagnostic paths; `FileRetentionManager` doc/behaviour drift on `StorageStatus`; dead `MaxPrintAttempts` option; unbounded `_spoolerTag` dictionary; floating action pins (no SHA pinning); G-scenario password on command line (ephemeral runner); stale installer README claims; release URL hardcoded twice; plain-TextBox password reveal (UIA-scrapable) — full inventory in the audit evidence notes.

## 6. Deliberately well-implemented (do not churn)

- **Duplicate-print prevention chain**: idempotent enqueue → atomic backend claim → uncertain-state exclusion from replay/auto-processing → operator-only resolution (`MarkResolvedByOperatorAsync` never requeues) → tri-state spooler confirmation with no synthetic IDs. [evidence: JobProcessorIdempotencyTests + CI]
- **Fail-closed encryption**: SQLCipher provider probe + verified pragmas (WAL/NORMAL/busy_timeout/FK, each asserted); DPAPI key load never overwrites a key file (Phase 5 fix intact); classified corruption quarantine with journal + repeat-guard.
- **Bounded classified retry** + circuit breaker in `DatabaseRecovery.cs`; temp→verify→atomic-rename download; pre-claim PDF inspection; crash-safe durable command state machine (`executing→outcome_unknown`, `claimed→received` recovery); DPAPI token persistence with `.bak` round-trip verify.
- **CI rigor**: least-privilege permissions split (release job isolated), tag-must-match-commit + no-overwrite release guards, checksum round-trips, updater-contract asset check, forbidden-file publish scan, log secret scan, evidence uploaded even on failure.

## 7. Severity roll-up at audit close

- P0: 3 — all FIXED (2cdac2e). P1: 9 — 7 FIXED (2cdac2e/f94291c/c0fc700), 2 OPEN (installer, Stage 9).
- P2: 23 — OPEN (scheduled Stages 2-15). P3: 16 — tracked.
- Local validation: Queue.Tests 61 passed / Infrastructure.Tests 222 passed (incl. 5 new regression tests); Windows CI runs 46208069224/46208069176 + the c0fc700 push runs are the acceptance gate for the fix batches.

Evidence note: this document records static findings plus the direct code verification of each
accepted finding. Behavioral Windows evidence lives in the CI artifacts referenced per stage.
