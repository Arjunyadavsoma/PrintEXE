# PRINTELYX Unified Shopkeeper Ecosystem — Windows-Side Program Index

**Program:** one unified shop-management and printing ecosystem — Windows
PrintEXE as the complete shopkeeper desktop application and local physical
printing engine, the website and Android app as synchronized shopkeeper
clients, the SaaS backend as the shared source of truth.

**This repo (PrintEXE):** branch `feat/unified-device-control` ·
[PR #5](https://github.com/Arjunyadavsoma/PrintEXE/pull/5) (draft, not for
merge until release gates + explicit authorization).

**Canonical program documentation** lives in the SaaS repo
(`Arjunyadavsoma/printshop-saas`, same branch):
[`docs/unified-platform/`](https://github.com/Arjunyadavsoma/printshop-saas/tree/feat/unified-device-control/docs/unified-platform)
— `BASELINE-AUDIT.md` (verified SHAs/PRs/CI + defect ledger D-1…D-11),
`FEATURE-GAP-MATRIX.md` (per-feature classification), and
`IMPLEMENTATION-ROADMAP.md` (milestones M2–M10). This file maps the Windows
side.

**Predecessor programs (delivered):** Device Linking (merged, PR #4) and
Unified Multi-Device Control (in review, PR #5) — see
[`docs/device-control/README.md`](../device-control/README.md).

---

## Milestone status (Windows side)

| Milestone | Scope | Status |
|---|---|---|
| M0 Device Linking | account login → explicit device link, DPAPI credentials, 13-state machine | **Merged** (PR #4, 2026-12-01) |
| M1 Unified Device Control | 23-type CommandExecutor, CloudWorkGate, delta sync, credential consolidation | **In review** (this PR) |
| M2 Notifications | `NotificationsView`/`ViewModel` + `GetNotificationsAsync` device surface + conservative toasts | **In this PR** |
| M4 Devices | `DevicesView`/`ViewModel` + `GetShopDevicesAsync` surface + self-actions (reconnect, sync now) | **In this PR** |
| M4 Dashboard enrichment | Overview (the live landing dashboard) gains unread-alerts + device-fleet KPI cards via the companion surfaces | **In this PR** |
| M5 Shopkeeper modules | Customers (store-derived), Reports (daily reconciliation, plan-gated), Pricing (active rules + addons, read-only) — **in this PR**; Account + Shop settings remain | Partial — remaining: Account & permissions, Shop settings |

## Code locations (this repo)

- **Notifications screen** — `src/PrintShopCompanion.App/Views/NotificationsView.xaml`
  + `ViewModels/NotificationsViewModel.cs`; backend method
  `HttpPrintShopBackend.GetNotificationsAsync` (`GET /api/v1/companion/notifications`,
  SaaS route added in printshop-saas PR #24). Read-only by contract: read
  state is shopkeeper-owned (cleared on the web for the whole shop).
- **Devices screen** — `src/PrintShopCompanion.App/Views/DevicesView.xaml`
  + `ViewModels/DevicesViewModel.cs`; backend method
  `HttpPrintShopBackend.GetShopDevicesAsync` (`GET /api/v1/companion/devices`).
  This PC identified by the server-assigned agent id; sibling devices are
  display-only (management stays on the web dashboard — the view says so).
  Self-actions reuse the REAL restart-class behaviors: cloud reconnect via
  `RemoteControlHooks.RestartCloudConnection` (Socket.IO ForceReconnect),
  sync via `PrinterSyncService.SyncNowAsync`.
- **Contract** — `Core/Contracts/IPrintShopBackend.cs` (default interface
  methods, ADR-10 pattern, so existing test fakes keep compiling);
  `Core/Models/CompanionSurfaces.cs` (`DeviceNotification` with the shared
  `Describe()` builder, `ShopDeviceEntry`).
- **Tests** — `tests/PrintShopCompanion.Infrastructure.Tests/CompanionSurfacesHttpContractTests.cs`
  (wire-contract: mapping, unread derivation, revocation → 401
  `DeviceTokenRejectedException`, disabled → 403 `DeviceDisabledException`,
  `Describe()` safety on garbage payloads) + `FakeLinkServer.cs` extended
  with the two companion endpoints.

## Defect ledger (Windows-relevant, from the Phase 0 audit)

| ID | Finding | Status |
|---|---|---|
| D-5 | Dashboard is scaffold-grade (local queue counts only) | **Closed in this PR for the LIVE dashboard** — Overview (the landing page) already mirrors the web KPIs via the store and now also shows unread alerts + the device fleet. Note: `DashboardView`/`ViewModel` turned out to be an orphaned scaffold (not registered in DI or navigation) — a separate cleanup decision, not enriched |
| D-6 | Missing views: Customers, Pricing, Reports, in-app Notifications, Account, Shop settings | **Notifications, Devices, Customers, Reports, Pricing closed in this PR**; Account & permissions + Shop settings remain (M5 follow-up) |
| D-7 | Updater asset-name question (`PrintShopCompanion-portable.zip` vs `PrintEXE-vX.Y.Z-win-x64.zip`) | **Verified NOT a defect** — CI creates a byte-identical portable copy and the release job refuses to publish without it (checked `build-windows.yml` release job, this branch) |
| D-8 | `Directory.Build.props` stale "0.4.3" comment beside the 1.0.2 fallback | **Fixed in this PR** |

## Verification standard

No .NET SDK exists in the development sandbox — the branch's GitHub Actions
run (build + tests per TFM + real-WPF smoke + UIA probe + XAML audit) is the
compile and test evidence for every Windows change, cited by run/job id.
Physical-print and real-Windows validation remain owner-gated and are
recorded separately from CI.
