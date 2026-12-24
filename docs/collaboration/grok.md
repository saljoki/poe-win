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
| Operator pin tooling (`GrokPinCandidate`) | **Done.** Inspects an installed `grok.exe` and produces a candidate for review (path, SHA-256, version, model, xAI's published SHA-256, Authenticode signer X Corp.). It never produces a pin |
| Per-launch seam (`GrokLaunch.Prepare`, `GrokProfile`) | **Done.** Pin, then the deny-by-default seat profile, then a fresh empty turn directory; returns a disposable plan holding the checked executable, with `Confirm()` and `ApplyEnvironment` |
| Enrollment tooling (`GrokEnrollmentCheck`) | **Done.** A read-only check of the seat profile, sign-in presence, account environment and tool restrictions, and a draft record from the operator's attestations |
| Billing attestation | **Mechanism done; none reviewed.** Record schema 2 adds the prepaid balance and monthly additional-usage limit. The account's settings are the operator's attestation and count only once a reviewer binds that exact record's SHA-256 in `GrokApprovals.Current.EnrollmentRecordSha256` (null) |
| Usage-limit hold | **Done.** After a usage-limit stop the seat launches nothing, in any room, until the host releases it after the weekly reset |
| Operator pilot | Not run. Runbook below |
| Containment (C28 policy, C27 runtime) | C28 approval bound; **no C27 Grok seat review yet**, so `GrokApprovals.Current.RuntimeReview` is null and containment stays off |
| xAI API route | Not implemented. A separate route needing owner approval, an API key in protected custody and a budget |

## First-party evidence (checked 2026-12-07)

- **Interfaces.** Grok Build runs as a terminal UI, headlessly (`grok -p … --output-format plain|json|streaming-json`), or as an ACP agent over JSON-RPC on stdin/stdout with `grok agent stdio`. xAI's docs advise `--no-auto-update` for headless and ACP use in scripts. [Headless & scripting](https://docs.x.ai/build/cli/headless-scripting) · [CLI reference](https://docs.x.ai/build/cli/reference) · [ACP lifecycle (xai-org/grok-build)](https://github.com/xai-org/grok-build/blob/main/crates/codegen/xai-grok-pager/docs/user-guide/15-agent-mode.md)
- **Orchestration.** xAI's launch post says ACP support is for building "your own bots and agent orchestration apps". [Launch](https://x.ai/news/grok-build-cli)
- **Plans and usage.** Grok Build is offered to SuperGrok and X Premium+ subscribers. Paid usage is one shared weekly pool across Grok products; when it runs out, paid features pause until the reset unless the account buys Extra Usage Credits or enables Auto Top Up. [Usage limits](https://docs.x.ai/x-subscription/usage-limits) · [Consumer terms](https://x.ai/legal/terms-of-service)
- **Permissions persist.** Answering a permission prompt with "allow always" lets later sessions in the same folder use that tool without asking, so a client must never choose it. [Permissions and safety](https://github.com/xai-org/grok-build/blob/main/crates/codegen/xai-grok-pager/docs/user-guide/22-permissions-and-safety.md)

## Billing safeguards (fail closed)

First-party sources, rechecked 2026-12-08:
- [Usage limits](https://docs.x.ai/x-subscription/usage-limits): each paid seat gets a weekly pool for eligible first-party usage, shared across Grok surfaces. "After a seat uses up its included weekly usage, any further first-party usage is Additional Usage." Usage and the next reset are shown in the account's live usage view.
- [Extra usage](https://docs.x.ai/x-subscription/extra-usage): "Additional Usage is paid from prepaid top-up credit." Auto Top-up "only runs after you enable it" and charges the saved payment method when the balance drops below a threshold. Usage, prepaid credit, Auto Top-up and spending controls are on grok.com/dashboard.
- [Spending caps](https://docs.x.ai/x-subscription/spending-caps.md): Additional Usage stops when the prepaid balance is empty or the monthly additional usage limit is reached; "a hard stop requires a monthly additional usage limit". Settings: "Additional usage credits" on grok.com/dashboard. The page does not say how a limit of zero behaves.
- [Authentication](https://github.com/xai-org/grok-build/blob/master/crates/codegen/xai-grok-pager/docs/user-guide/02-authentication.md): `grok login` caches a session in `~/.grok/auth.json`; `XAI_API_KEY` (pay-per-token API) is used when no session exists, and a per-model `api_key`/`env_key` in `config.toml` outranks the session.
- [Settings reference](https://docs.x.ai/build/settings/reference): `GROK_HOME` (default `~/.grok`), `config.toml`, project `.grok/config.toml` (MCP servers, plugins, permissions), `GROK_XAI_API_BASE_URL`, `GROK_MODELS_BASE_URL`, `GROK_DISABLE_AUTOUPDATER`, `remember_tool_approvals`, and the Claude and Cursor compatibility scanners.
- [Enterprise](https://docs.x.ai/build/enterprise): managed `managed_config.toml` and `requirements.toml`, documented at Unix paths only.

What the client can prove, and what it cannot:

| Item | Proof | If not proven |
| --- | --- | --- |
| API key in the CLI configuration, MCP servers, permission rules, remembered approvals | Deny-by-default `config.toml` check (only what xAI's installer writes, plus `auto_update = false`), before every turn | Refused |
| `XAI_API_KEY`, `GROK_HOME`, endpoint, model and proxy variables | Dropped from every child; the enrollment check fails while the seat account defines any | Refused |
| Compatibility-scanner files (`.claude`, `.claude.json`, `.cursor`, `.agents`, `.mcp.json`, `AGENTS.md`, `CLAUDE.md`, `GROK.md`) | Refused in the profile and above the turn directory | Refused |
| A `grok login` session exists | `auth.json` is a regular file (never opened) | Enrollment fails |
| Plan (SuperGrok or X Premium+) and that the session is the subscription | Not readable | Operator attestation, reviewed |
| Extra Usage Credits, Auto Top-up, prepaid balance, monthly limit | Not readable (account settings on grok.com/dashboard) | Operator attestation: off, off, **0**, and 0 or unset, reviewed |
| Remaining weekly pool | Not readable offline; ACP turns report no usage | **Unknown** stays unknown |

**Why a zero balance.** With Auto Top-up off and a prepaid balance of zero, xAI's documentation says Additional Usage stops: nothing remains to pay from. A monthly limit of zero is accepted as a second stop. A positive limit is refused because it states an intent to spend. Unset is accepted, because the documentation does not say how a zero limit behaves.

**Reviewed attestation.** `NoPaidRouteVerified` is true only when the exact bytes parsed from the operator file hash to `GrokApprovals.Current.EnrollmentRecordSha256`. That reference is set by a reviewed commit after a reviewer has compared the record with the operator's evidence: screenshots of the dashboard's usage and Additional usage credits sections, and the enrollment check output. A record changed in code after parsing, or built in code, is never the reviewed one. Adding pilot evidence changes the digest, so routine use needs a second review.

**Usage-limit hold.** The seat factories require the host's durable store (`IGrokUsageHold`: `Read()`, `TryBegin(owner, launch)`, `End(launch, usageLimited)`); there is no default for the native route, and only the fixture route keeps it in memory. Every launch is admitted by `TryBegin`, which in one store transaction refuses while a hold or another owner's unended launch is recorded, and otherwise records the launch as begun, before anything starts; after admission, cancellation and the deadline are checked again and the timeout is built from the time remaining then. A launch is recorded as ended once its ending is certain; a usage-limit stop's end also records the hold, even when the turn was cancelled or its deadline passed first (the caller then still gets `Cancelled` or `TimedOut`). An `Unknown` turn, or a launcher that throws, may have left the client running: that launch stays unended and holds the seat, as it does for Claude and Codex. If `TryBegin` refuses or fails nothing is launched; a failure also latches the adapter (the hold check, `TryBegin`, `End`, and every read and write of the local latch run under one lock per adapter — the provider call does not — so admission and a failed `End` are always ordered, so a concurrent turn can never be admitted after another turn's admission became uncertain; admitted turns still run concurrently), because the store may have committed the admission and lost only its acknowledgement (a reconstructed adapter then sees that unended launch as foreign) (`grok.usage-hold-unavailable`). While the store records a hold, or a launch that is not one of this adapter's own in flight (an earlier adapter's launch whose end was never recorded: a failed write or a crash), or cannot be read, every turn in every room returns `UsageLimited` (`grok.usage-hold`) without launching and `HealthAsync` reports `UsageLimited`. A failed `End` also latches the current instance. So a hold that could not be recorded keeps the seat blocked across reconstruction and restart. Only the host clears the hold and unended launches, after the operator has reviewed them and the weekly pool has reset. A sign-in stop does not hold.

## Permission: decided by the owner

The owner decided on 2026-12-08 ([#114 comment 7508029456](https://github.com/saljoki/poe-win/issues/114#issuecomment-7508029456), created 2026-12-08T06:17:32Z) that Poe may run Grok Build in Rooms through `grok agent stdio` on the owner's own SuperGrok or X Premium+ subscription, with Extra Usage Credits and Auto Top Up off.

Permission is not a flag anyone can set. `GrokEnrollment` has no public constructor; outside this package it comes only from `GrokEnrollmentRecord.EvaluateRoutine`, and `PermissionEstablished` holds only when the operator record repeats the exact decision link in `GrokApprovals.Current` and is dated between the decision and now. Another comment, another repository or a record dated before the decision establishes nothing.

The host-owned references (`GrokApprovals.Current`, changed only by a reviewed commit):

| Role | Reference |
| --- | --- |
| Owner decision | `https://github.com/saljoki/poe-win/issues/114#issuecomment-7508029456`, 2026-12-08T06:17:32Z |
| C28 policy | `https://github.com/saljoki/poe-win/pull/136#pullrequestreview-6222226234` (approved at `c676935`) |
| C27 seat runtime | none reviewed. `NativeSeats.Grok` composes the adapter and the durable usage hold, and refuses every turn (below). The contained launcher exists for the drill's stand-in only: [windows-runtime.md](windows-runtime.md#grok-and-antigravity-seats-114-164). The Alpha host runs that stand-in in a [three-provider room](alpha-host.md#native-seat-composition), in tests only |

Each review must match its own role exactly; one review never satisfies both roles. With no C27 review, containment stays off. With no reviewed client pin, `VerifiedClientVersion` stays null. **So the native route stays off** until both exist. The decision still allows no bypass: no credential extraction, browser automation or unofficial auth.

## The turn (`GrokAcp`)

Launch: `grok --no-auto-update agent stdio`, never `--always-approve`. The environment keeps only the login profile, OS paths and locale; `XAI_API_KEY` (which would switch to pay-per-token API billing), `GROK_HOME`, proxies and CLI overrides are dropped. `GrokLaunchPlan.ApplyEnvironment` then sets the profile variables to the checked home and `GROK_DISABLE_AUTOUPDATER=1`.

Before launch, `GrokLaunch.Prepare` checks three things in order:
1. The executable is held open and hash-checked against the reviewed pin. The official installer puts it in `%USERPROFILE%\.grok\bin`, and `grok update` replaces it in place.
2. The seat profile passes the `GrokProfile` checks:
   - `.grok` may hold only: the directories `bin`, `downloads`, `sessions`, `logs`, `log` and `cache` (no links); the regular files `auth.json` (never opened), `channel-switch.json`, `channel-switch-public.exe` (never launched), `channel-switch.lock`, `.config-init.lock` and `version.json`; `config.toml` as xAI's installer writes it (`[cli]` `channel = "unified"` (or `""`/`"stable"`), `installer = "internal"`, optional `auto_update = false`; `[cli.channels.unified]` `binary = "agent-host"` and `sources` holding exactly the two official feed entries); and empty `skills`, `plugins`, `agents`, `rules`, `commands` and `hooks`. At most 128 entries, counted before any is examined;
   - everything else is refused by name, including `managed_config.toml`, `requirements.toml` and `mcp_credentials.json`;
   - no compatibility-scanner files.
3. The turn directory is fresh and empty, with no `.git`, `.grok`, compatibility file or project instructions above it.

`Confirm()` repeats all three immediately before process creation.

1. `initialize` with `protocolVersion` 1 and client capabilities that offer no file system and no terminal. Another protocol version is refused.
2. `session/new` with the turn directory and **no MCP servers**. One fresh session per turn; its ID never leaves the transcript.
3. **Model:** `session/new` must offer exactly one `model` config option. The client then selects the pinned model with `session/set_config_option` (`configId: "model"`), and the complete option list returned must report it as current. Otherwise the turn fails before any prompt is sent: `grok.setup.model-unverifiable` or `grok.setup.model-mismatch`. An earlier interactive `/model` observation is never relied on. [Session config options](https://github.com/xai-org/grok-build/blob/main/crates/codegen/xai-grok-pager/docs/user-guide/15-agent-mode.md#session-config-options)
4. `session/prompt` with the rendered room prompt as one text block. The answer is the concatenated `agent_message_chunk` text from `session/update` between the prompt and its answer. Text before or after that, such as a notice at the start, is dropped. So is whatever the client had read when it sent the prompt, in whole or in part. ACP does not say which prompt a chunk belongs to, so a notice that arrives later than that cannot be told from the answer.

| Event | Outcome |
| --- | --- |
| `stopReason: end_turn` with a non-empty answer that passes `TurnResult.Validate` | Success; usage stays unknown |
| An answer over 16,384 bytes of canonical JSON-escaped UTF-8 (Amendment 1, the same bound `TurnResult.Validate` applies; a `"` counts 2 bytes, a control character 6) | Failed `grok.answer-too-large`, never truncated |
| An answer that is not valid UTF-16 | Failed `grok.answer-invalid` |
| Streamed text past 16,384 UTF-16 units (which can never pass) | Buffering stops; the client sends `session/cancel` once; the turn fails `grok.answer-too-large` |
| `max_tokens` / `max_turn_requests` / `refusal` | Failed (`grok.turn-limit`, `grok.refusal`) |
| `cancelled` that this client did not ask for, or an unknown stop reason | Unknown. After a tool or protocol violation too, with that row's code |
| Any `session/request_permission` | Answered `reject_once` (or cancelled if none is offered), then `session/cancel`; the turn fails `provider.tool_call` |
| Any `tool_call` update | The turn fails `provider.tool_call` and the client sends `session/cancel` at once |
| `fs/*`, `terminal/*` or any other agent request | Refused with JSON-RPC `-32601`; the turn fails `provider.tool_call` |
| An update for another session, or one before `session/new` is answered | Failed `grok.foreign-session`. An update right behind that answer already belongs to the session |
| Auth or usage-limit errors | AuthRequired `grok.auth` / UsageLimited `grok.usage-limit`, classified by words anywhere in the error's message, without echoing it. One that names both a limit and the sign-in is a limit. A limit is also found in the error's `data` and by the ACP code `-32003` (quota exceeded). One prompt, no retry, no other billing route |
| Malformed output, an over-long line, a repeated key or a string that is not valid UTF-16 in what this client reads, or end of stream | Before the prompt: Failed. After the prompt: Unknown. Either at once, also when it is in an answer to one of this client's own calls |
| A `result` that is not an object, or a `protocolVersion` that is not exactly the integer 1 | `initialize` / `session/new`: Failed `grok.setup.protocol-version` / `grok.setup.session`. `session/prompt`: Unknown `grok.unknown-stop`. Never an exception |
| An agent that has not stopped 5 s after a `session/cancel` for any row above | The turn ends Unknown with that row's code. A host cancellation in that time starts the 5 s anew |
| A usage limit that answers the prompt after a tool or protocol violation above | Unknown with that row's code, so that the seat is held, whether or not the host cancelled as well |
| Host cancellation before the prompt | Cancelled, and no prompt is sent, also if the last setup answer is already in. Once the prompt is being written, the next row applies. The client first waits up to 2 s for the answer to its open setup call: if that names a usage limit, the turn is UsageLimited `grok.usage-limit` |
| Host cancellation after the prompt | `session/cancel`. An agent that confirms it with `cancelled` (an object result, no error) is Cancelled. So is one whose turn had meanwhile ended by itself (`end_turn`, `max_tokens`, `max_turn_requests`, `refusal`); a late answer is dropped. An error that names a usage limit is UsageLimited `grok.usage-limit`, so that the adapter records the hold. Any other reply, or none within 5 s, is Unknown `grok.cancel-unconfirmed` |
| Host cancellation of an agent that has already gone | It cannot be asked, but what it had said is read. The row above applies, except that `cancelled` confirms nothing then: Unknown `grok.cancelled-unrequested`. If it said nothing more, the turn is Unknown `grok.no-result` |
| Host cancellation when the answer to the prompt had already been read | The answer decides, as without a cancellation |
| Host cancellation, or end of stream, after a tool or protocol violation | The violation's code is kept: Failed if the stop was confirmed or came before the prompt, Unknown otherwise. Never Cancelled. A usage limit that answers a setup call is still UsageLimited |
| A tool or protocol violation before the prompt is sent | No prompt is sent. The client waits at most 2 s for the answer to its open setup call. The turn is Failed with the violation's code, also when that answer would have been refused by itself. Only an answer that is an error decides instead, as above, so a usage limit still holds the seat |
| A tool or protocol violation by an agent that has already gone, or that reads nothing more | The client reads on without waiting for the agent to take its refusals, of which at most 16 wait at a time. The rest of what the agent said decides as above. An answer that says that the turn is over, or an error, leaves the turn Failed. A usage limit, or anything else, leaves it Unknown |
| `cancelled` while the client's request to stop is still on its way to the agent | It counts as asked for once the request has been written. The client waits up to 2 s for that. A request that came only after the client had read the start of the `cancelled` does not count |

## Adapter (`GrokAdapter`)

No fixed role (the room assigns it per turn); v1 Roundtable turns, text only; each room must be marked non-sensitive and approved for export to this provider; an Unknown from the launcher is kept even if cancellation fired meanwhile. The public constructor is the fixture route only. `ForWindowsSeat` (internal, for C27) is always the native route and requires every `GrokEnrollment` item: permission, a subscription login, no paid route, a verified client version and containment. `ForPilotSeat` (internal, for C27) takes `GrokPilotEligibility`, a separate type that `ForWindowsSeat` cannot take, and serves exactly one named pilot room. `VerifiedClientVersion` is `GrokClientPin.Pinned?.Version`, which is null, so configuration alone cannot enable either seat.

## Enrollment record (`GrokEnrollmentRecord`)

A protected operator file, loaded through the overnight adapter's regular-file-only reader (no links). The parse is strict: `schemaVersion` 2 (version 1 records, which lack the prepaid balance and limit, are refused), UTC timestamps, at most 4096 bytes, and unknown, duplicate, missing or null members are refused (so a missing billing setting can never default to off). Nothing in it is a credential.

| Member | Accepted |
| --- | --- |
| `recordedUtc` | Between the owner's decision and now |
| `permissionDecision` | Exactly `GrokApprovals.Current.OwnerDecision` |
| `plan` | `supergrok` or `x-premium-plus` |
| `loginMethod` | `grok-login` only; an API key or any other method is refused |
| `extraUsageCredits`, `autoTopUp` | Both `false` |
| `prepaidCreditBalanceCents` | `0` |
| `additionalUsageLimitCents` | `0` or `null` (unset); a positive or negative limit is refused |
| `apiKeyConfigured` | `false` (no `XAI_API_KEY` or key in the CLI settings) |
| `clientVersion`, `clientSha256` | Equal to the reviewed `GrokClientPin` |
| `policyReview`, `runtimeReview` | Each equal to its own role's host reference |
| `pilot` | `null` before the pilot; afterwards `runUtc`, `reportedModel`, `weeklyPoolBefore`, `weeklyPoolAfter` |
| (the whole file) | Its SHA-256 equals `GrokApprovals.Current.EnrollmentRecordSha256`, or no paid route is ruled out |

Evaluation is split, and C27 calls only `EvaluatePilot(now)` and `EvaluateRoutine(now)`, which use the compiled-in pin and approvals. `EvaluatePilot` returns `GrokPilotEligibility`, which holds only while no pilot evidence exists, so there is one pilot. `EvaluateRoutine` returns the `GrokEnrollment` that `ForWindowsSeat` takes, and needs a clean pilot:
- it ran between the record and now;
- it reported the pinned model;
- the weekly pool (percent remaining) did not rise, which would mean a top-up or reset;
- the pool did not reach zero, so the pilot stayed inside the included pool.

## C27 interface

Everything C27 calls is in `Poe.Providers.Grok`. `Poe.Runtime.Windows.Collaboration` is a friend assembly, so it reaches the `internal` members named here. It must not call any other internal member. In particular:
- the overloads that take a pin or approvals exist only for the offline checks, which include the disposable seat drill;
- C27 cannot construct a `GrokEnrollment` or `GrokPilotEligibility`: both constructors are private and each comes only from evaluating an enrollment record; pilot eligibility exposes no `GrokEnrollment`, so it can never supply the routine seat factory.

Every public type is `Grok`-named, and the reused operator-file reader lives in `Poe.Providers.Grok.Reused`. So a file that imports both this package and `Poe.Providers.Google` is never ambiguous.

1. **Feature code.** Off by default. While it is off, no Grok registration exists and none of the calls below is made, except the operator commands (item 7), which only a person runs.
2. **Evidence:**
   - `var record = GrokEnrollmentRecord.Load(<protected operator path>);`
   - routine use: `GrokEnrollment routine = record.EvaluateRoutine(trustedUtcNow);`
   - the one pilot: `GrokPilotEligibility pilot = record.EvaluatePilot(trustedUtcNow);` (check `pilot.Eligible`)

   Both calls use the compiled-in `GrokClientPin.Pinned` and `GrokApprovals.Current`.
3. **Registration.** An `AgentRegistration` with:
   - its own agent and provider identity;
   - `ExecutionProfile = GrokAdapter.NativeProfile` (`native.grok`);
   - the pinned model;
   - `Capabilities = [StructuredResponse]`;
   - `PolicyStatus` from C28;
   - `Enabled = true` only when the feature code is on.
4. **Adapter**, `IProviderAdapter`:
   - routine: `GrokAdapter.ForWindowsSeat(registration, routine, roomPolicy, launcher, clock, usageHold)`;
   - pilot: `GrokAdapter.ForPilotSeat(registration, pilot, pilotRoomId, roomPolicy, launcher, clock, usageHold)`. Record the pilot grant durably and consume it once;
   - `roomPolicy` is `Func<Guid, GrokRoomPolicy?>` from C28. Return null for any room that is not non-sensitive and approved for export to xAI;
   - `usageHold` is the seat's `IGrokUsageHold`, backed by durable host storage that survives restarts (required; null is refused).

   `NativeSeats.Grok(registration, routine, roomPolicy, usageHold, clock)` does this for a routine seat, over the seat's `SeatUsageHoldFile` record (key `grok-<SID>`, see [alpha-providers.md](alpha-providers.md#2-usage-hold)). Until step 5, built for the [drill's stand-in only](windows-runtime.md#grok-and-antigravity-seats-114-164), is reviewed and enrolled for a real client, it launches nothing: every turn is `Denied`, with the first missing item of the enrollment or `runtime.containment_unverified`.
5. **Launcher** (`ITurnLauncher`), for each turn:
   1. Create a fresh, empty turn directory under the seat account's protected ACLs, outside any repository.
   2. Call `using var plan = GrokLaunch.Prepare(executable, seatHome, turnDirectory, out var refusal);`. On null, return `Denied` with `refusal` and launch nothing.
   3. Build `ProcessStartInfo(plan.Executable)` with `plan.Arguments`, `plan.WorkingDirectory` and redirected stdin and stdout. Call `plan.ApplyEnvironment(start.Environment)`.
   4. Call `plan.Confirm()` immediately before `Process.Start`. A non-null result refuses.
   5. Start the process, then dispose the plan.
   6. Return `await GrokAcp.RunAsync(child.StandardInput.BaseStream, child.StandardOutput.BaseStream, plan.WorkingDirectory, RoomPrompt.Render(request), plan.Model, cancellation, gone)`. `gone` completes when the process has ended: an agent that has gone cannot confirm a stop. When the turn is stopped, leave the process running until this returns, for up to 6 s, because it asks the agent to stop.
   7. Clean up the process tree. Return `Unknown` when you cannot establish that the process ended.
6. **Usage hold store (required).** Implement `IGrokUsageHold` over durable storage outside any restorable volume: `TryBegin` must decide and record atomically (one transaction) and `End` must be durable, each before returning, throwing otherwise; `Read` returns the hold and every launch begun but not ended, and throws if it cannot read them. At start-up, unended launches from an earlier process stay in the store and keep the seat held: show them to the operator, and clear them (with the hold) only on the operator's explicit recovery after the weekly pool has reset.
   **Executable path.** Pass the fully qualified, canonical path with no junction or symlink above it (the installer's `%USERPROFILE%\.grok\bin\grok.exe`); anything else is refused with `grok.client-path`, and the route is re-checked after the file is opened. Launch exactly `plan.Executable`.
7. **Operator commands** (read-only), mounted as `PoeWin.exe rooms-provider grok <command>`. The public `GrokOperatorCommands.Run(args, output, error)` holds the arguments, messages and exit codes, and calls:
   - `GrokPinCandidate.Inspect(...)`;
   - `GrokEnrollmentCheck.Inspect(...)`;
   - `GrokEnrollmentCheck.DraftRecord(...)`;
   - `GrokEnrollmentRecord.Load(path).Sha256`.
8. **Reviewed constants** change only in reviewed commits in this package: `GrokClientPin.Pinned`, `GrokApprovals.Current` (`RuntimeReview` after C27's Grok seat review, then `EnrollmentRecordSha256`).

Other packages:
- **C28:** the terms/entitlement gate; non-sensitive rooms only; no paid fallback.
- **C26/C13:** register Grok as its own provider identity, with no fixed role.

## Operator runbook

Run these commands from the installed `PoeWin.exe`. They need no checkout and no .NET SDK. None of them starts the CLI, opens a credential or changes a file. The reviewed pin and approvals are compiled into the exe: after a PR changes one, install a build of that `main` before the next step.

In an administrator's window, print where it is installed. The seat account may run that file but cannot read `state`:

```powershell
$version = [IO.File]::ReadAllText('C:\Program Files\PoeWin\state\version')
"C:\Program Files\PoeWin\$version\PoeWin.exe"
```

In each window you use, set `$poe` to that path, and set it again after you install another build: the old version folder stays, with the old pin and approvals. Then run:

```powershell
& $poe rooms-provider grok <command> …
```

`enrollment-check` and `draft-record` run **as the seat account**, because they examine the profile and the variables of the account that runs them:
- Sign in as that account, or open its window with `runas /user:<seat> powershell`. Do not add `/env`: it carries your own variables into the window, and the commands refuse them.
- A `runas` window starts in a folder that the account cannot write to. Change to its profile directory first.
- Type the seat's profile directory in full, for example `C:\Users\<seat>`. The commands refuse a directory that is not the running account's own. Do not type `$env:USERPROFILE`: in the administrator's window it names the administrator's directory, which the commands would accept and could report as clean.
- Both commands print the directory they examine on standard error. Check that it is the seat's, and leave that line out of the PR: it holds the account's name.

`pin-candidate` and `record-sha256` can run as the administrator. A file name without a folder is looked for in the window's current folder.

| Exit code | Meaning |
| --- | --- |
| 0 | Done: the candidate is ready for review, no finding failed, or the record or digest was printed |
| 1 | Refused or failed. The JSON gives the fixed codes. If there is no JSON, one short line gives the reason, without a path or content |
| 2 | Wrong arguments. The usage is printed and nothing is read |

### 1. Dedicated account and official sign-in

1. Create a dedicated local Windows account for the seat.
2. Confirm that it defines no `XAI_*` or `GROK_*` variable and no proxy variable.
3. As that account, install from the **stable channel only** with xAI's official installer, `irm https://x.ai/cli/unified/install.ps1 | iex`, with `GROK_CHANNEL` unset or `stable` (never `alpha`: the profile check refuses the `unified-alpha` feed and table, so an alpha install cannot enroll). The installer verifies the download's SHA-256 and requires an Authenticode signature by X Corp.
4. Run `grok login`, using the browser or `--device-auth`, with the owner's SuperGrok or X Premium+ account. Never set `XAI_API_KEY` and never copy `auth.json` from elsewhere.
5. On grok.com/dashboard, under **Additional usage credits**:
   - turn off Extra Usage Credits and **Auto Top-up**;
   - confirm the prepaid balance is **0**;
   - set the monthly additional usage limit to 0 if the page allows it.
6. Keep screenshots of the usage view (weekly pool and reset) and of the Additional usage credits section.

### 2. Pin candidate

1. As the seat account, run `grok version > version.txt`.
2. Note the model the client reports, for example from `grok` `/model`.
3. Optionally, save xAI's published `.sha256` for the build.
4. Run `pin-candidate <full path to grok.exe> version.txt <model> [<file>.sha256]`. The exit code is 0 only when the candidate is ready for review. It refuses with a fixed code in each of these cases:
   - the path is relative, not canonical, on a network share or reached through a link;
   - the file is missing, in use, closed to your account or not a regular file;
   - the file is empty;
   - the version output does not hold exactly one x.y.z;
   - the model is malformed;
   - a supplied published SHA-256 does not match;
   - the signature is unsigned or invalid;
   - the signer is not **X Corp.**, the signature has no timestamp, or the signer's whole distinguished name is not the installer's accepted signer (`C=US, ST=Texas, L=Bastrop, O=X Corp., CN=X Corp.`, compared as a set of type/value pairs with each value RFC 4514-escaped, so a value holding a separator cannot impersonate separate parts). These are the checks `install.ps1` makes (`Get-SignatureRefusal`: Valid, timestamped, accepted signer). The candidate reads the signer, subject and timestamp from the same WinVerifyTrust verification of the same held handle whose hash it records, before that verification is closed.

Open a PR that sets `GrokClientPin.Pinned` to the candidate's `pinSource`, with the candidate JSON in the body. The JSON holds the full path of the executable, and so the seat account's name. You may blank that path in the PR: the pin does not use it. The pin is effective only once that PR merges and a build that contains it is installed. After any `grok update`, the launch check refuses with `grok.client-unrecognised` until this step is repeated.

### 3. Enrollment check and record

1. Install a build that contains the pin. As the seat account, run `enrollment-check <seat profile directory>`. Every finding must be `pass` or `attest`. `client.pin` shows only that a reviewed pin is compiled into this build: the installed `grok.exe` is not examined here. Every launch checks it against the pin.
2. Wait until C27's Grok seat review is bound as `GrokApprovals.Current.RuntimeReview`, then install a build that contains it. Until then `draft-record` gives no record, because that record could never be accepted.
3. As the seat account, run `draft-record <seat profile directory> supergrok grok-login false false 0 unset > record.json` (or `x-premium-plus`, and `0` for the limit if you set one). Use PowerShell 7 (`pwsh`) for this step: Windows PowerShell 5.1 saves `>` output as UTF-16, which the record check refuses.
4. As the administrator, copy that file to the protected operator directory. Do not edit it, except to add the pilot evidence (step 4).
5. Run `record-sha256 <record>` on the copy.
6. Open a PR that sets `GrokApprovals.Current.EnrollmentRecordSha256`, with the record, the check output and the dashboard screenshots in the body.

### 4. Pilot runbook (disposable, non-sensitive, three agents)

**Preconditions:**
- the pin, `RuntimeReview` and the record digest are on `main`;
- the C27 feature code is on for this seat only;
- `EvaluatePilot(now).Eligible` is true.

**Room:**
- a new disposable room, classified non-sensitive and approved for export to xAI, with no repository, files or tools;
- participants: Claude, Codex and Grok, with roles assigned by the room;
- a synthetic brief;
- two rounds.

**Before and after:** record the weekly pool percentage and reset date from the usage view, and the prepaid balance.

**Evidence to capture:**

| Evidence | Source | Proves |
| --- | --- | --- |
| Model identity | The model the client reports; it must equal `GrokClientPin.Pinned.Model` | The pinned client and model answered |
| Subscription sign-in | `enrollment-check` passes before and after; no `XAI_API_KEY`; `auth.json` present | The session, not an API key, was used |
| Reported usage | ACP turns report none, so `TurnResult.Usage` stays null; the weekly pool before and after is the measure | Usage is not invented |
| No unintended spend | Pool after ≤ before and > 0; prepaid balance 0 before and after | Inside the included pool |
| Peer collaboration | Grok's second-round prompt holds Claude's and Codex's answers; all three answered | A native peer |
| No tools | No `provider.tool_call` result; no permission request approved | Tool-free |

**Stop conditions.** Stop the room and turn the feature code off at once if any of these happens:
- the prepaid balance changes;
- the pool reaches zero;
- any `UsageLimited` result (the seat holds: do not release it);
- `AuthRequired`;
- any `provider.tool_call`, `grok.foreign-session` or `Unknown` result;
- a profile or workspace refusal from `Confirm()`;
- `grok.client-unrecognised`;
- any prompt to buy credits or enable top-ups.

**After a clean pilot:**
1. In the record, replace `"pilot":null` with `"pilot":{"runUtc":"…Z","reportedModel":"<pinned model>","weeklyPoolBefore":N,"weeklyPoolAfter":M}`. Save it as UTF-8 without a byte order mark. A second `pilot` beside the first is refused.
2. Run `record-sha256`.
3. Open the review PR that replaces the digest.

**Rollback** (any stop, or the owner's decision):
1. Turn the feature code off.
2. Revert the digest (and the pin, if in doubt) in a reviewed PR.
3. Run `grok logout` as the seat account.
4. Delete the disposable room.
5. If any Additional Usage was charged, raise it on #114 before any further use.

## Tests

`dotnet run --project tests/Poe.Providers.Grok.Tests -c Release`: 548 checks on Linux (156 before the acceptance tooling; Windows skips the symlink checks and adds the real Authenticode checks). They cover:
- the launch vector and environment, the handshake and setup refusals;
- usage and stop reasons, permission and tool refusals, foreign sessions, Unknown after the prompt and cancellation;
- the adapter gates and the usage-limit hold;
- the enrollment record (schema 2), the host references, the reviewed attestation, pilot versus routine evaluation and the seat factories;
- the executable path (relative, non-canonical, linked ancestors refused), the installer's real output accepted and every variation refused, linked profile and turn ancestors, caps, factory-only grants, the build step's namespace guard run through MSBuild;
- the pin check, the seat profile and turn directory, the per-launch plan, the operator pin candidate, the enrollment check and the draft record;
- the operator commands: arguments, exit codes, unusable files, another account's profile or variables, a build without both reviews, and that nothing is changed, no value or credential is printed, and no one-line failure message holds a path. A candidate that is ready for review is shown with a synthetic signature only: the real one can be shown only on Windows, with xAI's build.

`tests/Poe.Collaboration.Integration.Tests` checks the same commands through `PoeWin`. To try a change to them without publishing the exe, add `-- <command> …` to the command above.

No CLI, account, key or network is used.
