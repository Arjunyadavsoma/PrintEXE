# PRINTEX IMPLEMENTATION AUDIT

Phase 0 deliverable — dual-repository audit against the **latest Printelyx SaaS
working model** (`printelyx.cc.cd`, companion contract v1.3, verified end-to-end
2026-12-08 per `docs/printex-working-model.md` in the SaaS repo).

Audit date: 2026-12-09 · Audited HEAD: `54d669d` (PrintEXE) · Contract source:
`src/lib/contracts/companion.ts` v1.3 (SaaS), `src/lib/commands/catalogue.ts`
(16-type command catalogue).

---

## 1. Existing functionality (verified by inspection)

| Capability | State | Evidence |
|---|---|---|
| Gen-2 single-use ticket pairing | ✅ complete | `PairWithTicketAsync` → `POST /api/v1/companion/pair` (HttpPrintShopBackend.cs:222) |
| Shopkeeper JWT login / single-flight refresh | ✅ complete | `HttpShopBackend.LoginAsync/RefreshAsync`, `AuthSessionState` process-wide singleton |
| Device-token agent surface (heartbeat, pending jobs, status, received receipts, token↔JWT exchange, token rotation, shop-snapshot w/ cursor, printers sync, sync trio, agents/me, revoke) | ✅ complete | HttpPrintShopBackend.cs (1,764 lines); v1.2 task-aware fields (`task`, `taskDownloadUrl`, `taskPdfSha256`) + `failedJobs` handled on the HTTP path |
| Secure download: streaming, 100 MB cap, traversal-safe ids, SHA-256 verify before atomic rename | ✅ complete | `DownloadPdfAsync` (HttpPrintShopBackend.cs:848) |
| SQLCipher encrypted local queue + classified recovery + circuit breaker | ✅ complete | `SqliteJobQueue`, `DatabaseRecovery`, corruption quarantine + JSONL journal |
| Duplicate-print protection (execution checkpoints, uncertain→needs_review, operator resolution, never auto-retry) | ✅ complete | `JobProcessor`, `SpoolerOutcomeTracker`, `MarkResolvedByOperatorAsync` |
| Command stack: 7 core types + durable 8-step state machine + dedup + expiry + outcome_unknown | ✅ complete | `CommandExecutor`/`CommandPoller`/`DurableCommandStore` |
| Realtime: connect, `auth` JWT handshake, capped backoff+jitter, HTTP fallback poller | ✅ partial (8/29 events) | `SocketIoRealtimeClient` |
| Printer stack: Windows discovery, SumatraPDF renderer, GDI fallback, spooler watcher, inventory sync | ✅ complete | `WindowsPrinterService`, `SumatraPdfPrinter`, `SpoolerChangeWatcher`, `PrinterSyncService` |
| Sync engine (15 s loop, pending-ops outbox, device snapshot mode) | ✅ complete | `SyncEngine` + `SqlitePendingOpsQueue` |
| Auto-update from GitHub Releases | ✅ complete | `GitHubUpdateService` |
| MSI installer + Windows CI (build + tests + MSI validation on push) | ✅ complete | `installer/`, `.github/workflows/build-windows.yml`, `msi-validation.yml` |
| WPF shell: 7-item sidebar, Login, DeviceLink (states A–E), OrderDetails, live Overview/Orders/SyncCenter | ✅ partial | see §5 |

## 2. Missing functionality (the implementation backlog)

1. **Realtime event coverage (21 of 29 server events unsubscribed)** — the
   client handles only `auth-ok/auth-error`, `device.kicked`, `job.dispatch`,
   `agent.revoked`, `device.command.issued`, `device.revoked`, `sync.pushed`.
   Missing the entire queue-v2 family (`queue.updated`, `task.claimed/released/
   priority.changed/held/status`), `printer.status`, `agent.status`,
   `job.printing/completed/failed/needs_review`, `order.new/paid/ready/cancelled`,
   `agent.heartbeat`, `delivery.received`, `device.disabled/enabled/token_rotated`.
2. **Cloud queue operations — no client exists.** `GET /api/v1/shop/queue`,
   `POST /api/v1/shop/queue/[taskId]/action` (hold/release/priority/reprint/toTop),
   `POST /api/v1/shop/queue/reorder`, `POST /api/v1/shops/me/jobs/[jobId]/resolve`,
   `GET /api/v1/shops/me/jobs` have zero callers. Operator resolution and
   hold/release are **local-only** today (silent divergence risk with the cloud
   board; the local queue is not the shop queue).
3. **9 of 16 command types unhandled** — `rename_device`, `rename_printer`,
   `set_default_printer`, `enable_printer`, `disable_printer`,
   `apply_printer_settings`, `restart_sync`, `refresh_cloud_connection`,
   `restart_application` are rejected as "unmapped" (the SaaS issues them from
   the dashboard/console). The desired-config acknowledgement route
   `POST /api/v1/agents/config/ack` has no caller.
4. **Shell UI gaps**: no top bar (shop name / connection / agent / notification /
   sync / profile), no persistent status area (cloud connectivity, agent
   running/stopped, active printer, pending jobs, last sync). Sidebar is 7 of
   the required 11 items — missing **Print Jobs**, **Devices**, **Notifications**,
   **Help & Support**.
5. **NotificationService is dead code** — not registered in DI, no callers, no
   dedup/throttle, severity icon never passed to the tray balloon.
6. **Settings page is largely decorative** — checkboxes unbound, `SaveCommand`
   and `RevokeDeviceCommand` never wired in XAML.
7. **Brand palette non-compliance** — brief mandates steel-blue `#334E68` +
   violet accent `#5B4BC4`; the app ships the SKYLEARn web palette `#1D4ED8`.
8. **Contract artifact drift** — `docs/contracts/companion-v1.schema.json`
   (7 command types, v1.2-era) vs the SaaS's current v1.3 artifact (16 types).
9. **Dark theme is partial** — theme dictionaries override only ~16 keys; the
   keys views actually bind (`BackgroundBrush`, `SurfaceBrush`, `TextPrimary*`,
   `BorderBrush`…) stay light in dark mode.
10. **Orphaned views** — `DashboardView`/`SetupView` (+ VMs) are not in DI and
    not navigable; `MainViewModel` is dead code; tray "Open Dashboard" falls
    through to Overview.

## 3. Broken functionality

| # | Defect | Impact | Fix (phase) |
|---|---|---|---|
| B-1 | `SocketIoRealtimeClient.MapDtoToRecord` (socket `job.dispatch` path) does not map the v1.2 task fields, unlike `HttpPrintShopBackend.MapToRecord` (HTTP path) | Push-dispatched planner tasks print with file-level settings, original `downloadUrl` and `pdfSha256` instead of the imposed task PDF | P3 |
| B-2 | Operator "Mark resolved / Reprint" on the queue page is local-only; no call to `POST /shops/me/jobs/{jobId}/resolve` | Cloud job stays `needs_review`/`uncertain` forever; web board and device disagree | P4 |
| B-3 | `TrayIconHost.ShowBalloon` computes a severity icon but drops it; `NotificationService` never fires | Users get no job-attention / connection notifications | P4 |
| B-4 | Settings toggles unbound → user changes never persist; Revoke device button absent | Dead UI, cannot revoke from the app | P4 |
| B-5 | SyncCenter button label restored to "↻ Sync Now" in code-behind vs "Sync now" in XAML (inconsistent casing flash) | Cosmetic | P4 |
| B-6 | Queue page empty-state/actions operate on the device-local queue while the operator believes they are managing the shop queue | Wrong mental model — the #1 operational screen per the brief | P3/P4 |

## 4. Cloud integration gaps (contract matrix)

| SaaS surface (v1.3) | PrintEXE today | Action |
|---|---|---|
| `GET /api/v1/shop/queue` (owner/staff JWT; composite order `isHeld ASC, priority DESC, position ASC, createdAt ASC`; 12-status set) | **No caller** | Add `IShopBackend.GetCloudQueueAsync` + queue page (P4) |
| `POST /api/v1/shop/queue/[taskId]/action` — hold (400 if printing), release, priority (0\|10), reprint (attempts+1, re-queue), toTop | **No caller** | Add + wire buttons with server confirmation (P4) |
| `POST /api/v1/shop/queue/reorder` — beforeId/afterId/toTop (no realtime fan-out) | **No caller** | Add (P4) |
| `POST /api/v1/shops/me/jobs/[jobId]/resolve` — needs_review+uncertain only; outcome completed\|failed; 10/60s rate limit; never requeues | **No caller** | Add + replace local-only resolution (P4) |
| `GET /api/v1/shops/me/jobs?status=` (12 statuses; attempts, lastError, device fields) | **No caller** | Add for Print Jobs page + queue enrichment (P4) |
| `GET /api/v1/shops/me/devices` (fleet w/ isEnabled), `[deviceId]` detail (health, printers, activeTasks, commands), PATCH (name/isEnabled), rotate-token | Only `shops/me/agents` (raw rows) + `SetDeviceEnabledAsync` | Add fleet page + methods (P4) |
| Queue-v2 realtime family — envelope `{shopId, queueVersion, event, payload, ts}`; reconcile on version gap | **Unsubscribed** | Subscribe + refetch on gap (P3) |
| `device.disabled/enabled/token_rotated`, `printer.status`, `agent.status`, `agent.heartbeat`, `order.*`, `job.*` lifecycle, `delivery.received` | **Unsubscribed** | Subscribe (P3) |
| Command catalogue: 16 types with strict per-type payload schemas (Phase C: rename_device `{name}`, rename_printer `{printerId,displayName}`, set_default_printer `{purpose:color|bw, printerId}`, enable/disable_printer `{printerId}`, apply_printer_settings `{printerId, settings≤16KB}`, restart_sync `{}`, refresh_cloud_connection `{}`, restart_application `{confirm:true}`) | 7 types only | Implement 9 handlers (P2) |
| `POST /api/v1/agents/config/ack` (printerId, ackRev, applied, error?) — desired/reported config revisioning | **No caller** | Add + apply flow (P2) |
| Command payload piggyback `payload.printerConfig = {systemName, desiredConfig, desiredConfigRev, configAckRev}` on printer-scoped commands | Not parsed | Parse + apply + ack (P2) |
| `restart_application` terminal-state caveat (accepted/executing then silence; expiry = unconfirmed; success signal = post-restart heartbeat) | n/a | Implement per caveat (P2) |

## 5. UI gaps

- Sidebar 7/11 items (missing Print Jobs, Devices, Notifications, Help & Support).
- No top bar; no persistent status area; `MainViewModel` (the intended shell VM)
  is dead code.
- Dark theme partial (surfaces/text stay light).
- Palette non-compliance (`#1D4ED8` vs required `#334E68` + `#5B4BC4`).
- No notification center; no notification preferences.
- No multi-device fleet UI (only this-device link/unlink).
- Orphaned Dashboard/Setup views; tray "Open Dashboard" misroutes.
- No Help & Support content.

## 6. Security gaps

| Check | State |
|---|---|
| Shop isolation on every call (server-enforced `shopId` scoping) | ✅ — device-token routes verify per-agent shop; JWT routes verify per-user shop |
| DPAPI credential storage; no plaintext tokens at rest | ✅ (`DeviceTokenStore`, `QueueKeyStore`) |
| Secret redaction in logs | ✅ (`DeviceTokenRedactor`, `PairingSecretSanitizer`) |
| Download integrity (SHA-256, size cap, traversal-safe ids) | ✅ |
| No arbitrary remote execution; allowlist-only commands | ✅ (will be re-verified after the 9 new handlers land) |
| Held-job / revoked-device protections | ✅ (`JobOwnershipValidator`, dispatcher gate, lease/ownership checks) |
| `restart_application` double-guard (`confirm:true` schema + distinct audit action) | Server-side ✅; **client must keep its own guard when implementing (P2)** |
| TLS default; `BypassTlsVerification` loudly warned | ✅ |

## 7. Test gaps

- No tests for: cloud queue action client, resolve client, fleet client,
  queue-v2 event mapping, the 9 new command handlers, config/ack flow,
  notification dedup, new viewmodels.
- Contract artifact test (`ContractArtifactTests`) currently passes against a
  **stale** artifact — must be refreshed against the v1.3 artifact and re-run.
- E2E on real Windows + real printer remains outstanding (see
  `NOT-VERIFIED.md`); Windows CI (build + unit/integration + MSI validation)
  is the only executable gate available from this Linux sandbox.

## 8. Implementation phases

| Phase | Scope | Acceptance |
|---|---|---|
| **P1** (this doc) | Audit + contract artifact sync | This file + refreshed `docs/contracts/companion-v1.schema.json` |
| **P2** | Command layer: 9 new handlers, config/ack, 16-type allowlist, payload piggyback parsing | New unit tests pass; unknown types still rejected; Windows CI green |
| **P3** | Realtime: subscribe to all 29 server events, queue-version reconciliation, B-1 socket task-field fix | `SocketDispatchMappingTests` extended; mapping parity HTTP vs socket |
| **P4** | Cloud queue + shop ops client + fleet client; Print Queue (cloud) page; Print Jobs (device) page rename; Devices fleet page; Notifications center + service wiring; Help & Support; Settings repair; shell top bar + persistent status area + 11-item sidebar; palette `#334E68`/`#5B4BC4`; dark-theme completion; orphan cleanup | All 11 nav items open real pages; every queue action server-confirmed; live updates without refresh |
| **P5** | Docs: ARCHITECTURE / CLOUD_CONTRACTS / SETUP / TROUBLESHOOTING / TEST_REPORT / RELEASE | Docs committed |
| **P6** | Windows CI verification loop (push → build + tests + MSI validation) + final report | CI green on `main` |

Phases must not be marked complete until their acceptance criteria pass.
