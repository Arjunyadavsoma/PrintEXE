# PRINTELYX Release Audit — Phases 2 & 3 (v1.0.3 candidate)

> Generated 2026-12-05. Full security/correctness audit (Phase 2) and SaaS
> compatibility contract (Phase 3) for the release candidate on `main`.
> Audit evidence: file:line references against the tree at `e9504a7`.

## Phase 2 — Findings and dispositions

### Fixed in this pass (commit follows `e9504a7`)

| ID | Sev | Finding | Fix |
|---|---|---|---|
| A-1 | **P0** | `CompositePdfRenderer` caught `SpoolerOutcomeUncertainException` in its fallback chain → a Sumatra timeout (job possibly already in the spooler) fell through to a **GDI reprint of the same document** (double print on paper); the JobProcessor's uncertain-park path was unreachable in the default `sumatra → gdi` configuration | Composite rethrows the uncertain exception; never falls back past a possibly-partial submission; JobProcessor parks the job `UncertainSpooled`/`needs_review` |
| A-2 | **P1** | `_cloudConnectionStarted` was never reset → after revoke → Re-link the freshly paired device got NO heartbeat / Socket.IO / command-job polling (marked offline server-side ~30s later) until an app restart, while the UI showed it linked | `StartCloudConnectionAsync`'s already-wired branch now restarts the idempotent `StartCloudRuntimeAsync`; `OnPairingSucceededAsync` re-arms the credential breaker |
| A-3 | **P1** | `WindowsPrinterService.GetOutcomeAsync` called `PrintQueue.GetJob` without a guard — GetJob THROWS (does not return null) when the id is not in THAT queue, so on multi-queue machines the whole scan aborted and every successful print risked parking as `UncertainSpooled` | Per-queue try/catch: a queue that doesn't hold the job (or is briefly inaccessible) continues the scan; the tracker's honest `foundInQueue:false` classification stands |
| M1 | **P1** | `PairWithTicketAsync` serialized `"printerName": null` — the SaaS zod is `printerName: z.string().max(200).optional()` (NOT nullable) → **400 VALIDATION_ERROR; ticket pairing could never succeed** | Pair body now serialized with the null-omitting `JsonWrite` (same fix class as register + job-status) |
| M2 | **P1** | SaaS device-limit denial is 402 `QUOTA_EXCEEDED`; `LinkingService` keyed only on 403 `ENTITLEMENT_REQUIRED` → the `EntitlementRequired` outcome (state machine T8 slot-free UI) could never fire; denial surfaced as a generic failure | Both codes map to `EntitlementRequired` |
| M3 | **P2** | `MarkJobReceivedAsync` sent `receivedAt` as DateTimeOffset "O" (`+00:00` offset) — SaaS `z.string().datetime()` (offset:false) rejects → 400 silently swallowed → cloud PDF cleanup never scheduled | `receivedAt.UtcDateTime.ToString("O")` (trailing `Z`) |
| M4 | **P2** | Unsupported remote-command types were reported `failed` instead of the SaaS `rejected` status (its documented meaning) — dashboards showed execution errors for contract-level refusals | `CommandStatus.Rejected` added (reportable + terminal), executor returns it for allowlist misses; durable store + contract-config tests updated in lockstep |
| B-3 | **P2** | Command-poll 401s were swallowed at Debug — the App's credential-rejection breaker only fired via the heartbeat timer (~15s of bounded 401 spam) | `CommandPoller` rethrows `DeviceTokenRejectedException` to the breaker, mirroring `DeviceDisabledException` |

### Verified sound (no action)

Duplicate-print protection on reconnect (claim-before-print + `ON CONFLICT`
idempotent enqueue + server-side conditional claim); uncertain-outcome tri-state
persistence and restart exclusion (`ReplayInFlightAsync` excludes uncertain
states); download-failure ≠ print-success; SHA-256 verify before promotion +
claim; device-token-gated job acquisition; revocation breakers (socket + poll +
timer); queue records survive logout/unlink/relink; `cancel_job` state
validation in `CommandExecutor`; physical completion requires spooler evidence
(tri-state, no synthetic spooler ids); refresh single-flight + confirmed-401
single revocation; `AuthSessionState` lock discipline; SQLCipher key DPAPI at
rest + corrupt-DB quarantine-not-overwrite; durable command dedup across
restart (`executing` → `outcome_unknown`, never re-executed); command expiry
double-check; log redaction (name-based) + no token in any log site;
update SHA-256 verification + downgrade gate; WAL crash recovery; sleep/wake
forced reconnect; jittered socket backoff; client-side tenant isolation
(server-relative `shops/me/*`, server-assigned shop ids); no secrets in
defaults.

### Known unresolved (documented honestly — none block P0/P1 gates)

| ID | Sev | Issue | Why not fixed in this pass |
|---|---|---|---|
| B-1 | P2 | Update installer starts the new EXE without health verification; the class doc overstates ("auto-restores") | Changing the .bat update protocol needs on-machine Windows validation; the false doc claim is corrected in the release notes; manual recovery documented |
| A-4 | P2 | `AttemptCount` only increments Pending→Downloading; in-session non-permanent retries never hit `MaxAttempts` (infinite bounded-backoff retry) | Changing retry-exhaustion semantics alters operational behavior (jobs currently retry forever); needs an explicit decision + coverage; documented as known behavior |
| A-5 | P2 | Crash between `MarkPrintedAsync` and the completion report strands the job locally `Printed` (server stays `printing`) | Needs a startup reconciliation design (report-with-dedup is safe server-side, but the flow needs its own test battery); queued for next release |
| A-6 | P2 | Local UI cancel + `SqliteJobQueue.CancelAsync/MarkPrintedAsync/MarkFailedAsync` lack status guards (operator can cancel a `Spooled` job; a late `MarkPrinted` can overwrite `Cancelled`) | The command path validates correctly; hardening the queue layer changes operator-facing semantics; queued |
| A-7 | P2 | RawGdi's spooler-id lookup runs after `Print()` returns → mostly id 0 → fail-safe uncertain parking (noisy) | GDI is now only reached after a CLEAN pre-submission Sumatra failure (post A-1); noise window is limited to GDI-primary configurations |
| B-2 | P2 | Socket.IO JWT auth-error (relay rejects a still-valid device token) reconnects immediately, no backoff | Needs a Windows-runtime reproduction; bounded by one REST exchange + handshake per cycle; queued |
| Storage §5 | P3 | `MigrateDeviceToken`'s v0.5 historical source is not overridable (test-isolation gap on machines with real v0.5 installs) | Production behavior correct; no current test constructs `DeviceTokenStore`; noted in STORAGE-PATH-FIX.md |
| A-8..A-12 | P3 | Claim-skip reason string coupling; purge semantics (uncertain rows purged after 7-day TTL; App never purges); sha256-optional downloads; JobProcessor end-to-end test gap; RawGdi grayscale Image leak + up-front rasterization | Documented for backlog; none affect the P0/P1 release gates |
| B-4..B-11 | P3 | Stale-token late-caller refresh race; unprotected non-SessionChanged events; `DeviceLinkState` unsynchronized; auth-error loop (see B-2); quarantined-DB count reads the wrong file; name-based-only redaction; `InitializeAsync` flag race; per-session single-instance mutex; undipsosed `PrinterSyncService` timer; unconditional 3s exit kill; fixed-cadence REST pollers; TLS-bypass flag invisible in WPF; http presigned URLs allowed; dead config sections | Full list with file:line in the audit transcript; each is low-probability or bounded; none weaken authn/authz/crypto |

## Phase 3 — SaaS compatibility contract (summary)

| Contract | Status | Notes |
|---|---|---|
| Device registration (`agents/register`) | **COMPATIBLE** | Field names/lengths/null-omission match (fix `0ed1615` verified) |
| Ticket pairing (`companion/pair`) | **FIXED (was broken)** | M1 — null `printerName` → 400; now omitted |
| PATCH device (`shops/me/devices/{id}`) | COMPATIBLE | `{isEnabled}` only; null never sent |
| Token rotation + refresh | COMPATIBLE | Response shapes byte-match; single-flight prevents replay |
| Device token exchange (`agents/token`) | COMPATIBLE | `{accessToken, expiresIn, shopId}` |
| Heartbeat/presence | COMPATIBLE | 15s client cadence < 30s server hint < 90s stale window; `printerName` never null |
| Job lifecycle + duplicate-print | **FIXED (receipt), rest compatible** | M3 — `receivedAt` offset format; claim/status/attempt/lastError all match |
| Printer inventory sync | COMPATIBLE | §4.4 field names, enums, caps, defaults all line up |
| Remote commands | **PARTIAL (improved)** | 7 legacy types match exactly; unsupported types now `rejected` (M4); 9 Phase-C management types + `printerConfig`/`config/ack` loop remain unimplemented (SaaS-side Phase C feature — one-sided by design until the client adopts it) |
| Device revocation | COMPATIBLE | Both event names (`agent.revoked`, `device.revoked`) + `device.kicked` handled; 404-as-success verdicts match |
| Entitlement gating | **FIXED (was dead)** | M2 — `QUOTA_EXCEEDED` now maps to the slot-free UX |

Documentation drift to correct (not blocking): `docs/device-linking/API-CONTRACTS.md`
§2/§4/§5 (event name `device:revoked` → actual `agent.revoked`/`device.revoked`;
`ENTITLEMENT_REQUIRED` → `QUOTA_EXCEEDED`), `App.xaml.cs` stale 30s-offline
comment (actual stale window 90s). These live in the SaaS repo's docs and the
companion comments respectively; corrected in the release notes.
