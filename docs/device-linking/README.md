# Device Linking — PrintEXE Doc Index

**Canonical cross-repo documentation lives in `printshop-saas/docs/device-linking/`** (single source of truth; this repo implements the Windows side):

| Canonical doc (printshop-saas) | PrintEXE relevance |
|---|---|
| `PHASE-0-BASELINE.md` | verified current state incl. PrintEXE inventory (mirrored here) + §10 post-merge re-verification |
| `OPEN-SOURCE-RESEARCH.md` | design rationale (state machine ← Tailscale; provisioning gate + machineId ← RustDesk-inspired, reimplemented; no AGPL code) |
| `ARCHITECTURE-COMPARISON.md` | option-level decision matrix — why bearer token + HMAC + DPAPI over keypairs/certs/mTLS/challenge-response |
| `ADR-001-DEVICE-IDENTITY.md` | the formal decision record: four separated identities, enrollment protocol, rotation/revocation/recovery, TPM future trigger |
| `ARCHITECTURE.md` | the linking journey, credential lifecycle rules R1–R5, component responsibilities incl. PrintEXE changes |
| `API-CONTRACTS.md` | request/response contracts PrintEXE implements (register/me/heartbeat/unlink calls, error-code table) |
| `DEVICE-STATE-MACHINE.md` | **the** PrintEXE state machine (T1–T22) and credential-survival matrix |
| `THREAT-MODEL.md` | binding rules: password handling, DPAPI storage, never-log lists |
| `SECURITY-LESSONS.md` | per-lesson enforcement mechanisms (studied systems + production incident) |
| `LICENSING-REVIEW.md` | license compliance record (zero code copied; AGPL/RustDesk handling) |
| `IMPLEMENTATION-REPORT.md` | per-phase deliverables with SHAs, 20-scenario coverage matrix, honest limitations |
| `RELEASE-VALIDATION.md` | release-gate evidence: CI, MSI installation matrix, production verification |
| `OPERATIONS-RUNBOOK.md` | shopkeeper recovery procedures; operator device management; incident triage by error code |

*(The canonical docs were renamed post-merge for cross-repo consistency: `OPEN-SOURCE-ARCHITECTURE-RESEARCH.md` → `OPEN-SOURCE-RESEARCH.md`, `STATE-MACHINE.md` → `DEVICE-STATE-MACHINE.md`, `SECURITY-THREAT-MODEL.md` → `THREAT-MODEL.md`.)*

## PrintEXE implementation summary (Phases 3–6, merged @ `6fd6cc1e`)

1. **Login inversion (Phase 3):** email + password primary journey; pairing-code/token paste behind an "Advanced" expander (labeled recovery path). No token strings in the normal journey.
2. **Device Link page (Phase 3):** new `DeviceLinkView`/`DeviceLinkViewModel` with States A–E (§6 of ARCHITECTURE.md); actions Link / Refresh connection / Reconnect / Unlink (confirm) / Sign out.
3. **State machine (Phase 4):** new `DeviceLinkState` coordinator owning `SignedOut … NetworkUnavailable` (DEVICE-STATE-MACHINE.md §1); replaces implicit `devicePaired`/`sessionRestored` booleans in `App.xaml.cs`.
4. **Credential rules (Phase 4):** `StoredCredentials` gains `MachineId` + `AgentId` (additive, DPAPI bundle unchanged otherwise); sign-out clears session only; unlink revokes server-side FIRST; session death never touches the device token and vice versa.
5. **Auto-repair retirement (Phase 4):** `TryAutoRepairPairingAsync` silent invocation removed — its primitives move into the explicit Link/Re-link flows.
6. **Reconnect (Phase 5):** quadratic backoff + full jitter (cap 60 s), separate 429/Retry-After handling, confirmed-401-only credential verdicts.
7. **Tests (Phase 6):** 45 linking tests in `PrintShopCompanion.Infrastructure.Tests` (moved from App.Tests after the Windows-CI discovery gap — commit `877a538`): state machine (10-phase theory + stale-event safety), `LinkingService` vs a real ASP.NET fake server (link success/failure matrix, relink, unlink ordering, machineId stability, double-click safety), HTTP contracts — executed on both TFMs on Windows CI with real DPAPI.
