# PRINTEX CLOUD CONTRACT MATRIX

Wire-contract conformance matrix: every cloud surface the v1.2.0 client
touches, verified against the SaaS source (`src/lib/contracts/companion.ts`
v1.3 + route files) and the byte-identical artifact
`docs/contracts/companion-v1.schema.json` (CI-enforced both sides).

## Agent surface (device token)

| Contract | Client call | Sync requirement | Status |
|---|---|---|---|
| `POST /companion/pair` (single-use ticket, 5-min TTL) | `PairWithTicketAsync` | pairing + revocation test | ✅ CI + artifact tests |
| `POST /agents/token` (device→JWT) | `ExchangeDeviceTokenForJwtAsync` | realtime auth | ✅ |
| `POST /agents/heartbeat` (90s staleness) | `HeartbeatAsync` (15s cadence) | heartbeat | ✅ |
| `GET /agents/jobs/pending` (v1.2 task-aware; failedJobs dead) | `FetchPendingJobsAsync` | dispatch + reconciliation | ✅ (task fields + failedJobs handled both paths since the B-1 fix) |
| `POST /agents/jobs/{id}/status` (applied/skipped/duplicate) | `ReportJobStatusAsync` | completion + failure; first-wins claim | ✅ all three response arms |
| `POST /agents/jobs/{id}/received` (gates cloud cleanup) | `MarkJobReceivedAsync` | durable receipt | ✅ |
| `GET/POST /companion/commands` (16 types; printerConfig piggyback) | Poller/Executor | command lifecycle; dedup by (commandId) | ✅ v1.1 |
| `POST /agents/config/ack` (revisioned, idempotent) | `ReportConfigAckAsync` | printer desired-config loop | ✅ v1.1 |
| `POST /companion/token/rotate` (10-min overlap) | `RotateDeviceTokenAsync` | credential rotation | ✅ |
| `GET /companion/shop-snapshot` (full + cursor delta) | `GetShopSnapshotAsync` | reconciliation after reconnect | ✅ |
| `POST /shop/printers/sync` | `SyncPrintersAsync` | capability inventory | ✅ |
| `GET /sync/{pull,push,status}` | Sync trio | reserved (snapshot + outbox in use) | ✅ implemented, deliberately unused |

## Shopkeeper surface (JWT)

| Contract | Client call | Status |
|---|---|---|
| `auth/login` / `auth/refresh` / `auth/logout` | LoginAsync / single-flight Refresh / SignOut | ✅ |
| `GET /shop/queue` (composite order) | `GetCloudQueueAsync` | ✅ v1.1 |
| `POST /shop/queue/{taskId}/action` (hold/release/priority/reprint/toTop) | `QueueActionAsync` — server-confirmed, re-fetch after every action | ✅ |
| `POST /shop/queue/reorder` | `ReorderQueueAsync` | ✅ |
| `POST /shops/me/jobs/{jobId}/resolve` (needs_review/uncertain only; 409 race) | `ResolveJobAsync` + typed `JobNotInReviewException` | ✅ |
| `GET /shops/me/jobs` (12 statuses; attempts/lastError/device) | `ListJobsAsync` (queue enrichment join) | ✅ |
| `GET/PATCH/DELETE /shops/me/devices…` + rotate-token | fleet client | ✅ |

## Realtime (Socket.IO, 29 server events)

Full catalog subscribed (CI-enforced `SocketEventCatalogTests`); queue-v2
envelope `{shopId, queueVersion, event, payload, ts}` reconciliation on
version gap; HTTP poll fallback 2s/15s. **Rest + realtime are
complementary, never exclusive**: every push-driven UI refetches from REST
on events and on reconnect — realtime is a hint, REST is the truth.

## Job lifecycle (12 cloud statuses + local execution states)

`queued → assigned → dispatched → received → printing → spooled →
completed/printed/uncertain/failed/cancelled/needs_review`, mapped to the
local Pending→…→ReportedPrinted pipeline; uncertain outcomes park with
operator resolution — never auto-retried (duplicate-print guarantee).
