# Alpha dashboard (A04, #177)

The Alpha 0.1 room workflow runs inside the existing Rooms workspace (`/collaboration/`). There is no second app and
no redesign: the same rail, Collaborate panel, conversation, details column and create dialog are reused.

## When it is active

On load the page asks `GET /api/v1/collaboration/alpha/status`.

| Answer | Dashboard |
|---|---|
| 404 (route not mapped: feature off) | The unchanged v1 Rooms controller runs. No alpha text, brief field or controls appear. |
| Valid `AlphaStatus` | The alpha controller takes over the Collaborate panel. The v1 workspace summary card is hidden. |
| 401, 403, 503, transport loss or a malformed answer | Nothing protected is shown; it keeps asking every 3 s. v1 controls are parked until the host answers. |

The route shapes are specified on #174/#177 (comment "A04 → A01 route request"). The client side is in
`src/Poe.Collaboration.Web/wwwroot/alpha.mjs` (validators, envelope client, idempotency, fixed text) and
`alpha-ui.mjs` (DOM controller). Field names are checked strictly. If A01 changes a name, only `alpha.mjs` and the
fixture change.

## Operator workflow

1. **Agents on this host.** Every agent the host reports, labelled with provider, `Native` or `Synthetic`, and
   `Enrolled`, `Eligible, not enrolled` or `Disabled`, its health (ready, sign-in required, usage limit and so on), any
   usage hold, and setup guidance. Guidance is fixed text chosen by code. Enrolment and sign-in happen outside the
   browser (see the alpha onboarding guide). The page has no credential field and shows no token.
2. **New room.** Name, mode, brief, 2–3 participants with roles, and a budget limited by the host's maxima. Modes
   that are not available are listed as disabled with their reason. An agent can be ticked only if the host marks it
   `selectable` **and** it is enrolled, ready, has no usage hold and supports the mode. This is checked again at
   submit against the latest status. The browser never sends an ineligible seat.
3. **Draft.** The brief can be edited (`editBrief`). Only the controls in the room's `allowedActions` are shown.
4. **Running.** Independent assessments and peer discussion appear with attribution: role, seat name, a
   `Native`/`Synthetic` tag, phase and round. The operator steers with a message to everyone or to one seat.
5. **Pause / Resume / Cancel** as allowed. A usage hold pauses the room with a banner naming the seat, and Resume is
   not offered. There is no paid fallback.
6. **Outcome.** The synthesis, plus unresolved disagreements with the seats that hold them.
7. **History.** The rail lists retained rooms, most recently updated first. After a host restart, running rooms come
   back paused. Selecting one reopens its brief, transcript and activity.

The banner at the top always states the host runtime: synthetic exercise, native agents, or mixed.

## Safety behaviour

- All text is set with `textContent`. The CSP stays `script-src 'self'; style-src 'self'`.
- **Validate, then render.** Each 3-second cycle reads status, the room list, the selected room and its feeds, and
  validates all of them before anything is drawn. A feed page is applied whole or not at all.
- **Withhold on failure.** On 401, 403, 503, transport loss, a malformed answer, or a POST receipt that does not move
  the room forward, the page clears and forgets every room title, brief, message, roster entry and outcome. It keeps
  only the selected room id, so a later valid answer reloads that room from the start. If the feature disappears
  (status 404 under a running alpha page), the page withholds everything and does not fall back to v1.
- **Idempotency.** There is one key per (route, fields, expected version). The key is reused only after an ambiguous
  outcome (transport loss, `unavailable`, malformed reply). Any definite answer retires it. A second click while a
  request is pending is ignored.
- **Feedback.** Refusals show fixed text: `hostBusy`, `staleVersion` (then a refresh), `invalidState`, `denied` (with
  the key/token hint for brief, title and steer text) and `tooLarge`.

## Tests

```bash
node --test tests/Poe.Collaboration.Web.Tests/rooms.test.mjs tests/Poe.Collaboration.Web.Tests/workspace.test.mjs   # includes alpha.test.mjs
dotnet run --project tests/Poe.Collaboration.Web.Tests -c Release                                                   # asset serving
node tests/Poe.Collaboration.Web.Tests/alpha-browser.cjs        # Chromium + installed Playwright; ALPHA_SHOTS=<dir> saves screenshots
node tests/Poe.Collaboration.Web.Tests/browser.cjs              # v1 regression
node tests/Poe.Collaboration.Web.Tests/workspace-browser.mjs    # C24 regression
```

`alpha-fake.mjs` mocks the A01 routes in memory: synthetic, deterministic, with no model or network calls. It
enforces operator headers, exact bodies, receipt replay and conflict, stale versions, one active room, ineligible-seat
and secret-text refusal, usage holds and restart recovery. A green fixture is not live acceptance. The native
two-seat and three-seat proofs remain owner gates under #173.
