# Alpha Rooms recovery

The Windows host supplies the authenticated operator, an approved enrollment roster and the per-turn policy. Alpha Rooms supports Roundtable with two or three seats and requires a separate Start after Create. Draft creation and edits do not contact a provider. An operator can steer, pause, resume or cancel using the current revision and an idempotency key. An identical retry returns its original acknowledgement. Reusing the key with a different request returns a conflict.

The room, ordered events, command receipts and account holds are stored in the existing protected Rooms SQLite directory. Each assessment, peer reply and synthesis is claimed and committed before provider dispatch. Alpha scheduling uses room input and authorized transcript context. Initial assessments receive the operator's input independently. The host bounds the context sent to its adapter. The transcript retains the seats, roles, outcomes, synthesis and dissent; credentials screened by the host never enter it. The Alpha Rooms API exposes data only to the authenticated room owner.

Running and paused rooms share one host slot. A canceled room with an unresolved claim retains the slot until the turn settles or startup recovery closes the claim. Pause requests cancellation and an acknowledgement can precede completion of that cancellation. An adapter which confirms it stopped cleanly can leave work queued for explicit resumption. A result arriving after an interrupt does not publish its answer, dissent or proposed work. A turn whose effect is uncertain is recorded as Unknown and the durable account hold applies to subsequent Alpha rooms for the same account. The interrupted item is never dispatched again. A clean host shutdown pauses between claims. After an abrupt shutdown startup records an open claim as Unknown once before any new dispatch, and pauses a running room even if no claim was open. In both cases a running room without an open claim is completed instead if its last turn is recorded or its deadline has passed. A room whose turn failed or ran out of time was paused with that turn. It stays paused, and keeps the slot until it is canceled. An ordinary pause requires explicit resumption. The integrated host permits only cancellation when a failed settlement prevents the Roundtable from continuing. The owner can release a held account on the operator route (below), after an uncertain turn only once the host has confirmed that the client is no longer running. The turn itself stays Unknown. What that route cannot release [stays held](#release-an-account-hold).

A settled usage limit or sign-in failure also holds the affected seat and account across cancellation, renaming and restart. The store records the hold in the same transaction as settlement and restores missing holds from retained history during startup. Other accounts remain available. Keep the host stopped if its history has been rolled back and account state is uncertain. Never retire history to bypass a hold. Release a verified hold as described below.

A turn that was paused, cancelled or timed out can still report a usage limit while its client stops. The room settles that turn as `Cancelled` or `TimedOut`, so the store records no account hold. The A02 seat record does hold the account: the seat is not selectable, a paused room offers no Resume, and nothing launches. The release route below lists this hold without a room, and the owner releases it in the seat record alone. The same goes for a launch whose end could not be saved although its turn has a normal result: it is listed once the host has restarted.

The local database accepts at most 32 alpha rooms, at most 16 dispatch attempts per room and 32 operator brief or steer edits per room. There is also a pause and resume limit, with space reserved for a final cancellation or settlement. Retained history persists until the administrator retires the private data directory. There is no per-room deletion, automatic expiration or external transcript export. To retire this history, stop the host, remove the entire private data directory according to the organization's data retention process, and account for backups and provider-side retention separately. This also retires any legacy state in that directory. File removal does not guarantee physical erasure. Keep production and client material out of the alpha.

Follow the [Rooms backup and restore procedure](storage.md#backup-and-restore) for the entire stopped private data directory, including SQLite sidecars and the registry and usage files if present. Keep the same protected ownership and access controls when restoring. The alpha schema is additive and leaves the legacy application ID, format version, event bytes and v1 reads intact. Before rolling back a host binary, cancel and drain the active alpha room or preserve the stopped directory for repair with an alpha-capable build. An older host can read legacy rooms from an upgraded database. The database continues to block any legacy Start while an alpha slot remains held; a host from before Alpha Rooms reports that as a conflict. Legacy rooms do not read the Alpha account holds, on an older host or on this one. Once the slot is free a legacy room can start on a held account. Keep that account out of use yourself until a host with `AlphaRoom` on runs again or the hold is resolved. Upgrading again retains the alpha transcript and its receipts. Restore the latest stopped backup to retain account holds. If a backup predates a possibly launched turn, hold the affected account outside Poe before using the backup and use the owner's reconciliation process.

## Release an account hold

The owner decided on #176 on 13 December 2026 that a usage limit or failed sign-in must not remove an account permanently. The owner releases one specific hold after verification. On 1 January 2027 the owner changed item 4 of that decision: an account held by an Unknown turn can be released too, once Poe itself has confirmed that the agent's program is no longer running. The turn stays Unknown and is never sent again. It may have used part of the plan.

The release exists only on the operator-certificate route of an Alpha Rooms host, under `/api/v2/collaboration/account-holds`. That route group already checks the loopback peer, the exact Host and scheme, and the operator certificate. On writes it also requires the exact `Origin` and `X-Poe-Operator: 1`, the same as every Alpha command. The Alpha dashboard offers this release in its overview ([Account holds](alpha-ui.md#account-holds), #177) on the same route. There is no general API. The desktop roundtable has its own store and its own control, with the same checks ([desktop-roundtable.md](desktop-roundtable.md#closing-reopening-and-held-reviewers)). The host lists only native seats it enrolled itself, by their `SeatHoldKey.Id`: the provider and the Windows account SID, for example `codex-S-1-5-21-…`. Fixture seats are never listed, so the list is empty in the synthetic profile. Enrolled native seats are listed, but until they are qualified (#174) none of their holds can be released.

**Account identity.**
- The Rooms store keys a native seat's holds by a digest of its `SeatHoldKey.Id`, so a hold follows the provider and Windows account when the seat is re-enrolled under another agent ID.
- The digest belongs to this store only. Another store keeps its own namespace and holds, for example the desktop roundtable's `desktop-seat:` keys (#192), and this route never reads or releases them. The A02 seat hold record is shared, because it is keyed by the account itself.
- A hold recorded under a seat's provider registration ID is never re-keyed. Such holds come from an older store, or from before the seat was bound to its key. They keep every seat on that key held. They are listed as `hold.legacy`, or `hold.unknown` if one of them is Unknown, and this route cannot release them or any other hold on that account.

1. Read `GET /api/v2/collaboration/account-holds`. For each account it shows:
   - the `accountKey`
   - the seat's availability and its A02 usage hold state: `held`, `clear`, `unended` or `unreadable`
   - each current hold's `roomId`, `sequence`, `reason`, `heldUtc` and whether it is `releasable`, with a `blockedReason` when it is not

   A hold that only the seat's record has is listed with `roomId` `00000000-0000-0000-0000-000000000000`, `sequence` 0 and no `agentId` or `heldUtc`. Its reason is `usageLimited` or `unknown`. The usage limit can stand beside a hold of another kind, and each is released by itself.

   The blocked reasons are:
   - `hold.unknown`: the account has an Unknown hold that stands beside another hold in the store, was recorded under a seat's provider registration ID (see Account identity), or has no settlement to explain it, for example after a partial restore. The last kind also has `sequence` 0. Every other hold in the store on that account is then listed with this reason too
   - `hold.legacy`: the account also has a hold under a seat's provider registration ID
   - `hold.multiple`: the store has more than one current hold on the account, none of them Unknown
   - `hold.clock_behind`: the clock shows an earlier time than the start of the usage or sign-in hold. If the clock is right, it was ahead when the hold began: wait until that time has passed
   - `seat.client_unconfirmed`: the seat record has a launch that never ended, and the host has not confirmed that its client is gone (step 4)
   - `seat.usage_hold_unreadable`: the seat record cannot be read
   - `seat.unknown`: for a usage or sign-in hold, a seat on the key reports Unknown for another reason than such a launch
   - `seat.unavailable`: for a usage or sign-in hold, the status of a seat on the key cannot be read
   - `seat.not_ready`: a seat on a sign-in hold's key is not Ready
   - `seat.qualification_required`: native seats are not qualified yet

   The list and the release route take the same decision from every seat on the key. A hold shown as `releasable` is refused only for something the request itself carries, such as the reset time, or for a change between the two calls. There is one exception. A launch that never ended hides what else a seat reports. The host ends it first and may then still refuse. The list shows why.

   Earlier releases appear under `releases`.
2. **Usage limit.**
   1. Wait until the provider's plan page shows that the limit has reset.
   2. Note the time you saw the reset, in UTC. It must be later than `heldUtc` and not in the future.
   3. Post to `/api/v2/collaboration/account-holds/release` with `{"schemaVersion":1,"data":{"idempotencyKey":"<new UUID>","accountKey":"…","roomId":"…","sequence":N,"reason":"usageLimited","limitResetObservedUtc":"…Z"}}`.

   If the seat record has launches that never ended, the host first confirms that their client is gone and ends them, as in step 4. Then it clears the A02 seat hold with your reset time. A02 checks again, under the same lock as its write, that no launch is pending, so a launch that another process begins in the meantime is never erased. The host then reads the record again and records the release only if it reads clear with nothing pending. For a limit that only the seat's record has, the list does not show when it began. A reset that is not later is refused.
3. **Sign-in failure.**
   1. Sign the seat's Windows account in to its provider again, as in [alpha-providers.md](alpha-providers.md) step 13.
   2. Restart the Rooms host. A seat that reported a sign-in failure refuses further turns until the host restarts.
   3. Check that the seat now reports `ready`.
   4. Post the release with `"reason":"authRequired"` and `"signInConfirmed":true`.

   The host reads the seat status again and records the release only if it is Ready. Launches that never ended are handled first, as in step 4. Starting or resuming a room also requires a fresh Ready from each native seat.
4. **Unknown turn.**
   1. If the Rooms host was running when the turn was lost, and has not been restarted since, [stop it](release.md#stopping-the-host) and start it again. Never just close its window: that would lose a turn that is running now. The host can confirm only launches that were already pending when it opened: the host that began them has gone.
   2. Read the list. The hold is `releasable` once every process recorded for those launches has left Windows' process list, and no process that one of them started is left either. Poe recorded each process with its number and name. The first is on record before the client can run: for a seat account the seat's worker, which alone holds the client's kill-on-close job, and for a desktop reviewer the client itself. While the turn runs, Poe adds every process that Windows counts in that job, however far it is below the client.
   3. If the hold is still blocked with `seat.client_unconfirmed`, stop the host and restart Windows. Choose **Restart**, not **Shut down**: with Fast Startup, a shutdown may keep session 0, in which the worker runs. Start the host and read the list again. A new process with the same number and name also keeps the account held, because Poe cannot tell them apart and assumes nothing. So does a program that was started by another one with that number, unless it was there before the turn. In both cases restart Windows once more.
   4. Post the release with `"reason":"unknown"`. Leave out `limitResetObservedUtc` and `signInConfirmed`: with either, the answer is HTTP 400.

   The host checks the processes again under the lock of A02's write and ends the launches in the seat record. It reads the record again and then records the release. A usage limit in the seat record stays, and is released by itself.
5. Read the list again. The hold should be gone and the release should appear under `releases`. For a hold that only the seat's record had, the answer has `"release":null` and nothing appears there: nothing is written to the store. For a limit, the seat's record keeps the time of clearance. The room that stopped on the hold stays cancel-only, and its interrupted turn is never sent again. Cancel it and create a new room. An agent that was new, and already held when the host started, is still shown as unavailable: restart the host once to enable it.

**Still held.** This version of Poe cannot release the following. The account stays held, and other accounts are not affected. Keep the data folder and note the case on [#176](https://github.com/saljoki/poe-win/issues/176):
- a launch recorded by an older build, or by a launch path that records no processes (Grok and Antigravity today)
- an account with more than one current hold in the store, for example an Unknown beside another hold
- a hold that an earlier build recorded under a provider registration ID
- an Unknown hold that no settlement explains

A seat record that cannot be read also keeps its account held. There is a [procedure](alpha-providers.md#a-missing-or-damaged-record) for it.

**Before the operator certificate expires** (after 90 days in the guide), copy the results that you want to keep, cancel open rooms and release what can be released. Alpha rooms and holds belong to the operator certificate with which they were made. With another one the host [does not start](alpha-troubleshooting.md#certificates-and-the-browser) on the same data folder.

**Retries and errors.**
- **Lost response:** retry with the same key and data. You get the original record and the seat is not cleared twice. Reusing the key with changed data returns a conflict. A hold that only the seat's record had leaves no record to return: the retry gets HTTP 409, and the list shows that the hold is gone.
- **HTTP 409:** the hold was already released, a newer or second hold exists, the host has not confirmed that the client is gone, a seat reports Unknown, or for a sign-in release a seat is not Ready or the clock is behind. Read the list again before acting.
- **HTTP 403:** the request named another account, provider or reason, an early or future reset, no sign-in confirmation, an account with a legacy hold or another Unknown, or a reset that is not later than a newer limit on the seat. Native seats that are not qualified get it too, and so does a usage release if a launch began in the meantime.
- **HTTP 503:** the host could not read a seat's status or record, or could not complete or verify a write. Any change to the seat record comes before the store release. If the host stops or the store write fails in between, the account stays held, and Start and Resume stay refused until both writes are done. Retry the same request. The retry is refused if a newer limit, a launch that may still run or another Unknown has appeared on the account in the meantime.

Each release is an appended, immutable record. It names the room and sequence of the settlement it releases, and holds your attestation, what the host observed, and the release time. The observation is the time the host cleared the seat (`seatHoldClearedUtc`), saw it Ready (`readyObservedUtc`) or, for an Unknown turn, `clientEndedUtc`. That last one is not the time at which the client ended. It means that no launch of the seat was pending any more at that time, either because none was on record or because Poe had confirmed those on record as ended. Room history and the earlier hold index are never edited. A later limit, sign-in failure or Unknown turn is a new hold, including after a restart or a rebuild of the hold index from history. Restoring a backup taken before a release, or running an Alpha build without release support, enforces the hold again until the release is repeated. See [rollback](release.md#rollback) for what an older build does with these records.

## Testing

The offline store suite exercises two- and three-seat transcripts, backup and restore, foreign-room access, stale and repeated commands, the host slot, interrupted claims and fault-injected settlement recovery. It also covers every hold release guard, the rebuild of the hold index and the immutability of release records. `dotnet run --project tests/Poe.Collaboration.Integration.Tests -c Release -- --alpha-holds` drives the release over the in-memory route with fixture seats bound to real A02 seat hold records. It covers:
- the refusals
- a fault after the seat clearance, and a restart between the two writes
- a launch begun between the host's read and the A02 write, including under a clock that ran backwards
- a newer limit or an Unknown before a retry
- duplicate, stale and reused-key requests, and a new hold after release
- legacy holds in an old store, and re-enrollment under another agent ID
- an Unknown release: refused in the same run, while a recorded process is listed (also one below a worker and a client that have both gone), without recorded processes or with an unreadable process list, and released once the process is gone, with the turn still Unknown and nothing sent again
- holds that only the seat's record has, and launches that never ended under a usage or sign-in hold

Stand-ins take the place of Windows' process list there. CI does not exercise this release on Windows 11, or across a sign-out, a restart of Windows or Fast Startup.

The seat runtime suite covers the A02 clearance used by the route. `pwsh tests/HoldRecoveryMutations.ps1` weakens each store, host, seat and route guard and requires a suite to fail. `pwsh tests/RoomStoreRollback/Run.ps1` opens a database holding a completed and a paused Alpha room with a host from before Alpha Rooms, then with this one again. It checks the blocked legacy Start, both transcripts, every receipt and the account hold ([release.md](release.md#rollback)). Windows installation, live seat isolation and provider use require their own acceptance checks.
