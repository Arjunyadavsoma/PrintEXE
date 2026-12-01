# Phase 0 — Baseline: Authenticated Device Linking (PrintEXE side)

**Date:** 2026-12-01 · **PrintEXE HEAD:** `9b514f2691765e037ba3f7031b152927fbccee14` (`main`, clean, `windows-build` + `msi-validation` green) · **SaaS HEAD:** `ee13199c8a83381777a5a7686b180cfda140a9a2`

> **Canonical cross-repo baseline:** `printshop-saas/docs/device-linking/PHASE-0-BASELINE.md`. This file carries the PrintEXE-relevant subset so this repository's device-linking doc set is self-contained.

## 1. What this redesign changes in PrintEXE

The shopkeeper signs into PrintEXE with the **same account email and password used on Printelyx**, then explicitly links this PC to their shop from a dedicated **Device Link** section. No pairing-code copy-paste in the normal journey; no manual token handling.

## 2. Verified current state (source-inspected)

### 2.1 Login (`src/PrintShopCompanion.App/ViewModels/LoginViewModel.cs`)
- Path 1 (today's default): pairing-ticket paste → `POST /api/v1/companion/pair` (ticket minted on the website).
- Path 2 (legacy): paste device token.
- Path 3 (labeled "legacy, NOT recommended"): email + password → `HttpShopBackend.LoginAsync` → `POST /api/v1/auth/login`.
- **Redesign inverts this order.** Email/password becomes the primary journey; ticket/token paste becomes an explicitly-labeled recovery path. Cross-field classification helpers (`PairingInputClassifier`, `PairingSecretSanitizer`) already exist.

### 2.2 Credentials (`src/PrintShopCompanion.Infrastructure/Storage/DeviceTokenStore.cs`)
- DPAPI `CurrentUser`, `%LocalAppData%\PrintShop\Companion\Security\device.dat`; atomic write with `.bak` + round-trip verify; v0.4.7→v0.5 path migration.
- `StoredCredentials { Session, DeviceToken }` — two independent fields, merge-on-save semantics (a session save never wipes the device token and vice versa).

### 2.3 Backend clients
- `HttpShopBackend.LoginAsync` (:83) — account login.
- `HttpShopBackend.RefreshAsync` (:108) — **single-flight** refresh (incident fix `e4c3456`).
- **`HttpShopBackend.RegisterDeviceAsync(machineName, os, version)` — account-authed `/api/v1/agents/register` client already exists** (currently used only by the auto-repair path). It becomes the engine of the explicit "Link this device" action.
- `HttpPrintShopBackend.PairWithDeviceTokenAsync` / `PairWithTicketAsync` / `RestoreAsync` (+`LastRestoreWasAuthRejection`), typed `DeviceTokenRejectedException`.
- `DeviceSlotRecovery.DisableOfflineRowsAsync` — disables offline device rows (used by auto-repair).

### 2.4 Startup (`src/PrintShopCompanion.App/App.xaml.cs:321–458`)
Restore device token → restore session → **auto-repair re-pair on confirmed 401** (`TryAutoRepairPairingAsync`, :1110 — disables stale/offline rows, possibly ALL offline rows on entitlement retry, then registers a fresh device) → navigate → local pipeline → cloud services only when paired. Mid-session 401 circuit breaker present.

**Auto-repair is retired as a silent behavior** by this redesign (it mints replacement devices and disables other rows without an explicit user decision). The same primitives become the explicit, confirmation-guarded "Link this device" flow.

### 2.5 Views / navigation
Views: Login, Setup (website-centric 3-step wizard), Overview, Orders, OrderDetails, PrintQueue, Printers, Settings, SyncCenter, Diagnostics, Dashboard. **No Device Link view exists.**

## 3. Gaps to close (PrintEXE side)

| # | Gap | Phase |
|---|---|---|
| G-4 | Login journey inverted (ticket-paste is default; email/password "legacy") | 3 |
| G-5 | No Device Link page (States A–E), no link-status surface, no Link/Unlink/Reconnect actions | 3 |
| G-6 | Silent auto-repair must become explicit, user-confirmed linking | 3/4 |
| G-7 | No explicit auth state machine (`SignedOut … NetworkUnavailable`) — implicit booleans in `App.xaml.cs` today | 4 |
| G-8 | Sign-out preserves device credential; unlink revokes server-side FIRST then clears local — not surfaced in UI today | 3/4 |

## 4. Incident context (2026-12-01)

Full classification in the SaaS baseline (§5): RC1 refresh-replay guard (serverless, fixed `56fdd95`), RC2 device-token row mismatch (unknown for the affected device — needs authorized production DB read), RC3 single-flight (fixed `e4c3456`), RC4 P/Invoke (fixed `6832701`), RC5 sync semantics + diagnostics DI (fixed `46fdab3`/`a01d395`). PrintEXE client behavior on rejection was already correct; what it lacked was a working session to recover with, and an explicit linking UX.

## 5. Constraints honored

- Local queue, uncertain execution records, printer configuration, and valid credentials are never deleted by this work.
- No plaintext secrets in logs/UI/diagnostics (`DeviceTokenRedactor` already enforced; new UI follows).
- Account session and device credential lifecycles stay independent (refresh failure ≠ unlink; device rejection ≠ sign-out).
