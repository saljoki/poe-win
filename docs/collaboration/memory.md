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

`Context` returns a C08 `Packet` encoded with C01 `Wire.Encode`, including envelope, provenance, trust labels and truncation metadata. Count actual canonical UTF-8 bytes. Printable Urdu stays literal, required JSON escapes still count. The service returns only whole records, stops when the next record cannot fit, and marks omissions. Each item is untrusted source material. The caller must allocate this packet within its remaining budget, up to 65,536 bytes. C01 v1 `ContextSnapshot` contains whole room messages only. C03/C11 must agree a reviewed optional input boundary before supplying C08 context to a provider. A retrieved memory item must never masquerade as an authenticated room message, tool instruction or authorization.

Provider retrieval drops stale source versions and expired evidence immediately. Operator export spans all retained records in the authenticated project at or below the operator's clearance and identifies stale ones. Export and explicit deletion are project-scoped; replacement additionally requires the origin room. Delete checks the expected version and removes the row and its FTS entry in the transaction that retires the ID. Retention preserves the same tombstone on expiry. Export dates are UTC day numbers as used by .NET `DateOnly.DayNumber`. Logical deletion neither erases an original transcript nor recalls content already disclosed.

## Operation and verification

Construct one `ProjectMemory` for a protected database path selected by the host. Serialize its operations, including source updates, cleanup and revocation, on that single trusted owner. Initialize schema v1 only in an empty, unclaimed SQLite database. A single transaction sets the C08 application ID and version and creates the tables. Reopens require both identifiers. Existing unclaimed tables and foreign or unsupported databases are refused without writing. On reopen, notes, source heads, tombstones, attribution and FTS persist. Each distinct observed message adds a source head. Expiring notes retains these metadata-only high-water marks so a replay of an older transcript revision cannot become eligible again. Safe pruning requires an authoritative transcript deletion or replay watermark from C02 before C08 can discard a head. Transactions provide logical deletion. C02/C05/C11 must verify deployment ACLs and make an explicit retention decision for exports, SQLite temporary files, backups and physical erasure before enabling this extension. The component has no embeddings, listeners or provider clients.

With .NET 10 and a populated locked package cache, run:

```sh
dotnet restore tests/Poe.Memory.Tests --locked-mode
dotnet run --project tests/Poe.Memory.Tests -c Release --no-restore
```

Tests use a temporary file-backed database, synthetic v1 messages and room/registration projections, and a manual UTC day. They exercise real FTS5, reopen and VACUUM. Production composition and the Windows protected-storage/deletion drill belong to C11 with C02/C05. [Epic #32](https://github.com/saljoki/poe-win/issues/32)
