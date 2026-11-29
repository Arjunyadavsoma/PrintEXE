# Phase 11 — Stage 3: Database & Data Protection (verification report)

Status of every Phase 10.3 inherited item after the Phase 11 evidence runs. Evidence =
`msi-validation-evidence` artifacts of runs 46208206657, 46210600352, 46214603392 and
46215748980 (+ local run logs). This document separates VERIFIED / PARTIALLY VERIFIED /
BLOCKED honestly.

## 1. SQLCipher provider and encryption — VERIFIED (with one honest partial)

| Item | Verdict | Evidence |
|---|---|---|
| Native provider load + `cipher_version` | VERIFIED | app log markers: `SQLCipher native provider ready — cipher_version 4.5.2 community` (every matrix run since 10.2) |
| Correct native DLL architecture (win-x64) | VERIFIED | provider loads and opens the DB in every CI run (x64 runner, publish `win-x64`) |
| Encryption actually applied to queue.db | VERIFIED | harness seed snapshot header `0D70B22F27A0BE4721ABF8B651591F6F` (≠ plain SQLite magic `53514C69…`); file created by the app's own `EnqueueAsync` |
| Wrong-key / plaintext rejection (fail-closed) | VERIFIED (delegated) | Phase 9 fatal-path suite: a DB that cannot be decrypted quarantines (`queue.db.corrupt-<stamp>`, byte-identical, journaled) and the app fails visibly; the runner-side plain-file refusal path additionally requires a paired session (documented limitation) |
| Pragmas (WAL/NORMAL/busy_timeout/FK) | VERIFIED | asserted per-connection by `SqlCipherInitializer`/`SqliteJobQueue` init (unit-tested) |

## 2. DPAPI key lifecycle — VERIFIED

- `queue.key` created by matrix run 1, **RETRIEVED after restarts and MSI upgrades** by later
  runs (262 B, fingerprint continuity=True in every verify; content never exported or logged).
- Fail-closed load: a wrong DPAPI context NEVER regenerates/overwrites the key file
  (Phase 5 contract; `SecureKeyAccessException` since `f94291c` → startup classifies it FATAL
  with an operator-visible reason instead of laundering it as non-fatal).
- ACLs: per-user profile path; ACL capture in the evidence bundle.

## 3. Encrypted data preservation across upgrade — VERIFIED (Phase 10.3 blocker CLOSED)

Run 46214603392 (`b004231`), scenario F: **REAL encrypted queue DB preserved across the MSI
upgrade** — key fingerprint continuity=True; still SQLCipher-encrypted=True; jobs 2→2 (pending
stay pending, printed stay printed, no duplicates/loss); queued PDFs byte-identical (SHA-256);
`PRAGMA integrity_check=ok`; upgraded app launches and shuts down gracefully. Re-confirmed for
`cba32f3` (run 46215748980).

The three blockers that stood between Phase 10.3 and this verdict were **test-infrastructure
defects, not product defects** (sharing-mode collision `c0fc700`; JSON schema probe `d812613`;
hand-built connection string `b004231`) — full analysis in the Phase 10.3 report §20.

## 4. Migrations, corruption quarantine, recovery

- v0.4.7→v0.5 migration with backup preservation: unit-tested (MigrationTests), now with a
  **hermetic** legacy root (`cba32f3` — the tests previously touched the real %APPDATA% path).
- Interrupted migration (garbage legacy DB): legacy file preserved as `queue.db.v047.bak`,
  queue still opens (CorruptionRecoveryTests, green on both TFMs).
- Wrong-key/corrupt DB: quarantine contract (Phase 9) + journal + repeat-guard; never deletes
  user data; the new encrypted DB starts empty while the corrupt file is preserved.
- Upgrade compatibility: scenarios A–J of the MSI matrix, incl. F2 downgrade refusal (1603).

## 5. Data-retention & recovery policy (documented contract)

- Per-user data lives under `%LocalAppData%\PrintShop\Companion` (Database/, Security/, Jobs/,
  Temp/) and `%AppData%\PrintShop\Companion` (token, logs).
- **Uninstall preserves user data** (no RemoveFile authoring for data; scenario J).
- **Upgrade preserves encrypted data** (scenario F, above).
- Key loss = data loss by design (fail-closed): if the DPAPI context cannot unprotect the key,
  the app refuses to regenerate (which would orphan the encrypted DB) and instructs the operator;
  the encrypted DB is quarantined only on undecryptable-content, never on key-load failure.
- Completed/failed PDFs are deleted by `FileRetentionManager` after the retention window
  (default 60 min, configurable); terminal job rows purge after the 7-day TTL.

## 6. Remaining gaps (unchanged, external)

1. Real Printelyx backend path (BLOCKED on test-shop credentials) — database-level readiness
   does NOT imply end-to-end dispatch→report readiness.
2. Win10/11 desktop pass with real printers (runner = headless).
3. `G1` exit-code observability (standard-user hand-off).
4. CANTOPEN (SqliteError 14) classifier gap — classified `Unknown`; no destructive cleanup.
