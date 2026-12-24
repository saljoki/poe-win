# Room artifacts and usage accounting

These libraries implement C30. The Windows Rooms host uses them only behind feature switches that are off by default:
- `AlphaRoom` keeps a usage ledger in `alpha-usage.sqlite`.
- `SyntheticRoom` keeps a usage ledger in memory.
- `SyntheticRoom` with `Artifacts` also stores the synthesis as a report in `synthetic-reports.sqlite`. The host can publish and read that report, and save one copy of it if the operator approves.

The default two-seat pilot and the desktop Roundtable use neither library.

The host supplies separate, already-open SQLite connections in protected local storage. A dedicated connection belongs to one component at a time. Preserve both databases across restart. Only the trusted host can configure budgets, invoke expiry, supply caller identities and adjudicate grants. No credentials, provider account balance, provider client, network destination or user-supplied filename enters either library.

## Artifact lifecycle

An admitted publisher supplies a report, diff or finding of 1 byte through 1 MiB. The store snapshots its bytes, calculates SHA-256 and assigns a fresh artifact ID. It persists the exact project, room, originating turn, kind and publisher alongside the payload. Reusing bytes across publications never conveys access between rooms. A later consumer with the project's room and exact artifact reference can request the original provenance, subject to its current read grant.

Publication, read, export and retirement each consult the host's current policy. Export is a distinct operation that requires approval bound to the exact artifact ID, digest and origin. Both read and export re-hash the bytes before returning them. Export returns bytes to the host, which must enforce destination, classification, classification-specific consent and trusted output handling before any external transfer. Use non-sensitive fixtures only.

The synthetic room shows the binding a host needs. Its export decision becomes a C28 `ApprovalRecord` for one `ExportOrigin` (project, room, turn, artifact, digest and classification) and one destination, and the store's `Export` asks `AuthorizeExport` with that record. The approval names the revision of a single export grant, so revoking the grant spends the approval. The host asks through `RecordedPolicyEngine`: the answer is in the policy decision log before the store returns any bytes, and an answer that cannot be recorded is a refusal that leaves the approval unspent. The host holds one lock from the check to the finished file and revokes the grant before it writes. A failure can therefore lose an export but not repeat it. The grant and the approval live in process memory, like the exercise itself. A host that keeps its rooms across a restart must also use the durable `SqliteGrantAuthority`, so that a spent grant stays spent.

The host supplies an explicit retention period of 1–90 days. Access stops at the expiry instant even before cleanup runs. Explicit retirement and expiry cleanup clear the payload while retaining its digest and provenance. Local database backups and SQLite free pages have separate physical retention requirements. The module does not promise secure erasure.

## Usage reservations

Set independent project-scoped caps for each room and provider. A missing cap or zero cap refuses new turns. Reserve an upper bound before dispatch. Only a fresh `Granted` result authorizes one dispatch. A repeat returns `AlreadyRecorded`; after a crash, reconcile the existing turn without issuing another provider call. Both caps and the reservation are checked in a single SQLite write transaction. Restart preserves active reservations, settled evidence and consumed budgets.

A complete vendor report counts the input and output counters. Partial vendor reports retain the known subtotal and count the turn as unavailable for complete accounting. A missing report remains unknown. Explicit local estimates have their own total. Only complete vendor reports release unused reserved capacity. Unknown, partial and estimated turns charge at least their original reservation. If a settlement exceeds its reservation, the full observed charge counts and subsequent reservations stop at the relevant cap. Repeating identical settlement does not charge twice. Conflicting settlement refuses. Application token budgets do not estimate subscription quotas or authorize paid fallback.

C26 owns public wire formats and C28 owns policy. C27 must verify the protected storage directory, file ownership, ACLs and anti-link checks before opening either connection, choose enrollment-scoped limits, supply the authenticated room/turn provenance and serialize grant changes with use. C23 can consume scoped references after that binding. C24 can display reported and estimated quantities separately alongside unknown and open counts.
