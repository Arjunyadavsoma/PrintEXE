# PRINTEX SYNC FAILURE MATRIX

How the v1.2.0 client behaves under every synchronization failure mode the
brief requires. "Cloud" = Printelyx SaaS; "local" = SQLCipher queue.

| Failure | Behavior | Recovery | Guarantee |
|---|---|---|---|
| Internet disconnection | Socket drops; HTTP poller keeps trying with backoff; queue keeps processing already-downloaded jobs; UI shows Offline pills | Reconnect with capped backoff+jitter; snapshot pull reconciles | No job lost — pending jobs wait server-side |
| Server restart under agent | Poll errors are swallowed (classified); agent stays alive | Next poll/socket picks up; state refetched | No crash (v1.0 fix §3.3 of the working model) |
| Agent (app) restart mid-job | In-flight rows replayed at startup (`ReplayInFlightAsync`); un-verifiable spooler outcomes park as UncertainSpooled | Operator resolves; reprint is explicit | Never auto-reprints an ambiguous print |
| Job dispatch missed (socket down) | HTTP pending poll (2s) delivers the job | First-wins claim on both paths | At-least-once delivery, exactly-once execution (claim) |
| Duplicate `job.dispatch` (reordered/replayed) | Enqueue idempotent on jobId; claim is server-side atomic first-wins | Loser receives `skipped` | No double print |
| Download interrupted / corrupted | `.tmp` never renamed; SHA-256 mismatch → job failed with precise reason; corrupted file never printed | Retry from queue | Corrupt files never reach the spooler |
| Signed URL expired (900s) | Re-pull pending on next poll for a fresh URL (EnqueueFreshUrl path) | Automatic | No dead-end jobs |
| Lease lost to another agent | Ownership checks (`JobOwnershipValidator`) + server claim arbitration | Loser skips; winner proceeds | Single executor per job |
| Spooler/printer failure | Classified failures (Transient → backoff+jitter; Corruption → quarantine; DiskFull/Permission → stop with diagnosis); printer-offline detection via watcher | Circuit breaker (60s probe) auto-resumes | Queue never discards jobs |
| Uncertain physical outcome | Persisted intent + spooler submission id + progress checkpoints; crash reconciliation routes to UncertainSpooled/OutcomeUnknown | Operator: Resolve as completed / failed (cloud-confirmed) or explicit Reprint | Ambiguity never triggers automatic reprint |
| Cloud ack of status lost (network blip after print) | Local terminal state `Printed` persists; `ReportedPrinted` only after 2xx; replay on restart re-reports (idempotent (taskId, attempt, status) dedup cloud-side) | Duplicate report absorbed (`duplicate` arm) | Completion eventually recorded; no double report side-effects |
| Device revoked mid-shift | `agent.revoked`/`device.revoked`/kick events → credentials cleared, navigation to Device Link; no new jobs accepted; in-flight job finishes or parks per outcome rules | Explicit re-pair with a fresh ticket | Revoked device reads no shop data |
| Multiple concurrent agents (2 PCs) | Atomic claim arbitration (server) + ownership validation (client) | One winner per job | Same as lease-lost row |
| Command delivery duplicated | Durable command store dedup by commandId; executing-commands recovered as `outcome_unknown` (never re-executed) | Server TTL expiry = unconfirmed, by contract | Side-effects (test print) never auto-repeated |

Known residual gaps (documented, not hidden):

1. **Lease renewal** for very long physical prints — the claim model
   covers the PC executor's job sizes; the mobile executor exercises
   renewal. If print jobs exceeding the claim window appear, wire
   `/jobs/:id/lease/renew` (endpoint exists cloud-side).
2. **Offline pending-ack queue for status reports** — the local queue
   persists terminal states and replays them; a fully offline outbox for
   non-terminal progress reports is future work (SyncEngine's pending-ops
   outbox covers order operations today).
