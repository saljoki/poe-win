# Rooms turn scheduling

C03 implements the frozen v1 `IRoomService` in `Poe.Collaboration.Engine`. The host constructs one coordinator for the leased Rooms store, supplies its authenticated operator check, approved registrations and their `IProviderAdapter` instances, `IRoomPolicy` and the active policy version, and drives `StepAsync`. The project references only `Poe.Contracts`. C02 owns durable claims, receipts, the atomic host slot and exclusive startup recovery. C04/C05 own provider enrollment, process lifetime and containment. C11 owns mounting the service and pumping it for the active room. [Contract](contracts.md) · [Amendments](../specs/rooms-contract-v1-amendments.md)

## Planning a turn

The fixed pre-start brief comprises all messages before the first Running transition. The first start checks its serialized context object against the room budget minus 20,480 bytes, including messages that will be withheld from individual seats. Both initial seats see the same cutoff across restarts. Their snapshots contain only broadcasts and their own addressed messages. Operator-only messages stay out of provider inputs. Later turns see eligible messages through the current history snapshot.

When context exceeds the room limit, retain the entire visible brief and the longest chronological suffix of later whole messages that fits with a truncation notice. Count the canonical JSON bytes of the context object using `Wire.Encode`. The byte count includes metadata and the notice. V1 accepts room budgets from 32,768 to 65,536 bytes. It applies the encoded 16,384-byte cap to visible answers and message content.

Each successful initial or peer slot advances the plan by one. Participants alternate in registration order within the room. The first participant performs the synthesis in the final round when the room's successful-turn limit leaves a slot after its configured rounds. A result's structured disagreements remain in the turn history. When they fit the encoded message cap, the scheduler also appends them to the visible answer under its original audience so later participants can read them. A synthesis claiming consensus cannot erase earlier disagreements.

A provider may propose a reply to a whole message included in its dispatched snapshot and may address a participant in the room. A malformed suggestion, unknown recipient or invisible reply target discards the suggestion and records `routing.invalid`. The service retains the answer as an operator-visible message. This avoids broadcasting a reply originally intended for a private recipient. All provider text remains untrusted.

## Interruptions and time

The store commit precedes dispatch. Pause and cancel commit immediately and signal the in-flight call. A pause can be acknowledged with start for every pause reason, including `recoveredUnknown`. Pause on an already-paused room returns `InvalidState`. Each interrupted slot retains its historical outcome and usage. An explicit start reattempts the same agent, purpose and round with a fresh TurnId. Only successes consume slots. If start arrives before the old provider returns, cancellation stays latched to the old attempt and the replacement waits until settlement.

Turn time is bounded by the earlier of the configured turn timeout and remaining room time. The engine derives accumulated Running time from stored transitions. At the room deadline it settles an active turn as TimedOut and completes the room with `roomDeadline`. A turn-only timeout pauses it. Auth, usage, policy and provider stops never automatically relaunch a turn. Startup recovery must settle abandoned claims before scheduling. The next pump can reconstruct the first cutoff, successful slots and outstanding stop from history.

## Verification and integration

Run `dotnet run --project tests/Poe.Collaboration.Engine.Tests -c Release`. The scenario driver sends real operator commands to `IRoomService` and drives the production scheduler with a fake clock, policy, provider adapters and in-memory store. It can be replaced by a host-backed driver while retaining the scenario assertions. The driver covers restart, interrupted settlements, retained usage, exact deadlines and brief size, recipient visibility, invalid routing, and repeated attempts. It uses synthetic data and launches no processes. Runtime-enforced process termination and native Windows evidence belong to C05/C11. [Engine issue #35](https://github.com/saljoki/poe-win/issues/35)
