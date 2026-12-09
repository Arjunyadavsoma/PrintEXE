# PrintEXE (PrintShop Companion)

The Windows print agent of the Printelyx platform. Paired with a shop from the
web dashboard, it receives that shop's print jobs, prints them on the shop's
Windows printers, and reports honest outcomes back — including
*needs-review* whenever the physical result cannot be confirmed.

**Current generation: v2.0.0** — the connection stack and the UI were rebuilt
from scratch (see [`docs/REBUILD-v2.md`](docs/REBUILD-v2.md) for the
from-scratch / ported / removed mapping).

## Quick start (non-technical shopkeeper)

1. Install the MSI from the [releases](../../releases) page.
2. Open **PrintEXE** from the Start menu.
3. On the web dashboard open **Settings → Devices → Add device**, then either
   scan/launch the pairing link on this PC or paste the one-time token into
   the Link page.
4. Pick your default printer on the **Printers** page and press
   **Print test page** — a green result means the Windows spooler confirmed it.

## Build it yourself (developer)

```powershell
# On a Windows 11 PC (or cross-build from Linux with -p:EnableWindowsTargeting=true):
dotnet build PrintShopCompanion.sln -c Release
dotnet test PrintShopCompanion.sln -c Release
dotnet publish src/PrintShopCompanion.App/PrintShopCompanion.App.csproj -c Release -r win-x64
```

GitHub Actions builds, tests, packages (MSI) and smoke-installs on every push
to `main` and every `v*` tag (`.github/workflows/build-windows.yml`).

## Repository layout

```
├── .github/workflows/                     # windows-build (build+test+MSI+release), msi-validation
├── docs/                                  # contract history + the v2.0 rebuild report
├── installer/                             # WiX MSI source + validation harness
├── Directory.Build.props                  # single version source (BUILD_VERSION overridable)
├── src/
│   ├── PrintShopCompanion.Core/            # domain models, contracts (ICloudClient), options
│   ├── PrintShopCompanion.Shared/          # CompanionProtocol constants (the wire vocabulary)
│   ├── PrintShopCompanion.Infrastructure/  # Connection/ (CloudClient, CloudRealtime,
│   │                                       #  CloudLink, PairingService, CommandJournal)
│   │                                       # + the durable SQLCipher queue, the print engine
│   │                                       # (SumatraPDF + raw GDI), spooler watching, storage
│   └── PrintShopCompanion.App/             # WPF shell: Link, Status, Queue, Printers, Settings
└── tests/                                  # xUnit + FluentAssertions invariant suites
```

## Non-negotiables (project hard rules)

- **Never print a job twice** because of a reconnect or retry — the durable
  queue is idempotent on `JobId`; UncertainSpooled / OutcomeUnknown jobs are
  never auto-retried; ambiguous physical prints are parked for the operator.
- **Never report a job as printed just because an API call succeeded** —
  `ReportedPrinted` requires the Windows spooler to confirm physical printing
  first; a renderer exit code 0 is never fabricated into a confirmation.
- **Persist before processing** — every accepted job is written to the queue
  before any rendering starts; every credential is DPAPI-persisted before the
  pairing call returns.
- **Authenticate every device** — every backend request carries the device
  token (`Authorization: Bearer`); tokens are revocable from the website; a
  401 clears the local credential and never retries.
- **Never expose device credentials in logs** — the `DeviceTokenRedactor`
  enricher strips `*Token` / `*Secret` / `*Password` from log events.
- **Honest command semantics** — `outcome_unknown` is terminal and never
  auto re-executed; `restart_application` reports success only when the
  post-restart process is its own evidence (restart-marker journal).

## Pairing (v2.0)

Two paths, one outcome — a DPAPI-persisted device token at
`%LocalAppData%\PrintShop\Companion\Security\device.dat`:

1. **Ticket (QR / URI scheme)** — the site mints a 5-minute single-use
   ticket; `printshop://pair?ticket=…` (or the legacy
   `printshopcompanion://`) launches the app with it pre-filled.
2. **Pasted token** (contract §15c) — the shopkeeper mints a token on the
   web and pastes it into the Link page; it is validated live via
   `GET /agents/me` before anything is persisted.

The companion speaks the companion-v1 contract
(SSOT: the SaaS repo's `docs/integration/COMPANION_V1_CONTRACT.md`, v1.3) —
REST + Socket.IO realtime with a §13 REST-poll fallback, 15-second
heartbeats, and lease renewal while a print is physically in flight.
