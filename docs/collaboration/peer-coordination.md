# Peer coordination (C15)

Status: used by three hosts.
- The [Alpha rooms](alpha-host.md), on `/api/v2/collaboration`, when `Features.AlphaRoom` is on. It is off by default.
- The [desktop Roundtable](desktop-roundtable.md). Live execution there is still disabled.
- The one-shot [synthetic room](release.md#opt-in-to-the-three-agent-synthetic-room) at startup, when `Features.SyntheticRoom` is on. It is off by default.

The first two go through `AlphaRoomService`, which keeps the log in SQLite. In all three the host decides who speaks next. A reply from a provider never becomes an intent, and every host policy refuses delegation. So agents cannot yet ask, send private messages, request reviews or delegate by themselves. Only the offline tests cover those paths. The v1 two-seat roundtable in `RoomService` is unchanged.

Code: `src/Poe.Collaboration.Engine/Peer/`. Tests: `tests/Poe.Collaboration.Engine.Tests/PeerChecks.cs`.

## Model

The coordinator opens a room for 2–8 registered agents. `AlphaRoomService` admits two or three, or one for a desktop review with a single reviewer. Providers may repeat, because seats are agents, not providers. Work is a queue of items:

| Kind | Created by | Visibility |
| --- | --- | --- |
| `Assessment` | the coordinator, one per seat, when the room opens | room |
| `Question` | an agent's `Ask` intent, or the host's schedule | room, or recipients if `Private` |
| `ReviewRequest` | an agent's `RequestReview` intent, or the host's schedule | room, or recipients if `Private` |
| `Delegation` | an agent's `Delegate` intent, one recipient | always delegator and delegate only |
| `Synthesis` | the host's schedule | room |

A host can give the coordinator a schedule. The coordinator asks it for one item each time the queue is empty and the budget allows. Scheduled work is always visible to the room.

An item's answer has the same audience as the item. A dispatched agent receives a `PeerWork` containing:
- the brief;
- its item;
- the notes it may read;
- the deadline;
- its effective capabilities.

It holds no handle to the coordinator, the log or another agent. An agent can only answer. Any further work goes back as an intent, which the coordinator verifies, bounds and queues. No agent invokes a provider or another agent directly.

## Guarantees

- **Independent first assessment.** Opening a room enqueues every seat's assessment before any peer work can exist, and dispatch is strict FIFO. Until the last assessment settles, every dispatch receives an empty context.
- **Actor binding.**
  - An intent names no sender: the sender is the agent whose claimed item produced it.
  - A settlement is accepted only for the open claim with its claim token. The fold refuses a second settlement or a forged token.
- **Recipient binding.**
  - Every recipient must be a distinct seat other than the sender.
  - One bad recipient refuses the whole intent, so a private message is never partly delivered or widened into a broadcast.
- **Capabilities and ancestry.**
  - A dispatched agent runs with its own live grants (`IPeerPolicy.Effective`).
  - Every item carries its causal chain and the capability ceiling inherited from any delegation on that path, whatever the kinds in between (a question or review inside delegated work keeps both).
  - A delegate, and anything requested inside its work, runs with its own grants ∩ the ceiling.
  - A delegator may pass on only what it holds within its ceiling, even if it holds more itself, so there is no confused deputy. A delegation to any agent already on the chain is a cycle.
  - The policy sees the narrowed set at dispatch, and can veto any dispatch or delegation. The engine never widens what the policy returns.
- **Bounds:**
  - room work budget (≤ 128 items);
  - depth (≤ 4);
  - fan-out per settlement (≤ 8);
  - delegation count (≤ 16);
  - room deadline;
  - suppression of identical duplicate requests;
  - delegation cycles refused along the chain.

  Every refusal is recorded as a `Suppressed` event with its reason. Recursive asking always terminates.
- **Stop criteria:**
  - quiescent, when no queued work remains;
  - budget spent;
  - deadline;
  - operator cancel.

  Stopping or cancelling cancels all queued work.
- **A turn without an answer (Alpha profile).** Every turn of a scheduled room is needed for its plan. A turn that ends with anything but Success pauses a running room in the same write, and no other turn is dispatched. The reason names the kind of end: `peer.usageLimited`, `peer.authRequired`, `peer.dispatchDenied`, `peer.timedOut`, `peer.turnUnknown`, or `peer.turnFailed` for any other. The settlement keeps the agent's own code. This is the v1 rule ([contracts.md](contracts.md), `timedOut` and `turnFailed`). The hosts then allow only Cancel. A confirmed stop is not such an end, because the turn returns to the queue. If the room's deadline passed during the turn, the room ends with `peer.deadline` instead, except after an Unknown, which always pauses it. A fault of the dispatch policy fails the turn with `engine.checkFailed`, unless it is a `ContractException` (see Agent faults, last item). A room without a schedule goes on with its other work.
- **Host stop and start (Alpha profile).** A host stop, and the start after a stop that recorded nothing, pause a running room with `peer.hostStopped`. If one of the stop criteria above is met already, they stop the room with that reason instead, as the next step would. A room with its synthesis is therefore completed, and it does not keep the host's only slot. A stop that ends a turn pauses the room in the same write, or completes it with `peer.deadline` if the deadline has passed by then. A room whose work budget ran out with that turn is paused, and ends at the first step after it is resumed.
- **Pause, resume and cancel.**
  - A pause or cancel recorded while a claim is open marks that claim interrupted, durably (folded from the log), so a resume or restart cannot un-interrupt it.
  - Only a stop the coordinator itself confirmed (the adapter observed cancellation) returns the item to the queue, because it committed nothing. A host stop (the caller's token) is confirmed the same way.
  - If an interrupted agent finishes anyway (after a pause, cancel or host stop, the host stop judged after settlement has read the log), the claim settles once as Cancelled (`peer.interruptedLate`): its answer, dissent and intents are discarded, no seat can read them, and it is never run again (frozen Amendment 3, `docs/specs/rooms-contract-v1-amendments.md` §10 points 1–2). In the Alpha profile a host stop also pauses the running room, or ends it at its deadline (see above). A room that lost its last answer this way does not count as finished.
  - Cancel settles the running turn as Cancelled and cancels the queue.
- **Deadline.** Any UTC deadline is accepted. One timer waits at most ~24.8 days, so the deadline is re-armed in steps and the turn is cancelled only once the true deadline has passed. It is checked before dispatch and again when the turn ends: an answer that arrives after the room deadline is recorded as TimedOut (`peer.lateSettlement`) without its answer or intents. An answer that arrived in time is not late because the log was busy and took it after the deadline.
- **Diagnostics.** An adapter diagnostic is evidence, never control. It is kept only if it is a well-formed code, carries no credential and avoids the coordinator's `engine.` and `peer.` prefixes; otherwise it becomes `provider.diagnostic`. An explicit Unknown keeps its screened diagnostic (Amendment 3, `docs/specs/rooms-contract-v1-amendments.md` §10).
- **Unknown.**
  - An adapter's Unknown is kept as Unknown, carries no answer, dissent or intents, and pauses a running room. Its screened diagnostic is kept only when the envelope passes the same validation rule as every other outcome: an Unknown that also carried an answer, dissent or intents, or whose dissent or intent array is uninitialised rather than empty, is recorded as `provider.diagnostic` (Amendment 3, `docs/specs/rooms-contract-v1-amendments.md` §10 point 1).
  - It is never rewritten by a cancel or pause that arrived first, and never redispatched.
- **Agent faults.** This is the `IPeerAgent` contract. Once `RunAsync` has been called, any exception other than the coordinator's own confirmed stop has an unknown effect.
  - A **confirmed stop** is identified by token, not by timing. It is an `OperationCanceledException` that carries the token passed to `RunAsync`, after the coordinator has cancelled that token for a pause, cancel, host stop or the deadline. To confirm a stop, an agent lets that exception escape, for example with `cancellation.ThrowIfCancellationRequested()` or an API that was given the token. A stop requeues the item; the deadline records TimedOut.
  - Everything else is an agent fault:
    - a `ContractException` from the agent's own validation, for example a seat whose v1 `Validate()` refuses a malformed Unknown;
    - any other exception;
    - an `OperationCanceledException` that carries a different token, such as a provider HTTP timeout or a token the agent linked itself;
    - an `OperationCanceledException` with our token before we cancelled it.

    This holds even when a stop or the deadline is already pending as the exception escapes.
  - An agent fault settles exactly once as Unknown, with the fixed diagnostic `provider.diagnostic`. That is the code Amendment 3 gives a malformed Unknown (`docs/specs/rooms-contract-v1-amendments.md`, §10 point 1).
    - Nothing is published and the claim closes.
    - A running room pauses (`peer.turnUnknown`). A room the operator paused or cancelled keeps the operator's state and reason.
    - The item is never dispatched again.
    - The exception is not rethrown and no claim is left open. Its type and message are never stored or published: only fixed codes are.
  - Recording a throw as Unknown, which pauses the room, instead of Failed is a **C15 owner decision, not an Amendment 3 requirement**. Amendment 3 covers an adapter that *returns* Unknown, and keeps every other outcome as it was. The reason for the decision is that nobody knows what a provider that threw has committed.
    - A deterministic adapter bug therefore pauses the room on every turn that reaches that seat, instead of failing one seat's turn and carrying on.
    - The v1 `TurnPump` and the C18 mode strategies still record an adapter throw as `Failed / provider.failure`. C15 differs from both on purpose. Neither calls C15.
  - A cancellation callback the agent registered on its token that throws, when the deadline, a pause or a cancel fires, does not replace the turn's outcome and does not fail the operator's pause or cancel. Every callback still runs; the exception is dropped unread and the turn settles from the agent's own result (Codex review of `ff11c1e`). A host stop is the caller's own source, so callback exceptions from it reach the caller.
  - An `OutOfMemoryException` propagates, and the claim it leaves is recovered as `engine.recoveredUnknown`.
  - A `ContractException` raised by the coordinator itself, such as an unavailable credential screen, is still rethrown with the claim open. The next step recovers that claim once as Unknown (`engine.recoveredUnknown`) without calling the agent again.
- **Crash recovery.**
  - A claim, and a settlement together with the work it creates, are each one atomic append.
  - If the log is busy or unavailable when a turn settles, the coordinator keeps the outcome. The next step, or a host stop (`SettlePendingAsync`), writes it before anything else.
    - Every attempt reads the log again and decides from it. An operator's pause or cancel, or a host stop, that came before the write counts as for any late answer.
    - A usage limit (`UsageLimited`) or a sign-in failure (`AuthRequired`) is no answer. If the turn ended with one before the pause or host stop reached it, it is recorded as itself, so that the account is held. In the Alpha profile it also pauses a running room. If it came after the pause or host stop, or if the room is cancelled before the write, the claim is recorded as Cancelled and no account is held.
    - A claim that already has an outcome is left alone, so nothing is written twice or over a recovery's record. An Unknown stays Unknown.
    - A refusal that would only repeat, such as `TooLarge`, drops the outcome. So does a fault of the coordinator's own while it plans the intents, such as an unavailable credential screen. The claim is then recovered as below.
  - A claim left open by a crash is settled once as Unknown (`engine.recoveredUnknown`), in any room state, with no adapter call. A running room is paused by it; a paused or cancelled room keeps its state. It is never replayed.
- **Dissent.** Disagreements stay on each settled answer. `PeerState.Unresolved(viewer)` returns them as that viewer may see them, so private dissent stays with its audience. Only a seat is a viewer.
- **Budget at open.** The room's work budget must cover every seat's first assessment.
- **Screening.** A credential in an answer, a disagreement or a request fails the turn or refuses the intent before anything is stored. Malformed outcomes fail closed as Failed; adapter crashes fail closed as Unknown (see Agent faults).
- **Determinism.**
  - Item IDs and claim tokens are derived from the room, the parent item and the ordinal, so the same inputs give the same queue.
  - State is always folded from the log (`PeerState.Fold`).

## Seams and integration requirements

| Seam | Now | Still to do |
| --- | --- | --- |
| `IPeerLog` | `AlphaRoomService` uses `SqliteRoomStore`, with atomic batch append and expected-version checks. The synthetic room and the tests use logs in memory | nothing |
| `IPeerPolicy` | each host returns a fixed capability set, allows only the kinds of work its schedule makes, and refuses delegation. The Alpha and synthetic rooms also call C28's `AuthorizeTurn` with live grants before each turn | C28's `AuthorizeDelegation`; `Effective` as the C26 configured ∩ advertised ∩ granted set |
| `IPeerAgent` | the hosts' seats, over the C13 inventory and the v1 `IProviderAdapter` | C26 `IProviderAdapterV2` |
| `PeerRoom` / `PeerWork` / `PeerOutcome` | engine-local records. The hosts check the seats and limits of a room with two or more seats as a C26 `RoomSpec`. Turns use the v1 `TurnRequest` and `TurnResult` | C26 `WorkRequest` and `WorkResult` |
| strategies | FIFO peer queue. The hosts take the next turn from C18's `roundtable@1`. A desktop review with one reviewer has its own two turns | the other C18 strategies |

## Limitations

- **Interrupted turns.** A confirmed stop is requeued on the assumption that the adapter's observed cancellation means no side effect was committed. Tools with side effects need C28's approval path before they are enabled here.
- **Context.** Context is the newest 64 visible notes. The Alpha and desktop hosts then drop the oldest messages until the turn's `ContextSnapshot` is within its byte limit.
- **Durability.** The synthetic room keeps its log in memory and starts again after a restart. Alpha and desktop rooms keep theirs in SQLite.
- **Agent faults share a code.** A thrown agent fault and a malformed returned Unknown are both recorded as `Unknown / provider.diagnostic`, so the record cannot tell them apart. No new reason is added (Amendment 3 point 7).
