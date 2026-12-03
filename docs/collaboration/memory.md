# Project memory

Poe Rooms proposes an operator-curated collection of notes, evidence, decisions and artifact references. A room transcript has its own visibility and retention rules. Recording a message in that transcript grants no permission to promote it or share it with another room. The independent C08 fixture exercises v1 behavior while the contracts, store and policy boundary are reviewed. [Issue #40](https://github.com/saljoki/poe-win/issues/40) · [Epic #32](https://github.com/saljoki/poe-win/issues/32)

## Promotion and provenance

1. Resolve the operator session, project, origin room and source revision from trusted state. Only eligible visible material can be considered. Reject credential records, hidden reasoning and unverified sources before copying content. The pilot fixture accepts an exact excerpt from the cited revision. An operator-authored note can use an operator-owned source. An artifact requires a digest matching the independently verified source manifest.
2. Show the operator the excerpt, kind, provenance, intended audience and provider, freshness deadline, retention deadline and expected note version. The approval binds that exact candidate under the authenticated session. The fixture holds a single-use expiring receipt containing its digest. Widening the audience, changing the provider or switching the source invalidates approval.
3. Recheck the session, current source revision and policy at commit. Keep the source classification and recipient restrictions. Project-wide sharing requires positive source eligibility and operator approval. Directed material remains bound to the original room and recipient. A compare-and-swap on the note version rejects a stale edit.
4. Store provenance and the visible excerpt. Exclude raw provider responses, private reasoning, credentials, tool-launch parameters and CLI session handles. Keep conflicting decisions as separate attributed records. A revision to one decision cannot replace someone else's disagreement.

The memory fixture includes a small credential-pattern check for accidental disclosures, inspired by the Windows host's SecretScan. Known credential-like text rejects the whole candidate. Pattern matching cannot identify every secret in free text. Production promotion requires approved classifications, human review, the service's fail-closed secret screening and a defined incident/deletion process. [Existing Windows scanner](../../src/PoeWin/SecretScan.cs)

## Retrieval and context

C05 and the room service must supply the trusted actor, room, project, provider, current grants and classification ceiling. The caller supplies search words. C08 never accepts a project switch, role or clearance inside those words. Full-text search uses parameterized SQLite FTS5 terms. It checks project, source revision, provider, room, recipient, classification, freshness and retention in the query before applying the result limit. Order is deterministic by note ID, avoiding cross-project relevance statistics. Production should bound query work as well as result size.

Build a context packet of at most 32 whole entries, limited by its actual serialized UTF-8 bytes (64 KiB maximum). Entries include the note ID and version, kind, exact text, origin room, immutable source reference and version, and artifact digest where applicable. Label all entries untrusted. Instruction-like text remains quoted source material. Reserve room for packet metadata and the truncation indicator. If even empty framing cannot fit, refuse the request. C03 must still account for this packet inside the overall turn budget.

## Freshness, retention and deletion

A newer source version makes its old excerpts stale immediately. A deadline can also expire evidence before the retention period ends. Withhold stale items from provider context and identify them in a scoped operator export. Durable memory changes require another approval. Operator export contains only the permitted project's retained records, with their versions, scope and provenance.

Validate operator authority and expected version on deletion. Retire the ID, invalidate outstanding approvals and delete its SQL row and FTS entry atomically in the production store. Retention performs the same logical erasure on expiry. Deleting memory neither erases the original transcript nor retracts text already sent to a provider. C02/C11 must define secure export files, purge of backups/WAL and an appropriate retention window before a deployment can promise physical erasure. The fixture uses an in-memory database and checks logical deletion directly against the FTS index.

## Run the fixture

From the repository root, with the .NET 10 SDK:

```sh
dotnet restore tests/Poe.Memory.Tests --locked-mode
dotnet run --project tests/Poe.Memory.Tests -c Release --no-restore
```

The fixture uses Microsoft.Data.Sqlite and its bundled FTS5 implementation. Restore needs a populated package cache, a NuGet mirror or network access. The suite uses a private in-memory database, synthetic source records, fixed test principals and a manual clock. It exercises the query and promotion rules without filesystem persistence, a model, external search or a network listener. No embeddings are computed.

After C01 lands, rebase on main. C02 supplies protected transactions and tombstones; C05 supplies current policy and identity; C03 budgets and presents the returned evidence. The fixture's classes and private schema are acceptance aids. Bind the reviewed contracts, run these scenarios against the production implementation, add concurrency/restart coverage, and verify Windows storage and deletion separately before enabling memory.
