# PRINTELYX Recovery — RawDeviceTokenPath Storage-Path Override Fix (v0.8.1)

> Generated 2026-12-05. Completes the unfinished Phase 0.3 follow-up from
> commit `0ed1615` ("credential dual-format separation"), which passed the
> build matrix but FAILED the test stage on Windows CI. This document is the
> Phase 0 baseline + Phase 1 root-cause/fix record for that failure.

## 1. Phase 0 baseline (exact state)

- Repository: `Arjunyadavsoma/PrintEXE` (public), default branch `main`.
- Starting HEAD: `0ed1615509db2b9ecdbf9afd6cfa3b488c714ee9` — in sync with
  `origin/main`, working tree had exactly ONE uncommitted file:
  `src/PrintShopCompanion.Core/Options/Options.cs` (a new
  `StorageOptions.RawDeviceTokenPath` property with its doc comment — the
  interrupted start of this fix; preserved and completed, not recreated).
- Last release tag: `v1.0.1` (2026-12-01). No `v1.0.2`/`v1.0.3` tag exists.
  `Directory.Build.props` local fallback version: `1.0.2`.
- Failing CI run: **windows-build 47423211536**
  (https://github.com/Arjunyadavsoma/PrintEXE/actions/runs/47423211536)
  on `0ed1615` — job `Build, test, package PrintEXE (win-x64)`, step 8
  `Run tests` FAILED; every packaging/smoke step downstream skipped.
  `msi-validation` on the same commit: success (it does not run the test
  suite). Previous run 47366694448 on `54b4f30` was green — the regression
  was introduced by `0ed1615`.
- Open draft PR: #5 (`feat/unified-device-control`) — unrelated to this fix,
  not merged, not part of this release candidate.

### Failing tests (7 unique, both TFM legs)

| Test | Project | Failure |
|---|---|---|
| `LinkingServiceTests.Link_success_...persists_the_token` | Infrastructure | `Assert.True` — file not at the pinned bundle path |
| `WindowsRuntimeSecurityTests.DPAPI_Credential_Persist_Restore_RoundTrip` | Infrastructure | "credential file must exist after persist" |
| `WindowsRuntimeSecurityTests.RevokeDevice_Removes_Credential_File` | Infrastructure | `Assert.True` — file not at the pinned bundle path |
| `SelfHealContractTests.RestoreAsync_without_saved_token_...` | Integration | phantom token restored / rejection flag set |
| `SelfHealContractTests.RestoreAsync_with_rejected_saved_token_...` | Integration | revoked token restored (`restored == true`) |
| `PrinterSyncContractTests.Printer_sync_requires_authentication` | Integration | "No exception was thrown" |
| `AgentContractTests.Unauthorized_calls_fail_closed` | Integration | "No exception was thrown" |

## 2. Root cause (verified against the run's build-logs + test-results artifacts)

`0ed1615` introduced the raw/bundle credential format separation and added
`LocalStorageLayout.RawDeviceTokenPath` — but **hardcoded it to the contract
directory** (`%AppData%\PrintEXE\device-token.raw.dat`), ignoring
`StorageOptions.DeviceTokenPath` overrides and `rootOverride`:

1. Every hermetic test that persisted a token (WindowsRuntimeSecurityTests,
   LinkingServiceTests, AgentContractTests, PrinterSyncContractTests,
   PairingSecretSanitizerTests, SelfHealContractTests self-heal flow)
   pinned `StorageOptions.DeviceTokenPath` into a temp root — but
   `PersistDeviceTokenAsync` wrote the RAW token to the REAL
   `%AppData%\PrintEXE\device-token.raw.dat` on the Windows runner (DPAPI
   succeeds there; on Linux it throws non-fatally, which is why local runs
   never saw it).
2. File-existence assertions against the pinned bundle path then failed
   (the 3 Infrastructure failures).
3. The machine-global raw file became a PHANTOM CREDENTIAL: every
   fail-closed/restore test (fresh backend, fresh auth state, its own temp
   root) lazily restored the polluter's token via
   `TryRestoreTokenFromDiskSync` → `TryReadPersistedToken` →
   `ResolveDeviceTokenPath()` → the hardcoded REAL path — so
   "unauthorized calls fail closed" found an authenticated device, and
   "restore without saved token" restored one (the 4 Integration failures).

This is the same defect class as Windows CI runs 319/320 (fixed in
`8c63594`/`9b514f2` for the JSON bundle path), now via the raw path.

## 3. The fix (production code)

### 3.1 `LocalStorageLayout` — the layout OWNS the raw path

Resolution chain, in the constructor, right beside the bundle override:

1. explicit `Storage:RawDeviceTokenPath` (verbatim, deterministic);
2. derived from an explicit `Storage:DeviceTokenPath` as
   `<DeviceTokenPath>.raw.dat` — **pinning the bundle pins the raw
   credential too** (test isolation + portable installs cover BOTH files);
3. default: `%AppData%\PrintEXE\device-token.raw.dat` (v1 contract dir).

Plus a fail-fast collision guard: a configuration where
`RawDeviceTokenPath == DeviceTokenPath` throws `InvalidOperationException`
at construction — the two formats must never share a file (the Phase 0.3
collision the split exists to fix).

The derivation deliberately does NOT consider `rootOverride`: the contract
token family (bundle + raw) follows contract paths / explicit token
overrides only — exactly like the bundle has always done.

### 3.2 `HttpPrintShopBackend.ResolveDeviceTokenPath` — no more machine-global fallback

A backend constructed WITHOUT a layout now throws instead of silently
resolving to the real `%AppData%\PrintShop\Companion\device.dat` (the old
"backward compat with tests that don't inject the layout" fallback — the
original polluter vector from runs 319/320). Production DI always injects
the `LocalStorageLayout` singleton (`InfrastructureModule`).

### 3.3 Concurrent-persist hardening (`PersistDeviceTokenAsync`)

- The staging file is now unique **per call**
  (`{credPath}.{pid}.{guid}.tmp`) — two same-process writers sharing one
  `{credPath}.{pid}.tmp` staged into each other's file, and writer A's
  round-trip verification decrypted writer B's blob and threw
  "DPAPI round-trip verification failed" although every staged blob was
  individually valid.
- The atomic move now retries transient `IOException` /
  `UnauthorizedAccessException` (5 × 50 ms) — a sharing violation from a
  concurrent writer or an external reader (AV/backup) no longer fails the
  whole persist; the final attempt still surfaces permanent errors.

### 3.4 Raw-format readers completed the format split (3 P1 gaps from `0ed1615`)

Post-split production code that still assumed `DeviceTokenPath` (the JSON
bundle) is the only credential file — a paste-paired device has ONLY the
raw file:

- `App.xaml.cs` startup `hasSavedCredentials` — now also checks
  `layout.RawDeviceTokenPath` (auto-sign-in UX no longer skipped).
- `App.xaml.cs` `TryRotateStaleCredentialAsync` (30-day rotation policy) —
  now ages the credential restore would actually read (raw first, bundle
  fallback); the policy silently never fired for raw-only devices.
- `DiagnosticsService.CollectCloudAsync` `CredentialsStored` — now also
  checks the raw file; raw-only devices were misreported as "unpaired"
  (replaying the v1.0.2 incident's core misdiagnosis).

## 4. Test coverage (Phase 1.4 checklist)

Updated to the split reality (assert the DERIVED raw path, inside the
per-test temp root): `WindowsRuntimeSecurityTests` (persist/rotate/revoke),
`LinkingServiceTests` (link persists the raw credential).

New `StoragePathIsolationTests` (Infrastructure.Tests):

| # | Gate | Mission requirement |
|---|---|---|
| 1 | Default paths resolve to the v1 contract (pure computation, no disk) | default production path resolution |
| 2 | Bundle pin derives the raw path inside the same root | custom `DeviceTokenPath` + derived raw override |
| 3 | Explicit `RawDeviceTokenPath` honoured verbatim | explicit raw-path override |
| 4 | raw == bundle fails fast at construction | no accidental path collision |
| 5 | `rootOverride` relocates the queue tree, not the contract token family | paths derive consistently |
| 6 | **CI safeguard**: the real `%AppData%\PrintEXE\device-token.raw.dat` must NOT exist — no released build writes that file, so its presence can only be a mis-isolated test | tests never access real `%AppData%` |
| 7 | Corrupted raw bytes → `RestoreAsync` false, no crash, no rejection flag (cross-platform) | corrupted file / invalid DPAPI data |
| 8 | Persist surfaces the error when the raw directory cannot be created (deterministic on every OS) | permission failures |
| 9 | 4 concurrent same-process writers → one consistent credential, no orphan staging files (Windows leg) | concurrent reads and writes |
| 10 | Bundle (DPAPI-JSON) and raw (DPAPI-token) coexist; restore prefers the raw token (Windows leg) | JSON bundle / raw token isolation + persistence/restoration |

Existing coverage that already satisfies other checklist items:
missing token file (`SelfHealContractTests.RestoreAsync_without_saved_token...`),
token clearing (`RevokeDevice_Removes_Credential_File`, `DeviceTokenStore.ClearAsync`
destroys the raw file + `.bak`s), multiple service instances (round-trip test's
fresh backend), account switching / re-registration (`LinkingServiceTests`
relink + revoked-row relink), backward compatibility
(`RestoreAsync_with_rejected_saved_token...` still exercises the legacy
shared-file raw format; `MigrateDeviceToken` covers v0.5/v0.4.7 migration),
temp-dir cleanup (per-test roots deleted in `Dispose`).

New raw-format rejection test: `SelfHealContractTests.RestoreAsync_with_rejected_raw_format_token_sets_rejection_flag`
(Windows leg) — the CURRENT format must classify the same way as the legacy
shared file.

## 5. Known limitation (recorded, not fixed in this pass)

`LocalStorageLayout.MigrateDeviceToken()`'s v0.5 historical source
(`%LocalAppData%\PrintShop\Companion\Security\device.dat`) is not
overridable — constructing `DeviceTokenStore` (whose ctor runs the
migration probe) on a machine WITH a real v0.5 install would migrate that
real file into the layout's bundle path. Production behavior is correct;
no current test constructs `DeviceTokenStore` (the coexistence test
hand-writes the DPAPI-JSON bundle instead). Classified P3.

## 6. Verification

Local `dotnet` SDK is unavailable in this sandbox (as recorded in
`0ed1615`); the windows-build matrix on GitHub is the build+test verifier
for this push. Evidence for the fix will be the exact run URL + commit SHA
recorded in the release report once green.
