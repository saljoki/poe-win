# Peer coordination (C15)

Status: offline engine module, **not routed**. No host endpoint, CLI or web route reaches it. It is wired in only after C26 (#107, the v2 contract) and C28 (#108, policy) merge and C27 enables the feature. The v1 two-seat roundtable in `RoomService` is unchanged.

Code: `src/Poe.Collaboration.Engine/Peer/`. Tests: `tests/Poe.Collaboration.Engine.Tests/PeerChecks.cs`.

## Model

A peer room seats 2–8 registered agents. Providers may repeat, because seats are agents, not providers. Work is a queue of items:

| Kind | Created by | Visibility |
| --- | --- | --- |
| `Assessment` | the coordinator, one per seat, when the room opens | room |
| `Question` | an agent's `Ask` intent | room, or recipients if `Private` |
| `ReviewRequest` | an agent's `RequestReview` intent | room, or recipients if `Private` |
| `Delegation` | an agent's `Delegate` intent, one recipient | always delegator and delegate only |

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
- **Capabilities.**
  - A dispatched agent runs with its own live grants (`IPeerPolicy.Effective`).
  - A delegate runs with its own grants ∩ the delegated set.
  - A delegator may pass on only what it holds. Under a delegation, it may pass on only what was delegated to it, even if it holds more itself, so there is no confused deputy.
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
- **Pause, resume and cancel.**
  - Pause interrupts the running turn. Its item returns to the queue with no answer and no intents.
  - Cancel settles the running turn as Cancelled and cancels the queue.
  - A host stop (the caller's token) requeues the item.
- **Unknown.**
  - An adapter's Unknown is kept as Unknown, carries no answer, dissent or intents, and pauses a running room.
  - It is never rewritten by a cancel or pause that arrived first, and never redispatched.
- **Crash recovery.**
  - A claim, and a settlement together with the work it creates, are each one atomic append.
  - A claim left open by a crash is settled as Unknown (`engine.recoveredUnknown`) and pauses the room. It is never replayed.
- **Dissent.** Disagreements stay on each settled answer. `PeerState.Unresolved(viewer)` returns them as that viewer may see them, so private dissent stays with its audience.
- **Screening.** A credential in an answer, a disagreement or a request fails the turn or refuses the intent before anything is stored. Malformed outcomes and adapter crashes fail closed.
- **Determinism.**
  - Item IDs and claim tokens are derived from the room, the parent item and the ordinal, so the same inputs give the same queue.
  - State is always folded from the log (`PeerState.Fold`).

## Seams and integration requirements

| Seam | Now | Integration |
| --- | --- | --- |
| `IPeerLog` | in-memory test log with optimistic versioning | C27 provides a durable store with atomic batch append and expected-version checks |
| `IPeerPolicy` | fake grants | C28's `AuthorizeTurn` and `AuthorizeDelegation` from live, non-revoked grants; `Effective` is the C26 configured ∩ advertised ∩ granted set |
| `IPeerAgent` | scripted fakes | the C13 registry and C26 `IProviderAdapterV2`, behind the host's provider dispatch |
| `PeerRoom` / `PeerWork` / `PeerOutcome` | engine-local records | map to C26 `RoomSpec` seats, `WorkRequest` and `WorkResult`; capability codes are C26's |
| strategies | FIFO peer queue | C18 strategies plug in through `IModeStrategy`, in their own paths |

## Limitations

- **Interrupted turns.** A paused or host-stopped turn is requeued on the assumption that the adapter's confirmed stop means no side effect was committed. Tools with side effects need C28's approval path before they are enabled here.
- **Context.** Context is the newest 64 visible notes. A byte budget matching C26's context limits is applied when the v2 contract is integrated.
- **Durability.** The in-memory log is a test double; real durability is C27's store.
