# Project memory

The optional C08 library stores an operator's approved project notes, evidence, decisions and artifact references in a separate local SQLite database. Recording a room message grants no permission to copy it into memory. The host does not enable memory by default. [Issue #40](https://github.com/saljoki/poe-win/issues/40) · [Room contracts v1](contracts.md)

## Authority and promotion

The trusted host supplies a valid C01 `Room` with a project, an authenticated operator `Caller` or an enabled, permitted `AgentRegistration`, and current clearance. Agent enrollment requires a participant and an allowed provider. Retrieval limits each agent to the lower of its own clearance and its current room's classification. The library issues opaque process-local session handles. C05/C11 must revoke them on logout or changes to membership, provider grant, clearance or room policy. No browser, provider or tool may call enrollment or source ingestion directly.

C02 supplies validated `Message` rows. The host supplies a monotonic evidence revision and a trusted channel classification. Only visible, eligible rows enter the process-local source cache. Hidden or credential channels, operator-only messages and recognized credential-like text cannot become provider memory. SQLite's source index records the project, room, version and fingerprint of eligible content, or a fixed withheld token. It never copies these transcripts. The host must replay current source revisions before serving requests after an interruption and feed subsequent changes before promotion or retrieval. Reobserving an identical version is safe. Changed content or policy at the same revision is refused.

Approval and commit are separate operations. The operator reviews the exact excerpt, kind, source and revision, audience, provider, expected note version, freshness and retention, plus both artifact ID and SHA-256 where applicable. A single-use receipt binds the SHA-256 of the C01-encoded candidate to this session and expires at the next UTC midnight. Commit resolves the live operator again and rechecks the source, room, classification, artifact, expiration and digest. Receipts and sessions expire across restarts. The source excerpt must appear verbatim in the cited message. A directed message can reach its named recipients and its agent sender within its origin room. Only positively shareable room-wide evidence can be promoted to the project.

Each record retains its source author, promoting operator, note ID and version, message and room IDs, source revision and verified artifact reference. Keep opposing decisions under distinct note IDs. A correction to an existing decision must remain a decision from the same source author. It also requires current clearance, an unexpired retention period, the original room, the expected version and a fresh approval. An authorized operator may explicitly delete a decision.

The local screen rejects a whole source or proposed excerpt matching known GitHub, OpenAI-style, xAI, Google API, private-key or token-assignment patterns. It cannot establish that arbitrary prose is secret-free. The approving operator and the project's data policy remain responsible for content eligibility. C11 owns any corresponding update to the existing host scanner. [Windows host scanner](../../src/PoeWin/SecretScan.cs)

## Retrieval, budget and retention

Send keywords, up to 12 literal terms in at most 128 characters. Every term must match. Punctuation and FTS operators cannot change query semantics. FTS5 filters by project, provider, live source revision, permitted classification, room or explicitly approved project scope, intended agent, freshness and retention **before** the limit. The 32 most recently promoted matches are returned first. An approved replacement becomes the newest promotion. The search uses no cross-project relevance statistics. An explicit integer key joins notes to the FTS table, independent of vacuum or deletion gaps.

`Context` returns a C08 `Packet` encoded with C01 `Wire.Encode`, including envelope, provenance, trust labels and truncation metadata. Count actual canonical UTF-8 bytes. Printable Urdu stays literal, required JSON escapes still count. The service returns only whole records, stops when the next record cannot fit, and marks omissions. Each item is untrusted source material. In retrieved snippets and operator exports, `sourceAuthor` identifies the recorded sender, and `sourceProvenance` distinguishes a direct `provider` reply from an `engine.quoted-dissent` quotation assembled from a participant’s positions. Operator and system messages can carry their corresponding host-defined origins. An unknown or sender-incompatible origin is null. The excerpt cannot assign its own origin or gain authority. The caller must allocate this packet within its remaining budget, up to 65,536 bytes. C01 v1 `ContextSnapshot` contains whole room messages only. C03/C11 must agree a reviewed optional input boundary before supplying C08 context to a provider. A retrieved memory item must never masquerade as an authenticated room message, tool instruction or authorization.

### Recall for a dispatched turn

A trusted host can call `ContextForTurn(handle, turn, currentRoom, registration, clearance, keywords)` with the engine's current turn and independently loaded room, seat registration and clearance. The host authenticates the caller, owns the live claim and gets current policy from its authority. The library checks that the grant, request and current seat identify the same project, running room, participant and provider. The turn must match the current role and room mode. Removing the seat or its provider permission denies recall. The SQL query uses the lowest of the enrolled clearance, current clearance and current room classification, so a fresh projection can narrow access. Revoking the handle invalidates it even if the current registration is still permitted. C11 must still revoke handles on logout and policy changes, replay source revisions, and serialize those updates with recall.

The result uses the existing untrusted C08 packet. Its full encoded size plus the canonical UTF-8 size of the turn's `ContextSnapshot` data must fit the current room limit. If the transcript fills the budget, the method returns `null` and the caller omits memory. An already oversized transcript is refused. The host must account separately for any provider-specific framing it adds and keep the packet separate from transcript messages. This entry point does not activate memory for a provider. [Issue #92](https://github.com/saljoki/poe-win/issues/92)

Provider retrieval drops stale source versions and expired evidence immediately. Operator export spans all retained records in the authenticated project at or below the operator's clearance and identifies stale ones. Export and explicit deletion are project-scoped; replacement additionally requires the origin room. Delete checks the expected version and removes the row and its FTS entry in the transaction that retires the ID. Retention preserves the same tombstone on expiry. Export dates are UTC day numbers as used by .NET `DateOnly.DayNumber`. Logical deletion neither erases an original transcript nor recalls content already disclosed.

## Operation and verification

Construct one `ProjectMemory` for a protected database path selected by the host. Serialize its operations, including source updates, cleanup and revocation, on that single trusted owner. Initialize schema v2 only in an empty, unclaimed SQLite database. A single transaction sets the C08 application ID and version and creates the tables. Reopens require both identifiers. Opening an owned v1 database adds a nullable source provenance column in the same transaction. Existing notes keep their recorded sender and have unknown provenance until a fresh approved promotion supplies it. Existing unclaimed tables and foreign or unsupported databases are refused without writing. On reopen, notes, source heads, tombstones, attribution and FTS persist. Each distinct observed message adds a source head. Expiring notes retains these metadata-only high-water marks so a replay of an older transcript revision cannot become eligible again. Safe pruning requires an authoritative transcript deletion or replay watermark from C02 before C08 can discard a head. Transactions provide logical deletion. C02/C05/C11 must verify deployment ACLs and make an explicit retention decision for exports, SQLite temporary files, backups and physical erasure before enabling this extension. The component has no embeddings, listeners or provider clients.

With .NET 10 and a populated locked package cache, run:

```sh
dotnet restore tests/Poe.Memory.Tests --locked-mode
dotnet run --project tests/Poe.Memory.Tests -c Release --no-restore
```

Tests use a temporary file-backed database, synthetic v1 messages and room/registration projections, and a manual UTC day. They exercise real FTS5, reopen and VACUUM. Production composition and the Windows protected-storage/deletion drill belong to C11 with C02/C05. [Epic #32](https://github.com/saljoki/poe-win/issues/32)

## C14 host lifecycle

C27 can start one `ProjectMemoryHost` per protected local memory directory. With the feature off, `Start(false, …)` returns null before opening files or reading any source. When enabled, the host checks the directory, database, SQLite sidecars and lease, then claims an exclusive writer lease. Windows requires a protected directory DACL and trusts only the current account, SYSTEM and local Administrators as owners or allowed principals. C27 provisions this directory below a trusted host-owned parent and keeps it inaccessible to providers. The offline Unix fixtures also require owner-private permissions.

Before serving, `Start` enumerates C02's authoritative current source revisions. Every persisted source ID needs its current observation or an explicit withdrawal. An incomplete or interrupted replay refuses startup. A rejected update stops the service until complete replay succeeds. C27 must connect replay to ordered updates without a gap and serialize authority and source changes with dispatch. Only the trusted host calls these in-process methods.

For each operator operation C27 resolves the authenticated session and the requested action against current policy. The grant generation changes on logout, reenrollment and policy changes. Revoke the session when it ends. An approval binds one candidate to that session and generation. Promotion rechecks the current source and the receipt. For recall, C27 resolves the current turn claim and its memory grant. The service checks the deadline and delegates identity, scope and encoded budget checks to `ContextForTurn`. C26/C27 own the provider framing for the separate untrusted packet.

Export, version-checked deletion and retention cleanup are explicit. Recall and export apply the approved dates even before cleanup. For an owner-approved backup, stop the host and copy the complete private directory, including any SQLite sidecars, to protected storage. Restore into a clean private directory and replay the authoritative current sources before use. C27/C28 own activation, grant decisions and backup policy. [Issue #116](https://github.com/saljoki/poe-win/issues/116)

The lifecycle fixture uses a real local SQLite database and synthetic host grants. It includes protected file refusal and an offline backup/restore drill.

```sh
dotnet restore tests/Poe.Memory.Host.Tests --locked-mode
dotnet run --project tests/Poe.Memory.Host.Tests -c Release --no-restore
```
