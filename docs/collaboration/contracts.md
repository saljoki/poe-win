# Poe Rooms contract v1

**Contract v2** (C26, [#107](https://github.com/saljoki/poe-win/issues/107)) is defined in [rooms-v2-contract.md](../specs/rooms-v2-contract.md) (`src/Poe.Contracts/V2`). Everything on this page is unchanged by it. v1 frames, fixtures and stored history stay v1, and a v1 reader refuses every v2 frame rather than misreading it. The one shared change adds the v2-only error codes `UnsupportedCapability` and `StaleRevision`, and a v1 `ApiError` cannot carry either.

The C01 assembly defines the boundary between host, scheduler, store, runtime and provider. Each component references only `Poe.Contracts` and the .NET 10 platform. C11 owns host composition, CI and the main project's references. Run the contract examples with `dotnet run --project tests/Poe.Contracts.Tests -c Release`. The fixtures contain synthetic data and can be used independently of the example provider. [Epic #32](https://github.com/saljoki/poe-win/issues/32) · [Golden fixtures](../../tests/Poe.Contracts.Tests/Fixtures)

## Serialization

Use `Wire.Encode<T>` and `Wire.Decode<T>` at v1 JSON boundaries. The envelope has exactly two fields, `schemaVersion` (integer 1) and `data` (the concrete DTO). The constructor parameters of the sealed records define their JSON members in lower camel case. Nullable fields are explicit JSON nulls unless the constructor defines a default. Enums serialize as lower camel case strings. Unknown members, duplicate keys, unsupported versions, unknown statuses and integer enum values fail validation. Keep recorded v1 payloads as v1. A contract change needs a reviewed C01 change with migration or compatibility examples before integration.

Use opaque, nonempty UUIDs for entity IDs and idempotency keys. Model IDs, policy versions, audit provenance codes and executor profile names come from trusted registration. `CreatedUtc`, deadlines and expiry timestamps require explicit UTC, with Z or +00:00. The wire frame limit is 1 MiB, including its envelope. JSON integer cursors, versions and usage counts must fit exactly in a browser number (maximum 9,007,199,254,740,991). A transport checks its length before allocating and while reading chunked bodies. Text limits count UTF-8 bytes. The four message and answer fields below count bytes after JSON escaping. Use contract validation on incoming data and on service-constructed values before persistence or dispatch. Shape validation cannot establish identity, membership, entitlement or freshness.

The assembly's compact UTF-8 output is the canonical form. All serialized byte counts and hashes use the same `Wire.Options` with `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`. In a JSON string, quotation marks, backslashes, C0/C1 controls and DEL are escaped. The standard short escapes include `\"`, `\\`, `\b`, `\t`, `\n`, `\f` and `\r`. Printable characters such as `é`, `ا`, `中`, `<`, `>`, `&`, `'` and `+` are emitted literally. The .NET 10 encoder's global block list is runtime-defined. It also escapes blocked Unicode characters (including private-use, undefined and non-ASCII space separators, line/paragraph separators and U+FEFF) and writes supplementary characters such as 😀 as uppercase UTF-16 surrogate escapes (`\uD83D\uDE00`). Interoperating implementations must reproduce those bytes for hashes. Serve the envelope as `application/json` with `X-Content-Type-Options: nosniff`. A required null supplied on the wire or to validation in process fails with `InvalidInput`.

| Field | Maximum canonical UTF-8 bytes |
| --- | ---: |
| `Message.Content`, `MessageWrite.Content`, `PostMessage.Content`, `TurnResult.Answer` | 16,384 per JSON string, excluding the surrounding quotes |
| Serialized `ContextSnapshot`, including JSON framing and metadata | 65,536 |

Measure each of the four strings with the canonical encoder in `Wire.Options`. A quotation mark uses two bytes, U+0001 uses six, and 😀 uses twelve. A string at exactly 16,384 encoded bytes is accepted. The full snapshot measurement also includes the string delimiters and message metadata.

## Scheduling and visibility

V1 has one operator per host, and every authenticated operator caller may read and act on every room. A room may have a project. Exactly two distinct registered agents participate in v1. Their role names apply only within that room. The server snapshots the policy version and allowed providers when it creates the room. The pilot uses Roundtable and NonSensitive data. Additional modes and classifications have reserved enum values. A service must deny an unsupported choice explicitly. A disabled registration, missing policy or entitlement other than Permitted blocks dispatch. Administrative callers authenticate outside the contract. Provider diagnostics use stable codes and never carry raw client output, credentials or hidden reasoning.

Rooms allow one to three rounds, two to seven successful turn slots, up to twelve minutes per turn, up to sixty minutes of Running time and a serialized context budget of 32,768 to 65,536 bytes. Count the optional synthesis against the turn cap and deadline and use the final round number. Scheduling is serial. Both initial assessments read the same pre-assessment snapshot. Peer-visible messages appear only after both initial assessments close. Each later turn sees only the room's broadcasts and messages addressed to or from that agent. Operator-only messages stay out of model context.

A snapshot carries whole messages. The brief consists of every message whose sequence precedes the room's first transition to Running. The engine refuses that first start with `TooLarge` if the serialized brief snapshot (whole pre-start messages, untruncated, including its JSON metadata) exceeds `ContextBytes − 20,480`. Equality is allowed. The brief is retained throughout the room and audience restrictions apply every time a snapshot is constructed. When an eligible snapshot exceeds the room's budget, the engine drops its oldest whole non-brief messages until the serialized snapshot fits, sets `Truncated`, and supplies the bounded notice. Include the notice and metadata in the byte count.

`TurnRequest` carries the claimed room/turn identities and requested capability subset. The scheduler supplies the trusted purpose (initial assessment, peer reply or synthesis), room mode and participating role independently of untrusted context. The caller supplies the cancellation token separately. `IProviderAdapter` discovers a registration, reports health, and invokes a turn. `ITurnLauncher` independently checks the registration, entitlement, actual process boundary, policy and effective capabilities. The pilot disables external tools, paid fallbacks and repository writes. A provider may suggest a message kind, recipients and reply target through `TurnResult.Reply`. The engine resolves those IDs within the room, assigns the sender and normalizes visibility. Preserve explicit unresolved disagreements in a synthesis even when agents reach no consensus.

V1 starts a fresh provider process for each turn. `Capability.NativeSessionResume` is reserved and v1 never grants it. Adding session resume requires version 2. `TokenUsage.InputTokens` is total input for this turn, including cached input. The adapter normalizes vendor-specific counters to this meaning. Unknown usage stays null. If only one count is known, leave the other null. Estimates must remain separately labelled by their consumer.

## Room state machine

| State | Start | Pause | Cancel | Post message |
| --- | --- | --- | --- | --- |
| Draft | Running | no | Cancelled | yes |
| Running | no | Paused | Cancelled | yes |
| WaitingApproval | no | Paused | Cancelled | yes |
| Paused | Running | no | Cancelled | yes |
| Completed, Failed, Cancelled | no | no | no | no |

Consumers can use the pure rules in `RoomTransitions` and the published `RoomReasons` constants. The store evaluates the rules using its transactionally current room and host state. Every unlisted operator action returns `InvalidState`. The first start of an empty room returns `InvalidState`. A client resumes a Paused room by sending `start`. This acknowledges any pause reason. Only the operator may resume a room. Posting an accepted message leaves the room in its current state.

Running and WaitingApproval hold the single host slot. Draft, Paused and terminal rooms release it. For a start, validate the requested state transition and the first-message prerequisite before checking host occupancy. The store checks for another holder in the same transaction as the start and returns `HostBusy` if occupied. WaitingApproval is reserved. V1 exposes no route to record an approval decision, so no v1 room transitions into WaitingApproval.

| Event reason | Resulting state |
| --- | --- |
| `created` | Draft |
| `operatorStart` | Running |
| `operatorPause` | Paused |
| `operatorCancel` | Cancelled |
| `usageLimited`, `authRequired`, `timedOut`, `denied`, `turnFailed`, `hostStopped`, `turnUnknown`, `policyDenied`, `contextBudget`, `recoveredUnknown` | Paused |
| `synthesisRecorded`, `turnPlanFinished`, `roomDeadline` | Completed |
| `internalError` | Failed |

`RoomCreated` uses `created`. A subsequent `StateWrite` rejects `created`, and `StateChanged` uses the remaining entries with their stated destinations. The reason must be null on `MessagePosted`, `TurnClaimed` and `TurnCompleted`. An `ActionDecided` reason may be null or any valid contract code. The scheduler may transition Running to Paused or Completed with a corresponding system reason. Recovery may also pause a WaitingApproval room as described below. An invariant violation in the service or store can move any non-terminal room to Failed with `internalError`. Provider failures pause the room with the appropriate reason.

Pause and cancel commit immediately and signal cancellation to the in-flight provider call. On an operator start from Paused, the engine dispatches any interrupted slot again with the same agent, round and purpose and a new `TurnId`. The engine latches cancellation against the interrupted TurnId. If the operator starts again before that call returns, settle the interrupted attempt as Cancelled with any reported usage and no message before dispatching the replacement. If that attempt returned Unknown, it is settled as Unknown and the room pauses with `turnUnknown` instead (Amendment 3). The stopped attempt and its status remain in history. `MaxTurns` counts slots settled with Success. Each repeat requires an operator start and is bounded by the room deadline.

The engine accumulates only time in Running, derived from `StateChanged` timestamps. A turn's deadline is the earlier of its own timeout and the remaining room time. If room time expires, settle the in-flight turn as TimedOut and complete the room with `roomDeadline`. Expiry of the turn's own deadline while room time remains pauses the room with `timedOut`.

## Storage and decisions

Room version equals the latest committed per-room event sequence. Creation assigns `Room.CreatedUtc` in UTC and version 1 and emits `roomCreated`. An atomic batch of N subsequent events advances the version by N, with no partial writes or gaps in the stored stream. A stored message's sequence matches its `messagePosted` event. Event and message instances are immutable. Only the store assigns sequence, timestamps and resulting versions. A store returns the room snapshot at the acknowledged version.

Use a unique idempotency key for each logical create/append/operator command. Create receives the authenticated caller and validated original CreateRoom separately from the server-proposed identity and policy snapshot. Index creation receipts by actor and key, storing the operation and SHA-256 of Wire.Encode(input). Newly proposed IDs are ignored on replay. For appends index by room, actor and key. MutationIdentity carries the operation and SHA-256 of the original canonical Wire.Encode(command); generated messages and timestamps do not enter this digest. An internal action uses its separately identified trusted principal and operation. Match a replay to its original caller, room, operation and payload and return the original acknowledgement before checking the now-stale proposed version. Reusing a key with different input yields Conflict. A new mutation with an old expected version yields StaleVersion. Use an exclusive write transaction for the read/compare/append sequence.

Claim and complete use the same composite key (roomId, turnId). `ClaimAsync` requires the expected version and refuses a claim outside Running with `InvalidState`. Only `ClaimDisposition.Acquired` authorizes dispatch. InProgress, Completed and RecoveredUnknown prevent a second dispatch.

`CompleteAsync` is guarded by the claim and accepts completion in every room state. Compare an identical replay with the original completion input and return the existing acknowledgement without another write. A different second completion returns `Conflict`. For a new completion while Running, commit the outcome, visible message if any, and terminal turn event together. If the room is no longer Running when the completion commits, or the claim was interrupted, discard the message, preserve any reported usage and return the room. Settle the turn as Unknown with the submitted diagnostic code when the submitted status is Unknown, and as Cancelled otherwise (Amendment 3). At startup the exclusive host owner settles every abandoned claim as Unknown. Pause the room with `recoveredUnknown` only if it is Running or WaitingApproval. Preserve other room states, including terminal states. Recovery never infers provider success or redispatches an ambiguous claim.

Use an artifact ID and lowercase SHA-256 of its bytes. Before executing a tool, the broker resolves actor and registration, validates the tool-specific arguments and classification, and checks deadlines, capability and policy. The v1 argument map holds named text values only. The broker computes the SHA-256 using ToolRequest.ComputeDigest() after validating and normalizing arguments. It hashes the compact UTF-8 v1 envelope in constructor member order, sorting argument names by ordinal comparison, including the room, agent, turn, tool, effect and idempotency key. Use `ComputeDigest()` for a tool approval. A raw `Wire.Encode(tool)` frame can enumerate its argument dictionary in a different order. The `tool.json` / `decision.json` and `tool-unicode.json` / `decision-unicode.json` fixtures provide ASCII and Unicode known-answer pairs. The approval record binds that digest, policy version, room version, decider and expiry. Look up the decision by (roomId, requestIdempotencyKey). ClaimApprovedActionAsync rechecks its request digest, requesting identity, Permitted decision, policy version and expiry before atomically consuming the approval and storing an in-progress receipt. The protected decision write uses the pre-decision room version; its own audit event advances the version. The claim must still see that post-decision version. A new claim token is returned only for Acquired. CompleteActionAsync settles that claim once; Completed returns its original result and InProgress suppresses duplicate execution. Startup recovery also marks incomplete effect claims RecoveredUnknown and blocks replay. Retain terminal room states. Caller or request mismatch is a conflict. A broker must reserve even an automatically authorized effect before dispatch. Keep decisions append-only. `actionDecided` exposes only the safe audit projection. The underlying record remains in the protected store.

## Local HTTP v1

The base path is `/api/v1/collaboration`. Every operation requires the local authenticated operator. C06 checks host/origin, authenticates the operator and requires anti-CSRF evidence for mutations before constructing a `Caller`. No mutation body accepts an actor, permission set, provider launch profile, sequence or timestamp. C11 mounts these endpoints explicitly with loopback defaults. The browser never invokes a provider directly.

| Method and suffix | Request data or query | Success data |
| --- | --- | --- |
| GET /agents | afterId?, limit? | Inventory of AgentRegistration |
| GET /rooms | afterId?, limit? | Inventory of Room |
| POST /rooms | CreateRoom | Room |
| GET /rooms/{id} | | Room |
| GET /rooms/{id}/messages | after?, limit? | Page of Message |
| GET /rooms/{id}/events | after?, limit? | Page of RoomEvent |
| POST /rooms/{id}/messages | PostMessage | Updated Room |
| POST /rooms/{id}/start, /pause, /cancel | RoomCommand | Updated Room |

`POST /rooms` returns 201 for creation. Other successful operations return 200. Polling works without persistent connections. Inventory lists use ascending canonical UUID text with exclusive `afterId`. Use the last returned ID for the next page. Clients may sort the rooms they have already loaded by the store-assigned `createdUtc`. The inventory cursor always follows UUID order. The default limit is 50, with a maximum of 100. Sequence-based pages take an exclusive numeric `after` (default zero). Responses contain `items` and `nextCursor`, the last sequence examined, or the supplied cursor if no progress was made. It may advance on an empty page when visibility filters skip rows. Stop before the frame limit; an undelivered visible row stays eligible for the next page. The room header version is a high-water mark for a snapshot and a starting cursor for future updates. Replay history from zero to reconstruct earlier usage, synthesis, or disagreements, resuming by cursor across reconnects. Render all user/provider text as untrusted content.

| Sender kind | Identity assigned by the service |
| --- | --- |
| Agent | A participant's `AgentId`. The service verifies room membership. |
| Operator | The authenticated caller's `ActorId`. The service supplies both sender fields for `PostMessage`. |
| System | `Message.SystemSenderId` (`7a1e4d2c-0b9f-4c6e-9d3a-5e8f1b2c3d4e`). |

`MessageKind.System` and `SenderKind.System` require each other. The system sender ID is reserved exclusively for System messages. Both Agent and Operator messages reject that ID. Synthesis requires an Agent sender. These rules apply both to append inputs and to stored messages. A targeted message must name participant IDs from this room. An empty recipient list broadcasts. Resolve any reply target and turn reference against the same room and visible history. Room events expose only `roomId, sequence, createdUtc, kind, message, state, turn, reason`. Turn summaries expose safe status, code, measured counts and disagreements. When a completion yields a visible answer, its text is in the linked message. The service verifies the host, caller and provenance and applies the state machine above.

Errors return the same versioned envelope with `ApiError`. Use the mapping in `RoomApi.HttpStatus`, stable enum codes and bounded operator-safe detail. Caller-supplied text, exceptions, private paths and provider diagnostics are unsuitable for detail. The following conditions all return HTTP 409.

| Code | Meaning |
| --- | --- |
| `StaleVersion` | The supplied expected version differs from the current room version. |
| `Conflict` | An idempotency key was reused with different input, or a turn received a different second completion. |
| `InvalidState` | The action is unavailable in the current room state. |
| `HostBusy` | Another room holds the host slot. |

Refetch after a stale update and require a fresh operator decision before submitting a different command.

## Integration checkpoints

C02 implements `IRoomStore`, C03 implements `IRoomService`, C04 implements `IProviderAdapter`, and C05 owns the trusted launch and authorization boundary. C06 and C11 use the routes and public DTOs above. C07 owns tool execution after policy review. Sibling implementations and existing overnight state stay outside the Contracts assembly. Fixture-only consumers may substitute a synthetic provider. Native entitlement verification, Windows identity/process tests, host wiring, storage migrations and live rollout belong to their respective tracks. This v1 proposal comes from the Windows epic and introduces no copied Linux implementation.
