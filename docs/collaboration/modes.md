# Collaboration Modes (C18)

C18 implements deterministic, pure collaboration mode strategies under `src/Poe.Collaboration.Engine/Modes/**` (`namespace Poe.Collaboration.Engine.Modes`), aligned with the C26 v2 room contract (`StrategyRef`, `RoomSpec`, `Slot`, `SettledSlot`, `IModeStrategy`), C28 fail-closed policy boundaries (`IModePolicy`), and C15 peer coordination interfaces.

**Status:** Offline and unrouted. `Roundtable` (`roundtable@1`) remains the default strategy. No existing v1 scheduler, host endpoint, dashboard route, or live provider path is modified or enabled by this package. C15 and C27 integrate these strategies once C26 and C28 merge.

## Supported strategies

| Strategy | Code & Version | Required Capability | Roles | Summary |
|---|---|---|---|---|
| **Roundtable** *(default)* | `roundtable@1` | *(none; `rooms.participants.n` for 3–8 seats)* | Any non-empty roles (2–8 seats) | Exact v1 2-seat parity and 2–8 seat deterministic scaling: independent round-1 assessments, alternating peer replies, and final synthesis by seat 0 when `MaxTurns > Seats.Length * MaxRounds`. |
| **Debate** | `debate@1` | *(none; `rooms.participants.n` for 3–8 seats)* | `>= 2` debaters + optional single `moderator` or `synthesizer` | Independent round-1 proposals (pre-start brief only), bounded cross-critique rounds, and explicit synthesis that retains all public unresolved disagreements without forcing consensus. |
| **Lead-Specialists** | `lead-specialists@1` | *(none; `rooms.participants.n` for 3–8 seats)* | Exactly 1 `lead` + `1..7` specialists | Lead frames from the frozen brief, specialists run independent bounded round-1 work (seeing only the brief and lead framing/own directed notes, never sibling specialists' round-1 work), followed by bounded lead review, specialist revisions, and lead synthesis. |
| **Research** | `research@1` | `rooms.strategies` | `2..8` seats; optional single `verifier` or `synthesizer` | Independent round-1 hypotheses, evidence verification rounds, and evidence-backed synthesis. Every citation is verified against the room's authoritative `ModeEvidenceCatalog`. |
| **Red-Team / Red-Blue** | `red-team@1` | `rooms.strategies` | `>= 1` `blue`, `>= 1` `red`, optional single `arbiter` | Independent round-1 blue proposals, independent round-1 red critiques, alternating blue defense and red critique rounds, and arbiter (or first blue) synthesis preserving all unresolved red-team risks. |

Unknown strategy codes or versions fail closed (`ErrorCode.Denied` on v1 `Poe.Contracts`; maps to C26's `ErrorCode.UnsupportedCapability` once `#135` merges). Rooms with more than 2 seats require `rooms.participants.n`; non-v1 strategies (`research@1`, `red-team@1`) require `rooms.strategies`; extended round/time/context bounds require `rooms.limits.extended`.

## Separation of scheduling and policy

- **Pure scheduling (`IModeStrategy.Next`):** Takes only immutable `ModeRoomSpec` and `ImmutableArray<SettledModeSlot>` and returns the next `ModeSlot?`. Identical inputs always yield identical outputs. Only `TurnStatus.Success` advances the plan index; interrupted turns never auto-retry.
- **Separate policy seam (`IModePolicy.AuthorizeTurn`):** Consulted before every turn dispatch with room, project, strategy, seat, slot, required strategy capabilities, and the strategy's role ceiling. Strategies never grant or widen capabilities.
- **Red-team zero adversarial permissions:** `RedTeamStrategy.SeatCapabilityCeiling` caps every `red` seat to `ModeCapabilities.StructuralOnly` (`rooms.participants.n`, `rooms.strategies`). Even if an upstream caller or policy supplies `tools.read`, `tools.write`, `tools.shell`, `network.egress`, `artifacts.export`, `memory.write`, `delegation.subtask`, `sessions.interactive`, `connectors.external`, `channels.remote`, or `rooms.limits.extended`, `ModeLifecycle.NarrowCapabilities` strips every privileged capability before dispatch.

## Visibility, evidence, disagreement and lifecycle invariants

- **Independent initial proposals:** `InitialAssessment` slots in Roundtable, Debate, Research, Lead framing, and Red-Team `blue-proposal` see only pre-start brief messages (`Sequence < preStartCutoff`). In Lead-Specialists round 1, specialists see the brief and lead framing (plus their own directed messages) but never sibling specialists' round-1 work. In Red-Team round 1, red seats see the brief and settled round-1 blue proposals but never sibling round-1 red critiques.
- **No visibility widening:** Operator-only messages are never shown to any agent. Recipient-scoped messages are visible only to their sender and explicit recipients. Invalid recipient routing downgrades to `Visibility.Operator` with diagnostic `routing.invalid` and never broadcasts to `Visibility.Room`.
- **No fabricated evidence (Research):** Every `EvidenceCitation` must be structurally valid, match a `ModeSourceRecord` visible to both the speaker and the output message's audience, match `ContentDigest` when `ExcerptDigest` is supplied, and never assert `ClaimedVerified = true` on an unverified source. Verification and synthesis turns against a non-empty catalog must cite registered sources or explicitly set `ReportsEvidenceGap = true`. Violations settle as `TurnStatus.Failed` (`evidence.invalid`, `evidence.fabricated`, `evidence.unverified`, `evidence.visibility`, or `evidence.missing`) and never enter the transcript.
- **No forced consensus:** `ModeLifecycle.PreservePublicDisagreements` carries all distinct public unresolved disagreements from room-visible agent turns into synthesis and clears `ClaimsConsensus` whenever public dissent remains. Private and operator-only disagreements never leak into public synthesis. Rooms reaching `MaxTurns` without a synthesis slot terminate cleanly with `completedWithDisagreement` or `turnPlanFinished`.
- **Cancellation and `Unknown` preservation:** Operator cancellation stops execution cleanly as `Cancelled` (`operatorCancel`) without replay. Adapter `TurnStatus.Unknown` is preserved unconditionally (even if cancellation was concurrently signalled) and pauses the room with `turnUnknown`.

## Verification

Run both the standalone C18 mode suite and the unchanged parent collaboration engine suite offline:

```bash
dotnet run --project tests/Poe.Collaboration.Engine.Tests/Modes/Poe.Collaboration.Engine.Modes.Tests.csproj -c Release
dotnet run --project tests/Poe.Collaboration.Engine.Tests -c Release
dotnet run --project tests/Poe.Contracts.Tests -c Release
```

## Integration notes (C15 / C26 / C27)

- Once C26 (`#135`) merges, map `Poe.Contracts.V2.RoomSpec`, `Seat`, `Slot`, `SettledSlot`, and `StrategyRef` directly onto `Poe.Collaboration.Engine.Modes` (the field shapes, capability code strings, and `LimitsV2` bounds match C26 `4d5b044` one-to-one).
- Once C28 (`#136`) merges, implement `IModePolicy` by delegating to `PolicyEvaluator.AuthorizeTurn` and `GrantAuthority`, passing live effective grants into `ModeLifecycle.NarrowCapabilities`.
- C27 wires `ModeStrategyRegistry.Default` into host composition and registers `ModeChecks.RunAllAsync()` in the parent engine test entry point after C15 and C18 merge.
