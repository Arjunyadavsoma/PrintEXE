# PRINTEX RELEASE READINESS

Current release posture. Latest: **v1.1.0** (published). Working tree
carries the v1.2.0 navigation consolidation (unreleased).

## Checklist for v1.2.0

| Item | Status |
|---|---|
| Build + tests + MSI validation green on `main` | ⏳ pending CI on the v1.2.0 commit |
| Navigation consolidation verified (7 destinations; removed items reachable: Print Queue → device jobs; Settings → Sync/Diagnostics/Help) | ✅ implemented; interactive Windows check pending |
| Contract artifact v1.3 byte-identical | ✅ CI-enforced |
| Docs current (FINAL_AUDIT, CONTRACT_MATRIX, SYNC_FAILURE_MATRIX, E2E_REPORT, this file, OPEN_SOURCE_RESEARCH) | ✅ this pass |
| Real-Windows smoke script (see E2E_REPORT §3) | ❌ owner/machine required |
| Version bump (Directory.Build.props → 1.2.0) | ⏳ at tag time (tag sets BUILD_VERSION) |

## Release process (unchanged, per PRINTEX_RELEASE.md)

Tag `vX.Y.Z` on a green `main` → CI builds, tests, packages, publishes the
GitHub Release with SHA256SUMS. Manual approval gates: the tag push itself
(owner action).

## Standing limitations (must accompany every release note)

1. Real-printer verification executed only through v1.0.3's recorded
   session; v1.1+/v1.2.0 rely on CI + the honest NOT-VERIFIED list.
2. Lease renewal unwired on the PC executor (see SYNC_FAILURE_MATRIX).
3. Email notifications for the platform support system depend on owner
   provider configuration (SaaS side).
