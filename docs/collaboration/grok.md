# Grok Build as a Rooms participant (C17B)

[Issue #114](https://github.com/saljoki/poe-win/issues/114) · [Master epic #32](https://github.com/saljoki/poe-win/issues/32) · builder Claude, reviewer Antigravity.

This package makes xAI's Grok Build CLI a Rooms participant through its Agent Client Protocol (ACP) mode. **The live route is off.** What is here runs offline against a scripted ACP agent and cannot reach xAI.

## Status

| Item | State |
| --- | --- |
| ACP client for one turn (`GrokAcp`) | Done offline; 33 checks |
| Rooms adapter (`GrokAdapter`) | Done; public route is fixture-only, native seat via `ForWindowsSeat` behind `GrokEnrollment` |
| Owner permission for Rooms use of Grok Build under the subscription | **Not established.** Blocker: no owner decision yet |
| Plan, sign-in and billing settings | Not verified; needs the operator at enrollment |
| Client version | **None verified.** The fixtures follow the published protocol, not a recorded install |
| xAI API route | Not implemented. A separate route needing owner approval, an API key in protected custody and a budget |

## First-party evidence (checked 2026-12-07)

- **Interfaces.** Grok Build runs as a terminal UI, headlessly (`grok -p … --output-format plain|json|streaming-json`), or as an ACP agent over JSON-RPC on stdin/stdout with `grok agent stdio`. xAI's docs advise `--no-auto-update` for headless and ACP use in scripts. [Headless & scripting](https://docs.grok.com/build/cli/headless-scripting) · [CLI reference](https://docs.grok.com/build/cli/reference) · [ACP lifecycle (xai-org/grok-build)](https://github.com/xai-org/grok-build/blob/main/crates/codegen/xai-grok-pager/docs/user-guide/15-agent-mode.md)
- **Orchestration.** xAI's launch post says ACP support is for building "your own bots and agent orchestration apps". [Launch](https://x.ai/news/grok-build-cli)
- **Plans and usage.** Grok Build is offered to SuperGrok and X Premium+ subscribers. Paid usage is one shared weekly pool across Grok products; when it runs out, paid features pause until the reset unless the account buys Extra Usage Credits or enables Auto Top Up. [Usage limits](https://docs.x.ai/x-subscription/usage-limits) · [Consumer terms](https://x.ai/legal/terms-of-service)
- **Permissions persist.** Answering a permission prompt with "allow always" lets later sessions in the same folder use that tool without asking, so a client must never choose it. [Permissions and safety](https://github.com/xai-org/grok-build/blob/main/crates/codegen/xai-grok-pager/docs/user-guide/22-permissions-and-safety.md)

## Permission: open

The launch material describes ACP orchestration, but nothing establishes that unattended Rooms use under the owner's particular consumer agreement is permitted, and the owner has not decided it (unlike Antigravity, #115). Until the owner records a decision, `GrokEnrollment.PermissionEstablished` is false and the native route stays off. There is no bypass: no credential extraction, browser automation or unofficial auth.

## The turn (`GrokAcp`)

Launch: `grok --no-auto-update agent stdio`, never `--always-approve`. The environment keeps only the login profile, OS paths and locale; `XAI_API_KEY` (which would switch to pay-per-token API billing), proxies and CLI overrides are dropped.

1. `initialize` with `protocolVersion` 1 and client capabilities that offer no file system and no terminal. Another protocol version is refused.
2. `session/new` with the turn directory and **no MCP servers**. One fresh session per turn; its ID never leaves the transcript.
3. `session/prompt` with the rendered room prompt as one text block. The answer is the concatenated `agent_message_chunk` text from `session/update`.

| Event | Outcome |
| --- | --- |
| `stopReason: end_turn` with a non-empty answer within 16 KiB | Success; usage stays unknown |
| `max_tokens` / `max_turn_requests` / `refusal` | Failed (`grok.turn-limit`, `grok.refusal`) |
| `cancelled` that this client did not ask for, or an unknown stop reason | Unknown |
| Any `session/request_permission` | Answered `reject_once` (or cancelled if none is offered); the turn fails `provider.tool_call` |
| Any `tool_call` update | The turn fails `provider.tool_call` and the client sends `session/cancel` at once |
| `fs/*`, `terminal/*` or any other agent request | Refused with JSON-RPC `-32601`; the turn fails `provider.tool_call` |
| An update for another session | Failed `grok.foreign-session` |
| Auth or usage-limit errors | AuthRequired `grok.auth` / UsageLimited `grok.usage-limit`, classified without echoing the message; one prompt, no retry, no other billing route |
| Malformed output, an over-long line or end of stream | Before the prompt: Failed. After the prompt: Unknown |
| Host cancellation | `session/cancel`; a confirmed `cancelled` stop is Cancelled, otherwise Unknown after 5 s |

## Adapter (`GrokAdapter`)

No fixed role (the room assigns it per turn); v1 Roundtable turns, text only; each room must be marked non-sensitive and approved for export to this provider; an Unknown from the launcher is kept even if cancellation fired meanwhile. The public constructor is the fixture route only. `ForWindowsSeat` (internal, for C27) is always the native route and requires every `GrokEnrollment` item: permission, a subscription login, no paid route, a verified client version and containment. `VerifiedClientVersion` is null, so configuration alone cannot enable it.

## Integration requirements

- **Owner:** decide whether Rooms use of Grok Build under the subscription is permitted.
- **C27:** a Grok seat family; a dedicated account and profile signed in with `grok login`; the vector and environment above; a fresh empty turn directory; `GrokAcp.RunAsync` on the child's stdin/stdout; process-tree cleanup that returns Unknown when unverified; executable pinning once a version is verified; a feature gate off by default.
- **C28:** the terms/entitlement gate; non-sensitive rooms only; no paid fallback.
- **C26/C13:** register Grok as its own provider identity, no fixed role.

## Enrollment (operator, only after the owner's decision)

1. Record the owner's decision.
2. Use a SuperGrok or X Premium+ account in a dedicated profile, signed in with `grok login` (no API key in the environment or settings).
3. Turn off Extra Usage Credits and Auto Top Up; record the weekly pool state.
4. Record the installed version and executable hash; confirm the ACP handshake; pin the version in a reviewed change.
5. Run a disposable non-sensitive room with Claude and Codex as peers; record usage before and after to show nothing beyond the included pool was bought.

## Tests

`dotnet run --project tests/Poe.Providers.Grok.Tests -c Release`: 33 checks covering the launch vector and environment, the handshake, setup refusals, usage and stop reasons, permission and tool refusals, foreign sessions, Unknown after the prompt, cancellation and the adapter gates. No CLI, account, key or network is used.
