# Poe v2 Threat Model and Capability Policy Specification (C28)

**Package:** C28 (#108) | **Parent:** #106 / #32 | **Status:** Offline policy engine, durable SQLite grant/revocation authority, and fixture suite ready for independent review; live routes remain disabled until C27 composition, independent review, and native Windows/Linux drills pass.

This specification extends — and never relaxes — the v1 Rooms threat model ([`docs/collaboration/security.md`](../collaboration/security.md)) and live-pilot specification ([`docs/specs/rooms-live-pilot.md`](rooms-live-pilot.md)) to cover general-purpose multi-provider Poe 2.0 collaboration.

---

## 1. Security Invariants and Zero-Relaxation Guarantee

1. **Fail closed everywhere.** Missing configuration, unauthenticated callers, absent/zero budget caps, expired or revoked grants, stale revisions, unverified provider terms, unattested execution profiles, unsupported isolation, or unknown destinations always return `Denied`, `Unauthorized`, `StaleRevision`, or `UnsupportedCapability`.
2. **Read-only pilot isolation stays untouched.** `PolicyProfile.ReadOnlyPilot` and `PilotCompatibilityPolicy` preserve every guard of the existing v1 `PilotPolicy` (`NonSensitive` `Roundtable` only, max 1 active room, max 2 participants, `StructuredResponse` only, explicit pilot profile allowlist, zero tools/memory/sessions/delegation/export/egress/paid-fallback).
3. **Three-layer capability separation (aligned with C26 #107 at `f48ba3b`).** Effective capabilities for every turn, tool, memory, delegation, session, export, and egress action are strictly the intersection:
   $$\text{Effective} = \text{Configured (C27)} \cap \text{Advertised (Runtime} \subseteq \text{Enrolled)} \cap \text{LiveNonRevokedGrants (C28)} \cap \text{MatrixCeiling}$$
   No layer is ever inferred from another. Host feature configuration never grants authority; runtime advertisements can only narrow (never widen) the enrolled capability ceiling; policy grants never enable unconfigured features or unsupported adapters.
4. **Byte-for-byte digest compatibility with C26 `f48ba3b`.** `PolicyDigest.Of(kind, data)` computes lowercase SHA-256 over canonical compact JSON `{ "schemaVersion": 2, "kind": kind, "data": data }` using `Wire.Options`-identical serialization (`CamelCase`, `UnsafeRelaxedJsonEscaping`, explicit UTC `Z` timestamps, camelCase enum tokens). `Poe.Policy.Tests` pins both frozen C26 digests (`CodexB.IdentityDigest()` and `Fixtures/v2/subject-digest.txt`).
5. **No automatic paid fallback.** Exhausted subscription quotas, `UsageLimited`, `AuthRequired`, or exhausted room/provider token budgets pause or deny work; automatic fallback from a subscription route to a paid API is unconditionally `Denied` (`policy.paid_fallback_denied`). Explicit paid API use (`BillingMode.ExplicitPaidApi`) is permitted only in non-pilot, non-`Restricted` profiles with explicit operator opt-in and verified terms/entitlement.
6. **No live routes enabled by this package.** `src/Poe.Policy` is an offline library consumed through fixtures. C27 mounts it only after independent review and owner approval.

---

## 2. Assets and Trust Boundaries

### Trusted Computing Base (TCB)
- OS kernel (Windows 11 Pro x64 NTFS / future hardened Linux runtime), SYSTEM, local Administrators, installed versioned coordinator (`PoeWin.exe`), protected policy/grant/approval/ledger/artifact SQLite stores, and the authenticated operator.

### Untrusted Inputs and Principals
- Provider processes and CLIs, LLM outputs, peer room messages, repository/workspace files, MCP tool outputs, artifact payloads before SHA-256 verification, browser/HTTP payloads, IPC frames before peer-SID kernel authentication, and model-proposed routing/approval text.

### Host Input Provenance Contract (C27 Obligation)
`CapabilityPolicyEngine` evaluates host-populated request records. C27 **must** populate the following strictly from protected local stores and kernel/runtime attestations — never from HTTP mutation DTOs, browser requests, or provider output:
- `Caller` (derived from mTLS client certificate or kernel named-pipe peer SID); for `PrincipalRole.RoomAgent`, `PrincipalBinding` binds concrete `(BoundRoomId, BoundAgentId, AllowedProjectIds)`;
- `AgentPolicyPin` (enrolled identity from C13 plus host-attested policy-only fields outside C26's wire `IdentityDigest`: `Terms`, `Billing`, `PaidApiExplicitOptIn`, `Isolation`, `HasFilesystemQuota`, `AcceptedRisks`);
- `CurrentRoomVersion`, `CurrentRegistryRevision`, `Classification`, `AllowedProviderIds`, `ActiveRoomsOnHost`, `ActiveTurnsOnSeat`, and `BudgetSnapshot` (from C30 `UsageLedger` and room store);
- `FromProviderProcess` on `EgressAuthorizationRequest` (for `PrincipalRole.RoomAgent`, the engine also derives `effectiveFromProviderProcess = true` from the principal itself so a `RoomAgent` can never clear the flag; `AuthorizeEgress` additionally denies `ExternalExport` for every caller so `AuthorizeExport` is the sole export gate);
- `InitiatedByUntrustedText` on `ToolAuthorizationRequest`, which may be `false` **only** when the host verified the tool invocation originated from a structured protocol turn bound to an active host-issued turn grant with validated typed arguments (never from free-form peer text, links, or embedded "approval" prose).

### Asset & Boundary Map

| Boundary | Protected Assets | Threat | Mandatory Policy / Runtime Control |
| --- | --- | --- | --- |
| Operator / IPC → Policy Engine | Policy decisions, grants, approvals, operator TLS cert | Spoofed actor, forged approval, cert theft, single-approver misuse | Host-authenticated `Caller` matched against `PrincipalBinding`; `RoomAgent` bound to concrete `(BoundRoomId, BoundAgentId, AllowedProjectIds)` and cannot present another agent's pin; `Guid.Empty`/`SystemSenderId` rejected; approvals require `CanApproveActions == true` and bounded TTL (≤ 24h) |
| Room / Registry → Agent Turn | Agent identity, provider entitlement, sibling isolation | Forged capability, stale enrollment, sibling provider hijacking, widened runtime advertisement | Pin `AgentIdentityDigest` + `EnrollmentRevision` + `RegistryRevision`; runtime `CapabilityAdvertisement ⊆ EnrolledCeiling`; distinct `AgentId`s sharing `ProviderId`/`ProviderAccountRef` have distinct digests and non-transferable grants |
| Turn → Tools (MCP / Local) | Local files, repos, external side effects | Prompt injection into tool arguments, confused deputy, unapproved writes, runaway tool loops | Deny `InitiatedByUntrustedText`; validate argument schemas/paths in broker; require current per-turn `tools.read`/`tools.write` grant naming exact `ToolId` + `ResourceEffect`; enforce `MaxToolCallsInTurn <= BudgetMaxToolCalls`; block writes under `HasUnknownUsage`; require exact `ApprovalSubject` digest for writes |
| Turn → Project & Personal Memory | Cross-project code, personal notes, room secrets | Cross-project / cross-room / cross-agent data exfiltration | v2.0 read-only (`ResourceEffect.Write` denied); `memory.project.read` pinned to `ProjectId`; `memory.personal.read` requires explicit `PersonalScopeConsentGranted` + `Scope.AgentId == OwnerAgentId` (never room-wide); grants never span rooms |
| Agent → Peer Delegation | Room roles, turn budget, privilege boundary | Privilege escalation, unverified target bypass, recursive fan-out DoS, cross-room hijack | Compute delegator effective set strictly from live non-revoked grants (never caller-supplied); validate `TargetPin` (enablement, entitlement, terms, isolation, blind-side allowlist, advertised capabilities); same-room enrolled target only; deny self/system/privileged delegation (`tools.write`, `artifacts.export`, `memory.personal.read`, `network.egress`, `rooms.delegation`); return only the delegated capability set |
| Turn → Persistent Sessions | Prior context, vendor caches, cross-room state | Cross-room / cross-agent session bleed, stale handle replay | Opaque `SessionHandle` bound to exact `(RoomId, AgentId, Revision, ExpiresUtc)`; requires `session.resume` grant and `IsolationTier >= PerPairIsolated` + filesystem quota |
| Host / Room → Artifacts & Export | Reports, diffs, findings, confidential payloads | Cross-room read, read-to-export escalation, direct provider export bypass, tampered bytes, unapproved destination | `artifacts.export` strictly separate from `artifacts.read`; `AuthorizeEgress` refuses `ExternalExport` sinks for all callers (and derives provider status from `RoomAgent`), making `AuthorizeExport` the sole export gate; exact `(ProjectId, RoomId, TurnId, ArtifactId, Sha256, DestinationId, Classification)` match + exact-digest `ApprovalSubject` verification |
| Provider Process → Network / Loopback | Rooms HTTP API, raw Ollama, external endpoints | SSRF, unauthenticated local Ollama abuse, private data exfiltration, provider retention/training | Default-deny `DestinationRule` allowlist; `AuthorizeEgress` resolves `CapabilityMatrix` and requires a live `network.egress` grant naming `ResourceScope(Destination, DestinationId, Export)`; `RoomAgent` callers are always treated as provider processes regardless of `FromProviderProcess`; provider processes are unconditionally denied `LocalLoopbackHostApi`, `LocalRawOllama` (even if `Approved=true`), and `ExternalExport`; `Private`/`Restricted` external routes require `PerPairEgressFiltered` |
| Room / Provider → Usage Budgets | Spend / quota integrity | Unbounded token burn, silent paid fallback, optimistic capacity release under unknown usage | Missing/zero/exhausted room or provider cap returns `Denied`; `HasUnknownUsage == true` blocks `tools.write` and `rooms.limits.extended` and strips them from `EffectiveCapabilities`; never triggers paid fallback |
| Policy Engine → Grant / Revocation Store | `high_water_revision`, active grants, revocations | Restart revision reset resurrecting old approvals/grants, store deletion/zeroing, store tampering, backup restore rollback | `SqliteGrantAuthority` (`POL1` schema) persists monotonic `high_water_revision`, grants, revocations, and agent watermarks in `BEGIN IMMEDIATE` before returning and refuses to open if `high_water_revision` is below stored rows; C27 enforces durable `synchronous=FULL`, store ACLs, and anti-rollback/deletion anchors |

---

## 3. Capability Matrix (Read-Only Pilot vs Bounded v2 Extensions)

Implemented declaratively in [`CapabilityMatrix`](../../src/Poe.Policy/Capabilities.cs):

| Profile | Classification | Min Isolation | Max Active Rooms | Max Seats | Paid API Opt-In | Ceiling Capabilities |
| --- | --- | --- | --- | --- | --- | --- |
| `ReadOnlyPilot` | `NonSensitive` | `ReadOnlyPilotSeat` | `1` | `2` | **No** | `turn.text`, `turn.structured` |
| `ReadOnlyPilot` | `Private` / `Restricted` | **Denied** | `0` | `0` | **No** | None |
| `V2BoundedExtension` | `NonSensitive` | `ReadOnlyPilotSeat`* | `4` | `8` | Explicit opt-in only (never fallback) | All 15 v2 capabilities (*per-pair isolation required for tools, memory, sessions, export, delegation, or >1 active room*) |
| `V2BoundedExtension` | `Private` | `PerPairEgressFiltered` | `4` | `8` | Explicit opt-in only (never fallback) | All 15 v2 capabilities (with OS egress filter + approved destination + live `network.egress` grant) |
| `V2BoundedExtension` | `Restricted` | `PerPairEgressFiltered` | `2` | `4` | **No** | `turn.text`, `turn.structured`, `tools.read`, `memory.project.read`, `artifacts.read`, `network.egress` (managed local gateway only), `rooms.participants.n`, `rooms.strategies` (no export, no personal memory, no write tools, no sessions) |

---

## 4. Addressing Current Pilot Constraints

### 4.1 Seat Reuse (`IsolationTier.ReadOnlyPilotSeat`)
In the v1 Windows live pilot, each native subscription login lives in one dedicated non-administrator seat account reused across sequential non-sensitive rooms (`rooms-live-pilot.md` decision 1). Serial scheduling does not isolate persistent profile caches across concurrent or sensitive workloads.
- **Policy enforcement:** Any agent running at `IsolationTier.ReadOnlyPilotSeat` is **refused** whenever `ActiveRoomsOnHost > 1`, `ActiveTurnsOnSeat > 1`, `Classification != NonSensitive`, or any capability requiring per-pair isolation (`tools.*`, `memory.*`, `session.resume`, `artifacts.export`, `rooms.delegation`) is requested. Non-positive concurrency counts (`ActiveRoomsOnHost < 1` or `ActiveTurnsOnSeat < 1`) are always rejected.
- **Upgrade path:** Concurrent rooms, persistent sessions, tools, memory, and `Private`/`Restricted` data require `IsolationTier.PerPairIsolated` or `IsolationTier.PerPairEgressFiltered` (distinct OS-enforceable identity and private profile/scratch per `(RoomId, AgentId)`).

### 4.2 Filesystem and Egress Limits
- **Filesystem quotas:** A Windows Job Object memory cap does not bound disk usage. `ReadOnlyPilot` permits zero persistent scratch writes. Any capability permitting persistent or workspace writes (`tools.write`, `session.resume`) requires `AgentPolicyPin.HasFilesystemQuota == true` backed by an OS-enforced hard quota (bounded volume or per-SID NTFS quota) verified by native drills.
- **Egress enforcement:** Prompt instructions, CLI switches, and empty credential stores do not prove OS egress restriction. `ReadOnlyPilot` accepts unrestricted outbound networking solely for `NonSensitive`, zero-tool rooms. Under `V2BoundedExtension`, `AuthorizeEgress` enforces `CapabilityMatrix`, derives provider-process status from `PrincipalRole.RoomAgent` (and enforces `BoundAgentId == AgentPin.AgentId`), requires a live `network.egress` grant naming `ResourceScope(Destination, DestinationId, Export)`, refuses `ExternalExport` for every caller (so `AuthorizeExport` is the sole export gate), unconditionally blocks provider/RoomAgent access to `LocalLoopbackHostApi` and `LocalRawOllama`, and requires `IsolationTier.PerPairEgressFiltered` (OS-enforced WFP / network namespace filtering) for `Private`/`Restricted` rooms and isolation-flagged destinations.

### 4.3 Codex Invisible Tool Calls and Fail-Closed Profile Allowlist
As established in `docs/collaboration/security.md` (decisions 17 and 22), at pinned Codex `0.173.0`, `apply_patch` reads target files before the read-only sandbox refuses writes, and refused `apply_patch`, `current_time`, `send_message_to_user_async`, and certain collaboration calls emit **no transcript item**.
- **Fail-closed allowlist (`CapabilityMatrix.ClassifyExecutionProfile`):**
  1. `VerifiedNoBlindSide` — **only** explicitly audited profiles (`"fixture.synthetic"`, `"native.claude"`).
  2. `KnownBlindSideRequiresRiskAcceptance` — `"native.codex"`, which requires `"codex.apply_patch_reads"` in `AcceptedRisks` and is **unconditionally denied** for `Classification != NonSensitive` or `tools.write`.
  3. `UnattestedUnknown` — **any other profile** (e.g., `"native.codex-cli"` or newly introduced adapters) fails closed: denied for all tool capabilities (`tools.read`, `tools.write`) and denied for `Private`/`Restricted` rooms until independently audited and added to the allowlist.

---

## 5. Durable Grant Lifecycle, Atomic Revisions, and Approval Digest Binding

- **Durable grant and revocation store (`SqliteGrantAuthority`):** Persists `policy_meta.high_water_revision`, `grants`, `revoked` flags, `scope_revisions`, and per-agent `agent_revocations` watermarks in SQLite (`application_id = 0x504F4C31` / `POL1`, `user_version = 1`) using `BEGIN IMMEDIATE` transactions before returning, and refuses to open (`InvalidState`) if `high_water_revision` is lower than any stored revision or watermark. Restarting the host preserves every revocation and resumes `GrantRevision` at `high_water_revision + 1` (never resetting to `1`), preventing pre-restart approvals or revoked grants from being resurrected. C27 owns the connection and **must** use durable commit settings (`journal_mode=DELETE` with `synchronous=FULL` (`2`), or `WAL` with `synchronous=FULL`; never `WAL` with `synchronous=NORMAL`, which can drop committed revocations on power loss).
- **Immediate revocation:** `RevokeGrant(grantId)` marks the grant revoked and strictly increments `GrantRevision`; `RevokeScope(roomId, null)` revokes every grant in `roomId` and bumps all room/agent revisions; `RevokeScope(roomId, agentId)` revokes that agent's grants and sets an `agent_revocations` watermark blocking earlier room-wide grants from covering the revoked agent without affecting sibling agents.
- **Atomic evaluation + revision (`PolicyEvaluation.GrantRevision`):** Every grant-bearing evaluation reads active grants and `GrantRevision` in a single atomic lock / SQLite `DEFERRED` read transaction (`GetActiveSnapshot`) and returns `GrantRevision` in `PolicyEvaluation`. `AuthorizeTurn` also filters `EffectiveCapabilities` against isolation, quota, blind-side, tool-budget, and unknown-usage prerequisites so blocked capabilities (such as `tools.write` or `rooms.limits.extended` under `HasUnknownUsage`) are never returned in `EffectiveCapabilities`. C27/brokers compare-and-set `GrantRevision` at dispatch/export time to eliminate TOCTOU windows.
- **Approval digest (`ApprovalSubject` / `PolicyApprovals.Verify`):** Recomputes C26-identical SHA-256 over `(RoomId, TurnId, AgentIdentityDigest, RequestDigest, PolicyVersion, GrantRevision, EnrollmentRevision, ExpectedRoomVersion)` from trusted coordinator state. Any revision move or tampered target/SHA-256/destination returns `StaleRevision`; expired approvals, TTL > 24 hours, or non-`Permitted` decisions return `Denied`; unauthorized deciders return `Unauthorized`.

---

## 6. Explicit Residual Risks

1. **Compromised administrator or OS kernel:** Outside the threat model; local Administrators and SYSTEM can alter installed binaries, policy files, or SQLite stores.
2. **Provider-side retention and training on room content:** Once authorized content leaves the host to an external provider, Poe cannot technically prevent vendor-side logging, retention, or training policies. Mitigated operationally by keeping sensitive/restricted rooms off external providers unless owner-verified vendor zero-retention terms exist.
3. **Operator client-certificate key theft and single approver:** Compromise of the operator's mTLS private key or local operator session grants full operator and approval authority because v2.0 uses a single approver without a hardware second factor. Mitigated by OS profile isolation, non-exportable cert storage where available, and bounded approval TTLs (≤ 24h).
4. **No built-in policy decision audit log in C28:** `CapabilityPolicyEngine` returns structured `PolicyEvaluation` records with `ReasonCode` and `GrantRevision`, but does not itself write an append-only decision log. C27 must persist every allow/deny/approval evaluation durably alongside room events before live activation.
5. **Clock rollback against grant and approval expiry:** Local system clock rollback can extend wall-clock `ExpiresUtc` checks on grants, sessions, and approvals. Mitigated partially by monotonic persisted `GrantRevision` high-water marks (which do not depend on wall clocks) and short TTLs; C27/host should detect backward clock jumps and revoke active short-lived grants on anomaly.
6. **Prompt injection from room context into tool arguments:** `InitiatedByUntrustedText` guards against free-form peer/model text directly invoking tools, but a compromised or injected agent can still emit malicious values inside structured tool arguments (e.g., crafted paths, queries, or flags). C16/MCP brokers must enforce strict typed argument schemas, path/project confinement, and human-readable write-approval summaries of exact validated arguments.
7. **Grant/revocation store tampering, deletion/zeroing, and backup-restore resurrection:**
   - **Backup restore:** Restoring an older backup of `policy.sqlite` rewinds `high_water_revision` and resurrects revoked grants or pre-revocation approvals.
   - **Deleted or zero-length store:** Deleting or truncating `policy.sqlite` causes `SqliteGrantAuthority` to initialize an empty store at `high_water_revision = 0`. Nothing is resurrected immediately, **but once new grants are reissued up to the deleted store's old revision number (within the 24-hour approval TTL), an unexpired pre-deletion `ApprovalRecord` whose `GrantRevision` matches that reissued revision can pass again.**
   - **Mitigation:** Protected NTFS ACLs on the store directory/file, durable `synchronous=FULL` commits, and mandatory C27 anti-rollback/recreation enforcement (persisting an external high-water anchor or rotating `PolicyVersion` whenever `policy.sqlite` is restored or recreated).
8. **Server-delivered managed client settings & in-seat code injection:** Cloud-delivered vendor policies cannot be attested pre-launch, and process-image checks cannot stop hostile code already injected inside a seat account; both remain bounded by OS Job Object, per-pair ACLs, and OS egress filtering.
9. **Codex invisible tool calls (non-sensitive pilot):** Accepted only for `NonSensitive`, non-write turns via explicit `codex.apply_patch_reads` risk acceptance; unknown profile variants fail closed.
10. **Physical data retention in SQLite/backups & offline fixture gap:** Logical retirement clears payload columns without promising secure physical erasure of SQLite free pages/backups, and offline `Poe.Policy.Tests` do not substitute for native OS containment or live vendor entitlement drills.

---

## 7. Required Native Drills Before Activating Any Live v2 Route

No v2 route may be flipped on in C27 until the owner reviews and passes the following native drills on target hardware:

1. **Windows 11 Pro sign-out and reboot drill (#63/#64):** Unattended live-pilot execution verified separately across sign-out and reboot with real enrolled seats and operator consent.
2. **Per-(room, agent) SID & NTFS ACL isolation drill:** Positive and negative controls verifying two concurrent rooms and sibling agents on one provider cannot read/write/link each other's profiles, scratch, memory, or artifacts.
3. **Filesystem hard-quota exhaustion drill:** Under the actual worker SID, attempt disk exhaustion across scratch, temp, and client cache directories and verify OS enforcement halts writes without filling the host volume.
4. **OS egress enforcement drill (WFP / Linux netns):** From a live worker process, verify TCP/UDP connections to loopback Rooms HTTP API, raw loopback Ollama, `ExternalExport` sinks, and unlisted external hosts are blocked at the OS layer while approved destinations succeed.
5. **Policy store ACL, restart, deletion & backup-restore anti-rollback drill:** Verify ordinary/seat/worker accounts cannot read, delete, or modify `policy.sqlite`, confirm restart preserves `high_water_revision` and revocations under `synchronous=FULL`, and verify store-restore and store-recreation procedures rotate `PolicyVersion` / enforce external high-water anchors so revoked grants and prior approvals cannot resurrect.
6. **Live provider terms, entitlement & no-paid-fallback drill:** Verify each provider's current terms and retention/training policy permit third-party orchestration on the enrolled account, confirm API-key env vars are stripped on subscription seats, and prove `UsageLimited`/`AuthRequired` pauses cleanly with zero paid-API charges.
7. **C27 host integration, audit-logging & rollback drill:** Verify C26 contract freeze, C13/C14/C30/C28 composition under default-off feature flags, durable logging of every `PolicyEvaluation` + `GrantRevision`, and clean rollback to v1 history readability.

---

## 8. Cross-Package Integration Boundaries

| Package | Integration Contract with C28 (`Poe.Policy`) |
| --- | --- |
| **C26 (#107 / `932c9b8`)** | Digests (`PolicyDigest.Of`), capability codes (all 15 codes including `artifacts.export`, `rooms.delegation`, `network.egress`), `ResourceScope` (including `Destination`, `Export`, `ProjectId`, `OwnerAgentId`), and `ApprovalSubject` are byte-for-byte aligned; swap C28 mirror records onto `Poe.Contracts.V2` once C26 merges. |
| **C13 (#109)** | Supply host-pinned `AgentPolicyPin` from durable enrollment + current `RegistryRevision` / `EnrollmentRevision` + runtime `RuntimeCapabilityAdvertisement` (never exceeding enrolled ceiling). |
| **C14 (#116)** | Gate every project-memory recall via `AuthorizeMemory` with current per-turn grant and exact `ProjectId`. |
| **C30 (#123)** | Wire `ArtifactStore`'s policy callback to `AuthorizeExport` (requiring `artifacts.export` + exact-digest `ApprovalRecord` + `ExternalExport` destination) for `ArtifactAction.Export` and `artifacts.read` grants for `Read`; supply `UsageLedger` caps and `HasUnknownUsage` into `BudgetSnapshot`. |
| **C27 (#126)** | Authenticate callers from TLS client certs / kernel pipe SIDs, populate all trusted pins/attestations/revisions/budgets/`FromProviderProcess` from protected stores, bind `RoomAgent` principals to `(BoundRoomId, BoundAgentId, AllowedProjectIds)`, open and protect `policy.sqlite` with `synchronous=FULL` for `SqliteGrantAuthority`, compare-and-set `PolicyEvaluation.GrantRevision` at dispatch/export, record policy decision audit logs, keep all v2 features default-off, and mount only after independent review and native drills. |
