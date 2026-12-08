# Grok Build as a Rooms participant (C17B)

[Issue #114](https://github.com/saljoki/poe-win/issues/114) · [Master epic #32](https://github.com/saljoki/poe-win/issues/32) · builder Claude, reviewer Antigravity.

This package makes xAI's Grok Build CLI a Rooms participant through its Agent Client Protocol (ACP) mode. **The live route is off.** What is here runs offline against a scripted ACP agent and cannot reach xAI.

## Status

| Item | State |
| --- | --- |
| ACP client for one turn (`GrokAcp`) | Done offline |
| Rooms adapter (`GrokAdapter`) | Done; public route is fixture-only; native seats via `ForWindowsSeat` (routine) and `ForPilotSeat` (one pilot room) |
| Owner permission for Rooms use of Grok Build under the subscription | **Decided:** permitted ([#114 comment](https://github.com/saljoki/poe-win/issues/114#issuecomment-7508029456), 2026-12-08T06:17:32Z), bound in `GrokApprovals.Current` |
| Enrollment evidence (`GrokEnrollmentRecord`) | Done offline; strict 4 KiB operator record, evaluated against host-owned references |
| Plan, sign-in and billing settings | Not verified; needs the operator at enrollment |
| Client version | **None verified.** `GrokClientPin.Pinned` is null; the fixtures follow the published protocol, not a recorded install |
| Containment (C28 policy, C27 runtime) | C28 approval bound; **no C27 Grok seat review yet**, so `GrokApprovals.Current.RuntimeReview` is null and containment stays off |
| xAI API route | Not implemented. A separate route needing owner approval, an API key in protected custody and a budget |

## First-party evidence (checked 2026-12-07)

- **Interfaces.** Grok Build runs as a terminal UI, headlessly (`grok -p … --output-format plain|json|streaming-json`), or as an ACP agent over JSON-RPC on stdin/stdout with `grok agent stdio`. xAI's docs advise `--no-auto-update` for headless and ACP use in scripts. [Headless & scripting](https://docs.grok.com/build/cli/headless-scripting) · [CLI reference](https://docs.grok.com/build/cli/reference) · [ACP lifecycle (xai-org/grok-build)](https://github.com/xai-org/grok-build/blob/main/crates/codegen/xai-grok-pager/docs/user-guide/15-agent-mode.md)
- **Orchestration.** xAI's launch post says ACP support is for building "your own bots and agent orchestration apps". [Launch](https://x.ai/news/grok-build-cli)
- **Plans and usage.** Grok Build is offered to SuperGrok and X Premium+ subscribers. Paid usage is one shared weekly pool across Grok products; when it runs out, paid features pause until the reset unless the account buys Extra Usage Credits or enables Auto Top Up. [Usage limits](https://docs.x.ai/x-subscription/usage-limits) · [Consumer terms](https://x.ai/legal/terms-of-service)
- **Permissions persist.** Answering a permission prompt with "allow always" lets later sessions in the same folder use that tool without asking, so a client must never choose it. [Permissions and safety](https://github.com/xai-org/grok-build/blob/main/crates/codegen/xai-grok-pager/docs/user-guide/22-permissions-and-safety.md)

## Permission: decided by the owner

The owner decided on 2026-12-08 ([#114 comment 7508029456](https://github.com/saljoki/poe-win/issues/114#issuecomment-7508029456), created 2026-12-08T06:17:32Z) that Poe may run Grok Build in Rooms through `grok agent stdio` on the owner's own SuperGrok or X Premium+ subscription, with Extra Usage Credits and Auto Top Up off.

Permission is not a flag anyone can set. `GrokEnrollment` has no public constructor; outside this package it comes only from `GrokEnrollmentRecord.EvaluateRoutine`, and `PermissionEstablished` holds only when the operator record repeats the exact decision link in `GrokApprovals.Current` and is dated between the decision and now. Another comment, another repository or a record dated before the decision establishes nothing.

The host-owned references (`GrokApprovals.Current`, changed only by a reviewed commit):

| Role | Reference |
| --- | --- |
| Owner decision | `https://github.com/saljoki/poe-win/issues/114#issuecomment-7508029456`, 2026-12-08T06:17:32Z |
| C28 policy | `https://github.com/saljoki/poe-win/pull/136#pullrequestreview-6222226234` (approved at `c676935`) |
| C27 seat runtime | none yet |

Each review must match its own role exactly; one review never satisfies both roles. With no C27 review, containment stays off. With no reviewed client pin, `VerifiedClientVersion` stays null. **So the native route stays off** until both exist. The decision still allows no bypass: no credential extraction, browser automation or unofficial auth.

## The turn (`GrokAcp`)

Launch: `grok --no-auto-update agent stdio`, never `--always-approve`. The environment keeps only the login profile, OS paths and locale; `XAI_API_KEY` (which would switch to pay-per-token API billing), proxies and CLI overrides are dropped.

1. `initialize` with `protocolVersion` 1 and client capabilities that offer no file system and no terminal. Another protocol version is refused.
2. `session/new` with the turn directory and **no MCP servers**. One fresh session per turn; its ID never leaves the transcript.
3. `session/prompt` with the rendered room prompt as one text block. The answer is the concatenated `agent_message_chunk` text from `session/update`.

| Event | Outcome |
| --- | --- |
| `stopReason: end_turn` with a non-empty answer that passes `TurnResult.Validate` | Success; usage stays unknown |
| An answer over 16,384 bytes of canonical JSON-escaped UTF-8 (Amendment 1, the same bound `TurnResult.Validate` applies; a `"` counts 2 bytes, a control character 6) | Failed `grok.answer-too-large`, never truncated |
| An answer that is not valid UTF-16 | Failed `grok.answer-invalid` |
| Streamed text past 16,384 UTF-16 units (which can never pass) | Buffering stops; the client sends `session/cancel` once; the turn fails `grok.answer-too-large` |
| `max_tokens` / `max_turn_requests` / `refusal` | Failed (`grok.turn-limit`, `grok.refusal`) |
| `cancelled` that this client did not ask for, or an unknown stop reason | Unknown |
| Any `session/request_permission` | Answered `reject_once` (or cancelled if none is offered); the turn fails `provider.tool_call` |
| Any `tool_call` update | The turn fails `provider.tool_call` and the client sends `session/cancel` at once |
| `fs/*`, `terminal/*` or any other agent request | Refused with JSON-RPC `-32601`; the turn fails `provider.tool_call` |
| An update for another session | Failed `grok.foreign-session` |
| Auth or usage-limit errors | AuthRequired `grok.auth` / UsageLimited `grok.usage-limit`, classified without echoing the message; one prompt, no retry, no other billing route |
| Malformed output, an over-long line, a string that is not valid UTF-16, or end of stream | Before the prompt: Failed. After the prompt: Unknown |
| A `result` that is not an object, or a `protocolVersion` that is not exactly the integer 1 | `initialize` / `session/new`: Failed `grok.setup.protocol-version` / `grok.setup.session`. `session/prompt`: Unknown `grok.unknown-stop`. Never an exception |
| Host cancellation | `session/cancel`; a confirmed `cancelled` stop (an object result, no error) is Cancelled, otherwise Unknown after 5 s |
| Host cancellation, or end of stream, after a tool or protocol violation | The violation's code is kept: Failed if the stop was confirmed or came before the prompt, Unknown otherwise. Never Cancelled |

## Adapter (`GrokAdapter`)

No fixed role (the room assigns it per turn); v1 Roundtable turns, text only; each room must be marked non-sensitive and approved for export to this provider; an Unknown from the launcher is kept even if cancellation fired meanwhile. The public constructor is the fixture route only. `ForWindowsSeat` (internal, for C27) is always the native route and requires every `GrokEnrollment` item: permission, a subscription login, no paid route, a verified client version and containment. `ForPilotSeat` (internal, for C27) takes `GrokPilotEligibility`, a separate type that `ForWindowsSeat` cannot take, and serves exactly one named pilot room. `VerifiedClientVersion` is `GrokClientPin.Pinned?.Version`, which is null, so configuration alone cannot enable either seat.

## Enrollment record (`GrokEnrollmentRecord`)

A protected operator file, loaded through the overnight adapter's regular-file-only reader (no links). The parse is strict: `schemaVersion` 1, UTC timestamps, at most 4096 bytes, and unknown, duplicate, missing or null members are refused (so a missing billing setting can never default to off). Nothing in it is a credential.

| Member | Accepted |
| --- | --- |
| `recordedUtc` | Between the owner's decision and now |
| `permissionDecision` | Exactly `GrokApprovals.Current.OwnerDecision` |
| `plan` | `supergrok` or `x-premium-plus` |
| `loginMethod` | `grok-login` only; an API key or any other method is refused |
| `extraUsageCredits`, `autoTopUp` | Both `false` |
| `apiKeyConfigured` | `false` (no `XAI_API_KEY` or key in the CLI settings) |
| `clientVersion`, `clientSha256` | Equal to the reviewed `GrokClientPin` |
| `policyReview`, `runtimeReview` | Each equal to its own role's host reference |
| `pilot` | `null` before the pilot; afterwards `runUtc`, `reportedModel`, `weeklyPoolBefore`, `weeklyPoolAfter` |

Evaluation is split. `EvaluatePilot` returns `GrokPilotEligibility`, which holds only while no pilot evidence exists, so there is one pilot. `EvaluateRoutine` returns the `GrokEnrollment` that `ForWindowsSeat` takes, and needs a clean pilot:
- it ran between the record and now;
- it reported the pinned model;
- the weekly pool (percent remaining) did not rise, which would mean a top-up or reset;
- the pool did not reach zero, so the pilot stayed inside the included pool.

## Integration requirements

- **Owner:** decided (above).
- **C27:** load the enrollment record from a protected operator path and evaluate it against `GrokClientPin.Pinned` and `GrokApprovals.Current`; record each pilot grant durably and consume it once; a Grok seat family; a dedicated account and profile signed in with `grok login`; the vector and environment above; a fresh empty turn directory; `GrokAcp.RunAsync` on the child's stdin/stdout; process-tree cleanup that returns Unknown when unverified; executable pinning once a version is verified; a feature gate off by default. Its approved review becomes `GrokApprovals.Current.RuntimeReview` in a reviewed commit.
- **C28:** the terms/entitlement gate; non-sensitive rooms only; no paid fallback.
- **C26/C13:** register Grok as its own provider identity, no fixed role.

## Enrollment (operator)

The owner's decision is recorded and bound. The remaining steps, in order:

1. Use a SuperGrok or X Premium+ account in a dedicated profile, signed in with `grok login`. Configure no API key in the environment or settings.
2. Turn off Extra Usage Credits and Auto Top Up on the account's usage page.
3. Record the installed version (`grok --version`) and the executable's SHA-256, and confirm the ACP handshake. Pin version, hash and reported model in `GrokClientPin.Pinned` in a reviewed change.
4. After C27's Grok seat review is approved, bind it as `GrokApprovals.Current.RuntimeReview` in a reviewed change.
5. Write the enrollment record with `pilot: null`, dated after the decision, and repeat each reference exactly. `EvaluatePilot` must report `Eligible`.
6. Run one disposable non-sensitive room through `ForPilotSeat`, with Claude and Codex as peers. Note the weekly pool percentage before and after, and the model the client reported.
7. Add the pilot evidence to the record. `EvaluateRoutine` admits routine use only for a clean pilot. Any other result keeps the route off.

## Tests

`dotnet run --project tests/Poe.Providers.Grok.Tests -c Release`: 156 checks (155 on Windows, where the symlink check is skipped). They cover the launch vector and environment, the handshake, setup refusals, usage and stop reasons, permission and tool refusals, foreign sessions, Unknown after the prompt, cancellation and the adapter gates. Hostile reply shapes (non-object results, non-integer protocol versions, invalid UTF-16), the canonical answer bound, violations surviving cancellation and the bounded stream buffer are each pinned by a check that a mutant of its guard fails. They also cover the enrollment record, the host references, pilot versus routine evaluation and the seat factories. No CLI, account, key or network is used.
