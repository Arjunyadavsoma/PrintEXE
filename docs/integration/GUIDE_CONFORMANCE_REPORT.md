# PrintEXE × PRINTELYX — Guide Conformance Report (mismatch audit)

**Date:** 2026-11-29 · **Audited commit:** `cba32f3` (main) · **Guide:** `PRINTELYX-PRINTEXE-TECHNICAL-INTEGRATION-GUIDE.md` v1.0, source revision `2e18ca8` (printshop-saas)

> Method: every §12 Compatibility Matrix row was re-verified against the actual
> PrintEXE source (not against its HONEST-STATUS claims). Live probes were run
> against both candidate base URLs. This report was written and committed BEFORE
> any conformance code changes; the fixes that follow it are listed in §3.

## 1. Mismatches found (PrintEXE side — the §12 matrix overstated three rows)

### M-1 · CRITICAL — `POST /shop/printers/sync` is NOT implemented

§12 claims "Printer sync | Implemented | ✅". False at `cba32f3`:
`printers/sync` has **zero occurrences** anywhere in `src/` or `tests/`, and the
path kinds `WINDOWS_QUEUE` / `LAN_IPP` / `RAW9100` appear nowhere. The
`refresh_printers` command only re-enumerates locally and pushes the selected
printer's *name* via heartbeat (`CommandExecutor.RefreshPrintersAsync`).

Why it matters (guide §4.4): "This data drives the dispatcher gate — a job whose
printer has no `WINDOWS_QUEUE` path from an online+enabled PC agent is NOT
dispatched to `/agents/jobs/pending`." **A paired PrintEXE that never syncs
printers will never receive print jobs**, while shop-snapshot data (orders,
analytics) still works — exactly the "logged in but nothing is syncing" symptom.

### M-2 · HIGH — status reports lack the `attempt` idempotency key

§6.5: body is `{status, lastError?, printerName?, attempt?, ippJobId?, detail?}`;
`attempt` (int ≥ 1, per job per status, 24 h server cache) makes crash-retried
reports safe. `ReportJobStatusAsync` (HttpPrintShopBackend.cs:621) sends only
`{status, printerName, lastError}`. §12's "Status reporting (+ attempt
idempotency) | Implemented | ✅" is false on the attempt half. Retried reports
after a crash can re-apply transitions (e.g. `failed` → `attempts+1` again).

### M-3 · HIGH — re-polled jobs never refresh the presigned URL (900 s TTL)

§8.2: "a fresh URL is generated each poll. Never cache URLs beyond TTL." The
2 s poll fallback and the Socket.IO dispatch both feed
`SqliteJobQueue.EnqueueAsync`, whose SQL is `ON CONFLICT(job_id) DO NOTHING`
(SqliteJobQueue.cs:127) — the stored `pdf_url`/`pdf_sha256` stay frozen at the
first sighting. A job that sits locally > 15 min (offline period, long queue,
crash-restart) downloads a 403-expired URL, fails non-permanently, retries the
**same stale URL** 5 times, and gets failed locally even though every poll
carries a fresh URL.

## 2. Verified conformant (no action) — evidence rows

| Contract | Evidence at `cba32f3` |
|---|---|
| Base URL | `printelyx.cc.cd` everywhere (App/Worker appsettings `Backend`+`PrintShop`, `SocketIoUrl` default). Zero `vercel` refs in source. Live probes 2026-11-29: `printelyx.cc.cd` → 200 `/api/v1/health` + `/api/v1/ready` (db+storage healthy); `printshop-saas-three.vercel.app` → also 200 (same deployment, no redirect). Canonical stays `printelyx.cc.cd` per SaaS `APP_BASE_URL`. **§12's ⚠️ row is already resolved; no change made.** |
| Pairing (pair, deep link, DPAPI) | `companion/pair` implemented; `MagicLinkPairingService` handles `printshop://pair` tickets; token persisted DPAPI-protected |
| Token rotation | `companion/token/rotate` implemented + tested (10-min overlap) |
| Heartbeat | 15 s default (`BackendOptions.HeartbeatInterval`), any-auth presence refresh |
| Pending pull | `agents/jobs/pending` implemented; 2 s poll fallback always runs (SocketIoRealtimeClient.cs:417) + Socket.IO; ≤10/req |
| Claim race | `skipped:true` → move on (JobProcessor.cs:436); cross-session "still printing" → honest `OutcomeUnknown` (JobProcessor.cs:459) |
| Receipt | `agents/jobs/{id}/received` with bare 64-hex checksum (prefix stripped, HttpPrintShopBackend.cs:976-983) + `fileSize`; idempotent |
| Commands | 7 types; `outcome_unknown` terminal; dedupe store; 3 s poll |
| Realtime auth | `POST /agents/token` JWT exchange (device token never sent to the socket) |
| Dispatch safety | Claim-before-print; shop-mismatch defense (D-12) on both dispatch and poll paths; queue dedupes by `job_id` |
| pdfSha256 | Verified during download; mismatch → delete + throw (no print); trust-on-first-use when null via receipt checksum |
| PDF magic | `PdfDocumentInspector` (D-04) refuses non-`%PDF-` before claim |
| needs_review | Uncertain + recovered jobs → `needs_review`, never auto-reprint (JobProcessor.cs:443/542); preserved |
| Secure behaviors | DPAPI token, SQLCipher queue, crash-safe replay, UncertainSpooled/OutcomeUnknown states, DeviceTokenRedactor — all intact |
| Mobile-only routes | `claim`/`lease/renew`/`release`/`pullback` are NOT called anywhere (PC agent) ✓ |
| §13 endpoints | None of the 8 missing SaaS capabilities are called from PrintEXE ✓ |

## 3. Fixes implemented after this report (app side, verified contracts only)

1. **printers/sync** (fixes M-1): new `PrinterInventoryEntry`/`PrinterPathReport`
   models, pure `PrinterInventoryMapper` from `WindowsPrinterService` discovery
   (real `PrintCapabilities` → supportsColor/supportsDuplex/paperSizes),
   `IPrintShopBackend.SyncPrintersAsync` + HTTP implementation with the exact
   §4.4 JSON shape, `PrinterSyncService` (startup + `refresh_printers` command +
   `SpoolerChangeWatcher.PrintersChanged`), ≤50 printers, 1..200 name bounds.
2. **attempt key** (fixes M-2): `ReportJobStatusAsync` gains `int? attempt`;
   JobProcessor sends the persisted per-job attempt counter at all 6 report
   sites → crash-replays reuse the same key and the server de-duplicates.
3. **fresh-URL upsert** (fixes M-3): `EnqueueAsync` conflict clause now updates
   `pdf_url`/`pdf_sha256`/metadata for rows still `Pending` (never mid-print),
   so every 2 s poll refreshes TTL-bound URLs per §8.2.

**For the Printelyx team (SaaS side, per §13 — not worked around):** P1
task-aware PC payload; P1 wire `checkLeaseExpiry()`; P2 printer-status endpoint;
P2 `job.cancel` channel; P2 `duplexEdge` plumbing; P3 `prevTokenHash` clear;
P3 upload size reconciliation; P3 contract-schema regeneration (pdfSha256 +
failedJobs typing). PrintEXE prints file-level values as given (§10.3) and
defaults to long-edge duplex until a task-aware payload exists.
