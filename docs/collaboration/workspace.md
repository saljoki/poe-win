# Unified Workspace, Dashboard & Remote UI (C24)

C24 extends the local loopback Rooms UI in `src/Poe.Collaboration.Web/**` into a five-surface unified operator workspace (**Collaborate**, **Engineering**, **Live**, **Memory**, and **Connect**) while preserving all v1 `/collaboration/*` and `/api/v1/collaboration/*` routes, security headers, and operator console ergonomics.

**Status:** Offline fixture verified; v2 surfaces default **disabled** until their owning tracks merge and C27 explicitly composes them. No public listener is created or permitted.

## Surfaces & independent mount boundaries

The host decides which surfaces are on (`surfaces[].enabled` in the overview). Only those have a tab, and with Collaborate alone there is no tab bar. A `#surface=<id>` link to a surface that is off still opens its page, which says why it is off, and shows its tab for as long as it is open. While the overview cannot be read, the tabs already on the page stay.

| Surface | Default state | Purpose & boundaries |
|---|---|---|
| **Collaborate** | Enabled (v1 default) | Full local Rooms UI (dynamic agents, rooms, messages, synthesis, unresolved disagreements, activity, budget/usage). The v1 room creation dialog stays strictly Roundtable-only (`POST /api/v1/collaboration/rooms`) until a separately negotiated v2 create endpoint exists, while the summary card displays advertised host strategies read-only. |
| **Engineering** | Disabled | Scoped artifacts, pending plan/decision approvals with explicit digests, and workflow progress. Pending decision buttons disable while in flight, reuse the exact `idempotencyKey` on retry after dropped/ambiguous responses, and reconcile settled decisions on every 3-second overview refresh. Shows a clear feature-disabled status with zero fake actions when disabled. |
| **Live** | Disabled | Unified interactive provider sessions (C25) and session usage telemetry (`Unknown` / `Partial (incomplete)` / `Measured`). Disabled with zero fake start controls until C25 + explicit enrollment. |
| **Memory** | Disabled / unmounted | Persistent single-instance mount container (`#surface-memory-mount`, `data-owner-track="C29"`) reserved for `#117` (`Features/Memory/**`). C24 never edits `Features/Memory/**`, never recreates `#surface-memory-mount` on unrelated tab switches or refreshes, mounts once when enabled, calls `update()` on refresh, and calls `unmount()`/cleanup when disabled or unregistered. |
| **Connect** | Disabled (loopback only) | Transparently displays local loopback boundary (`LoopbackOnly = true`, `PublicListenerAllowed = false`, `RemoteAccessEnabled = false`) and required opt-in security gates. Never exposes fake remote-enable toggles or a public listener. |

## Security & compatibility invariants

- **Loopback-only binding:** `WorkspaceEndpoints.MapWorkspace` rejects any non-loopback `Uri` at startup and refuses non-loopback peer IPs, mismatched `Host` headers, and mismatched schemes (`403 Denied`).
- **Authorized operations only:** Every GET and POST requires an authenticated operator `Caller` (rejecting anonymous callers and reserved `Message.SystemSenderId` with `401 Unauthorized`).
- **CSRF & Origin protection:** Every POST requires exact `Origin`, `X-Poe-Operator: 1`, `application/json`, `schemaVersion: 1`, valid UUID `idempotencyKey`, and a 64 KiB streaming body cap.
- **Idempotent decision retries & live reconciliation:** `DecisionAttemptTracker` blocks concurrent double-clicks, retains the exact `idempotencyKey` across dropped/503/invalid responses until reconciled, and drops keys once periodic overview refreshes report a settled decision.
- **XSS-free rendering & strict CSP:** All assets (`index.html`, `rooms.css`, the three `design-*.css`, `design.js`, `rooms.js`, `api.mjs`, `workspace.mjs`, `surfaces.mjs`) use `createElement` + `textContent` exclusively with zero `.innerHTML`, zero `eval`, zero external URLs, and zero inline event handlers, served under `Content-Security-Policy: default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'`, `X-Frame-Options: DENY`, `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`, and `Cache-Control: no-store`.
- **Unknown usage clarity:** `UsageStates.Unknown` always renders as `Unknown` (never `0`), distinct from `Partial (incomplete)` (`N reported · partial`) and `Measured` (`N`).
- **Accessibility, deep-link routing & responsiveness:** Five-surface navigation implements WAI-ARIA `tablist` / `tab` / `tabpanel` with `ArrowLeft`/`ArrowRight`/`Home`/`End` keyboard navigation between the tabs on show, visible focus outlines, durable `#surface=<id>` deep-links across reloads and inventory refreshes alongside v1 `#<room-uuid>` links, and zero horizontal overflow at both `390px` and `1280px` viewports.

## Verification

```bash
dotnet run --project tests/Poe.Collaboration.Web.Tests -c Release
node tests/Poe.Collaboration.Web.Tests/demo-wire.mjs | dotnet run --project tests/Poe.Collaboration.Web.Tests -c Release -- --decode-demo
node --test tests/Poe.Collaboration.Web.Tests/rooms.test.mjs tests/Poe.Collaboration.Web.Tests/workspace.test.mjs
node tests/Poe.Collaboration.Web.Tests/workspace-browser.mjs
```

## Integration notes (C27 / C29 / C13 / C25 / C30)

- C27 mounts `MapWorkspace(origin, provider, authenticate)` alongside `MapRooms(...)` on the existing loopback operator listener and supplies an `IWorkspaceProvider` backed by C13 (agents), C18 (modes), C23 (engineering), C25 (live), C29 (memory), and C30 (artifacts & usage).
- C29 (`#117`) registers its independent Memory UI into `#surface-memory-mount` by importing `{ registerMemoryFeature }` from `/collaboration/workspace.mjs` (`Features/Memory/**` supplies `{ mount(slot, state), update?(slot, state), unmount?(slot) }` or a mount function returning a cleanup callback).
- Cross-machine/remote control remains deferred until a separately reviewed and approved authorization design exists.
