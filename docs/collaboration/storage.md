# Rooms SQLite storage

`Poe.Collaboration.Store.SqliteRoomStore` implements the frozen v1 `IRoomStore` from main at `a38bc70`. It opens a dedicated local database and keeps a lifetime-exclusive handle to `rooms.lock`. Create one store per host, perform recovery before accepting work, and share that instance with the trusted room service and broker. Each operation opens a separate SQLite connection. This lets callers race through the same store while a second host is refused. The overnight queue, ledger and credentials use their existing paths. [C02 issue](https://github.com/saljoki/poe-win/issues/34) · [Contract v1](contracts.md)

## Transactions and receipts

| Operation | Durable behavior |
| --- | --- |
| Create | The authenticated actor and input idempotency key identify the receipt. It stores the original command digest and acknowledged room. Replaying it with a different proposed room ID returns the original room at version 1. Changing the command conflicts. The store assigns the UTC creation time. |
| Append | Under an immediate transaction, resolve a receipt by room, actor, key, operation and original command digest **before** checking the expected version or derived events. Allocate one sequence per event and update the room snapshot, receipt and event batch in the same commit. An operator message uses the actor from the trusted mutation. |
| Start and interrupt | Check state, brief and exclusive host slot in the write transaction. A partial unique index also protects the single slot held by Running or WaitingApproval. Pause and cancel mark any live turn as interrupted. A rapid resume cannot publish that attempt's late answer. |
| Claim and complete | A fresh claim requires Running and the current version. One outstanding attempt per room is permitted. Only Acquired authorizes dispatch. Completion uses its claim, accepts later room versions and discards late messages from interrupted or non-Running rooms. Such a completion is recorded as Cancelled, or as Unknown with its diagnostic code when it was submitted as Unknown. The terminal event retains measured usage. Replaying identical completion input returns the original acknowledgement. |
| Decide and consume | Persist the entire immutable `ActionDecision` in a private table and publish only its decision code. The tool broker supplies the authenticated requesting agent as `Caller`. A new effect claim checks the room, agent, live turn, digest, decision, policy, expiry and post-decision version. A matching completed effect returns its original result. Only a new claim receives a token that can settle the effect. |
| Recover | The exclusive host calls `RecoverIncompleteAsync` at startup. It records each abandoned turn or effect as Unknown and pauses only rooms that still hold a slot. An already-cancelled room stays cancelled. Subsequent recovery produces no duplicate events. The C11 host owns startup sequencing and killing any predecessor's children. |

SQLite uses WAL, synchronous FULL, foreign keys, bounded busy waits and no connection pooling. A timed-out SQLite lock returns `Unavailable`. Events and decisions have explicit insert-collision, update and delete triggers, including for clients using conflict replacement with SQLite's default trigger settings.

## Queries, export and retention

Room inventory uses an exclusive canonical UUID cursor. The trusted operator event stream uses an exclusive sequence, a maximum of 100 rows and the contract's 1 MiB response limit. An event omitted for space is eligible on the next page. The service and engine own participant visibility and authorization before returning a room or constructing a provider context.

`ExportAsync(roomId, destination, cancellation)` streams a consistent read snapshot. The first JSON line is the canonical v1 room envelope with its high-water version. Each subsequent line is a room event envelope in sequence through that version. Message records include their artifact IDs, hashes and provenance. Protected approval records, claim tokens and tool receipts stay inside SQLite. The operator-authorized host must supply a private destination, discard partial output on cancellation or I/O failure, and publish the finished export atomically. Release a slow destination promptly so its WAL reader can close.

### Backup and restore

Back up with the host stopped. Copy every file in the private data directory, including `rooms.sqlite`, any `-wal` or `-shm` file and `rooms.lock`. Nothing prevents a copy of a running host: the lease makes an ordinary Windows copy report an error at `rooms.lock`, but the database files are still copied, other platforms and snapshot tools are not blocked, and a store recreates a missing `rooms.lock` on start. Discard any copy taken while the host was running. To restore, create a new private directory with the same owner-only ACL, copy the files in and start the host. On an installed Windows host the access rules of the data directory admit only the host account, so an administrator's window is refused. Copy, restore and delete in a window of the host account, and to restore keep the directory and replace the files in it. The onboarding guide has the commands for [backup](alpha-onboarding.md#h1-upgrade-owner-action-owner-gate) and [restore](alpha-onboarding.md#h2-rollback-owner-action-owner-gate). They hold `rooms.lock` themselves instead of copying it, so that they refuse a running host and none can start meanwhile. Startup recovery runs as usual. A restored store keeps each room's state, version and event history and its deduplication receipts, so a replayed mutation returns its original acknowledgement and runs nothing again. Receipts are only as recent as the backup: anything acknowledged after it is forgotten, so restoring an older backup can let a later action run again. `BackupRestore.cs` in the store tests exercises this procedure. The pilot's defaults for keeping, deleting and exporting history follow.

### Pilot retention and export defaults

The owner set these for the pilot (#75). They hold until the owner changes them.

| | Pilot default |
| --- | --- |
| Room history (rooms, events, decisions, receipts) | Kept locally in `%ProgramFiles%\PoeWin\rooms\data`, with no expiry, until the owner explicitly deletes it, in a window of the host account |
| Automatic deletion | Disabled. Nothing deletes or expires history on a schedule, at startup or on upgrade |
| Backups | Allowed when the operator starts one, to local storage the operator controls, using the procedure above. Nothing backs up automatically |
| External export | Disabled. Poe provides no external history export. An enrolled live provider can receive the room messages authorized for its turn |

- **Deleting history** is an explicit operator action, and it removes everything at once. Stop the host and delete the files in the data directory (or move them somewhere you control), keeping the directory itself and its access rules; the next start creates an empty store. The store has no per-room or per-event delete, and its triggers refuse updates and deletes of events and decisions. Deleting the directory also forgets every deduplication receipt, so an action replayed against the new store can run again. Delete or keep backups separately, in the same deliberate way.
- **The policy decision log** (`policy-decisions.sqlite`) is separate from room history. It keeps the newest 100,000 decisions and drops the oldest as new ones arrive.
- **Backups** stay with the operator. A backup holds the same private history as the live store, so keep it in storage with the same owner-only access, and delete it when you no longer want that history.
- **What a provider receives is not an export.** For each turn, `RoomPrompt.Render` puts the room messages authorized for that turn into the prompt sent to the seat's provider. For an enrolled live provider that text leaves the machine under the provider's own terms (see `security.md`). These defaults do not change that; they cover exporting stored history.
- **Export.** `ExportAsync` writes a room's history only to a stream the calling code supplies, on this machine. No Rooms HTTP route, console action, connector or scheduled job calls it, and the Rooms API has no route that exports, deletes, purges or backs up this history (the Web tests check this). Adding any of them, or any automatic expiry, needs the owner's approval and a change to this section first.
- **Personal notes are not room history, and follow other rules.** With `PersonalMemory` on (it is off by default), the synthetic host keeps the operator's own notes in a separate `personal-memory` folder. The operator can show an export of them on the page and delete them, and each note expires on its own retention day ([personal-memory.md](personal-memory.md#5-on-the-rooms-host)). Nothing exports, deletes or expires room history with them.

Live retention is append-only. Keep room events, decisions and deduplication receipts together for the life of this schema. C11 owns any future operator-approved expiry period and archival procedure. Purging an individual receipt would permit an old action to execute again.

## Installation, format and upgrades

C11 must provision the absolute Rooms directory below a trusted service-controlled parent on local NTFS. The store rejects reparse-point path components, a shared directory, and linked database, lock or sidecar entries. On Windows it checks the protected directory DACL, owner and allowed principals, and checks each existing managed file's owner and access rules. Only the service identity, Administrators and SYSTEM may have allow entries. The service must inherit access to create files. In the portable fixture the leaf directory must be private to its Unix owner. C11 and C05 must verify the installed path cannot be replaced by an agent and the production worker cannot traverse or open it. The fixture's Windows-only ACL code and cross-build need native execution under the actual identities.

A fresh store creates format 2 in a transaction with application ID `0x504F4552`. A recognized format 1 database gains an append-only resolution table in the same transaction as the version advance. Existing events and decision receipts retain their original bytes. A foreign database, a newer version, and an unmarked file left by an interrupted first creation require operator investigation. Preserve such a file and its sidecars before choosing a fresh private directory. No old operational or pre-freeze fixture database is imported.

For future formats, take a verified SQLite-consistent backup in protected storage before migration. Apply schema changes and the version increment together, roll back on failure, and test restores before release. Copying an open WAL database file alone can omit acknowledged writes. Downgrade requires restoring the verified compatible backup.

## Verification and integration

```sh
dotnet restore tests/Poe.Collaboration.Store.Tests --locked-mode
dotnet run --project tests/Poe.Collaboration.Store.Tests -c Release --no-restore
```

The only external dependency is Microsoft.Data.Sqlite 10.0.15 and its locked SQLitePCLRaw native bundle. Restore from a populated cache or approved package mirror before an offline run. C11 owns locked restore in CI, reviewing dependency updates and advisories, and publishing and exercising the real self-contained Windows payload. The suite uses private temporary files and synthetic Rooms data. It launches its own test executable to verify host exclusion and crash recovery. At startup C11 must recover abandoned claims and then enumerate and pump Running rooms, including a clean stop between claims. The host invokes no provider when replaying a claim. The frozen contract requires `InvalidState` for all claim requests outside Running, including retries; the original claim history remains available. C11 also owns feature-gated host wiring, administrator authentication, Windows filesystem and installer acceptance, and signed-out/reboot drills where applicable.

A running successful turn commits exactly one matching answer. A failure carries no message. An interrupted turn discards the supplied answer and retains reported usage. It is recorded as Cancelled unless it was submitted as Unknown, which stays Unknown with its diagnostic code. An operator can resolve a waiting action decision once to Permitted or Denied for the same request digest, turn and policy. The final decision uses a new decision ID and the current expected version. Each stage retains its immutable event and original receipt. Only the latest valid permission can authorize an effect. Public action reasons use camel-case v1 tokens.
