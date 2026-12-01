# Device Linking — PrintEXE Doc Index

**Canonical cross-repo documentation lives in `printshop-saas/docs/device-linking/`** (single source of truth; this repo implements the Windows side):

| Canonical doc (printshop-saas) | PrintEXE relevance |
|---|---|
| `PHASE-0-BASELINE.md` | verified current state incl. PrintEXE inventory (mirrored here) |
| `OPEN-SOURCE-ARCHITECTURE-RESEARCH.md` | design rationale (state machine ← Tailscale; provisioning gate + machineId ← RustDesk-inspired, reimplemented; no AGPL code) |
| `ARCHITECTURE.md` | the linking journey, credential lifecycle rules R1–R5, component responsibilities incl. PrintEXE changes |
| `API-CONTRACTS.md` | request/response contracts PrintEXE implements (register/me/heartbeat/unlink calls, error-code table) |
| `STATE-MACHINE.md` | **the** PrintEXE state machine (T1–T22) and credential-survival matrix |
| `SECURITY-THREAT-MODEL.md` | binding rules: password handling, DPAPI storage, never-log lists |

## PrintEXE implementation summary (Phases 3–5)

1. **Login inversion (Phase 3):** email + password primary journey; pairing-code/token paste behind an "Advanced" expander (labeled recovery path). No token strings in the normal journey.
2. **Device Link page (Phase 3):** new `DeviceLinkView`/`DeviceLinkViewModel` with States A–E (§6 of ARCHITECTURE.md); actions Link / Refresh connection / Reconnect / Unlink (confirm) / Sign out.
3. **State machine (Phase 4):** new `DeviceLinkState` coordinator owning `SignedOut … NetworkUnavailable` (STATE-MACHINE.md §1); replaces implicit `devicePaired`/`sessionRestored` booleans in `App.xaml.cs`.
4. **Credential rules (Phase 4):** `StoredCredentials` gains `MachineId` + `AgentId` (additive, DPAPI bundle unchanged otherwise); sign-out clears session only; unlink revokes server-side FIRST; session death never touches the device token and vice versa.
5. **Auto-repair retirement (Phase 4):** `TryAutoRepairPairingAsync` silent invocation removed — its primitives move into the explicit Link/Re-link flows.
6. **Reconnect (Phase 5):** quadratic backoff + full jitter (cap 60 s), separate 429/Retry-After handling, confirmed-401-only credential verdicts.
