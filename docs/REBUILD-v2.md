# PrintEXE v2.0 — the from-scratch rebuild report

**Date:** 2026-12-09 · **Base:** `44a34ec` (main, v1.2.0) + PR #6 fixes absorbed · **Resulting version:** 2.0.0

The brief: *build the Windows app from scratch again, taking some parts from
the previous generation — the connection from scratch, the UI from scratch,
remove the unwanted, fix the app.* This document maps every part of the
previous generation to its fate, so nothing is silently lost.

---

## 1. Rebuilt FROM SCRATCH (new code, new architecture)

| Layer | What was there (v1.2.0) | What is there now (v2.0) |
|---|---|---|
| **Cloud protocol** | `IPrintShopBackend` (473 lines) + `IShopBackend` (450) — two interfaces, two HTTP clients, a shopkeeper session login + device token, `Shared/Dto/PrintShopDto.cs` (1,419 lines) | **`ICloudClient`** — one surface implementing COMPANION_V1_CONTRACT v1.3 exactly; lean wire DTOs in `Connection/CloudWire.cs` |
| **REST transport** | `HttpPrintShopBackend` (1,886) — §14 retry, error taxonomy, download validation, messy-paste cleaning | **`CloudClient`** — all of those hard-won semantics re-implemented (and unit-tested): §14 retry policy, `AUTH_CONFIGURATION_ERROR` fast-fail, `ValidateDownloadUrl`, `PairingSecretSanitizer` cleaning, SHA-256-streaming download with mismatch refusal, DPAPI persist-before-return (non-Windows degrades loudly, never silently) |
| **Realtime** | `SocketIoRealtimeClient` (961) | **`CloudRealtime`** — one authenticated Socket.IO channel: auth handshake, proactive 12-min JWT refresh, auth-error retry, §13 reconnection → reconciliation trigger |
| **Orchestration** | `LinkingService` (355) + `CommandPoller` (383) + `SyncEngine` (309) + `HttpShopBackend` (903) + the 7-file notification stack | **`CloudLink`** — one supervision loop + link state machine; 15 s heartbeat with a 2-failure offline latch; event-driven ingest when realtime is authed, §13 REST poll when not — both funnel through the ONE idempotent enqueue; 401 → clear credential + stop (never retried) |
| **Commands** | `CommandExecutor` (1,464) + `CommandPoller` + `CommandDedupStore` (66) + `DurableCommandStore` (721) | `CommandExecutor` **ported** (its 16-type allowlist + per-type invariants are hard-won) + a **new `CommandJournal`** (durable in-flight record: `outcome_unknown` on crash, restart-marker evidence for `restart_application`) driven by `CloudLink` |
| **Pairing** | `MagicLinkPairingService` + `LinkingService` registration paths | **`PairingService`** — ticket (QR / URI) + pasted-token (§15c, live-validated) + local unpair |
| **Job mapping** | duplicated in `HttpPrintShopBackend.MapToRecord` AND `SocketIoRealtimeClient.MapDtoToRecord` | **`JobMapping`** — the ONE wire→domain mapping (v1.2 task-aware: task fields preferred, task-PDF sha when using `taskDownloadUrl`) |
| **UI** | 17 views + 17 viewmodels, 6 theme dictionaries, tray + notification center, `App.xaml.cs` = 1,759 lines | **5 lean pages** (Link, Status, Queue, Printers, Settings), a fresh shell (top bar + state pill + nav rail + status strip), `Tokens.xaml` + Light + Dark, new `ThemeService` (OS-following incl. dark title bar), new `TrayIcon` (menu, balloons, close-to-tray), lean composition root (~230 lines) |
| **DI** | `InfrastructureModule` wiring the five-class sprawl | rewritten for the new stack (one client, one realtime channel, one link) |

## 2. Ported from the previous generation (proven, kept with surgery)

- The **print engine**: `JobProcessor` (with the full claim→lease→submit→
  confirm→report chain and every guard), `JobLeaseRenewer`, `RawGdiPrinter`
  (PR #6 GDI+ clone fix), `SumatraPdfPrinter` (PR #6 process-tree kill +
  `SpoolerOutcomeUncertainException`), `CompositePdfRenderer` (PR #6 no
  fallback on caller cancellation), `WindowsPrinterService` (PR #6 honest
  3-state test print), `SpoolerChangeWatcher`, `SpoolerOutcomeTracker`,
  `PrinterSyncService`, `PdfDocumentInspector`, `TestPagePdf`.
- The **durable queue**: `SqliteJobQueue` + `DatabaseRecovery` +
  `SqliteConnectionPragmas` + `SqlCipherInitializer` + `QueueKeyStore` —
  untouched (the data layer is not where the bugs were).
- **Storage**: `DeviceTokenStore` (DPAPI), `LocalStorageLayout` (all
  migration tiers), `DevicePairingMetadataStore`, `LocalSettingsStore`,
  `FileRetentionManager`.
- **CommandExecutor** (with surgery: `IPrintShopBackend`→`ICloudClient`, the
  SyncEngine/realtime hooks re-pointed — see §3).
- `DiagnosticsService` (minus the shop-store observability — honest
  "not applicable" now), `GitHubUpdateService`, `AutoStartService` (PR #6),
  `SingleInstance`, `UriActivator`, `AppVersion`, the token redactors.
- The surviving invariant test suites (adapted to `ICloudClient`): processor
  idempotency, pause/resume, spooler outcome tracking, SQLite/SQLCipher,
  corruption recovery, migration, path isolation, runtime security,
  sanitizer + ticket validation, lease/MSI workflow pieces.

## 3. Removed (and why)

- **`PrintShopCompanion.Backend`** — the in-repo mock server. The production
  contract lives in the SaaS; a divergent mock invites exactly the drift it
  caused historically.
- **`PrintShopCompanion.Worker`** — the duplicate headless host. One app, one
  mode; the MSI no longer ships a service registration (WorkerFeature /
  WorkerComponents removed from WiX and both workflows).
- **`tools/PrintEXE.QueueHarness`** — dev tooling, gone with its subject.
- **The shop-data sync stack** — `SyncEngine`, `SqlitePendingOpsQueue`,
  `ShopDataStore`, `HttpShopBackend` (903 lines), the shopkeeper session
  login (`AuthSessionState` keeps only the device-credential state).
  This build is a paired print agent; the dashboard web app owns the
  shopkeeper UX. `restart_sync` is now an **explicit no-op success** with a
  result note (honest, visible).
- **The notification center** (7 files) — folded into `CloudLink` events +
  the Status activity feed + tray balloons.
- **13 legacy pages/VMs** (Overview, Orders, OrderDetails, CloudQueue,
  SyncCenter, Devices, Notifications, Help, Diagnostics, Login, Setup,
  DeviceLink, Dashboard) and the 6-dictionary theme sprawl.
- **Dead DTOs**: `Shared/Dto/PrintShopDto.cs` (1,419 lines) + `LegacyDto.cs`;
  `WebUiCatalog`; the old `Converters`.
- **Tests for deleted subjects**, including the fake-ASP.NET-server harness
  (`FakePrintelyxBackend` + `AgentContractTests` + `PrinterSyncContractTests`,
  8 DTO types) — the largest real loss in this rebuild; the SaaS-side
  contract tests + the ported client unit invariants (sanitizer, download
  validation, §14 retry) cover the wire surface. `ContractArtifactTests` /
  `ContractFixtureTests` (DTO pinning) went with the old DTOs.

## 4. Fixed (the "fix the Windows app" ask)

Every item of the reliability backlog is in this build:

1. PR #6 A–H fully absorbed (GDI+ stream lifetime, Sumatra tree-kill,
   double-print guards, honest test print, lease renewal, honest autostart,
   shutdown safety, MSI release asset) — commit 1 of this series.
2. The v1.0.0 **messy-paste pairing fix** (mid-string newline in a 64-hex
   code) — re-implemented in `CloudClient` + covered by the ported
   `PairingSecretSanitizerTests`.
3. **`ValidateDownloadUrl`** (hostile file/ftp/smb presigned URLs) and
   SHA-256 refusal — ported into `CloudClient.DownloadPdfAsync`.
4. **`AUTH_CONFIGURATION_ERROR`** fast-fail — ported into the §14 core.
5. The **v0.7.3 DI incident class** — new composition gates resolve the
   concrete queue type, the full connection stack and the processor pair.
6. `restart_application` now reports success only when the restarted
   process is its own evidence (restart-marker journal) — previously the
   crash path could never report honestly.

## 5. Known limitations (honest)

- The windows-TFM test legs (WPF/GDI/spooler integration) execute only on
  the Windows CI runner; the neutral TFM is what runs on Linux dev hosts.
- DPAPI persistence degrades (loudly, in-memory-only) on non-Windows hosts —
  by design, for test hosts.
- Printer-config application (`apply_printer_settings`) acknowledges with
  the revision loop but does not mutate Windows driver defaults — same as
  the previous generation.
- Hardware verification (real printers, real pairing on a shop PC) is
  pending exactly as before; CI smoke-installs the MSI on every push.
