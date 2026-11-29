# Contract sync — 2026-11-29 (integration program Phase 1)

Regenerated machine artifact synced byte-identical from
`Arjunyadavsoma/printshop-saas` — see that repo's `src/lib/contracts/companion.ts`
(SSOT) and commit "feat(integration): Phase 1 contract truth alignment".

## What changed in the artifact (contractVersion stays 1.1 — additive + corrective)

- `printJob` now carries **`pdfSha256`** (64-hex or null) — matches the actual
  `GET /agents/jobs/pending` response (B-010) and our existing
  `PrintJobDto.PdfSha256`.
- **`failedJobs` corrected**: `{ jobId, fileId, code, message }` records
  (DOCUMENT_MISSING | JOB_INVALID | STORAGE_UNAVAILABLE) — the previous
  artifact mis-typed them as the print-job shape. Our `FailedJobDto` already
  modeled the real wire shape.
- `jobStatusResponse` now includes the **duplicate** shape
  `{ jobId, status, applied: false, idempotent: true, reason }` (the 24 h
  `(taskId, attempt, status)` idempotency guard) — our `JobStatusReport`
  deserializes it (Applied=false, Skipped=false, Reason carried).
- `heartbeatRequest` documents the additive v2 fields (`appVersion`,
  `platform`, `capabilities`, `agentName`, `printersOnline`) the route already
  accepts; `os` cap corrected 80→40; pair `deviceName` 255→120 (runtime zod).
- `jobStatusRequest` documents `attempt`, `ippJobId`, `detail`; `lastError`
  is optional-and-omitted (a literal JSON null is rejected — our client
  already omits nulls).
- `jobReceivedRequest` documents `deliveryAttemptId`, `transferId`,
  `fileSize`, `receivedAt`; `checksum` is optional 64-hex (we send bare hex).
- **11 real routes** added to the registry (mobile claim/lease/release/
  pullback, agents/register, agents/:id DELETE, shops/me/agents, shops/me/jobs,
  jobs/:jobId/resolve, devices/register, shop/printers/sync).
- Socket catalogue completed: server adds `order:new`, `order.cancelled` and
  the queue-v2 dashboard family (`queue.updated`, `task.*`, `printer.status`,
  `agent.status`); client adds `auth:order`, `ping`.

## New automated check

`tests/PrintShopCompanion.Infrastructure.Tests/ContractArtifactTests.cs` —
deserializes the artifact's example sets into our client DTOs and asserts the
three status-route shapes (applied / skipped / duplicate). Breaks in our
Windows CI the moment the SaaS regenerates the artifact with an incompatible
wire change.

## Phase 2 addendum (same day — device lifecycle events)

The artifact was regenerated once more with two additional socket events:
`device.disabled` and `device.enabled` (payload `{ agentId, deviceName,
isEnabled }`, published by `PATCH /api/v1/shops/me/devices/:id` when
`isEnabled` changes). The relay KICKS the disabled agent's socket and bars
re-authentication until `device.enabled`; PrintEXE stops all cloud activity
via its circuit breakers and auto-resumes when the device is re-enabled.

## Phase 6 addendum — contract v1.2 (task-aware payload)

`CONTRACT_VERSION` is now **1.2** (additive; the pair response's
`protocolVersion` stays 1). `printJob` gains three nullable fields:
`task` (truthful settings for planner-built tasks: kind/copies/colorMode/
paperSize/duplex/sheetCount/pagesPerSheet/setLabel/pageRange),
`taskDownloadUrl` (presigned imposed task PDF, 900 s) and `taskPdfSha256`.
Our client PREFERS `task` + `taskDownloadUrl` + `taskPdfSha256` and falls
back to the file-level fields otherwise; the integrity gate verifies the
bytes actually downloaded (task hash for the task PDF, original otherwise).
Also: SumatraPDF process deadline (killed → `SpoolerOutcomeUncertainException`
→ UncertainSpooled + needs_review, never a retryable failure), and
paper-id normalization ("a4" → "A4") so `paper=` tokens are never silently
ignored.
