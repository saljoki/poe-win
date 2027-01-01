# Alpha Rooms recovery

The Windows host supplies the authenticated operator, an approved enrollment roster and the per-turn policy. Alpha Rooms supports Roundtable with two or three seats and requires a separate Start after Create. Draft creation and edits do not contact a provider. An operator can steer, pause, resume or cancel using the current revision and an idempotency key. An identical retry returns its original acknowledgement. Reusing the key with a different request returns a conflict.

The room, ordered events, command receipts and account holds are stored in the existing protected Rooms SQLite directory. Each assessment, peer reply and synthesis is claimed and committed before provider dispatch. Alpha scheduling uses room input and authorized transcript context. Initial assessments receive the operator's input independently. The host bounds the context sent to its adapter. The transcript retains the seats, roles, outcomes, synthesis and dissent; credentials screened by the host never enter it. The Alpha Rooms API exposes data only to the authenticated room owner.

Running and paused rooms share one host slot. A canceled room with an unresolved claim retains the slot until the turn settles or startup recovery closes the claim. Pause requests cancellation and an acknowledgement can precede completion of that cancellation. An adapter which confirms it stopped cleanly can leave work queued for explicit resumption. A result arriving after an interrupt does not publish its answer, dissent or proposed work. A turn whose effect is uncertain is recorded as Unknown and the durable account hold applies to subsequent Alpha rooms for the same account. The interrupted item is never dispatched again. A clean host shutdown pauses between claims. After an abrupt shutdown startup records an open claim as Unknown once before any new dispatch, and pauses a running room even if no claim was open. In both cases a running room without an open claim is completed instead if its last turn is recorded or its deadline has passed. A room whose turn failed or ran out of time was paused with that turn. It stays paused, and keeps the slot until it is canceled. An ordinary pause requires explicit resumption. The integrated host permits only cancellation when a failed settlement prevents the Roundtable from continuing. Resolving an uncertain account requires an owner-directed incident process. The owner can release a verified usage or sign-in hold on the operator route (below). Unknown holds are not covered by it.

A settled usage limit or sign-in failure also holds the affected seat and account across cancellation, renaming and restart. The store records the hold in the same transaction as settlement and restores missing holds from retained history during startup. Other accounts remain available. Keep the host stopped if its history has been rolled back and account state is uncertain. Never retire history to bypass a hold. Release a verified usage or sign-in hold as described below.

A turn that was paused, cancelled or timed out can still report a usage limit while its client stops. The room settles that turn as `Cancelled` or `TimedOut`, so the store records no account hold. The A02 seat record does hold the account: the seat is not selectable, a paused room offers no Resume, and nothing launches. The release route below needs a store hold to name, so it cannot release this one yet. Until the owner decides how it should, only a host-side `SeatUsageHoldFile.Clear` with a verified reset clears it. This must be settled before a native seat is enabled.

The local database accepts at most 32 alpha rooms, at most 16 dispatch attempts per room and 32 operator brief or steer edits per room. There is also a pause and resume limit, with space reserved for a final cancellation or settlement. Retained history persists until the administrator retires the private data directory. There is no per-room deletion, automatic expiration or external transcript export. To retire this history, stop the host, remove the entire private data directory according to the organization's data retention process, and account for backups and provider-side retention separately. This also retires any legacy state in that directory. File removal does not guarantee physical erasure. Keep production and client material out of the alpha.

Follow the [Rooms backup and restore procedure](storage.md#backup-and-restore) for the entire stopped private data directory, including SQLite sidecars and the registry and usage files if present. Keep the same protected ownership and access controls when restoring. The alpha schema is additive and leaves the legacy application ID, format version, event bytes and v1 reads intact. Before rolling back a host binary, cancel and drain the active alpha room or preserve the stopped directory for repair with an alpha-capable build. An older host can read legacy rooms from an upgraded database. The database continues to block any legacy Start while an alpha slot remains held; a host from before Alpha Rooms reports that as a conflict. Legacy rooms do not read the Alpha account holds, on an older host or on this one. Once the slot is free a legacy room can start on a held account. Keep that account out of use yourself until a host with `AlphaRoom` on runs again or the hold is resolved. Upgrading again retains the alpha transcript and its receipts. Restore the latest stopped backup to retain account holds. If a backup predates a possibly launched turn, hold the affected account outside Poe before using the backup and use the owner's reconciliation process.

## Release a usage or sign-in hold

The owner decision on #176 says a usage limit or failed sign-in must not remove an account permanently. The owner releases one specific hold after verification. An Unknown outcome stays held and keeps its incident process.

The release exists only on the operator-certificate route of an Alpha Rooms host, under `/api/v2/collaboration/account-holds`. That route group already checks the loopback peer, the exact Host and scheme, and the operator certificate. On writes it also requires the exact `Origin` and `X-Poe-Operator: 1`, the same as every Alpha command. The Alpha dashboard offers this release in its overview ([Account holds](alpha-ui.md#account-holds), #177) on the same route. There is no general API. The desktop roundtable has its own store and its own control, for a sign-in hold only ([desktop-roundtable.md](desktop-roundtable.md#closing-reopening-and-held-reviewers)). The host lists only native seats it enrolled itself, by their `SeatHoldKey.Id`: the provider and the Windows account SID, for example `codex-S-1-5-21-…`. Fixture seats are never listed. The current Alpha profile composes no native seat, so the list stays empty until native seats are enabled under #174.

**Account identity.**
- The Rooms store keys a native seat's holds by a digest of its `SeatHoldKey.Id`, so a hold follows the provider and Windows account when the seat is re-enrolled under another agent ID.
- The digest belongs to this store only. Another store keeps its own namespace and holds, for example the desktop roundtable's `desktop-seat:` keys (#192), and this route never reads or releases them. The A02 seat hold record is shared, because it is keyed by the account itself.
- A hold recorded under a seat's provider registration ID is never re-keyed. Such holds come from an older store, or from before the seat was bound to its key. They keep every seat on that key held. They are listed as `hold.legacy`, and this route cannot release them or any other hold on that account. They need the owner's incident process.

1. Read `GET /api/v2/collaboration/account-holds`. For each account it shows:
   - the `accountKey`
   - the seat's availability and its A02 usage hold state: `held`, `clear`, `unended` or `unreadable`
   - each current hold's `roomId`, `sequence`, `reason`, `heldUtc` and whether it is `releasable`, with a `blockedReason` when it is not

   The blocked reasons are:
   - `hold.unknown`: the hold, or another hold on the account, is Unknown
   - `hold.legacy`: the account also has a hold under a seat's provider registration ID (see Account identity)
   - `hold.multiple`: the account has more than one current hold
   - `seat.unended_launch`: the seat record has an unended launch
   - `seat.usage_hold_unreadable`: the seat record cannot be read
   - `seat.unknown`: a usage hold's seat, or any other seat on the same key, reports Unknown
   - `seat.unavailable`: the status of a seat on the key cannot be read
   - `seat.not_ready`: a seat on a sign-in hold's key is not Ready

   The list and the release route take the same decision from every seat on the key. A hold shown as `releasable` is refused only for something the request itself carries, such as the reset time, or for a change between the two calls.

   Earlier releases appear under `releases`.
2. **Usage limit.**
   1. Wait until the provider's plan page shows that the limit has reset.
   2. Note the time you saw the reset, in UTC. It must be later than `heldUtc` and not in the future.
   3. Post to `/api/v2/collaboration/account-holds/release` with `{"schemaVersion":1,"data":{"idempotencyKey":"<new UUID>","accountKey":"…","roomId":"…","sequence":N,"reason":"usageLimited","limitResetObservedUtc":"…Z"}}`.

   The host refuses the request if the seat record has an unended launch. Otherwise it clears the A02 seat hold with your reset time. A02 checks again, under the same lock as its write, that no launch is pending, so a launch that another process begins in the meantime is never erased. The host then reads the record again and records the release only if it reads clear with nothing pending.
3. **Sign-in failure.**
   1. Sign the seat's Windows account in to its provider again, as in [alpha-providers.md](alpha-providers.md) step 13.
   2. Restart the Rooms host. A seat that reported a sign-in failure refuses further turns until the host restarts.
   3. Check that the seat now reports `ready`.
   4. Post the release with `"reason":"authRequired"` and `"signInConfirmed":true`.

   The host reads the seat status again and records the release only if it is Ready. Starting or resuming a room also requires a fresh Ready from each native seat.
4. Read the list again. The hold should be gone and the release should appear under `releases`. The room that stopped on the hold stays cancel-only, and its interrupted turn is never sent again. Cancel it and create a new room.

**Retries and errors.**
- **Lost response:** retry with the same key and data. You get the original record and the seat is not cleared twice. Reusing the key with changed data returns a conflict.
- **HTTP 409:** the hold was already released, a newer or second hold exists, a seat reports Unknown, or a seat is not Ready for a sign-in release. Read the list again before acting.
- **HTTP 403:** the request named another account or provider, an early or future reset, no sign-in confirmation, an Unknown or legacy hold, a seat with an unended launch, or a reset that is not later than a newer limit on the seat.
- **HTTP 503:** the host could not read a seat's status or record, or could not complete or verify a write. The seat hold is always cleared before the store release is recorded. If the host stops or the store write fails in between, the account stays held, and Start and Resume stay refused until both writes are done. Retry the same request. The retry is refused if a newer limit, a pending launch or an Unknown has appeared on the account in the meantime.

Each release is an appended, immutable record. It names the room and sequence of the settlement it releases, and holds your attestation, the time the host cleared the seat or saw it Ready, and the release time. Room history and the earlier hold index are never edited. A later limit or sign-in failure is a new hold, including after a restart or a rebuild of the hold index from history. Restoring a backup taken before a release, or running an Alpha build without release support, enforces the hold again until the release is repeated.

## Testing

The offline store suite exercises two- and three-seat transcripts, backup and restore, foreign-room access, stale and repeated commands, the host slot, interrupted claims and fault-injected settlement recovery. It also covers every hold release guard, the rebuild of the hold index and the immutability of release records. `dotnet run --project tests/Poe.Collaboration.Integration.Tests -c Release -- --alpha-holds` drives the release over the in-memory route with fixture seats bound to real A02 seat hold records. It covers:
- the refusals
- a fault after the seat clearance, and a restart between the two writes
- a launch begun between the host's read and the A02 write, including under a clock that ran backwards
- a newer limit or an Unknown before a retry
- duplicate, stale and reused-key requests, and a new hold after release
- legacy holds in an old store, and re-enrollment under another agent ID
- Unknown holds and the absence of replay

The seat runtime suite covers the A02 clearance used by the route. `pwsh tests/HoldRecoveryMutations.ps1` weakens each store, host, seat and route guard and requires a suite to fail. `pwsh tests/RoomStoreRollback/Run.ps1` opens a database holding a completed and a paused Alpha room with a host from before Alpha Rooms, then with this one again. It checks the blocked legacy Start, both transcripts, every receipt and the account hold ([release.md](release.md#rollback)). Windows installation, live seat isolation and provider use require their own acceptance checks.
