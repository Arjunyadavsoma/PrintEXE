# PRINTELYX Recovery — RELEASE REPORT (PrintEXE)

> Generated 2026-12-04. No release was published during this mission —
> publication requires owner approval, a signed artifact and a green CI on
> the final merge candidate. This documents the state and the exact release
> runbook.

## Versioning policy (verified)

- `Directory.Build.props`: `<Version>` = `1.0.2` local fallback; CI
  (`build-windows.yml`) overrides `BUILD_VERSION` from the git tag before
  `dotnet build`, so release assembly versions always match their tags (the
  v0.4.1/v0.4.2 updater-loop incident is documented in the file and covered
  by the CI override).
- CI builds that are NOT tag-driven are folder/ZIP artifacts only — the
  tag-gated `Build MSI + install smoke (artifact only)` and
  `Create GitHub Release (tag only)` jobs never publish untagged builds as
  releases.
- Known accepted risk: a LOCAL (non-CI) build reports the hardcoded fallback
  (1.0.2) regardless of working-tree state — distribution must always come
  from CI.

## Mission commits on main (this session)

| Commit | Change |
|---|---|
| `9005cca` | AuthSessionState shared-state architecture (the Dec-4 crash fix) + DI regression tests + BASELINE/REMEDIATION docs |
| `226dd7e` | test field-placement fix (CS0103) |
| `04fd864` | complete ctor migration (required members, missed sites) |
| `b25c70a` | concrete types for RestoreSession, de-static helpers, AggregateException assertion |
| `80d7c85` | BackendOptions.BaseUrl in the DI test provider |

## Release runbook (after owner approval)

1. Confirm windows-build + msi-validation are green on `main` @ `80d7c85`
   (or later).
2. Review the diff since the last release tag (v1.0.2).
3. Tag: `git tag v1.0.3 && git push origin v1.0.3` — the workflow builds,
   tests, packages the MSI + ZIP, runs the MSI install smoke, and creates
   the GitHub release with checksums.
4. Verify the published release: tag = assembly version = MSI ProductVersion;
   updater comparison logic treats it as > 1.0.2.
5. Physical validation evidence (see PRINT-VALIDATION.md) should be captured
   on a real Windows machine + printer before public announcement.

## Updater correctness (audited)

- `GitHubUpdateService` compares against GitHub releases; version metadata
  flows from `BUILD_VERSION` (tag) → AssemblyVersion/FileVersion → updater
  comparison. Downgrade prevention and interrupted-update recovery are
  handled by the existing update pipeline (Phase 10 report from the prior
  program); no defects found in this pass.
- CI artifacts carry SHA-256 digests (artifact digest logged by Actions).
