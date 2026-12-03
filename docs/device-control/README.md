# Unified Multi-Device Control — PrintEXE (Windows) Documentation

**Program:** PRINTELYX — Unified Multi-Device Control · **Branch:** `feat/unified-device-control` · **PR:** PrintEXE#5

The program's canonical documentation set lives in the SaaS repository (`printshop-saas/docs/device-control/`) — both repos share one program. This index maps the Windows-side deliverables to it.

## Program documents (SaaS repo, shared)

| Document | Windows-side relevance |
|---|---|
| `BASELINE-AUDIT.md` (+ this repo's Phase 0 audit below) | The verified baseline both audits established. |
| `ARCHITECTURE-DECISIONS.md` | The 15 ADRs; the agent implements ADR-2 (wake-not-enroll), ADR-7 (command substrate), ADR-10 (desired-state client), ADR-11 (in-flight signal), ADR-13 (kill-switch), ADR-14 (updater/tag-guard), ADR-15 (capability negotiation + credential format). |
| `SECURITY-THREAT-MODEL.md` | T2/T3 (credential theft/cloning — DPAPI + documented residuals), T15/T21 (updates — digest verification, tag guard), T18 (malicious documents — renderer isolation). |
| `COMMAND-REFERENCE.md` | The 23-type registry this agent executes; `CommandType` mirrors it exactly (lockstep drift-guard tests both sides). |
| `DEVICE-STATE-MACHINE.md` | The agent-side 13-state `DeviceLinkPhase` lifecycle (T1–T30) implemented in `Linking/DeviceLinkState.cs`. |
| `API-CONTRACTS.md` | The device-surface contracts this agent consumes (commands, device-config, shop-snapshot delta, jobs claim/release). |
| `OPERATIONS-RUNBOOK.md` | Release process (tag-only), version guard, incident playbooks. |
| `IMPLEMENTATION-REPORT.md` | Phase-by-phase delivery record with evidence. |

## This repository's documents

| Document | Content |
|---|---|
| `BASELINE-AUDIT.md` | Phase 0 Windows-side audit: solution structure, device identity/linking (10-state machine + the 17-state target gap), HTTP backend/auth classification, background services (Incident C residual), printer integration (discovery/sync/execution/uncertainty tri-state), realtime/sync client, diagnostics/updater/installer, Incident D mechanism, 10 open items — every one now dispositioned (see IMPLEMENTATION-REPORT §1). |

## Where the Windows-side program code lives

| Capability | Code |
|---|---|
| commands.v2 wire set + execution | `Core/Models/CommandModels.cs` (`CommandType`), `Infrastructure/Commands/CommandExecutor.cs` |
| Capability advertisement | register + heartbeat (`commands.v2`) |
| Kill-switch (Incident C) | `Core/Services/CloudWorkGate.cs`; consulted by `Printers/PrinterSyncService.cs`, `Sync/SyncEngine.cs`; tripped by the App's 401/403 breakers |
| Desired-state client (ADR-10) | `IPrintShopBackend.GetDeviceConfigRawAsync/AckDeviceConfigAsync` + `HttpPrintShopBackend` |
| Client delta sync (ADR-15.5) | `IPrintShopBackend.GetShopSnapshotDeltaAsync`, `HttpPrintShopBackend`, `Sync/SyncEngine.PullDeviceSnapshotDeltaAsync`, `Core/Services/ShopDataStore.ApplyOrderDelta` |
| Credential bundle (single format) | `HttpPrintShopBackend.ReadPersistedDeviceToken/ReadPersistedBundle/PersistDeviceTokenAsync` + `Storage/DeviceTokenStore.cs` |
| Safe restart (ADR-14.4) | `Core/Services/RemoteControlHooks.cs` + `App.xaml.cs` (`RequestApplicationRestart` wiring, `RestartApplicationSafely`, `JobProcessor.IsProcessing` guard) |
| State machine extensions | `Linking/DeviceLinkState.cs` (Updating/Offline/RecoveryRequired) + App/MainWindow observers |
| Version guard (Incident D) | `.github/workflows/build-windows.yml` (tag-only distribution; CI artifacts marked NOT-FOR-DISTRIBUTION) |
