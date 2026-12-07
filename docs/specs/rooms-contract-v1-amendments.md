# Spec: Rooms contract v1 amendments

Status: ready for a builder. Owner: Ata. Architect: Claude. Builder: Codex (C01).
Scope: `src/Poe.Contracts/**`, `tests/Poe.Contracts.Tests/**`, `docs/collaboration/contracts.md`.
This closes the review of PR #45 at `0d03422`. Where it disagrees with contracts.md or the code, this spec wins.

## 1. Serialisation and sizes

1.1 Set `Wire.Options.Encoder` to `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`. Every byte count and digest in the contract uses these options. contracts.md states that the assembly's output is the canonical form and lists which characters it escapes.

1.2 Add a second known-answer pair for `ToolRequest.ComputeDigest`. Its argument values must contain: `é`, `ا`, `中`, `😀`, `<`, `>`, `&`, `'`, `+`, `"`, `\` and a newline. Keep the existing ASCII pair.

1.3 Text caps, in UTF-8 bytes:

| Field | Cap |
| --- | --- |
| `Message.Content`, `MessageWrite.Content`, `PostMessage.Content`, `TurnResult.Answer` | 16,384 |
| Serialised `ContextSnapshot` | 65,536 (unchanged) |

1.4 `RoomLimits`: `MaxTurns` is 2 to 7. `ContextBytes` is 32,768 to 65,536. Other bounds are unchanged.

1.5 Truncation rule, normative text in contracts.md (the engine enforces it):
- A snapshot carries whole messages only.
- The brief is every message with a sequence below the room's first transition to Running. The brief is never dropped.
- The first start is refused with `TooLarge` when the serialised brief exceeds `ContextBytes` minus 20,480.
- Over budget, the engine drops the oldest messages that are not part of the brief, sets `Truncated` and supplies the notice.

1.6 A `TurnRequest` with a null `Context`, and any other null where a value is required, fails with `ContractException(InvalidInput)`, never a framework exception.

## 2. State machine

2.1 Add `ErrorCode.InvalidState` and `ErrorCode.HostBusy`. Both map to HTTP 409. Meanings:

| Code | Meaning |
| --- | --- |
| `StaleVersion` | `expectedVersion` is not the current room version |
| `Conflict` | an idempotency key was reused with different input, or a turn was completed twice with different results |
| `InvalidState` | the action is not allowed in the room's current state |
| `HostBusy` | another room holds the host slot |

2.2 Operator actions. Anything not listed is `InvalidState`.

| State | start | pause | cancel | post message |
| --- | --- | --- | --- | --- |
| Draft | Running | no | Cancelled | yes |
| Running | no | Paused | Cancelled | yes |
| WaitingApproval | no | Paused | Cancelled | yes |
| Paused | Running | no | Cancelled | yes |
| Completed, Failed, Cancelled | no | no | no | no |

- The first start is refused with `InvalidState` when the room has no message.
- Start from Paused is allowed whatever the pause reason. It is the operator's acknowledgement. Nothing resumes a room automatically.
- "Resume" in a client is `start` on a Paused room.

2.3 System transitions:
- Running to Paused, with the reason in 2.5.
- Running to Completed, with the reason in 2.5.
- Any non-terminal state to Failed, reason `internalError`, only for an invariant violation in the service or store. A provider failure pauses the room; it does not fail it.
- WaitingApproval is reserved. v1 has no route that records an approval decision, so no v1 room reaches it. contracts.md says so.

2.4 Host slot. Running and WaitingApproval hold the slot. Draft and Paused do not. Starting a room while another holds the slot returns `HostBusy`. The store enforces this in the same transaction as the state change.

2.5 `StateChanged.Reason` and `RoomCreated.Reason` use this closed vocabulary. Publish it as constants in the assembly.

| Reason | Resulting state |
| --- | --- |
| `created` | Draft |
| `operatorStart` | Running |
| `operatorPause` | Paused |
| `operatorCancel` | Cancelled |
| `usageLimited`, `authRequired`, `timedOut`, `denied`, `turnFailed`, `policyDenied`, `contextBudget`, `recoveredUnknown` | Paused |
| `synthesisRecorded`, `turnPlanFinished`, `roomDeadline` | Completed |
| `internalError` | Failed |

2.6 Turns in flight.
- Pause and cancel commit the state change at once and signal cancellation to the provider call.
- `IRoomStore.ClaimAsync` keeps `expectedVersion`. The store refuses a claim with `InvalidState` unless the room is Running.
- Remove `expectedVersion` from `IRoomStore.CompleteAsync`. The claim is the guard.
- `CompleteAsync` is accepted in every room state, so a claim never dangles. If the room is not Running when the completion commits, the store discards the message, records the turn as `Cancelled`, keeps any reported usage and returns the room.
- An identical second completion is a no-op. A different second completion is `Conflict`.
- Startup recovery settles each abandoned claim as `Unknown`. It pauses the room with `recoveredUnknown` only if the room is Running or WaitingApproval. A terminal room stays terminal.

2.7 Resuming.
- When a Paused room is started, the engine dispatches the interrupted slot again (same agent, round and purpose) as a new turn with a new `TurnId`. The stopped attempt stays in the history with its status.
- `MaxTurns` counts slots settled with `Success`. A repeated attempt does not use an extra slot. Each repeat needs an operator start and is bounded by the room deadline.

2.8 Deadlines.
- `RoomTimeoutSeconds` counts accumulated time in Running, derived from the `StateChanged` timestamps. Paused time does not count.
- A turn's deadline is the earlier of its own timeout and the remaining room time.
- When the room time runs out, the in-flight turn is settled `TimedOut` and the room becomes Completed with `roomDeadline`.

## 3. Session references

Remove `TurnResult.SessionRef` and its fixture member. v1 starts a fresh provider process for every turn. Keep `Capability.NativeSessionResume` as a reserved value and say in contracts.md that v1 never grants it. Adding session resume later is a version 2 change.

## 4. Sender identity

4.1 Add `enum SenderKind { Agent, Operator, System }` and a `SenderKind` member on `Message` and `MessageWrite`.

4.2 Rules:
- Agent: `SenderId` is the `AgentId` of a participant in the room. The service checks membership.
- Operator: `SenderId` is the authenticated caller's `ActorId`. `PostMessage` is unchanged; the server assigns the kind and the id.
- System: `SenderId` is the constant `Message.SystemSenderId`, value `7a1e4d2c-0b9f-4c6e-9d3a-5e8f1b2c3d4e`.
- `MessageKind.System` if and only if `SenderKind.System`. `MessageKind.Synthesis` requires `SenderKind.Agent`.

## 5. Smaller changes

5.1 Add `CreatedUtc` to `Room`, assigned by the store. Inventory paging stays ordered by UUID text; clients sort what they have loaded.

5.2 Replace the sentence saying a room belongs to its operator with: v1 has one operator per host, and every authenticated operator caller may read and act on every room.

5.3 `TokenUsage.InputTokens` is the total input for the turn, including cached input. Adapters normalise provider-specific fields to that meaning. Unknown stays null.

## 6. Tests to add

One named check each, at minimum:
- Urdu, CJK and `<'+"` content of 16,384 bytes fits a context; 16,385 bytes is `TooLarge` on every capped field.
- The non-ASCII known-answer digest.
- `MaxTurns` 1 and `ContextBytes` 32,767 are refused.
- Null `Context` gives `InvalidInput`.
- `InvalidState` and `HostBusy` round-trip in `ApiError` and map to 409.
- Every reason constant is a valid `Check.Code`, and an event round-trips with each.
- `SenderKind` rules: System kind with an Agent sender, Synthesis with an Operator sender, and a System sender with the wrong id are all refused.
- A fixture containing `sessionRef` is refused as an unknown member.
- `Room` without `createdUtc` is refused.
Update every golden fixture that changes shape. Keep the existing 43 checks or replace them with stricter ones; do not drop coverage.

## 7. Out of scope

Store, engine, adapter, runtime and UI code. Approval routes. Debate and LeadSpecialists modes. Other tracks rebase after this merges.

## 8. Amendment 1 (re-review of 58f7fa7)

8.1 This replaces the measure in 1.3. The 16,384-byte cap on `Message.Content`, `MessageWrite.Content`, `PostMessage.Content` and `TurnResult.Answer` counts the UTF-8 bytes of the field's canonical JSON string encoding under `Wire.Options`, excluding the surrounding quotes. Raw length has no separate cap. contracts.md states the measure and drops the sentence saying control-heavy text can fit the first limit and exceed the second.

8.2 Tests, one named check each:
- 16,384 raw bytes of `"`, of emoji and of U+0001 are each `TooLarge` on all four fields.
- For `"`, emoji and U+0001, content whose encoding is exactly 16,384 bytes is accepted and one more unit is refused.
- A snapshot holding one message at the encoded maximum serialises to at most 20,480 bytes, for letters, `"`, emoji and U+0001.
- Keep the Urdu and CJK boundary checks. Adjust the punctuation pattern, since `"` now counts twice.

8.3 `SenderKind.Agent` and `SenderKind.Operator` messages are refused when `SenderId` equals `Message.SystemSenderId`.

8.4 `Reason` is null on `MessagePosted`, `TurnClaimed` and `TurnCompleted` events. `ActionDecided` may carry any valid code.

8.5 Add a check that `StateWrite` refuses the reason `created`.

## 9. Amendment 2

Two pauses are currently recorded under a reason that describes something else.

| Situation | Reason today | Reason after this amendment |
| --- | --- | --- |
| The host's cancellation token is signalled while a turn is in flight (host shutdown) | `turnFailed` | `hostStopped` |
| An adapter returns `TurnStatus.Unknown` for a live turn | `recoveredUnknown` | `turnUnknown` |

1. Add `RoomReasons.HostStopped = "hostStopped"` and `RoomReasons.TurnUnknown = "turnUnknown"`. Both map to `Paused` in `ResultingState`. Both are system-only, with the same transition rule as `turnFailed`.
2. `recoveredUnknown` is from now on written only by store recovery (`RecoverIncompleteAsync`). Its transition rule is unchanged.
3. The operator may Start a room paused for either new reason. The interrupted slot is dispatched again under a new turn id, as for any other pause.
4. An operator pause or cancel during a turn is unchanged (`operatorPause`, `operatorCancel`). Only the host token produces `hostStopped`.
5. `schemaVersion` stays 1. The change is additive and existing stored events are not rewritten. A binary without this amendment rejects an event carrying a new reason, because `RoomEvent.Validate` requires a known reason. Record in `docs/collaboration/release.md` that rolling back past this amendment needs a database with no such event.
6. The dashboard shows a plain label for each new reason.

Tests to add:

- Contract: state mapping for both reasons; `StateWrite` accepts them only for `Paused`; an operator command cannot produce them; frozen wire fixtures updated.
- Engine: host token cancelled mid-turn gives `Paused/hostStopped` with the turn recorded `Cancelled`; adapter `Unknown` gives `Paused/turnUnknown`; restart recovery still gives `recoveredUnknown`; Start after each new reason re-dispatches with a new turn id.
- Store: both reasons are accepted and replay correctly after reopen.
- Host integration: stopping the host during a turn leaves the room `Paused/hostStopped`.

## 10. Amendment 3

The engine overwrites an adapter's answer in three places. When the host is stopping, when the operator pauses or cancels during a turn, and when the turn or room deadline has passed, the settled turn is rewritten as `Cancelled` or `TimedOut` whatever the adapter returned. The store does the same under rule 2.6: a completion that commits while the room is not Running, or for a claim that a pause or cancel interrupted, is recorded as `Cancelled`. That is right for a late `Success`. It is wrong for `Unknown`.

`Unknown` is the adapter saying it cannot tell whether the client is still running. The Windows seat launcher returns `Unknown / runtime.cleanup_unverified` when it cannot confirm that a process tree is gone (live pilot decision 11). Recording that turn as `Cancelled` tells the operator the seat is clean when nobody knows that.

| Situation while the adapter returns `Unknown` | Turn recorded today | Turn recorded after this amendment |
| --- | --- | --- |
| Host cancellation token signalled | `Cancelled / engine.hostStopped` | `Unknown`, adapter's diagnostic |
| Operator pause or cancel during the turn | `Cancelled` | `Unknown`, adapter's diagnostic |
| Turn deadline or room deadline passed | `TimedOut` | `Unknown`, adapter's diagnostic |

1. An adapter's `Unknown` is never rewritten. The turn is settled as `Unknown` with the adapter's diagnostic code and its reported usage, and with no message. The existing rule that an adapter cannot use the `engine.` diagnostic prefix still applies first.
   - An adapter's `Unknown` never carries disagreements, and never the diagnostic `recoveredUnknown`, which is stored as `provider.diagnostic`. Startup recovery alone writes that code on a turn. (Added after the security audit of this change.)
   - A result whose status is `Unknown` stays `Unknown` even when the rest of it is refused. If it fails validation, or the reply screen refuses any of its text, the turn is settled `Unknown / provider.diagnostic`. Reported usage is kept only if it validates. Nothing else from the result is stored.
   - Rule 2.6 is amended to match. When the room is not Running as the completion commits, or the claim was interrupted, the store still discards the message and keeps the usage. It records the turn as `Cancelled` unless the submitted status is `Unknown`, which it records as `Unknown` with the submitted diagnostic code.
2. Every other status keeps today's behaviour in all three situations. A late `Success`, `Failed`, `Denied`, `AuthRequired` or `UsageLimited` is still recorded as `Cancelled` or `TimedOut` exactly as now, and a thrown cancellation is still `Cancelled` or `TimedOut`.
3. If the room is `Running` when an `Unknown` turn is settled, the engine records `Paused / turnUnknown` before it dispatches anything else. This replaces `hostStopped` when the host is stopping, and it is not replaced by `roomDeadline` when the room deadline has passed, as `Prepare` already refuses to do for a pending `turnUnknown`. It also covers the case where the operator paused during the turn and started the room again before the old turn settled: the room is `Running` at settlement, so it pauses with `turnUnknown`.
4. The pause in point 3 survives a crash between the settlement and the pause write. On the next step, a turn that settled `Unknown` after the room's latest Start pauses the room before any dispatch. Use the order of the stored events, not the order of the claims, to decide "after".
5. If the room is not `Running` at settlement because the operator's pause or cancel took effect, its state and reason stay as the operator set them (`operatorPause`, `operatorCancel`). Only the turn record carries `Unknown`, which the amended rule 2.6 now stores. No transition rule changes.
6. Start after `turnUnknown` is unchanged from Amendment 2: the operator decides, and the interrupted slot is dispatched again under a new turn id. The engine never blocks a Start because of an earlier `Unknown`. Refusing to launch into a seat whose last process tree is unverified is the launcher's job and belongs to the host work in PR 3b.
7. No reason is added and no wire shape or table changes. `schemaVersion` stays 1 and existing stored events are not rewritten. Startup recovery already stores `Unknown` turns, so a database written after this amendment holds nothing an older binary cannot read, and rollback needs no note.
8. The first draft of this amendment said the store needed no change. That was wrong: without the change to rule 2.6 the store hides the `Unknown` in exactly the pause and cancel cases, and point 4 cannot be derived from stored events.

Tests to add:

- Engine, for an adapter that returns `Unknown / runtime.cleanup_unverified` with usage: host token signalled mid-turn; operator pause mid-turn; operator cancel mid-turn; turn deadline passed; room deadline passed. Each asserts the stored turn status, diagnostic, usage and absent message, and the room's state and reason from points 3 and 5.
- Engine, the same five situations for an adapter that returns `Success` late: the stored turn and the room reason are exactly what they are on main.
- Engine: operator pause mid-turn, then Start before the old turn settles, then the old turn settles `Unknown`. The room pauses with `turnUnknown` and no second turn is dispatched.
- Engine: a crash between an `Unknown` settlement and its pause write. The next step writes `turnUnknown` and dispatches nothing. After Start the slot is dispatched again with a new turn id.
- Engine: an adapter returning `Unknown` with an `engine.` diagnostic is stored as `provider.diagnostic` and still pauses with `turnUnknown`.
- Engine: an `Unknown` result that fails validation (for example one carrying an answer), and one whose diagnostic the reply screen refuses, are each settled `Unknown / provider.diagnostic` and pause with `turnUnknown`. Neither becomes `Failed`.
- Store: a completion submitted as `Unknown` with a diagnostic and usage, for an interrupted claim and for a room that is Paused and one that is Cancelled, is stored as `Unknown` with that diagnostic and usage and no message. The same three cases submitted as `Success`, `Failed` and `TimedOut` are stored as `Cancelled` exactly as before. The identical-replay and different-second-completion rules still hold for an `Unknown`.
- The engine tests' in-memory store follows the amended rule, and the pause and cancel cases above assert the stored turn, not only what the engine submitted.
- Host integration: a stand-in adapter that returns `Unknown` when the host stops leaves the room `Paused / turnUnknown` with the turn `Unknown`, and a restart does not redispatch it.

Also in this change, because it sits in the Rooms test suite and has no other home: fix issue #68. `tests/Poe.Collaboration.Store.Tests/Program.cs` must take the store's fixed instant and every expiry it compares against it from one value. No product code changes for that.


## 11. Amendment 4

A clean host stop between turns records nothing today. The room stays `Running`, so under rule 2.8 the whole time the host is down counts as Running time, and a restart after the room's budget has run out completes the room with `roomDeadline` before the operator can act (issue #75). The owner chose to pause the room instead: time while no host is running must not use up the room's budget, and only the operator may resume it.

| Situation | Recorded today | Recorded after this amendment |
| --- | --- | --- |
| Clean host stop while a turn is in flight | `Paused / hostStopped` (Amendment 2) | unchanged |
| Clean host stop with no turn in flight, room `Running` | nothing; the room stays `Running` | `Paused / hostStopped` |
| Unclean exit (process killed, power loss) | nothing | unchanged: nothing can be recorded |

1. When the host stops cleanly, it first stops dispatching and lets any turn in flight settle as Amendment 2 requires. It then records `Paused / hostStopped` for every room that is still `Running`, as the system actor. `hostStopped` is no longer produced only by the host token during a turn; Amendment 2 point 4 is amended to "only a host stop produces `hostStopped`".
2. The host pause follows the engine's own order for a stop that is already due. If a settled turn's pause write was lost (Amendment 3 point 4), that pause is written with its own reason (`turnUnknown` and the others) instead of `hostStopped`. If the room's budget is already spent when the host stops, the room completes with `roomDeadline`, as the next step would have done. A room with an open claim that this host is not running is left to startup recovery.
3. Paused time does not count (rule 2.8), so the host's downtime uses none of the room's budget. Startup does not resume anything: nothing resumes a room automatically (rule 2.2). The operator decides, and Start re-dispatches the next slot as after any other pause (Amendment 2 point 3).
4. Only the operator resumes a room. The store enforces the writer for every state change: operator reasons (`operatorStart`, `operatorPause`, `operatorCancel`) are refused with `Denied` when the writer is the system actor, as system reasons already are for any other writer (#82).
5. An unclean exit cannot record a pause. The room stays `Running` and its downtime counts under rule 2.8, as before; this amendment does not change that.
   - A host stop is clean only if the scheduler finished, so that any turn in flight has a durable outcome, and every pause in point 1 is durable. A pause that hits a busy or briefly unavailable store is retried within the host's shutdown budget; each attempt re-reads the room, so nothing is written twice.
   - If the scheduler is still settling a turn when the budget runs out, or a pause still cannot be written, the host reports the stop as unsuccessful. It does not report a clean stop. Such a stop is an unclean exit for this rule. A turn still settling keeps running and settles normally when its provider returns, so an eventual `Unknown` still pauses the room with `turnUnknown` (Amendment 3).
   - The failure is reported at the deadline, but the host keeps its store open until the scheduler has settled that turn, and only then exits with the failure. The wait is bounded by the longest turn timeout (720 s) plus a minute; the engine cancels the provider call at the turn's deadline. A turn that is still unsettled after the bound is left to startup recovery, which records it as `recoveredUnknown`.
6. No reason is added and no wire shape or table changes. `schemaVersion` stays 1, existing events are not rewritten, and an older binary reads `Paused / hostStopped` already, so rollback needs no note.

Tests to add:

- Engine on SQLite, controlled clock: a clean host stop between turns records exactly `Paused / hostStopped`. A restart long after the room budget would have run out records nothing more and dispatches nothing. Only an operator Start resumes it, and the remaining budget is what was left at the stop: a turn is still dispatched just before it runs out, and `roomDeadline` is recorded only once that remaining time has passed.
- Engine: a lost `turnUnknown` pause and an exhausted budget at stop time are recorded as `turnUnknown` and `roomDeadline`, not `hostStopped`.
- Host: stopping the pilot pump between turns pauses the Running room.
- Host: with another SQLite writer briefly holding the database, the pause is retried and lands and the stop is clean. With a writer that outlasts the shutdown budget, the stop is reported unsuccessful and the room is still `Running` after reopening.
- Host: the production host (`RunMonitoredAsync`, with the host owning and disposing the store) stopped with a short budget while a turn is still finishing its cancellation reports an unsuccessful stop at the deadline and keeps running. The provider is released only after that. After the host and store are disposed, the reopened database holds the `Unknown` with its diagnostic and usage and `Paused / turnUnknown`, with nothing left for recovery.
- Store: the system actor cannot append `operatorStart`, `operatorPause` or `operatorCancel`, and the room is unchanged.
