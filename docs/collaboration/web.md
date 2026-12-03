# Rooms dashboard and local API

The C06 dashboard is a private, single-operator client. A local fixture exposes two synthetic rooms. The first is a discussion with a recorded disagreement and partially reported usage. The second has a final synthesis. Create a room, assign two permitted participants different roles, choose the limits, send a message to everyone or one participant, and start, pause, resume or cancel the room.

## Run the demo

With Node 22 or later, run the following from the repository root.

```sh
node tests/Poe.Collaboration.Web.Tests/demo.mjs
```

Open the single-use loopback URL printed by the process. It opens an HttpOnly, SameSite=Strict demo session in that browser. The server listens on a random port on 127.0.0.1. The demo enforces one running or approval-waiting room at a time. Pause the seeded discussion before starting a newly created room. Closing the process discards all rooms. The fixture holds synthetic data in memory and makes zero provider calls.

## Browser and HTTP behavior

The dashboard loads its own script and stylesheet from `/collaboration/`. It polls version 1 of `/api/v1/collaboration` when the tab is visible. Inventory pagination uses `afterId`. The chronological message and event feeds have independent `after` cursors. Both start at zero on a room switch so a returning operator can see earlier synthesis, disagreements and usage. An empty page may advance its cursor. A failed read leaves the saved cursor available for retry. The visible conversation retains the latest 150 messages and reports when earlier rows were omitted. Token totals distinguish unknown counts from zero and identify partial totals.

The browser sends same-origin JSON mutations with the operator control header and a generated idempotency key. Commands for an existing room include its last observed version. A stale write displays a conflict, refreshes the room and leaves the operator's draft intact. A manual retry after a lost response reuses the original key and version for the same request during that page session. After reloading, check the conversation before resubmitting. The browser never supplies a sender identity or permissions. Rooms, messages and diagnostic codes appear as plain text.

The demo rejects requests with a foreign Host, a missing session, or a mutation with a mismatched Origin or missing control header. It applies CSP, frame denial, a no-referrer policy and no-store responses. Its fixed fake identity exists only in the test fixture.

## Checks

```sh
node --test tests/Poe.Collaboration.Web.Tests/rooms.test.mjs
CHROMIUM_EXECUTABLE=/usr/bin/chromium node tests/Poe.Collaboration.Web.Tests/browser.cjs
```

The browser check uses an existing Playwright installation and Chromium. It verifies real controls, the keyboard-accessible modal, private recipients, stale writes, literal HTML text, synthesis, same-origin-only resources and widths of 390 and 1280 pixels. All API and browser tests use local fixtures. Set `CHROMIUM_EXECUTABLE` to the local Chromium binary when Playwright has no managed browser installed.

## Integration gate

This draft implements the UI and a test-only HTTP server for proposed wire version 1. C01 owns the wire schema and domain types. After its reviewed contract lands, C06 must bind ASP.NET Core endpoints to the canonical `IRoomService` and verify them with a contract fake. C11 owns mounting the resulting component on its private loopback host and resolving the authenticated operator. The host must validate the configured authority and operator before granting access to assets or data, check Origin and `X-Poe-Operator: 1` for every mutation, reject forged or oversized input, and project stable error codes without internal detail. Preserve these guards when exercising the mounted component. The dashboard has no authority to launch a CLI.

The fixture uses the policy and transition examples in the Windows epic. The existing operator console, host, overnight tasks, provider credentials and publishing capability are outside the component. [Rooms epic #32](https://github.com/Saljoki/poe-win/issues/32) · [C06 #38](https://github.com/Saljoki/poe-win/issues/38)
