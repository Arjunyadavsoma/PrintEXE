# PRINTELYX Recovery — RELEASE REPORT (PrintEXE)

> Updated 2026-12-05 (v1.0.3 release engineering mission). No release has
> been published during this mission — publication requires owner approval
> (tag push = release creation), a green Windows CI on the exact release
> commit, and the installer artifact + checksum. This documents the state
> and the exact release runbook.

## Versioning policy (verified)

- `Directory.Build.props`: `<Version>` = `1.0.2` local fallback; CI
  (`build-windows.yml`) overrides `BUILD_VERSION` from the git tag before
  `dotnet build`, so release assembly versions always match their tags (the
  v0.4.1/v0.4.2 updater-loop incident is documented in the file and covered
  by the CI override).
- `ThisApp.Version` (heartbeat header + diagnostics) reads the assembly
  version; the MSI passes the same tag version via `-d BuildVersion=`; CI
  artifacts carry `BUILD-INFO.txt` (version + commit + run).
- CI builds that are NOT tag-driven are folder/ZIP artifacts only — the
  tag-gated `Build MSI + install smoke (artifact only)` and `Create GitHub
  Release (tag only)` jobs never publish untagged builds as releases.
- Known accepted risk: a LOCAL (non-CI) build reports the hardcoded fallback
  (1.0.2) regardless of working-tree state — distribution must always come
  from CI.

## Release version decision — v1.0.3

- Last released tag: **v1.0.1** (2026-12-01). v1.0.2 was prepared in the
  changelog but never tagged. (The previous edition of this report
  inaccurately called v1.0.2 "the last release tag" — corrected.)
- Untagged CI builds self-report the 1.0.2 fallback, so the next tag must be
  **> 1.0.2** for the auto-updater to offer it: **v1.0.3**, carrying BOTH the
  v1.0.2 incident-fix set and everything since (device linking, the
  2026-12-04 crash fix, the storage-path ownership fix, and the release-audit
  fixes). Full notes: CHANGELOG.md v1.0.3 section.

## Mission commits on main (this session)

| Commit | Change |
|---|---|
| `e9504a7` | RawDeviceTokenPath storage-path override fix (Windows CI 47423211536) + raw-format readers (3 P1 gaps) + StoragePathIsolationTests (10 gates incl. the CI safeguard) + concurrent-persist hardening |
| `0e8649a` | Release-audit fixes: P0 double-print guard (renderer fallback), P1 re-link restart + spooler scan + ticket-pairing null + quota code, P2 receivedAt/rejected-status/poller-breaker + RELEASE-AUDIT.md |

Prior session commits on main (context): `9005cca`…`80d7c85` (AuthSessionState
shared-state crash fix + CI compile passes), `0ed1615` (register serializer
null-omission + credential dual-format separation — completed by `e9504a7`),
`6fd6cc1` (device linking, PR #4), `e47b843` (v1.0.2 incident follow-up),
`8c63594`/`9b514f2` (test isolation).

## Verification evidence (this session)

- Baseline failing run: windows-build **47423211536** on `0ed1615` (tests
  step 8: 7 failures) — root cause + fix documented in
  docs/recovery/STORAGE-PATH-FIX.md.
- `e9504a7`: windows-build **47459473077** failed at the BUILD step — one
  compile error in the new test file (CS9007 raw-string braces), no other
  errors; fixed in `0e8649a`.
- `0e8649a`: windows-build + msi-validation runs — see the final report for
  the exact run URLs and outcomes (recorded after completion).
- msi-validation (every push): builds two MSIs (A + B for an honest upgrade
  test), preflight error-1606 pattern check, install/upgrade/rollback smoke
  on the runner — never publishes.

## Release runbook (after owner approval)

1. Confirm windows-build + msi-validation are green on `main` @ the release
   commit (`0e8649a` or later).
2. Review the diff since the last release tag (v1.0.1) and CHANGELOG.md
   v1.0.3.
3. Tag: `git tag v1.0.3 && git push origin v1.0.3` — the workflow builds,
   tests, packages the MSI + ZIP (SHA-256 checksums written + verified),
   runs the MSI install smoke, and creates the GitHub release. The workflow
   refuses to create tags itself and refuses a tag/commit mismatch.
4. Verify the published release: tag = assembly version = MSI
   ProductVersion; updater comparison treats it as > 1.0.2.
5. Paste/enrich the release body from CHANGELOG.md v1.0.3 (the workflow's
   auto body carries download + checksum instructions).
6. Physical validation evidence (see PRINT-VALIDATION.md) should be captured
   on a real Windows machine + printer before public announcement.

## Updater correctness (audited)

- `GitHubUpdateService` compares against GitHub releases; version metadata
  flows from `BUILD_VERSION` (tag) → AssemblyVersion/FileVersion → updater
  comparison. `InstallUpdateAsync` does not re-check `IsNewer` (UI gates it)
  and the update installer starts the new build without a health check —
  see CHANGELOG v1.0.3 known issues; manual recovery from the updater's
  backup is documented there.
- CI artifacts carry SHA-256 digests (checksums generated and round-trip
  verified in the packaging stage).

## SaaS-side follow-ups (proposed patches — NOT applied; report only)

1. `docs/device-linking/API-CONTRACTS.md` §2/§5: document 402
   `QUOTA_EXCEEDED` (with `error.details.renewalRoute`) as the device-limit
   denial; `ENTITLEMENT_REQUIRED` is legacy. §4: the unlink events are
   Socket.IO `agent.revoked` (DELETE /agents/{id}) and `device.revoked`
   (DELETE /shops/me/devices/{id}) — not `device:revoked`.
2. Optional hardening: `companion/pair` + `agents/register` optional strings
   could accept `.nullish()` so old clients that serialize nulls still pair
   (the client fix in `0e8649a` is required regardless).
3. `jobs/[id]/received`: `z.string().datetime()` could accept
   `{ offset: true }` for robustness (client now sends UTC-Z regardless).
