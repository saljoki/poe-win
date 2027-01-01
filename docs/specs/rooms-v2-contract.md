# Poe Rooms contract v2 (C26)

[Issue #107](https://github.com/saljoki/poe-win/issues/107) · [Master epic #32](https://github.com/saljoki/poe-win/issues/32) · builder Claude, reviewer Codex. Code: `src/Poe.Contracts/V2`. Fixtures: `tests/Poe.Contracts.Tests/Fixtures/v2`. Run `dotnet run --project tests/Poe.Contracts.Tests -c Release`.

v2 adds what the Poe 2.0 work packages need:
- dynamic participants (C13/C15);
- strategies (C18);
- bounded work with grants (C28);
- sessions (C19);
- scoped memory and tools (C14/C16);
- artifacts and usage (C30);
- multi-room admission (C20);
- host features and extensions (C27).

**v1 is unchanged.** Every v1 type, the v1 `Wire`, its fixtures and all stored v1 frames stay byte-for-byte. The only edit to existing code adds two error codes, `UnsupportedCapability` and `StaleRevision`, and keeps them out of a v1 `ApiError`. Nothing here changes runtime behaviour: no component uses v2 until its owner integrates it in a reviewed PR.

## Wire

| | v1 | v2 |
| --- | --- | --- |
| Envelope | `{schemaVersion: 1, data}` | `{schemaVersion: 2, data: {requires: [...], value}}` |
| Encode / decode | `Wire.Encode` / `Wire.Decode<T>` | `WireV2.Encode` / `WireV2.Decode<T>(bytes, supported)` |
| Members, duplicate keys, enums, UTC, 1 MiB frame, exact integers | strict | identical rules, same `Wire.Options` (canonical bytes) |

**`requires`:**
- It sits inside `data`, so the top level keeps exactly v1's two members. It lists the capabilities a reader must understand to interpret `value` safely, as a canonical set: sorted by ordinal, distinct, at most 16 entries.
- Each value derives it from its own content (`IContractV2.Requires`). For example, a room with more than two seats requires `rooms.participants.n`.
- The decoder:
  1. refuses a frame whose version isn't 2 (`UnsupportedVersion`);
  2. refuses a frame requiring a capability the reader doesn't implement (`UnsupportedCapability`), before interpreting `value`;
  3. refuses a frame whose declared `requires` differs from what the data needs (`InvalidInput`), so a writer cannot hide a requirement.
- Optional features need no entry. A reader can ignore what it doesn't use; it can never misread what it doesn't understand.

**Mixed readers:** `WireVersion.Peek` returns the envelope version, so a reader that accepts both versions can dispatch. The raw token is classified, never a converted value: only a plain positive integer token (`[1-9][0-9]*`) is a version. Anything else (`null`, `true`, `"2"`, `{}`, `0`, `02`, `2.0`, `2e0`, a fraction however it would round) is `InvalidInput`; a future integer, however large, is `UnsupportedVersion`.

**v1 readers:** the unchanged v1 reader accepts the `{schemaVersion, data}` top level, reaches its version check and refuses every v2 frame with `UnsupportedVersion`, whether `requires` is empty or not. This is tested for every v2 fixture against the v1 `Wire` reader, which is unchanged from `main` apart from two appended v2-only error codes it never emits.

**Digests:** `Digest.Of(kind, data)` is SHA-256 (lowercase hex) over the canonical compact encoding of `{schemaVersion: 2, kind, data}`. The `kind` separates domains: `agent-identity`, `work-request` and `approval-subject`.

## Capabilities: configured, advertised, granted

Capability codes are namespaced strings (`turn.text`, `turn.structured`, `turn.stream`, `tools.read`, `tools.write`, `memory.project.read`, `memory.personal.read`, `session.resume`, `artifacts.read`, `artifacts.export`, `rooms.delegation`, `network.egress`, `rooms.participants.n`, `rooms.limits.extended`, `rooms.strategies`), not an enum, so a reader can name and refuse one it doesn't know. `Capabilities.Defined` is the v2.0 set.

There are three separate layers, and none is ever inferred from another:

| Layer | Type | Owner |
| --- | --- | --- |
| **Configured**: what the operator turned on | `HostFeature(Code, Version, Enabled)` in `HostConfiguration` | C27 |
| **Advertised**: what a component can do | `CapabilityAdvertisement(ComponentId, Revision, Capabilities)` | each adapter, store or broker |
| **Granted**: what policy authorized | `Grant(GrantId, Scope{RoomId, TurnId?, AgentId?}, Capabilities, Resources, PolicyVersion, Revision, ExpiresUtc)` | C28 |

**`Negotiation.Negotiate`:**
- It computes configured ∩ advertised ∩ the union of live grants covering the target room, turn and agent.
- It refuses with `UnsupportedCapability` if any required capability is missing. `Negotiation.Missing` names the missing ones for diagnostics.

**Grants:**
- A grant never spans rooms.
- A grant for one agent does not cover a sibling agent on the same provider.
- An expired grant authorizes nothing.
- Resources travel only inside a grant, and each needs its own capability there. The kinds and bindings were agreed with C28 (#136):

| Resource kind | Effect | Binding | Capability |
| --- | --- | --- | --- |
| `MemoryProject` | read | `ProjectId` | `memory.project.read` |
| `MemoryPersonal` | read | `OwnerAgentId`, granted only to that agent and never room-wide | `memory.personal.read` |
| `Tool` | read or write | — | `tools.read` / `tools.write` |
| `Artifact` | read, or export out of Poe | `ProjectId` optional | `artifacts.read` / `artifacts.export` |
| `Destination` | export (egress) to that destination only | — | `network.egress` |

- `rooms.delegation` is a capability with no resource.
- v2.0 grants memory **read** only. A read capability never implies export or egress.

**Host extensions:** `HostExtension(Code, Version, Required)`. `HostConfiguration.CheckExtensions(known)` refuses startup when a required extension is unknown or newer than the host implements; optional unknown extensions are ignored. The host must call it **before** opening any store or listener (C27).

**Limits:** limits never loosen silently. Values beyond the base ceilings exist only in a room that carries, and therefore requires, `rooms.limits.extended`.

## Types

| Area | Types | Notes |
| --- | --- | --- |
| Registry (C13) | `AgentDescriptor`, `AgentList`, `IAgentRegistry` | Identity is `AgentId`. Several agents may share a `ProviderId` and even a `ProviderAccountRef`. `IdentityDigest()` covers agent, provider, account, model, profile, capabilities and `EnrollmentRevision`, but not `Enabled` or `Entitlement` (status, not identity) |
| Rooms (C15/C18) | `RoomSpec`, `Seat`, `LimitsV2`, `StrategyRef`, `IModeStrategy`, `Slot`, `SettledSlot` | 2–8 distinct agents, providers may repeat. `Seat.ExpectedEnrollmentRevision` pins each agent's enrollment, and 0 means lifted from v1. More than two seats requires `rooms.participants.n`; a strategy other than `roundtable@1`, `debate@1` or `lead-specialists@1` requires `rooms.strategies`. Base limits: 3 rounds, turns ≤ seats × rounds + 1 (≤ 49), 720 s per turn, 3,600 s per room, 64 KiB context. With `rooms.limits.extended`: 6 rounds, 7,200 s, 256 KiB |
| Work (C15/C28) | `WorkRequest`, `WorkBudget`, `WorkResult`, `IProviderAdapterV2` | Bounded: output ≤ 32,768 tokens, ≤ 64 tool calls, ≤ 720 s, the v1 context bounds and visibility rules. Non-text requirements need a grant ID. Tool calls need a tool capability. `ComputeDigest()` binds every field. The adapter gets the negotiated set and must stay inside it |
| Sessions (C19) | `SessionHandle` | Opaque, one room and one agent, with a revision and expiry. Requires `session.resume`. A native session ID never appears in the contract |
| Usage and artifacts (C30) | `UsageRecord(Input?, Output?, Evidence{Reported, Estimated, Unavailable})`, `ArtifactRefV2` | Unavailable carries no counts. A result carrying artifacts requires `artifacts.read` and must be Success |
| Admission (C20) | `AdmissionRequest`, `AdmissionDecision`, `IAdmissionController` | Admitted grants 1–8 slots; Queued and Refused grant none |
| Approvals (C28) | `ApprovalSubject`, `ApprovalV2`, `Approvals.Check` | The subject digest binds room, turn, agent identity digest, request digest, policy version, grant revision, enrollment revision and expected room version. `Check` recomputes it from trusted state: **any moved revision gives `StaleRevision`**, and expiry or a decision other than Permitted gives `Denied` |
| Host (C27) | `HostConfiguration`, `HostFeature`, `HostExtension` | See above |

## Canonical fixtures (`Fixtures/v2`)

The canonical fixtures were written once from `V2Fixtures.cs` (`--write-v2-fixtures`) and are now frozen. Decoding and re-encoding each one must be byte-identical in JSON terms, and must equal the canonical value. All data is synthetic.

| Fixture | Shows |
| --- | --- |
| `registry.json` | Three agents. Two Codex agents share a provider and an account, and have distinct identity digests |
| `room-three-agents.json` / `room-two-agents.json` | `requires: ["rooms.participants.n"]` versus `[]` |
| `host-config.json` / `host-config-unknown-required.json` | Configured features, and an unknown required extension that refuses startup |
| `advertisement.json`, `grant.json` | Inputs to negotiation |
| `work-request.json`, `work-result.json` | A bounded request with tools under a grant; a result with usage evidence and an artifact |
| `approval.json`, `subject-digest.txt` | An approval bound to the frozen subject digest |
| `admission-request.json`, `admission-decision.json` | Admission |
| `unsupported-required.json` | A future frame that requires `rooms.quorum-votes` and is refused |

The v1 fixtures in `Fixtures/` are unchanged. The checks confirm a v1-only reader still decodes them, and rejects every v2 fixture with `UnsupportedVersion`.

## Migration and rollback

**Forward:**
1. Stored v1 rooms, messages and events stay v1 at rest. Nothing is rewritten.
2. A v2 reader lifts v1 rooms in memory with `RoomProjection.ToV2`: two seats with enrollment revision 0, `roundtable@1` / `debate@1` / `lead-specialists@1`, the same limits, registry revision 0, no capabilities, and a `V1Origin` carrying the persisted fields a spec has no place for (state, version, creation time, allowed providers). A lifted room keeps any limits v1 accepted, including one round with up to seven turns. An origin is valid only on exactly that shape (two unpinned seats, a v1 strategy, no capability, registry revision 0, v1 limits); any v2-only field alongside an origin is impossible history and is refused, so an origin can never buy a larger budget. Fresh rooms have no origin and get the seats × rounds + 1 budget; admission uses `RoomSpec.ValidateNew()`, which also refuses any origin.
3. New rooms are written as v2 only when a feature that needs v2 is enabled (C27 gate). A lifted room can still be served to a v1 client through `RoomProjection.TryToV1(spec, out Room)`, which is lossless: v1 → v2 → v2 wire → v1 gives a byte-identical v1 room, tested for every mode, state and v1-valid limit pair. It succeeds only with an origin, two seats, a v1 strategy, no room capability, registry revision 0 and no pinned enrollment; any v2-only binding makes it fail rather than be dropped. Anything else is invisible to a v1 client.
4. A store records each value's schema version, which it can read with `WireVersion.Peek`. A component integrates v2 only with a reviewed C26 change and its own tests.

**Rollback:**
1. Turn off every v2 feature (C27 gates). New rooms then stay v1.
2. List the v2-only rooms (more than two seats, extended limits, a new strategy, sessions) and export or close them. A v1 host cannot read them: it refuses their frames, so they are never misread, but they cannot be continued either.
3. Revert the host. v1 history was never rewritten, so it stays readable and writable.
4. To roll forward again, v2 rooms closed in step 2 stay readable by the v2 reader.

**Compatibility rules for later versions:**
- A field that older readers may ignore needs nothing.
- A field or meaning that changes interpretation adds a capability code, which goes into `requires` when used.
- Anything incompatible gets a new schema version.
- Limits are raised only behind a capability.

## Integration requirements

| Package | Needs to |
| --- | --- |
| C27 (host) | Call `CheckExtensions` before opening any store or listener. Hold `HostFeature`s per operator configuration. Never derive a feature from an advertisement or a grant |
| C28 (policy) | Issue `Grant`s with revisions and expiry. Build `ApprovalSubject` from trusted state and call `Approvals.Check`. Bump the grant revision on every change |
| C13 (registry) | Give every enrolled agent a revision that changes with each operator change. The host builds C28's `AgentPolicyPin` from the observed registration and that revision, and policy compares its digest and revision with those recorded at admission. The registry does not expose `AgentDescriptor`, which has the same identity digest and no user in the product ([why](../collaboration/agent-registry.md#compatibility-and-integration)) |
| C15/C18 (engine, strategies) | Negotiate per turn. Build `WorkRequest` with grant IDs. Implement `IModeStrategy` purely |
| C14/C16/C19/C30 | Use `ResourceScope`, `SessionHandle` and `UsageRecord`/`ArtifactRefV2` as defined. Ask C26 for any change |

## Limits of this version

- **Shape and binding only:** shape validation cannot establish identity, membership, entitlement or freshness. Those come from the owning components.
- **Memory:** read only.
- **Sessions:** a `SessionHandle` defines the boundary. Resuming needs C19, a grant and a provider that advertises it.
- **Strategy:** the contract names strategies; C18 implements them.
