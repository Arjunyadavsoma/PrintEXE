# Phase 11 — Stage 0 Baseline

Captured: 2026-11-29 (UTC). Purpose: recover and record the exact starting state for the
production-hardening initiative before any application code is touched.

## 1. Repository state

| Item | Value |
|---|---|
| Remote | `https://github.com/Arjunyadavsoma/PrintEXE` (origin) |
| Branch | `main` |
| Verified commit | `70b915c` — `fix(phase10.3): bounded exponential backoff for the AV extended-scan lock (run 46167832208 diagnostics)` |
| Working tree | clean (no uncommitted changes at capture) |
| vs `origin/main` | in sync — no divergence, no force-push used |
| Recovery note | the local clone was wiped by a sandbox recycle during Phase 10.3 closure and re-cloned from origin; the commit chain `22d69a1 → 53cbedf → 70b915c` was verified intact from the remote |

Phase 10.3 closeout status at baseline: commit `70b915c` (bounded exponential backoff for the
post-write AV file-lock, 5 attempts × 4/8/16/32 s, transient-class-only) was pushed, but its
confirming matrix run had **not yet been inspected** when this baseline was captured. The
inspect-the-`70b915c`-run item carries into Stage 3 (database verification) and is tracked there.

## 2. Build environment

| Item | Value |
|---|---|
| Local sandbox | Linux (no Windows display); used for builds, unit tests, static analysis only |
| Local SDK | .NET 10.0.404 at `/home/z/my-project/tools/dotnet-sdk10` (re-installed after recycle) |
| Windows validation | GitHub Actions `windows-latest` runners (both workflows) |
| MSI toolchain | WiX v5, installed per-run inside CI |
| Renderer | SumatraPDF, downloaded per-run by CI and bundled into MSI/ZIP artifacts |

## 3. Existing architecture (solution map)

```
src/
  PrintShopCompanion.App          WPF companion (net10.0-windows) — UI, DI host, lifecycle
  PrintShopCompanion.Core         Domain/queue logic
  PrintShopCompanion.Backend      Socket.IO/REST client toward Printelyx
  PrintShopCompanion.Infrastructure  Persistence (SQLCipher), printing, file pipeline
  PrintShopCompanion.Worker       Background worker exe (registered via ImagePath registry value)
  PrintShopCompanion.Shared       Shared contracts
tools/
  PrintEXE.QueueHarness          Standalone harness: real queue ops → seed/verify/integrity JSON
tests/
  PrintShopCompanion.Core.Tests / Infrastructure.Tests / Integration.Tests  (three test projects)
installer/
  PrintShopCompanion.Installer.wxs (+ Bundle.wxs, msi-preflight.ps1, msi-validation.ps1)
```

Lifecycle as documented in prior phases: startup → configuration → DI → auth/pairing →
backend connection → job dispatch → PDF download → SHA-256 verification → local encrypted queue →
printer selection → SumatraPDF printing → completion reporting → cleanup.

## 4. Existing CI gates (do not weaken)

`build-windows.yml` (single job, win-x64, 45-min timeout):
build + unit/integration tests → publish → published-output validation → SumatraPDF ZIP bundle →
startup verification (`--ci-smoke`) → UI automation probe (UIA login window) → fatal-path check
(malformed config fails closed) → verification-gate summary → version metadata (`BUILD-INFO.txt`) →
ZIP packaging → SHA-256 checksums → checksum round-trip verification.

`msi-validation.yml` (two jobs): MSI build job (version A `0.9.<run>`, version B `0.9.<run+1>`,
error-1606 preflight guard) → matrix job (installation matrix A–J, launch + metrics + QueueHarness
integration, secret scan of all captured MSI logs, evidence uploaded even on failure).

Versioning: tag push (`v0.5.5`) → `0.5.5`; branch push → `0.0.<run_number>`. MSI UpgradeCode
`A6F0B7D2-1A7C-4C9E-9B47-7C0F3B6A7D2E`, manufacturer `PrintShop`. No release/tag is created by CI.

## 5. Known defects / standing limitations (inherited baseline)

1. **Real Printelyx backend integration BLOCKED** — no isolated test-shop credentials; dispatch →
   download → verify → queue → report path untested against production
   (`docs/phase10.3/BACKEND_BOUNDARY.md`).
2. **QueueHarness upgrade-preservation (F)** — `PARTIALLY VERIFIED` pending the `70b915c`
   confirming run: key/token/PDF preservation proven; DB-content preservation awaits a seed+
   post-upgrade verify passing on the matrix runner (the AV extended-scan lock was diagnosed and
   addressed in `70b915c` but not yet confirmed green in CI).
3. **G1 (standard-user upgrade refusal)** — refusal proven by registration absence only; msiexec
   exit code not observable through the standard-user hand-off (documented 10.2 limitation).
4. **CANTOPEN classifier gap** — SqliteError 14 classifies as `Unknown` under permission ACLs.
5. **Windows desktop pass** — real Win10/11 desktop validation (multiple hardware/printers,
   physical printing) not available; headless-runner limitation documented (RENDER-UNVERIFIED,
   delegated to UIA probe).
6. **Code signing** — no certificate; distribution is unsigned MSI/ZIP (release blocker).

## 6. External dependencies

SQLCipher (encrypted SQLite), Microsoft.Data.Sqlite, Socket.IO client, DPAPI (per-user),
WiX v5, SumatraPDF (bundled renderer, downloaded by CI), .NET 10 runtime (self-contained publish).

## 7. Unavailable test environments

- Physical printers (USB/network/offline/out-of-paper/toner/spooler-failure classes).
- Real Printelyx test shop (account, device, credentials) for genuine integration.
- Code-signing certificate / trusted update channel.
- Windows 10/11 desktop VMs with interactive sessions (CI runners are headless).

## 8. Report inventory

- In-repo: `docs/PHASES.md`, Phase 2–6 reports, `docs/PHASE10_ROOT_CAUSE_1606.md`,
  `docs/phase10.3/Phase10_3_Real_Database_Integration_Report.md` + `BACKEND_BOUNDARY.md`,
  `docs/DATABASE_MIGRATIONS.md`, `docs/PRINTING.md`, `docs/PRINTEXE_SECURITY.md`, audit docs
  under `docs/architecture/audit/`.
- Workspace evidence copies (survived recycles): `download/Phase8_Release_Readiness_Report.md`,
  `download/Phase9_Reliability_Recovery_MSI_Report.md`, `download/Phase10_MSI_Deployment_Report.md`,
  `download/Phase10_3_Real_Database_Integration_Report.md`, plus `phase8/9/10_evidence/` bundles.

## 9. Existing release blockers (inherited)

(a) real-backend integration unverified (credentials missing); (b) encrypted-upgrade preservation
awaiting its confirming run; (c) unsigned distribution; (d) no physical-printing evidence;
(e) Win10/11 desktop pass outstanding. Verdict carried from Phase 10.3: **PARTIALLY READY**.
