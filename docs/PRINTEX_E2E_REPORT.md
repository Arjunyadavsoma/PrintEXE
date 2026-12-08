# PRINTEX E2E REPORT

End-to-end status for the customer→printer workflow. Verification levels
are separated honestly: what runs in automated CI, what was verified in the
SaaS sandbox working model, and what requires a real Windows + printer
session (the release checklist).

## 1. Automated (CI, every push — windows-build + msi-validation)

| Stage | Result (v1.1.0, cf2a267) |
|---|---|
| Solution build (Release, win-x64) | ✅ green |
| Unit + integration tests (630+) | ✅ pass — incl. contract-artifact drift tests (v1.3, 16 command types), 29-event catalog, socket/HTTP task-mapping parity, command executor matrix, queue corruption recovery, duplicate-print guards |
| MSI build + validation | ✅ silent install → layout → launch → uninstall → reinstall |
| Portable ZIP + SHA256SUMS | ✅ attached to the Release |

## 2. Working-model verification (SaaS sandbox, recorded in the SaaS repo's `docs/printex-working-model.md`)

Pairing (Gen-2 ticket) → order → payment (simulated PhonePe) → planner
tasks → realtime dispatch → agent claim → SHA-256 verify → print (demo
mode) → completion → live web board updates without refresh →
hold/release/urgent/reprint controls → dev-server restart resilience.
That loop used the **bun reference agent**; the Windows app implements the
same contracts, and its client surface is drift-tested against the same
artifact in CI.

## 3. Windows runtime (requires a real shop PC — release checklist)

Not yet executed for v1.2.0 (v1.0.3 was the last interactive-validated
build per `docs/recovery/RELEASE-REPORT.md`). The mandatory pre-release
script: sign in → pair → discover printers → test print → paid order
end-to-end → hold/release → resolve a needs_review → revoke device →
restart under load. **No production release claims Windows-runtime
verification until this list is executed and recorded here.**

## 4. Real hardware

Not tested from this Linux sandbox. Honest status: PrintEXE has never
claimed hardware verification it did not perform; `NOT-VERIFIED.md`
carries the standing list (SumatraPDF `-print-stat` spooler-id parsing,
GDI raw path, driver quirks).
