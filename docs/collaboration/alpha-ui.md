# Alpha dashboard (A04, #177)

The Alpha 0.1 room workflow runs inside the Rooms workspace (`/collaboration/`). The page opens on **All rooms**: the
form for a new room, then the rooms so far. Write the brief and give two or three agents a role, which also ticks them.
Nothing is sent until **Create room**, and no agent runs until **Start room**. The room name is optional: without one, the
room takes the first sentence of its brief. The form keeps its text while the page refreshes, and an agent that is not
ready for a moment comes back with its tick and role. A form that the operator typed also survives a network interruption
or a temporary service outage, with its agents and time limit, so that sending it again repeats the same request and creates
no second room. The page clears it when authorization is lost, the host refuses the session, an unexpected response arrives,
the room is created or the page reloads. A form filled by **Same brief again** holds text that came from the host. It is
cleared on every failure, with anything typed into it since.

## The three designs

**Design**, at the top right, switches the whole page between three layouts:

| Design | Layout | On a phone |
|---|---|---|
| **Side by side** (the default) | A column per agent, a row per stage, so answers to the same question stand next to each other | One column, in the order the turns were written |
| **Native** | Plain Windows look in two panes: the answer, the running turn and the note box above, the turns below with a column per agent, or one agent's turns only | One column |
| **Ledger** | A numbered log, one line per turn until it is opened | One column |

They share one document (`index.html`), one controller and every check in it. A design is one stylesheet,
`design-side-by-side.css`, `design-native.css` or `design-ledger.css`, on top of the shared `rooms.css`, so it can change how something looks
but not what the page does. `design.js` applies the choice before the page is first drawn. The choice is per browser: the
page keeps the design's name in `localStorage` under `poe.design` and stores nothing else, no room, brief or message. An
unknown name counts as the default. To remove a design, delete its stylesheet, its `link` and `option` in `index.html`, its
name in `design.js`, and its lines in `RoomsEndpoints.cs`, `demo.mjs`, the tests and the `rooms-browser` job of
`native-windows.yml`.

## When it is active

On load the page asks `GET /api/v2/collaboration/availability`. That is the A01 host contract in
[alpha-host.md](alpha-host.md) (#174/#184).

| Answer | Dashboard |
|---|---|
| 404 (feature off: route not mapped) | The v1 Rooms controller runs in the shared layout, with its rooms listed on the left (below on a phone) and the final synthesis above the conversation. |
| A valid availability answer | The alpha controller takes over the Collaborate panel. The v1 workspace summary, budget fields and activity list are hidden. |
| 401, 403, 503, transport loss or a malformed answer | Nothing protected is shown. The page keeps asking every 3 s, and v1 controls are parked until the host answers. |

The client is in `src/Poe.Collaboration.Web/wwwroot/alpha.mjs` (validators, envelope client, idempotency, fixed
text) and `alpha-ui.mjs` (DOM controller). They use:

- `GET /availability`, `GET /agents`, `GET /rooms`, `GET /rooms/{id}`
- `GET /rooms/{id}/messages?after&limit=100`, following `nextAfter` until it is null
- `POST /rooms`
- `POST /rooms/{id}/{edit-brief|start|steer|pause|resume|cancel}`
- `GET /account-holds` and `POST /account-holds/release` (#199, see [Account holds](#account-holds))

All requests use the `{schemaVersion:1,data}` envelope, the exact origin and `X-Poe-Operator: 1`. Field names are
checked strictly. A shape change in A01 fails `alpha.test.mjs` and the fixture, rather than falling back to v1.

## Operator workflow

1. **Agents on this host.** The form lists each agent with its model. If one cannot take a
   seat, fixed guidance text says why, chosen by the host's reason code. Without a reason code, the signals that block it
   are listed (enrolment, eligibility, authorization, quota). Enrolment and sign-in happen outside the browser (see the
   alpha onboarding guide). The page has no credential field and shows no token.
2. **New room.** Brief, 2–3 agents with roles, an optional name, the mode if the host reports more than one, and a time
   limit of 1–60 minutes after start. A seat can be ticked only if the host reports it `selectable` **and** it is enrolled,
   eligible, authorized and has quota available. This is checked again at submit against the latest catalog. The
   browser never sends an ineligible seat.
3. **Draft.** The room shows its plan: every turn, in order, as **Not written yet**. The brief can be edited (`editBrief` → `/edit-brief`). Only the controls in `allowedActions` are
   shown. Start is absent while another room is active, and the page names that room. Start with an unsaved change to the brief
   asks for it to be saved or discarded first.
4. **Running.** The turns stand under **First views**, **Replies** and the answer, in the order of the host's plan
   (`turns` in the room view). The page says which turn is being written, by whom and for how long; the text arrives when
   the turn ends. Each turn is attributed to role and seat name. The prompts the host writes to open each reply are left out of the count and
   shown, marked "Poe", only on request. A note to all agents (`steer`) stands with the turns it came after. Agents read it at the
   start of a turn, so the note box closes when the last turn starts, unless a note is being written in it.
5. **Pause / Resume / Cancel room** as allowed. A room that the host paused or ended shows the reason, for example "the host
   stopped; check the transcript before resuming". So does a room that ended at its deadline or budget. A turn that
   failed or ran out of time stops the room: the page says which agent it was, why it failed if the host has a reason and, if
   every agent of the room can still be chosen, that the same brief can be tried again after a cancel. The operator's own pause or cancel needs no explanation. A paused room that
   can only be cancelled is **Stopped**, not Paused: one whose turn ended without an answer, which includes a pause that reached
   the turn too late, and one whose time limit ran out. The page says which, and takes no note for it. A held seat is named. Resume is not offered while a seat
   is not ready, and there is no paid fallback.
   After a non-success turn settlement (`peer.turnUnknown`, `engine.recoveredUnknown`, `peer.usageLimited`,
   `peer.authRequired`, `peer.turnFailed`, `peer.timedOut`, and the other policy or outcome refusals), the dashboard offers **only
   Cancel** and no steering. It does this even if the host still lists resume, because the next claim would be refused.
   If a turn was refused or failed, a second line gives the host's reason (`refusal` or `failure`), in words for the common
   codes and as a neutral label otherwise.
   After `peer.usageLimited` or `peer.authRequired`, that room's seats stay unselectable for the rest of the page
   session, even if `/agents` still reports them available. Any agent `reason` code also blocks selection.
6. **Outcome.** The answer and the points still open appear above the conversation, once, with **Copy answer**. Each open
   point names the participant who raised it. Points can be open before there is an answer. A closed room has no note box, and offers **Same brief again**, which fills
   the form for a new room and sends nothing.
7. **All rooms.** The start page lists retained rooms, most recently updated first. After a host restart, a running room comes
   back paused, or completed if it was over. Selecting it reopens its brief, transcript and outcome.

8. **Account holds.** The start page lists each enrolled native seat account and lets the owner release
   a verified hold. The list is folded while no account is held. See [Account holds](#account-holds).

**Practice or real.** The page calls the host's `synthetic` agents *practice agents* and its `native` agents *real agents*.
The start page states which the host has and, when real agents are off, the host's reason. An open room says it once, beside
its title: `Practice agents`, `Real agents` or `Practice and real agents`. A `mixed` host also names the kind on every
agent and in the room list, and a room that seats both kinds names it on every agent's message. The list names it as well
when the host has kept rooms from before it changed from one kind to the other.

**Tabs.** Engineering, Live, Memory and Connect have a tab only when the host has switched them on. With Collaborate
alone there is no tab bar. A `#surface=` link to one that is off still opens it and says why it is off.

**An open room** starts with its title. The room list is one step back, under **All rooms**. The brief stays on show, cut to a
few lines with **Show in full** when it is long. The time limit and the token usage are folded under **Time and usage**.

**Keyboard.** A room that was just created, or opened from the list by keyboard, takes the focus to its title. After a command
the focus is back on the control that sent it, or on the title if that control is gone. A turn that arrives does not take it
away. On a phone (up to 46rem wide) controls are at least 44 pixels high.

## Account holds

A settled usage limit, sign-in failure or Unknown turn holds that seat's account in every room until the owner
releases it ([procedure](alpha-room-recovery.md#release-an-account-hold), #176/#199). The dashboard shows the host's list
and sends the owner's release. The host decides what can be released and checks every guard again on release.

- **Where.** The **Account holds** section of the start page. An open room shows **Review account holds** if one of its agents
  cannot be chosen now and the list has a hold for that agent's account. The button opens the start page with focus on that
  room's account. The list is read in the same validate-then-render cycle as the rest of the page. It is also read while
  an open room has an agent that cannot be chosen.
- **Per account.** The provider, the seat's availability and its A02 seat record, and the agents on the account. The
  account key, which holds the Windows account's SID (`codex-S-1-5-21-…`), is folded under **Account ID**. Each current hold shows its reason, its room and event, the seat and when it began.
  A hold that only the seat's record has comes without a room, a seat and a time. Two states keep an account held without
  a hold that the host can list: a seat record that it cannot read, and a turn of this run whose end was not saved. They count
  as a hold, and the text says what to do.
  Release history lists every earlier release, newest first, with the attestation and the host's evidence: when the
  seat hold was cleared, when the seat was seen Ready, or for an Unknown turn when the host confirmed that no client
  of the seat was still running.
- **Release.** Only a hold the host marks `releasable` gets a form. The mark must agree with the seat listed beside it,
  as the host decides both from one observation: every releasable hold needs a readable seat record. A usage hold
  also needs no Unknown seat, and a sign-in hold the seat Ready. Neither may come with the host's own `seat.unavailable` (a
  status it could not read). While the record still has a launch that never ended, the seat may report Unknown: the release
  ends that launch first. A list that breaks this is a malformed answer.
  - **Usage limit.** Enter the time you saw the limit reset on the provider's plan page, in your local time, and
    confirm that you checked. The page refuses a time before the hold or in the future and sends the time as UTC.
    If the list shows no start time for the hold, only the host checks that the reset came later.
  - **Sign-in failure.** Confirm that the seat account signed in again and that the host was restarted.
  - **Unknown turn.** Confirm that you accept an unknown result. The turn is never sent again, and may have used part of
    the plan. For a hold that only the seat's record has, no turn is named, and you confirm only that you want to release
    the account. The page does not send this confirmation: the host relies only on its own check that the client is no
    longer running.
  - Nothing is pre-filled, and nothing is sent until the attestation is complete. No provider is contacted.
- **Blocked holds.** An earlier-build or second hold, a seat whose client the host has not confirmed as ended, one with an
  unreadable record or an Unknown or unavailable status, a sign-in seat that is not Ready, or a clock that is behind a
  usage or sign-in hold, gets fixed text and no control. An unrecognised code gets a neutral "cannot be released from the dashboard".
- **Keyboard.** If a refresh removes the form you are in, because the hold was released or changed elsewhere, focus moves
  to that account's heading, or to the **Account holds** heading if the account is gone as well. After a refused release
  that keeps the form, focus is back on its button, unless you have moved on meanwhile.
- **Retry.** The idempotency key and exact body survive only an ambiguous outcome (transport loss, 503, malformed
  reply). Releasing again then repeats the same request, and the host returns the original record instead of clearing
  twice. A 503 means the account stays held: release again. On 409 or 404 the page refreshes and never retries on its
  own. That refresh can remove the hold and its form, so the reason is shown in the notice at the top of the page, which
  outlives the refresh. 403, 400 and 503 are explained beside the form.
- **Receipt.** The answer must name the account, room, event and reason that were sent, and the seat and start time of
  the hold the operator acted on. The account's history must list the same record (seat, hold time and release time
  included) with the attestation that was sent, and the hold must no longer be current. For a hold that only the seat's
  record had, the answer has no release record (`null`), and the hold must be gone from the list. Anything else counts
  as a malformed answer: the page withholds and does not apply the release.
- **Times.** Hold and release times are compared as instants to .NET's seven fractional digits, so the same instant
  written with another offset is equal. Every history entry must keep the store's order: the hold, then the attested
  reset, then the seat hold cleared, then the release; or the hold, then Ready seen, then the release. For an Unknown turn
  only the host's confirmation must come before the release: the clock can have been ahead when the turn was lost.
- **Seats offered again.** This page keeps seats of a room that stopped on a usage or sign-in hold unselectable for the
  session. Once the host lists a release for that room and no current hold names it, they are offered again, if the
  catalog also reports them available. The stopped room stays cancel-only and keeps the host's slot: cancel it, then
  create a new room.
- **Not shown.** A host without the #199 routes (404) shows no section and nothing else changes. A synthetic host lists
  no account. A synthetic host that lists one, or an account whose seat the catalog lists as synthetic, is a malformed
  answer.

## Safety behaviour

- All text is set with `textContent`. The CSP stays `script-src 'self'; style-src 'self'`.
- **Validate, then render.** Each 3-second cycle reads and validates availability, catalog, room list, the selected
  room and its new transcript pages before anything is drawn. Transcript pages are applied all together or not at
  all, and the cursor never moves back.
- **Superseded reads.** A cycle that was under way when the page withheld, or when a release receipt arrived, shows
  nothing it read: an answer begun before a 401 cannot bring the page back, and one begun before a release cannot
  bring the hold back. After a withholding, only the next poll reads again. A refresh asked for while a cycle runs
  (after a receipt, a 409 or a command) is queued and runs as soon as that cycle ends. A release answered after the
  page withheld is not applied or announced; the next validated cycle shows what the host recorded.
- **Consistency checks.** Several mismatches count as malformed answers (account holds add their own, above): a synthetic host listing a native agent (or
  the reverse), a room whose execution disagrees with its seats' catalog entries, a message or disagreement attributed
  to a non-seat, a steer with an author, an answer without one, or a list of turns that is missing, out of order, names
  a non-seat or has two turns running.
- **Withhold on failure.** On 401, 403, 503, transport loss, a malformed answer, or a command receipt whose revision
  does not pass the revision it was sent against, the page clears and forgets every room title, brief, message,
  catalog entry and outcome it received from the host. It keeps the selected room id so a later valid answer reloads
  that room from `after=0`. If the feature disappears under a running alpha page (404), the page withholds everything,
  does not fall back to v1, and shows the rooms again once the host offers them. The answer to a command that arrives after
  the page withheld is not shown either.
- **Idempotency.** A request's UUID key and its exact data stay together until a definite answer arrives. After an
  ambiguous outcome (transport loss, `unavailable`, malformed reply), a retry resends the same body. A changed command
  or a new revision gets a new key. A second submission while a request is pending is ignored.
- **409.** On `staleVersion`, `conflict` or `invalidState`, the page refreshes and shows "The room changed. Review the
  refreshed room before acting again." It never retries on its own. `hostBusy`, `denied` (with the key/token hint for
  title, brief and steer text) and `tooLarge` get fixed messages. The page checks the length of a text itself, so `tooLarge` means
  that a count is used up: 32 rooms on the host, 32 notes and brief changes in a room, or its pauses and resumes. What is wrong
  with a note is said beside the note box, or at the top of the page when the room no longer takes notes and the box is gone.

A running room's revision advances with every turn, so a command sent against the last 3-second view can meet 409
while turns are quick. The operator then acts again on the refreshed view.

## Tests

```bash
node --test tests/Poe.Collaboration.Web.Tests/rooms.test.mjs tests/Poe.Collaboration.Web.Tests/workspace.test.mjs   # includes alpha.test.mjs
dotnet run --project tests/Poe.Collaboration.Web.Tests -c Release                                                   # asset serving
node tests/Poe.Collaboration.Web.Tests/alpha-browser.cjs        # Chromium + installed Playwright, mock A01 and #199 holds; ALPHA_SHOTS=<dir> saves screenshots
# ALPHA_ONLY=rooms|designs|holds runs one part; POE_DESIGN=native|ledger runs the rooms and holds in that design
dotnet run --project tests/Poe.Collaboration.Integration.Tests -c Release -- --alpha-holds      # real hold route, contract sample
node tests/Poe.Collaboration.Web.Tests/browser.cjs              # v1 regression
node tests/Poe.Collaboration.Web.Tests/workspace-browser.mjs    # C24 regression
node tests/Poe.Collaboration.Web.Tests/Features/Memory/memory-browser.mjs   # C29 memory page
# Against the real host with synthetic agents: the journey, then a host restart and the same rooms reopened.
dotnet run --project tests/Poe.Collaboration.Integration.Tests -c Release -- --alpha-serve tests/Poe.Collaboration.Web.Tests/alpha-host-browser.cjs
# The same suite against another host started with Features.AlphaRoom:
ALPHA_HOST=https://127.0.0.1:<port> ALPHA_CLIENT_PFX=<operator .pfx> ALPHA_CLIENT_PASS=<password> ALPHA_STATE=<file> \
  [ALPHA_CONTROLS=1] node tests/Poe.Collaboration.Web.Tests/alpha-host-browser.cjs              # then restart the host and
ALPHA_PHASE=reopen ... node tests/Poe.Collaboration.Web.Tests/alpha-host-browser.cjs             # reopen the same rooms
```

Set `CHROMIUM_EXECUTABLE` if Chrome is not found, and `NODE_PATH` to the folder that holds Playwright. On every pull request
the `rooms-browser` job in `native-windows.yml` runs the four fixture suites, the room suite again in the other two designs,
and the real-host suite on Ubuntu with the runner's Chrome.

`--alpha-serve` is test code, not part of the product. It starts the real host on a free loopback port with synthetic agents,
new certificates and a private temporary folder, and deletes that folder when it stops. Without a suite it prints the address
and the operator certificate's path and serves until Ctrl+C, so a person can open the dashboard. Import that certificate only
into a throwaway browser profile. The browser warns about the self-signed host certificate, which is expected for this fixture
only. A room's first turn takes 30 seconds, which leaves time to steer and pause it. Later turns take 2 seconds.

`alpha-fake.mjs` mocks the A01 routes in memory. It is synthetic and deterministic, with no model or network calls,
and has the same paths, envelopes, view fields, paging and command bodies as #184. It enforces operator headers,
exact bodies, receipt replay and conflict, stale revisions, one active room, and refusal of disabled or held seats
and of secret-like text. It also simulates usage holds and restart recovery, and the #199 account-hold routes: blocked
reasons, the release guards and their order, replay and conflict, a failure after the seat clearance, and holds and
releases that survive a restart.

The hold routes have a contract sample, `tests/Poe.Collaboration.Web.Tests/fixtures/account-holds.json`. It holds the
real route's JSON from the `--alpha-holds` integration run: list, release, refusal and stale cases, and an account of
every provider the runtime knows. That run fails if the route's property names, value kinds, status or codes drift from the sample, and `alpha.test.mjs` fails if the
dashboard's validators stop accepting it. After a reviewed contract change, regenerate it with
`POE_ALPHA_HOLD_SAMPLE=<file> dotnet run --project tests/Poe.Collaboration.Integration.Tests -c Release -- --alpha-holds`. `alpha-host-browser.cjs` drives the real
host over mTLS. It fails if the dashboard does not discover the alpha routes. `ALPHA_CONTROLS=1` requires steering,
pause and resume, which needs turns slow enough to act between them.

A green fixture is not live acceptance. The native two-seat and three-seat proofs remain owner gates under #173.
