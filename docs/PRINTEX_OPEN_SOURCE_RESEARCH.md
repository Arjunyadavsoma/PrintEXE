# PRINTEX OPEN SOURCE RESEARCH

Evaluation record for the seven references in the platform-revamp brief.
Policy: inspect license first, adopt only what fills a real gap — PrintEXE
already has a mature token-based design system, so a UI-framework swap is
churn unless it unlocks capability.

| Project | License (verified) | What it offers | Decision | Reason |
|---|---|---|---|---|
| [lepoco/wpfui](https://github.com/lepoco/wpfui) | MIT | Fluent design system for WPF (Fluent window, nav view, controls) | **Not adopted** | PrintEXE v1.1.0 shipped its own token system (#334E68/#5B4BC4, light+dark) with working NavRail/StatusPill/Card components. Adopting WPF UI re-skins everything for zero workflow gain and adds a dependency on a third-party design cadence. Revisit only if the app adopts Fluent-native window chrome (Mica) — a visual bet, not a functional one. |
| [MahApps.Metro](https://github.com/mahapps/mahapps.metro) | MIT | Mature theming + dialogs + flyouts | **Not adopted** | Same class of churn. PrintEXE's dialogs are native MessageBox (deliberately — zero-dependency, OS-consistent); theming is token-driven already. |
| [KDE/print-manager](https://github.com/KDE/print-manager) | GPL-2.0+ | CUPS printer management UX reference | **Reference only — no code** (GPL incompatible with this repo's license posture for direct inclusion) | Used as UX reference for printer status vocabulary (idle/processing/stopped mapping). PrintEXE talks to the Windows spooler, not CUPS; the valuable idea — honest per-printer state + per-job outcome evidence — is already implemented (SpoolerChangeWatcher + PrinterStatusMapper). |
| [PaperCut NG/MF feature set](https://www.papercut.com/help/manuals/ng-mf/common/feature/) | Proprietary (docs reference) | Hold/release queues, rules, quotas | **Concept adoption only** | Hold/release with never-claim-held guarantee + operator resolution of uncertain outcomes — implemented v1.0–v1.1 against the Printelyx cloud contract. Quotas/billing rules are out of scope for Printelyx's commission-free model. |
| [jahmed-cloud/OpenPrint-Server](https://github.com/jahmed-cloud/OpenPrint-Server) | MIT (checked at clone) | Print server with job queue | **Not adopted** | Printelyx's cloud is the queue authority; embedding an open-source print server would create the exact second-source-of-truth the architecture forbids. |
| [isuruwa/printdash](https://github.com/isuruwa/printdash) | MIT | Print dashboard UI | **Reference only** | Confirmed the "one board, every device, live status" layout PrintEXE v1.1 already implements against real data (no code taken; the gap printdash fills — web dashboards — is owned by the Printelyx web app). |
| [jthy10/TapQueue](https://github.com/jthy10/TapQueue) | MIT | Print queue tooling | **Reference only** | Small utility; queue semantics (claim/complete) already strictly stronger via the cloud's atomic first-wins claim. |

**Net result: zero new dependencies.** The value extracted was conceptual
(status vocabulary, hold/release discipline, board layout) — all already
shipped or recorded as gaps in `PRINTEX_FINAL_AUDIT.md`.
