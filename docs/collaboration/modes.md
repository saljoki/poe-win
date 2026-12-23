# Collaboration Modes (C18)

C18 implements deterministic, pure collaboration mode strategies under `src/Poe.Collaboration.Engine/Modes/**` (`namespace Poe.Collaboration.Engine.Modes`), implementing merged C26 `Poe.Contracts.V2.IModeStrategy` (`StrategyRef`, `RoomSpec`, `Seat`, `LimitsV2`, `V1Origin`, `Slot`, `SettledSlot`, `Capabilities`) directly and separating scheduling from C28 policy authorization (`IModePolicy`).

**Status:** `Roundtable` (`roundtable@1`) is the default strategy and the only one a host uses. The Alpha rooms, the desktop Roundtable with two reviewers and the synthetic room take their turn order from it, through the [peer coordinator](peer-coordination.md). The other strategies, and `ModeSessionDriver`, are offline and unrouted. This package does not change the v1 scheduler or enable a live provider path.

## Supported strategies

| Strategy | Code & Version | Required Capability | Roles | Summary |
|---|---|---|---|---|
| **Roundtable** *(default)* | `roundtable@1` | *(none; derived `rooms.participants.n` for 3–8 seats)* | Any non-empty roles (2–8 seats) | Exact v1 2-seat parity (including historical `V1Origin` rooms lifted via `RoomProjection.ToV2`) and deterministic 2–8 seat scaling. |
| **Debate** | `debate@1` | *(none; derived `rooms.participants.n` for 3–8 seats)* | `>= 2` debaters + optional single `moderator` or `synthesizer` | Independent round-1 proposals (pre-start brief only), bounded cross-critique rounds, and explicit synthesis that retains all public unresolved disagreements without forcing consensus. |
| **Lead-Specialists** | `lead-specialists@1` | *(none; derived `rooms.participants.n` for 3–8 seats)* | Exactly 1 `lead` + `1..7` specialists | Lead frames from the frozen brief, specialists run independent bounded round-1 work (seeing only the brief and lead framing/own directed notes, never sibling specialists' round-1 work), followed by bounded lead review, specialist revisions, and lead synthesis. |
| **Research** | `research@1` | `rooms.strategies` | `2..8` seats; optional single `verifier` or `synthesizer` | Independent round-1 hypotheses, evidence verification rounds, and evidence-backed synthesis. Every citation's source ID, exact locator, digest, visibility, and verification status are checked against `ModeEvidenceCatalog`. |
| **Red-Team / Red-Blue** | `red-team@1` | `rooms.strategies` | `>= 1` `blue`, `>= 1` `red`, optional single `arbiter` | Independent round-1 blue proposals, independent round-1 red critiques, alternating blue defense and red critique rounds, and arbiter (or first blue) synthesis preserving all unresolved red-team risks. |

Unknown strategy codes or versions fail closed with `ErrorCode.UnsupportedCapability`. Fresh room admission enforces `RoomSpec.ValidateNew()` (refusing `V1Origin`), while historical interpretation uses `RoomSpec.Validate()`.

## Separation of scheduling, policy, and bounds

- **Pure scheduling (`IModeStrategy.Next`):** Takes only immutable `RoomSpec` and `ImmutableArray<SettledSlot>` and returns the next `Slot?`. Only `TurnStatus.Success` advances the plan index; interrupted turns never auto-retry.
- **Authoritative room & strategy policy check (`IModePolicy.AuthorizeTurn`):** Every turn request carries `Capabilities.Canonical(room.Requires.Concat(strategy.Requires))` (including derived `rooms.participants.n`, `rooms.strategies`, and any declared `rooms.limits.extended` / room capabilities). `ModeSessionDriver` refuses dispatch (`policy.missingRequiredCapability`) whenever live policy grants omit any required capability.
- **Red-team zero adversarial permissions:** `RedTeamStrategy.SeatCapabilityCeiling` caps every `red` seat to `ModeCapabilities.StructuralOnly` (`rooms.participants.n`, `rooms.strategies`), stripping all privileged C26 capabilities (`tools.read`, `tools.write`, `memory.*`, `artifacts.*`, `session.resume`, `rooms.delegation`, `network.egress`, `rooms.limits.extended`) before dispatch.
- **Context & time bounds:** `ModeSessionDriver` enforces canonical UTF-8 JSON brief admission (`ContextBytes - 20_480`) and per-turn context bounding (`<= ContextBytes`), plus turn and room deadlines via `TimeProvider`. A stalled participant ignoring cancellation past `cleanupGrace` settles promptly as `TurnStatus.Unknown` (`runtime.cleanup_unverified`) and pauses the room with `turnUnknown`.
- **Evidence integrity (Research):** Citation checks run *after* audience narrowing (never bypassed by `routing.invalid`), validate exact `Locator` equality against the registered `ModeSourceRecord`, enforce digest/visibility/verified checks, and require registered citations or explicit `ReportsEvidenceGap = true` on verification/synthesis turns even when `ModeEvidenceCatalog` is empty.
- **Rooms Amendment 3 diagnostics:** Host-reserved (`recoveredUnknown`, `engine.*`) or malformed provider diagnostics on `Unknown` (and non-`Unknown`) outcomes are rewritten to `provider.diagnostic` while preserving `TurnStatus.Unknown` and pausing with `turnUnknown`.

## Verification

```bash
dotnet run --project tests/Poe.Collaboration.Engine.Tests/Modes/Poe.Collaboration.Engine.Modes.Tests.csproj -c Release
dotnet run --project tests/Poe.Collaboration.Engine.Tests -c Release
dotnet run --project tests/Poe.Contracts.Tests -c Release
dotnet run --project tests/Poe.Collaboration.Integration.Tests -c Release -- --offline-scheduler
```
