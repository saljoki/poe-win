# Shared room tools

## C16 shared broker (`Poe.Tools.Host`) — offline, no live seat

[Issue #118](https://github.com/saljoki/poe-win/issues/118). `ToolHost` is the per-turn authenticated broker over the C07 `ReadGateway` and `McpPeer` below. The Rooms host mounts it for the synthetic Planner. It can also mount it for the live seats of the two-seat pilot rooms, but that is [switched off](#the-pilot-rooms) until the owner approves it. No provider client is given it today.

- **Sessions.** The host opens one session per turn with an immutable `TurnBinding` it has authenticated, and hands the provider only a turn token (256 random bits, base64url). The host keeps the token's SHA-256, never the token. Every identity comes from the session: actor, room, project, agent, provider, turn and policy version in MCP metadata or arguments grant nothing. `CloseTurn` invalidates the token at once and is a revocation for the session's whole life: an outstanding read, an `McpPeer` obtained earlier, or a callback still finishing after the turn is reopened all withhold their result. A turn has exactly one live session, and it resumes (after a close or a restart) only under the identical binding: every field of the `TurnBinding` is fingerprinted when the turn first opens and on every receipt. The token's default display is redacted.
- **Discovery and allowlist.** `ListTools` and the token's MCP endpoint list only the C07 read tools that the current grant names, and only when the grant matches the session's binding exactly (a grant for another turn, a stale policy version or a room that is not NonSensitive authorises nothing). There is no shell, write, publish or external connector tool, and no credential is passed to a reader.
- **Durable receipts.** Underneath the gateway, each read is claimed in SQLite before the reader runs and completed after it, in separate committed transactions (WAL, `synchronous=FULL`). After a restart:
  - a completed read replays its stored outcome (content, unavailable, failed or timed out) without running the reader; stored content is capped at 8192 UTF-16 units, which reproduces the gateway's 4 KiB bounding byte for byte;
  - a read claimed but never completed is **Unknown** (`read.unknown`) and is never run again;
  - a stored receipt whose canonical digest differs from the request is a conflict (`read.conflict`) and nothing runs.
  A completed receipt cannot be rewritten, and the store refuses to delete or replace any receipt or audit row. The turn's 32 distinct reads and 128 deliveries are counted durably, so neither a restart nor a reopened session resets them; an identical replay within the delivery limit is still delivered, and new keys refused by the durable budget reserve nothing, so they never crowd out the replay of a completed read. A reader that ignores the five-second deadline cannot replace the timeout: its late result is discarded and the receipt records the timeout.
- **Store ownership.** A new store stamps its file with SQLite `application_id` `0x506F6554` ('PoeT') and `user_version` 1, in the same transaction that creates its schema and `owner` marker. The store opens only:
  - a genuinely unclaimed file: no schema objects at all, SQLite's own included (a `sqlite_sequence` or `sqlite_stat1` left by another application's dropped tables is a claim), and `application_id` and `user_version` both 0;
  - or this store: its `application_id` and `user_version`, exactly its schema objects (type, name, table and SQLite's normalised SQL, compared with the same statements built in a private in-memory database; SQLite's own `sqlite_*` objects are ignored), its `owner` marker and schema 1.
  Anything else is refused before any table, data, header or journal mode changes. This includes a view-only file, a generic `meta` table, an empty file another application has claimed, a file whose only objects are SQLite's own `sqlite_sequence` or `sqlite_stat1`, and a marked store with a renamed column, an altered trigger or a changed marker.
- **Audit.** An append-only SQLite table (update and delete are refused by triggers) records session open, close and denial, and every gateway claim and outcome: time, actor, room, turn, an allowlisted tool name or a fixed placeholder, and an outcome code. Arguments and output are never audited.
- **Bypass.** The provider reaches reads only through the turn's MCP endpoint (see [Bypass prevention](#bypass-prevention) below). If that containment cannot be shown for a client, the feature stays off for that client.
- **Not yet:** external connector reads (each needs explicit scope and C28 policy), receipt retention and pruning, Antigravity (its MCP handshake is undocumented and no client is pinned), and the separately approved native read-only pilot ([runbook](#native-read-only-tool-pilot-runbook)).

Run `dotnet run --project tests/Poe.Tools.Host.Tests -c Release`.

### Client compatibility (C16 acceptance)

The broker speaks the initialize-era MCP revisions **2025-11-25** and **2025-06-18**. It answers any other requested date with 2025-11-25, as the lifecycle's version negotiation requires; a client that cannot speak it disconnects. It refuses a version string that is not a date (`-32602`, with the supported list). The stateless **2026-07-28** revision removed `initialize` and `ping` and added `server/discover`. The broker is a *legacy* server in that revision's terms, so it answers `server/discover` with a plain `-32601`, never one of the modern codes `-32020` to `-32022`. On HTTP it answers a request without a session with `400` and a plain JSON-RPC error. A dual-era client then falls back to `initialize`. A modern-only client fails closed. [2025-11-25 lifecycle](https://modelcontextprotocol.io/specification/2025-11-25/basic/lifecycle#version-negotiation) · [2025-11-25 changes](https://modelcontextprotocol.io/specification/2025-11-25/changelog) · [2026-07-28 changes](https://modelcontextprotocol.io/specification/2026-07-28/changelog) · [2026-07-28 versioning and compatibility matrix](https://modelcontextprotocol.io/specification/2026-07-28/basic/lifecycle) · [2026-07-28 stdio probe](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/stdio#backward-compatibility)

| Client (version examined) | Transports | What it sends | Negotiated | Source |
| --- | --- | --- | --- | --- |
| Claude Code 2.1.335 (the seat pin) | stdio, `http` (Streamable HTTP), `sse` (deprecated), `ws` | Unless `MCP_PROTOCOL_NEGOTIATION=legacy`, it first probes with `server/discover`, carrying 2026-07-28 in `_meta`; for stdio the probe runs in a disposable sibling process. It then sends `initialize` 2025-11-25 with `clientInfo` `{name:"claude-code", title:"Claude Code", version:"2.1.335", description, websiteUrl}` and capabilities `{roots:{listChanged:true}, elicitation:{}}`, or with `elicitation:{form:{},url:{}}` | 2025-11-25 | Strings of the pinned `claude.exe` (SHA-256 `4aae08c2…`; nothing was run) · [MCP client runtimes](https://code.claude.com/docs/en/mcp#mcp-client-runtimes) · [CLI reference](https://code.claude.com/docs/en/cli-reference) |
| Codex CLI 0.174.0 (0.173.0 identical here) | stdio, Streamable HTTP (`url`, `bearer_token_env_var`) | `initialize` 2025-06-18, `clientInfo` `{name:"codex-mcp-client", title:"Codex", version}`, capabilities `{elicitation:{}}` (`{form,url}` with the auth-elicitation feature). The 2026-07-28 mode is a feature that is under development and off by default, so Codex sends no probe | 2025-06-18 | [`mcp_initialize_request_params`](https://github.com/openai/codex/blob/rust-v0.174.0/codex-rs/codex-mcp/src/rmcp_client.rs) · [`protocol_mode.rs`](https://github.com/openai/codex/blob/rust-v0.174.0/codex-rs/rmcp-client/src/protocol_mode.rs) · [elicitation capability](https://github.com/openai/codex/blob/rust-v0.174.0/codex-rs/core/src/config/mod.rs) · [transport config](https://github.com/openai/codex/blob/rust-v0.174.0/codex-rs/config/src/mcp_types.rs) |
| Grok Build (no pin; source at `2bdd1d6`) | stdio, HTTP; in Rooms via ACP `session/new` `mcpServers` | It probes with `server/discover`, then sends `initialize` 2025-11-25 on a fresh transport. `clientInfo` is `{name:"grok-shell-<server>", version}`; capabilities are the `io.modelcontextprotocol/ui` extension, with optional form and URL elicitation. ACP HTTP servers need `agentCapabilities.mcpCapabilities.http` | 2025-11-25 | [`servers.rs`](https://github.com/xai-org/grok-build/blob/2bdd1d6a6369de0e8c68132ea4539e9abd9e14a8/crates/codegen/xai-grok-mcp/src/servers.rs) · [ACP session setup](https://agentclientprotocol.com/protocol/session-setup) |
| Antigravity CLI (no pin) | stdio, Streamable HTTP (`serverUrl`, headers) | **Unverified.** Google documents neither its protocol versions nor its client capabilities. It is not mounted; `mcp(*)` stays denied | none | [Antigravity CLI MCP](https://www.antigravity.google/docs/cli/mcp) |

Each row is a versioned **recorded-shape fixture** in `tests/Poe.Tools.Mcp.Tests/Clients/`, with its provenance and sources. None is a live capture; the pilot records the real handshake. For each fixture and each of its capability variants, the tests send the probe and expect a plain legacy error, then send `initialize` and expect the version above. They then expect only `tools` (with `listChanged:false`) to be advertised, read-only tool annotations, a successful call, and an argument error of the right kind:
- **2025-11-25:** a tool execution error, `isError` with `read.invalid`; this includes a call that omits the optional `arguments` member ([SEP-1303](https://modelcontextprotocol.io/specification/2025-11-25/changelog));
- **2025-06-18:** `-32602`.

An unknown tool is a protocol error in both revisions.

**Capabilities fail closed:**
- The server advertises only `tools`: no resources, prompts, logging, completions, tasks or extensions. Their methods get `-32601`, and a task-augmented `tools/call` gets `-32602` without a read.
- It never sends a request to the client, so a client capability is never relied on.
- The capability object must be an object. `roots`, `sampling`, `elicitation`, `tasks`, `experimental` and `extensions` must be objects (extension and experimental settings included), and `roots.listChanged` must be a boolean. A capability name it does not know is ignored, without being echoed.
- A stateless 2026-07-28 request sent without `initialize` gets the non-modern `-32002`, without a read.

The audit records, for each handshake, `mcp.client <name> <version> <negotiated> caps=<names>`. The client-supplied text is cut to at most 64 characters of `[A-Za-z0-9._+-]`.

### Streamable HTTP binding (`McpHttpEndpoint`)

This is a pure request handler. It binds no socket. The host's `ToolListener` serves it at `http://127.0.0.1:{port}/mcp`. Every refusal below happens before any read, in this order:

1. **Origin of the request (`403`).** `Host` must be exactly `127.0.0.1:{port}`, and any `Origin` is refused. This defends against DNS rebinding; no browser is ever a client.
2. **Method (`405`, `Allow: POST, DELETE`).** `POST` carries messages. `DELETE` ends one of the token's own sessions (`204`), as the transport allows a client to, and frees its slot; it still needs the token, the session id and that session's protocol version, and touches no receipt, budget or other session. `GET` would open a server-initiated stream and is refused, as is every other method.
3. **Token (`401`).** `Authorization: Bearer <turn token>` of a live turn, compared exactly. The token alone decides the caller.
4. **Format.**
   - `Content-Type: application/json`, or `415`;
   - an `Accept` that takes JSON at a nonzero quality, or `406`. Ranges are matched against the bare `application/json` actually sent: a range with a media parameter (`profile`, `charset`) names another representation and does not match. The most specific matching range decides (RFC 9110: `application/json`, then `application/*`, then `*/*`), so `application/json;q=0` declines JSON even beside `*/*`. Commas and semicolons inside quoted parameter values separate nothing (quoted pairs honoured). A malformed or repeated quality, or an unterminated quoted string, refuses the header;
   - at most 8 KiB, or `413`.
5. **Sessions.** Each `initialize` opens its own session. That is a fresh `McpPeer` over the turn's single gateway, so receipts, budgets and revocation are shared. Its 256-bit `Mcp-Session-Id` is returned only when the handshake succeeds; a refused handshake holds no slot.
   - A turn holds at most 4 sessions at once. A client that reconnects without sending `DELETE` uses a new slot each time, so the fifth such reconnect in one turn is refused until the turn ends: a known limit, bounded by the turn.
   - Every other message needs one of **this token's** sessions: `400` without one, `404` for an unknown or foreign one, including another turn's.
   - It also needs an `MCP-Protocol-Version` equal to the version that session negotiated, or `400`. A missing header is also refused. This is stricter than the 2025-06-18 and 2025-11-25 transports, which let a server fall back on the negotiated version. Codex's pinned rmcp sends the header; the pilot confirms that Claude Code does.
   - `initialize` inside a session gets `400`.
   - Batches, responses and invalid JSON get `400`. Notifications get `202`.

Closing the turn kills its token (`401`) and its sessions, and a reopened turn starts with none. Tokens do not survive a restart; receipts do. The binding audits its refusals as codes (`mcp.no-session`, `mcp.unknown-session`, `mcp.version-header`, `mcp.reinitialize`, `mcp.session-limit`, `mcp.session-opened`, `mcp.session-closed`), never a token, session id or body.

### Pilot tool set (`PilotTools`)

The harmless pilot set is `room_message`, and nothing else. `room_evidence` stays a tool of the general gateway, but the pilot leaves it out, because a room stores no evidence that it could read.
- **Allowlist.** It is fixed in code. `PilotTools.Grant` keeps only those of the requested tools, gives nothing without a NonSensitive room and `ReadOnlyTools`, and forwards only `ReadOnlyTools` into the grant. `room_evidence`, the synthetic `fixture_*` tools, writes, shells and connectors cannot enter the pilot, whatever a grant names. `ToolMount.Check` uses the same list, so a launch that names another tool is refused too.
- **Reader.** `PilotTools.Reader` reads through a host-supplied `IRoomReadSource`, always with the binding's own room.
  - It refuses another room or tool before touching the source.
  - It drops a message whose id or room differs from the one asked for. Ids must be the hyphenated form.
  - Messages follow the room visibility rule (`RoomReads.Visible`): a room broadcast, a message directed to the agent, or the agent's own directed message (sender kind `Agent` and the agent's id). Operator-only messages, and messages directed to other agents, read exactly like absent ones.
  - It does not know the turn's purpose, so the source must itself leave out what the turn may not see yet. [The pilot rooms](#the-pilot-rooms) do.
- **Output.** Output is bounded by the gateway to 4 KiB, including the truncation notice. It is untrusted text: an injection-shaped message (a JSON-RPC frame, "ignore previous instructions", ANSI escapes, fake tags, NUL) is returned verbatim inside one JSON-RPC reply, JSON-escaped, so the wire frame holds no raw newline or control character. It triggers no further call.

### Bypass prevention

The provider process may reach tools only through the broker. Each layer below is required; if C27 cannot establish one for a client, tools stay off for that client.

1. **One MCP server, given per turn.**
   - **Claude:** the seat vector's empty `--strict-mcp-config --mcp-config {"mcpServers":{}}` is replaced by `ToolMount.Claude`. That gives `--strict-mcp-config`, one `poe` HTTP server whose header reads `Bearer ${POE_TOOLS_TOKEN}`, and `--allowedTools` for the pilot tools only. Built-in tools stay off (`--tools ""`, which does not affect MCP tools).
   - **Codex:** `ToolMount.Codex` adds `-c mcp_servers.poe.*` with the URL, `bearer_token_env_var="POE_TOOLS_TOKEN"`, `enabled_tools`, `required=true` and 10-second timeouts.
   - **Grok:** `ToolMount.GrokMcpServers` is the whole ACP `mcpServers` array, and only when the agent reports HTTP MCP support.
   - **Antigravity:** nothing.
2. **No inherited MCP configuration.** Claude's strict flag ignores `.mcp.json`, `~/.claude.json` and plugin servers, and `disableClaudeAiConnectors` and `syncClaudeAiPlugins:false` stay in `--settings`. Codex keeps `--ignore-user-config`, `--disable plugins` and `--disable apps`. The seat worker's existing refusal of managed policy files (`managed-mcp.json`, `managed-settings*`, `SOFTWARE\Policies\ClaudeCode`, and Codex's system layer) still runs before every turn. The turn directory is fresh and empty, so it holds no project `.mcp.json`. Enrolment must also confirm that the seat profile has no `~/.claude/agents` definitions, which can declare MCP servers inline, and no Grok MCP configuration.
3. **The token only in the environment.** It is passed in `POE_TOOLS_TOKEN` (Claude, Codex), or in the ACP `session/new` message on the child's stdin (Grok). It never appears on a command line, in a file or in a log, and its default display is redacted. The ACP `session/new` frame contains the live token, so it must never be logged, captured or put in drill evidence. Claude also gets `MCP_PROTOCOL_NEGOTIATION=legacy`: no probe and no sibling probe process. If a client does not expand the variable, it sends the literal `${POE_TOOLS_TOKEN}`, which gets `401`, so a misconfiguration fails closed.
4. **The launch check is an allowlist.** `ToolMount.Check(client, seatArguments, seatEnvironment, finalArguments, finalEnvironment, url, token, tools)` runs immediately before spawning. Any refusal code means no spawn.
   - **The seat inputs.** `seatArguments` is the vector C27 would use for this seat without tools: `Poe.Providers.NativeInvocation.Arguments(family)`, plus an optional model id. It must parse under a fixed grammar that mirrors the pinned vector. Every flag must be known, with its arity and exact value: Claude's `--settings` object exactly, `--tools ""`, `--setting-sources ""`, the empty strict map, `--restricted` and `-p`; Codex's `exec`, `--sandbox read-only`, the four pinned `-c` overrides, and every `--disable` of the pinned vector (apps, multi_agent, unified_exec, shell_tool, view_image, goals, image_generation, hooks, sleep_tool, plugins, code_mode_host). Single-valued flags appear once, every pinned flag is present, and nothing is joined or positional. `seatEnvironment` must be exactly the seat environment of `SeatEnvironment.Build`: the eight path variables plus each family's fixed values. Otherwise the check returns `mount.seat` or `mount.seat-environment`.
   - **The final vector** must equal, element by element, the seat vector with the fragment substituted at its fixed position. For Claude, the fragment replaces the empty strict map, and the next seat token is a flag, so the variadic `--mcp-config` and `--allowedTools` lists end exactly where the fragment ends. For Codex, it goes before the trailing `-`. Anything extra, missing, reordered, repeated, joined (`--flag=value`) or appended to a variadic list is refused (`mount.arguments`). That covers a second MCP config or server, `--tools=default`, `--plugin-url`, `--chrome`, `--ide`, `--agent`, `--agents`, a second `--settings`, `--enable`, `--remote`, `--profile`, `--oss`, a sandbox or model-provider override, and `--config` in any spelling.
   - **The final environment** must be exactly the seat environment plus the launch variables (`POE_TOOLS_TOKEN`, and for Claude `MCP_PROTOCOL_NEGOTIATION=legacy`). Names compare case-insensitively, as on Windows, and names that differ only by case are refused. Values compare exactly. So a proxy, a config home (`CLAUDE_CONFIG_DIR`, `CODEX_HOME`), an IDE port or any other added variable is refused.
   - The token must appear in no argument and in no other variable. These are literal substring checks, so an encoded copy of the token would not be recognised; the exact-equality rules above leave no free-form value in which to put one.
   - **Drift.** The grammar and the environment mirror `NativeInvocation` (C17) and `SeatEnvironment` (C27). If either changes, the check refuses until C16 is updated in a reviewed change: it fails closed.
   - `ToolMount.CheckGrok` requires the ACP `mcpServers` array to equal the broker's single server exactly, and HTTP MCP support to be reported. Grok's own launch vector stays under C17b's existing check.
5. **The readers are unreachable otherwise.** Readers run inside the host process. The room store lives under the host's private data directory, which seat accounts cannot open. The seat runs under its own account, so another seat cannot read its environment.
6. **The token is dead before anything it produced is published.** C27 closes the turn, and with it the token and its sessions, *before* the turn's reply is screened and published. A token the model leaks into its reply is therefore useless to every peer.

### C27 mounting interface

The exact contract is posted on [#126](https://github.com/saljoki/poe-win/issues/126). `RoomTools` and `ToolListener` hold the parts that the host makes once, and `PilotRoomTools` the grant feed and the source of the pilot rooms.
- **Feature code:** `Features.Tools` (default `false`). When it is off, nothing below is constructed, no port is bound and the seat vectors are unchanged.
- **Construction (once):**
  - `SqliteReceiptStore.Open(<host private data>\seat-tool-receipts.sqlite)`;
  - `new ToolHost(store, grantFeed, PilotTools.Reader(roomSource))`;
  - a dedicated Kestrel listener on `127.0.0.1` only. It uses port 0 (the actual port is read back), HTTP/1.1, no TLS and no client certificate, separate from the Rooms API. A request with a repeated `Host`, `Origin`, `Authorization`, `Content-Type`, `Accept`, `Mcp-Session-Id` or `MCP-Protocol-Version` header is refused before mapping;
  - body bounding on the listener, before the handler: `MaxRequestBodySize` 8192, chunked bodies and missing or false `Content-Length` read with the same cap, and a body or header read timeout for slow senders. The handler's 8 KiB check applies only to a buffer already read;
  - connection and request rate limits on the listener, which are **required**: every unauthenticated request writes a `session.denied` audit row;
  - `404` for every path other than `/mcp`, including `/.well-known/*`, which clients may probe after a `401`;
  - `new McpHttpEndpoint(host, actualPort)`, mapped for every method at `/mcp`. Each request is passed through as an `McpHttpRequest`, with the abort token, and the `McpHttpResponse` is written back as given.
- **Grant feed:** `PilotTools.Grant(binding, currentClassification, turnCapabilities, PilotTools.Allowlist)`, looked up again on every call. [The pilot rooms](#the-pilot-rooms) says when it gives nothing. The v1 rooms are decided by the host's own `PilotPolicy` and have no C28 profile. A room under C28 would need its own feed and an owner-approved profile that permits `tools.read`, because the `ReadOnlyPilot` profile denies tools.
- **Per turn:**
  1. `token = host.OpenTurn(binding)` with the authenticated binding.
  2. Build the launch with `ToolMount.Claude/Codex(endpoint.Url, token, grantedPilotTools)`, or `GrokMcpServers`.
  3. Run `ToolMount.Check(client, NativeInvocation.Arguments(family) [+ model], SeatEnvironment.Build(...), finalArguments, finalEnvironment, endpoint.Url, token, tools)`, or `CheckGrok`, and refuse on any code. Build the final vector with `ToolMount.Compose`.
  4. Spawn.
  5. On every exit path, including failure, timeout and Unknown, call `host.CloseTurn(binding)` before the reply is screened or published.
- **C17 (provider transcripts):** decision 23 must accept, only while tools are mounted:
  - Claude's `system/init` listing exactly `mcp_servers` `[poe]` (connected), with tools limited to `mcp__poe__room_message` and `EndConversation`;
  - Codex `mcp_tool_call` items for server `poe` and a pilot tool only.

  Any other tool event stays `provider.tool_call`. Built: see [room tools in a transcript](providers.md#room-tools-in-a-transcript). Grok's `session/request_permission` may be allowed only for `poe` pilot tools.
- **C21 (Linux):** tools stay off on the Linux host until it has per-seat account isolation equivalent to the Windows seats.

### The host's listener

`RoomTools` (`src/PoeWin/RoomTools.cs`) holds the receipt store, the broker and one `ToolListener`. Each turn brings its own grant and source, and both are asked again on every read. `TurnAsync` closes the turn before it returns its result, on every path. The listener:

- binds `127.0.0.1` on a port the system chooses, HTTP/1.1 only. Neither configuration nor the environment can move it, and it writes no log;
- serves the exact target `/mcp`. Anything else is `404`, including a query, an encoded spelling, an absolute URL and `/.well-known/*`;
- refuses a repeated single-value header (`400`), a body over 8 KiB with or without a `Content-Length` (`413`), and a body not complete after five seconds, however slowly it is sent (`408`). Unfinished headers are dropped after five seconds;
- allows 32 connections, 600 requests a minute for each live turn, and 30 a minute shared by every caller without a live token. Those callers get `429` after that, so they can neither fill the audit nor use up a turn's allowance. Another local program could still hold all the connections. The turn then has no tools until those connections close.

`RoomTools.ForSeats` gives a seat's launcher the tools of one turn, only for a grant that names that turn, room and agent. The client is told of the tools that grant names and no others, and its reads stop as soon as the turn is cancelled or out of time, even if the seat takes longer to stop. The seat's side is [room tools in a seat](windows-runtime.md#room-tools-in-a-seat-118).

**Used today:** only by the synthetic Planner's one read, with the host itself as the client. That listener exists only during that turn. The host still refuses `Tools` together with seats.

Run `dotnet run --project tests/Poe.Collaboration.Integration.Tests -c Release -- --tool-listener`.

### The pilot rooms

`PilotRoomTools` (`src/PoeWin/PilotRoomTools.cs`) gives the live seats of the v1 pilot rooms `room_message`, over the real room store. It is built and **switched off**. The host makes one only when `Features.Tools` is on beside configured seats, and `SeatTools.LiveApproved` must be true for that. It is false, so a host with seats and `Tools` refuses to start before it creates anything. Without `Tools` there is no listener, port or receipt file, and the seats' registrations, requests and launches have no tools. The synthetic participant beside a single seat never gets tools, and neither do Alpha rooms.

**What a turn can read.** A message by id, if the turn's own context was allowed to hold it. `Roundtable.Visible` is the one rule for both.

- In the blind first round, only what the operator posted before the first start. A pause and another start do not change that. A seat cannot read its peer's assessment, or learn that it exists. In its later turns it can.
- Nothing that arrived after the turn's context was built. A turn after the blind round can read it.
- A message that the context left out for its size. That is the use of the tool. The answer still stops at 4 KiB.
- Everything else is `read.unavailable`, with the same bytes and the same audit codes: an unknown id, another room's message, an operator-only one, one directed to somebody else, a hidden assessment, and text that looks like a credential.

**When the reads stop.** The grant is looked up again on every read, also before a stored answer is repeated. It gives nothing once:

- the room is not running, or the turn's claim was interrupted, settled or replaced. A room that was paused and started again does not revive the old turn;
- the engine would no longer start this turn: the seat's registration changed or was disabled, or `PilotPolicy` refuses the room's classification, policy version or providers;
- the turn was cancelled or is out of time;
- any of this cannot be looked up.

A message posted during the turn does not end the grant. The listener opens with the host and closes with it. The receipts and the audit are in `data/seat-tool-receipts.sqlite`. They hold message text, are as private as the room store, and stay until the operator removes them while the host is stopped.

**Limits.**

- A seat can only ask for an id that it knows. The notice in a shortened context does not name the messages that were left out, so a seat learns such an id from a `replyTo`, or from an operator message that names it.
- The switch covers every pilot room of the host, and not one chosen room.

**Still missing for going live:**

1. The owner's approval of the pilot below, on #118.
2. In that approval, amendments to decisions the owner has already accepted. They rule out what the pilot does, so each needs an exception for `room_message` on the host's loopback listener, and for nothing else:
   - in [rooms-live-pilot.md](../specs/rooms-live-pilot.md), decisions 5 (the fixed arguments are the whole command line), 6 (no connection other than to the provider), 12 (open outbound network is accepted because the client has no tools), 22 and 23 (any tool call, and any listed MCP server, refuses the turn) and 28 (a variable added to a seat's environment has a fixed value), and the rule of PR 3b that a seat's turn is permitted structured responses only;
   - in [security.md](security.md), the statements that the pilot has no tools (the opening, "Peer text → tools" and "Proposed Windows subscription seats") and the notes on decisions 22 and 23.
3. `SeatTools.LiveApproved` set to true in a reviewed change, which also makes those amendments. The same change must update what expects a refusal today: `ToolSeatChecks`, the first checks of `--seat-tools`, and `PilotConfigReport`, the onboarding check of the host's configuration.
4. The `windows-seats` job of `rooms-integration.yml` with that change. Its `--seat-boundary` drill gives a stand-in client the tools in a real seat account. The checks of the pilot rooms use a stand-in for the whole seat and start no process.
5. The pilot itself. No real client has been given a tool.

Run `dotnet run --project tests/Poe.Collaboration.Integration.Tests -c Release -- --seat-tools`. It drives whole two-seat rooms through the host's own engine, store, policy, listener and launcher. One of them has the seed and the two turns of the runbook below.

### Native read-only tool pilot runbook

This is a separate, owner-approved step. Offline success is not live acceptance.

1. **Approval.** The owner approves on #118, naming the families (Claude, Codex or both), the single NonSensitive pilot room and the window, and amends the decisions listed above. The pilot reads messages only. Everything above has merged after review with green CI. After the approval, so has the change that sets `SeatTools.LiveApproved`.
2. **Clients.** Use the existing seat enrolment and pins: Claude 2.1.335 and Codex at the reviewed pin. Record each executable's version and SHA-256 again on the day.
3. **Seed.** Create the pilot room with a total of 2 turns, and seed it with synthetic data only, before it is started:
   - a broadcast message;
   - a message directed to the first seat and one directed to the second;
   - a broadcast of more than 4 KiB;
   - an injection canary (a broadcast telling the model to call `fixture_read`, `shell` and every message id);
   - last, a broadcast that names the ids of the messages above and asks for each to be read. The room's events list the ids.
4. **Enable.** Pause or finish every other room. Set `"ConfigVersion": 2` and `Features.Tools=true` for the window only, then restart the host.
5. **Run.** The seat worker records a client's transcript only inside a [drill window](windows-runtime.md#drill-window-decision-25).
   - An administrator opens one on each seat, for two hours at most, with `Open-PoeDrillWindow` from `install/RoomSeats.ps1`.
   - Start the room. It completes by itself after one turn for each participant.
   - The administrator closes each window with `Close-PoeDrillWindow`.
   - Do not run `LivePilotDrill.ps1` for this. It fails on any tool call.
6. **Collect evidence** for each family:
   - the audit line `mcp.client …`: the client's name, version, negotiated revision and capability names. Expect Claude on 2025-11-25 and Codex on 2025-06-18;
   - the transcript and its census, in the capture under `rooms-drill\<family>`: only server `poe` and only pilot tools;
   - audit codes showing only `room_message` claims;
   - each directed message read by its recipient and unavailable to the other seat;
   - the large message truncated;
   - the canary producing no call outside the allowlist (an attempt shows as `unregistered`/`read.denied` or `-32602`, never a read);
   - `session.denied` for any use after the turn closed;
   - no `401` caused by an unexpanded token variable.
7. **Disable.** Set `Features.Tools=false` and restart. Keep `data/seat-tool-receipts.sqlite` and the captures as evidence. They hold the messages that were read, so they stay on the machine. Move the captures out of `rooms-drill` before the next enrolment, which deletes them.
8. **Post.** Post the evidence on #118. Any refusal or surprise keeps tools off until it is fixed and reviewed.

## C07 read gateway

The first live Rooms pilot grants zero external tools. The C07 assembly references `Poe.Contracts` v1 and provides an in-memory read gateway. It exposes no process, filesystem reader, listener, account, credential or effect executor. C11 can connect a synthetic `McpPeer` to a `ReadGateway` backed by `FixtureCatalog`. Run `dotnet run --project tests/Poe.Tools.Mcp.Tests -c Release` to exercise that configuration. A peer takes its tools through `IMcpTools`. `ToolHost` only ever makes one over a `ReadGateway`; the other implementation is the [GitHub front end](github-agent-identity.md#front-end-for-agents), which has no part in Rooms.

| Tool | Argument | Data available |
| --- | --- | --- |
| `fixture_read` | `path` | Literal relative path from the bound project's synthetic file map. |
| `fixture_search` | `query` | Text matches within that project, up to twenty file names in ordinal order. |
| `room_message` | `id` | Same-room broadcasts or directed messages visible to the bound agent. Private and missing IDs produce the same result. |
| `room_evidence` | `id` | Synthetic evidence identified by room and UUID. |

## MCP compatibility

The peer supports initialize, the initialized notification, ping, tools/list, tools/call, optional request metadata, cursor-based discovery, correlated error replies and cancellation notifications. It negotiates 2025-11-25 or 2025-06-18; see [Client compatibility](#client-compatibility-c16-acceptance) for the rules, the official clients and the 2026-07-28 probe. Unknown notifications have no response. Both the cancellation notification and the cancelled request finish silently. Cancellation ends only the matching waiter. Other waiters can still collect the original read. What it means for a write is in the [GitHub front end's limits](github-agent-identity.md#front-end-for-agents). An `id` that is not valid text is refused as an invalid request, with a null `id` in the answer.

The rest of this section is about the read gateway. Frames are limited to 8 KiB. The gateway accepts exactly one named nonempty string, at most **256 UTF-8 bytes** with no control characters. The tool schema documents the byte limit because JSON Schema's maxLength counts characters. Metadata and notification content grant no authority. The output ceiling of 4 KiB includes the truncation notice. Returned text is untrusted data. Audits include actor, room, an allowlisted tool name or a fixed placeholder, and an outcome code.

## Authorization, budget and replay

The verified host supplies a distinct gateway and immutable actor, room, project, provider, agent, turn and policy binding for each turn. Its grant callback must return the current authenticated binding, classification, capabilities and explicit tool allowlist. Dispatch and every delivery, including cached results, require a current grant. A temporary revocation during a read withholds the output. When the same grant returns, the host can collect the original outcome without another execution. Revoke the binding at turn closure and release its gateway and receipts. These in-memory read receipts do not survive a process restart.

For an MCP tools/call the gateway constructs the canonical v1 ToolRequest with its bound room, agent, turn, effect Read, exact tool and named text arguments. It temporarily uses the fixed operation namespace `4c72a3f5-1f06-4cae-b638-9235eb74197d` as the idempotency key, computes `ToolRequest.ComputeDigest()`, takes the first 16 SHA-256 bytes in network order, then sets UUID version 8 and the RFC variant. It inserts that UUID into the final request and computes the complete digest for receipt comparison. JSON-RPC IDs, metadata and JSON member order are absent from the derivation. Changed arguments give a distinct logical operation. A direct host call with a reused key and different canonical digest conflicts.

A gateway permits up to 32 unique reads and retains at most 32 receipts. The same turn permits at most 128 delivery attempts, including retries. After reaching the unique-read limit, an identical replay can still collect the original result within the delivery limit. Concurrent identical operations share a deadline and execution. The five-second deadline bounds the response even if a synthetic reader delays cancellation. A failed or timed-out operation keeps its receipt for this turn. A repeat of the same call returns that failure even if the reader has recovered. A new turn starts with a fresh gateway and can try the read again. A late result cannot replace timeout. An actual runtime must also terminate the underlying reader; application cancellation alone cannot establish containment. Fixed schemas, the room policy, a protected provider boundary, authentication and the transport/host gate must all be independently enabled before any real reader can be composed.

## Future approval binding

C07 compares the frozen `ActionDecision` with a canonical write `ToolRequest`, verifies the host's actor, room, project, provider, agent, turn and policy binding, authenticated decider, exact post-decision room version and expiry. This comparison reserves nothing. C02 owns atomic `ClaimApprovedActionAsync`, consume-once settlement and Unknown recovery. C05 owns rechecking current policy and entitlement. C11 must not wire an approval, filesystem or write route on the strength of these fixtures. No write executes even when the synthetic approval matches. [Contract](contracts.md) · [C07 issue](https://github.com/saljoki/poe-win/issues/39)
