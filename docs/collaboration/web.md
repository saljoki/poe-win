# Rooms dashboard and local API

The C06 dashboard is a private, single-operator Roundtable client. A local fixture exposes two synthetic rooms. The first is a discussion with a recorded disagreement and partially reported usage. The second has a final synthesis. Create a room, assign two permitted participants different roles, choose the limits, send a message to everyone or one participant, and start, pause, resume or cancel the room.

## Run the demo

With Node 22 or later, run the following from the repository root.

```sh
node tests/Poe.Collaboration.Web.Tests/demo.mjs
```

Open the single-use loopback URL printed by the process. It opens an HttpOnly, SameSite=Strict demo session in that browser. The server listens on a random port on 127.0.0.1. The demo enforces the single host slot. Post an initial brief in a new room and pause the seeded discussion before starting it. Closing the process discards all rooms. The fixture holds synthetic data in memory and makes zero provider calls.

## Browser and HTTP behavior

The dashboard loads its own script and stylesheet from `/collaboration/`. It polls version 1 of `/api/v1/collaboration` when the tab is visible. Inventory pagination uses `afterId`. The chronological message and event feeds have independent `after` cursors. Both start at zero on a room switch so a returning operator can see earlier synthesis, disagreements and usage. An empty page may advance its cursor. A failed read leaves the saved cursor available for retry. The visible conversation retains the latest 150 messages and reports when earlier rows were omitted. Token totals distinguish unknown counts from zero and identify partial totals.

The browser sends same-origin JSON mutations with the operator control header and a generated idempotency key. Commands for an existing room include its last observed version. A stale write displays a conflict, refreshes the room and leaves the operator's draft intact. A manual retry after a lost response reuses the original key only while the room is still at the submitted version. A newer observed version retires earlier attempts, so a later Pause or repeated message gets a fresh key. Creation has no expected version and retains its retry key until confirmed. After reloading, check the conversation before resubmitting. The browser never supplies a sender identity or permissions. Rooms, messages and diagnostic codes appear as plain text.

The demo rejects requests with a foreign Host, a missing session, or a mutation with a mismatched Origin or missing control header. It applies CSP, frame denial, a no-referrer policy and no-store responses. Its fixed fake identity exists only in the test fixture.

## Checks

```sh
dotnet run --project tests/Poe.Collaboration.Web.Tests -c Release
node tests/Poe.Collaboration.Web.Tests/demo-wire.mjs | dotnet run --project tests/Poe.Collaboration.Web.Tests -c Release --no-build -- --decode-demo
node --test tests/Poe.Collaboration.Web.Tests/rooms.test.mjs
CHROMIUM_EXECUTABLE=/usr/bin/chromium node tests/Poe.Collaboration.Web.Tests/browser.cjs
```

The browser check uses an existing Playwright installation and Chromium. It verifies real controls, the keyboard-accessible modal, private recipients, stale writes, literal HTML text, synthesis, same-origin-only resources and widths of 390 and 1280 pixels. All API and browser tests use local fixtures. Set `CHROMIUM_EXECUTABLE` to the local Chromium binary when Playwright has no managed browser installed.

## Integration gate

C06 provides a .NET 10 ASP.NET Core route library. C11 supplies the authenticated host, exact numeric loopback origin, an operator authenticator and an implementation of the frozen `Poe.Contracts.IRoomService`. Call `endpoints.MapRooms(origin, service, authenticate)` during route registration. The component registers the four private assets and the v1 API. It opens no listener on its own. Requests from non-loopback peers, unexpected authorities and unauthorized sessions are refused. Mutations additionally require the exact Origin and operator control header. Every request body and service response crosses `Wire.Decode` or `Wire.Encode`; the component bounds chunked and declared bodies and returns the contract’s typed error status without internal detail.

The production authenticator must distinguish the operator from other local processes and the provider SID. A cookie on 127.0.0.1 is shared across ports; the synthetic demo’s one-use login and cookie are unsuitable as production authorization. C11 owns mounting the component, protecting session material and updating the host specification. C05 owns independent process-boundary evidence. The UI test suite includes the mounted route table against an in-process service fixture and Chromium against a synthetic HTTP server. [Rooms epic #32](https://github.com/Saljoki/poe-win/issues/32) · [C06 #38](https://github.com/Saljoki/poe-win/issues/38)

The transcript labels C03’s `engine.quoted-dissent` messages as engine-assembled quotations and names the participant whose positions were quoted. Earlier system-attributed quotations say that the participant was unrecorded. A provider reply with the same words retains its ordinary participant byline. The browser displays the quotation and role as literal text.
