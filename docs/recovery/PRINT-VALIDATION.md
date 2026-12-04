# PRINTELYX Recovery — PRINT VALIDATION (PrintEXE)

> STATUS: **BLOCKED — NO PHYSICAL HARDWARE IN THIS ENVIRONMENT.**
> Per the mission rules this phase is marked BLOCKED, not PASSED. No physical
> printer test is claimed.

## What was verified WITHOUT hardware (2026-12-04)

Architecture-level verification of the print-job lifecycle (see SaaS
REMEDIATION R-004/X-005 and the code audit notes):

- Job dispatch is payment-gated: print tasks are built on the `paid → queued`
  order transition (state-machine asserted); PRINT_THEN_PAY shops is an
  explicit configuration.
- `/api/v1/agents/jobs/pending` is device-token-authed; download URLs are
  presigned-scoped (900s); server-side SHA-256 (`pdfSha256`/`taskPdfSha256`)
  accompanies every job for pre-print verification.
- Queue durability: SQLCipher-encrypted local queue; `DatabaseRecoveryState`
  shared by queue/processor/diagnostics; `RecoverInterruptedAsync` never
  re-executes `executing` rows (→ outcome_unknown, re-reported);
  spooler-accepted vs confirmed-output distinguished (`OutcomeUnknown`
  semantics preserved end-to-end).
- Cloud gating: acquisition/command/heartbeat stop on rejection/revocation
  (circuit breakers), local queue recovery preserved.

## REQUIRED evidence for PASSED (next engineer, on a shop Windows PC)

1. Pair the device (explicit Link) — record agent id + heartbeat timestamp.
2. Printer discovery lists the REAL local printers (record names).
3. Dispatch a PAID test order for a 1-page B&W document.
4. Record: download checksum verification log line, queue entry, spooler
   job id, physical paper output, completion status reported to SaaS,
   customer-facing order status transition to `ready`.
5. Negative tests: printer-offline job → accurate failed/uncertain status;
   `outcome_unknown` NOT auto-reprinted.
6. Capture screenshots/logs into this file.
