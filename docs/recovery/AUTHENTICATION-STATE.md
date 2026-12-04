# PRINTELYX Recovery — AUTHENTICATION-STATE (PrintEXE)

> The 2026-12-04 "Not signed in" crash: architecture, root cause, fix, and
> the authoritative state model. Generated 2026-12-04.

## The crash

```
System.InvalidOperationException: Not signed in
  at HttpShopBackend.EnsureAuthenticated()
  at HttpShopBackend.SendAuthedAsync()
  at HttpShopBackend.RegisterDeviceForLinkAsync()
  at LinkingService.LinkAsync()
  at DeviceLinkViewModel.LinkAsync()
```

The shopkeeper signed in, navigated to Device Link, clicked Link — and the
app crashed with "Not signed in" even though they WERE signed in.

## Root cause

`HttpShopBackend` and `HttpPrintShopBackend` are registered as **typed HTTP
clients** (`services.AddHttpClient<IShopBackend, HttpShopBackend>(…)`), which
are **transient**: every DI resolution constructs a new instance. Both kept
their credentials in **instance fields** (`_session`, `_token`).

- The App restored the session on ONE instance at startup (`RestoreSession`).
- `LinkingService`'s factory (`() => sp.GetService<IShopBackend>() as
  HttpShopBackend`) resolved a **different, fresh instance** for the Link
  action.
- That instance's `_session` was null → `EnsureAuthenticated()` threw.

`HttpPrintShopBackend` carried a band-aid (Defect C): a per-instance lazy
DPAPI disk restore (`TryRestoreTokenFromDiskSync`). The ACCOUNT session had
none — and the band-aid still let instances diverge after a token rotation
(instance A rotates; instance B re-restores the OLD credential from disk).

Historic tests missed the entire bug class by manually constructing and
reusing ONE instance — the DI container was never in the test path.

## The fix (commits 9005cca + 226dd7e + 04fd864)

**Transport stays transient; only the STATE is shared.**

`Core/Services/AuthSessionState` — one process-wide, thread-safe singleton:

| Concern | API |
|---|---|
| Account session | `CurrentSession`, `IsAuthenticated`, `SetSession`, `ClearSession`, `RevokeSession` |
| Session events | `SessionChanged(ShopSession?)`, `SessionRevoked` (fired once per transition, outside the gate) |
| Cached shop profile | `CurrentShop`, `SetShop`, `ClearShop` |
| Device credential | `CurrentDeviceToken`, `HasDeviceToken`, `SetDeviceToken`, `ClearDeviceToken`, `DeviceTokenChanged` |
| Device registration | `CurrentDevice`, `SetDevice`, `ClearDevice`, `DeviceChanged` |

Consumers:
- `HttpShopBackend` — every session read/write goes through the state;
  `SessionChanged`/`SessionRevoked` forward to it; the refresh-401 path calls
  `RevokeSession()` (clears + raises once).
- `HttpPrintShopBackend` — device token through the state; pair candidate,
  rotation (persist-before-switch), unlink; the lazy DPAPI restore now
  PUBLISHES to the state (one restore, every consumer sees it).
- `LinkingService`, `JobProcessor`, `SyncEngine`, `SocketIoRealtimeClient`,
  `CommandPoller`, heartbeat, UI — all observe the same state at the same
  moment (transient instances read it on every call).

Independence invariants (device-linking ARCHITECTURE.md R1–R5): sign-out
never touches the device credential; unlink never touches the session; a
failed link never wipes the session.

## Regression gates (AuthSessionStateDiTests — REAL DI container)

1. Typed clients remain transient (transport hygiene preserved).
2. `AuthSessionState` is a process-wide singleton.
3. Session restored on one instance is visible to a freshly resolved instance.
4. **The Dec-4 crash path**: factory-resolved backend after restore no longer
   throws and sends the correct bearer token.
5. Refresh rotation on one instance observed by the other (1 HTTP round-trip,
   correct rotated token on the wire).
6. Sign-out observed by the other instance (and "Not signed in" then throws
   CORRECTLY — after a real sign-out).
7. Server-confirmed revocation clears state and fires exactly once.
8. Device token paired on one print backend observed by another.
9. Token-change notifications fire exactly once per transition.
10. Account sign-out never touches the device credential.

Plus the existing `RefreshSingleFlightTests` (single-flight rotation, 401
revocation semantics) — each backend now constructed with an isolated state.
