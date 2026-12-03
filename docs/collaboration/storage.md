# Rooms storage transaction design

C02 will provide the local SQLite implementation of the versioned Rooms store once C01 lands. The existing overnight queue and ledger keep their present format and ownership. The executable in `tests/Poe.Collaboration.Store.Tests` is a pre-freeze transaction experiment. It opens only temporary fixture databases. Its miniature schema and short synthetic IDs are private to the experiment. [C02 work item](https://github.com/saljoki/poe-win/issues/34) · [Proposed v1 contract](https://github.com/saljoki/poe-win/pull/45)

## Run the fixture

With the .NET 10 SDK, restore the pinned packages once. A populated package cache or local NuGet mirror supports offline restore. The test execution needs no network.

```sh
dotnet restore tests/Poe.Collaboration.Store.Tests --locked-mode
dotnet run --project tests/Poe.Collaboration.Store.Tests -c Release --no-restore
```

The fixture uses Microsoft.Data.Sqlite and the bundled SQLite native library. It enables foreign keys, WAL and synchronous FULL. Pooling is off so closing a connection really closes the handle. Two independent connections race with the same expected version. A separate child process sends a readiness line at a specified transaction boundary and the parent forcibly terminates it. One case leaves an uncommitted update, and another leaves a committed claim with no surviving writer. A fresh connection must recover the second case exactly once. All process launches use the fixture executable and fixed arguments.

## Transaction boundaries for C02

| Operation | Required atomic behavior |
| --- | --- |
| Create or mutate | Derive the replay identity from trusted caller, route, room and canonical original input. Check an existing receipt before checking the current version. Return its original acknowledgement on an identical replay. Reject a changed operation or digest. A create receipt must survive replacement of a server-proposed room ID during replay. |
| Append and page | Acquire the write transaction, compare the expected room version, allocate one sequence per event, append, advance the snapshot and save the receipt together. Index by room and sequence. Reads take an exclusive cursor with a bounded page size and byte budget. Only a separately authorized export may read administrative records. |
| Claim and complete a turn | The composite room/turn key has one acquired caller. Save message, terminal event, outcome and receipt in the same completion transaction. Recovery under the exclusive host lease marks abandoned claims Unknown and pauses each affected active room. A previously committed operator cancellation remains terminal. Identical completion is a no-op. A late completion after Unknown conflicts. |
| Approve and execute an action | Record decisions immutably. Bind the request key and digest to the room, caller, turn, policy and expiry. Claim the authorized effect durably before dispatch. A claim token settles one outcome. Recovery after an ambiguous external effect records Unknown and requires operator attention. The synthetic test consumes a receipt without executing any tool. |
| Export | Take one WAL read snapshot, record its room version, iterate ordered bounded pages through that version, and include provenance, artifact hashes and schema version. Stream to an operator-owned temporary file, verify the manifest and publish by atomic replacement. Avoid holding a reader open indefinitely and blocking WAL checkpointing. |
| Retain or delete | Keep the append-only live audit and all outstanding receipts until an operator-approved retention policy exists. Whole-room archival must stop new work first, write and verify an authorized export, and preserve enough tombstone and receipt state to refuse stale replays. Retention does not run in the fixture. |

## Migration and recovery

Use one SQLite transaction for schema changes and the schema-version update. Reject newer or incompatible formats before opening the database for ordinary operations. Roll back on any migration failure. For production upgrades, take a SQLite-consistent backup in protected storage and verify it before migration. Copying a live database without its WAL can omit committed changes. A downgrade requires an explicit restore of the verified compatible backup. Production migration and backup tooling belongs to the post-freeze implementation.

## Security and integration gates

C11 supplies a dedicated protected state path. Only the trusted Rooms service and its administrators should access the directory, database, WAL, SHM, backups and exports. Agents have no filesystem route to them. Production enrollment must verify directory ownership and ACL inheritance, reject unexpected links/reparse points in the path and SQLite files, and guard against replacement by an untrusted writer. The test checks a private fixture directory and demonstrates refusal of a shared directory before database creation. It cannot certify a Windows service identity or a production installer.

After the C01 merge, rebase and implement `IRoomStore` using the actual public types. Add contract-level tests for canonical create replays, visibility and byte-limited reads, effect claim/settlement with expiry and recovery, validated artifacts, export and retention. C11 must verify the native provider is present in the real published Windows payload and execute the fixture under the intended Windows identities. The current suite verifies SQLite behavior independently of production host wiring.
