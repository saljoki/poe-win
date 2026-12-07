# Poe v2 Threat Model and Capability Policy Specification (C28)

**Package:** C28 (#108) | **Parent:** #106 / #32 | **Status:** Offline policy engine and fixture suite ready for independent review; live routes remain disabled until C27 composition, independent review, and native Windows/Linux drills pass.

This specification extends — and never relaxes — the v1 Rooms threat model ([`docs/collaboration/security.md`](../collaboration/security.md)) and live-pilot specification ([`docs/specs/rooms-live-pilot.md`](rooms-live-pilot.md)) to cover general-purpose multi-provider Poe 2.0 collaboration.

---

## 1. Security Invariants and Zero-Relaxation Guarantee

1. **Fail closed everywhere.** Missing configuration, unauthenticated callers, absent/zero budget caps, expired or revoked grants, stale revisions, unverified provider terms, unsupported isolation, or unknown destinations always return `Denied`, `Unauthorized`, `StaleRevision`, or `UnsupportedCapability`.
2. **Read-only pilot isolation stays untouched.** `PolicyProfile.ReadOnlyPilot` and `PilotCompatibilityPolicy` preserve every guard of the existing v1 `PilotPolicy` (`NonSensitive` `Roundtable` only, max 1 active room, max 2 participants, `StructuredResponse` only, zero tools/memory/sessions/delegation/export/paid-fallback).
3. **Three-layer capability separation (aligned with C26 #107).** Effective turn capabilities are strictly the intersection:
   $$\text{Effective} = \text{Configured (C27)} \cap \text{Advertised (Adapter/Broker)} \cap \text{LiveNonRevokedGrants (C28)} \cap \text{MatrixCeiling}$$
   No layer is ever inferred from another. Host feature configuration never grants authority; component advertisements never authorize actions; policy grants never enable unconfigured features or unsupported adapters.
4. **No automatic paid fallback.** Exhausted subscription quotas, `UsageLimited`, `AuthRequired`, or exhausted room/provider token budgets pause or deny work; automatic fallback from a subscription route to a paid API is unconditionally `Denied` (`policy.paid_fallback_denied`). Explicit paid API use (`BillingMode.ExplicitPaidApi`) is permitted only in non-pilot, non-`Restricted` profiles with explicit operator opt-in and verified terms/entitlement.
5. **No live routes enabled by this package.** `src/Poe.Policy` is a pure offline library consumed through fixtures. C27 mounts it only after independent review and owner approval.

---

## 2. Assets and Trust Boundaries

### Trusted Computing Base (TCB)
- OS kernel (Windows 11 Pro x64 NTFS / future hardened Linux runtime), SYSTEM, local Administrators, installed versioned coordinator (`PoeWin.exe`), protected policy/grant/approval/ledger/artifact stores, and the authenticated operator.

### Untrusted Inputs and Principals
- Provider processes and CLIs, LLM outputs, peer room messages, repository/workspace files, MCP tool outputs, artifact payloads before SHA-256 verification, browser/HTTP payloads, IPC frames before peer-SID kernel authentication, and model-proposed routing/approval text.

### Asset & Boundary Map

| Boundary | Protected Assets | Threat | Mandatory Policy / Runtime Control |
| --- | --- | --- | --- |
| Operator / IPC → Policy Engine | Policy decisions, grants, approvals | Spoofed actor, forged approval, confused deputy | Host-authenticated `Caller` matched against `PrincipalBinding`; `Guid.Empty` and `SystemSenderId` rejected; approvals require `CanApproveActions == true` |
| Room / Registry → Agent Turn | Agent identity, provider entitlement, sibling isolation | Forged capability, stale enrollment, sibling provider hijacking | Pin `AgentIdentityDigest` + `EnrollmentRevision` + `RegistryRevision`; distinct `AgentId`s sharing `ProviderId`/`ProviderAccountRef` get distinct digests and non-transferable grants |
| Turn → Tools (MCP / Local) | Local files, repos, external side effects | Prompt injection / confused deputy, unapproved writes, runaway tool loops | Deny `InitiatedByUntrustedText`; require current per-turn `tools.read`/`tools.write` grant naming exact `ToolId` + `ResourceEffect`; enforce `MaxToolCallsInTurn`; require exact `ApprovalSubject` digest for writes |
| Turn → Project & Personal Memory | Cross-project code, personal notes, room secrets | Cross-project / cross-room / cross-agent data exfiltration | v2.0 read-only (`ResourceEffect.Write` denied); `memory.project.read` pinned to `ProjectId`; `memory.personal.read` requires explicit `PersonalScopeConsentGranted` + matching `OwnerAgentId`; grants never span rooms |
| Agent → Peer Delegation | Room roles, turn budget, privilege boundary | Privilege escalation, recursive fan-out DoS, cross-room hijack | Same-room enrolled target only; deny self/system delegation; enforce `MaxDepth` & `MaxFanOut`; delegated capabilities must be a subset of delegator's effective set and can never include `tools.write`, `artifacts.export`, or `memory.personal.read` |
| Turn → Persistent Sessions | Prior context, vendor caches, cross-room state | Cross-room / cross-agent session bleed, stale handle replay | Opaque `SessionHandle` bound to exact `(RoomId, AgentId, Revision, ExpiresUtc)`; requires `session.resume` grant and `IsolationTier >= PerPairIsolated` + filesystem quota |
| Host / Room → Artifacts & Export | Reports, diffs, findings, confidential payloads | Cross-room read, read-to-export escalation, tampered bytes, unapproved destination | `artifacts.export` strictly separate from `artifacts.read`; exact `(ProjectId, RoomId, TurnId, ArtifactId, Sha256, DestinationId, Classification)` match; exact-digest `ApprovalSubject` verification; destination validated as `DestinationKind.ExternalExport` |
| Provider Process → Network / Loopback | Rooms HTTP API, raw Ollama, external endpoints | SSRF, unauthenticated local Ollama abuse, private data exfiltration | Default-deny `DestinationRule` allowlist; provider processes unconditionally denied `LocalLoopbackHostApi` and `LocalRawOllama`; `Private`/`Restricted` external routes require `PerPairEgressFiltered` |
| Room / Provider → Usage Budgets | Spend / quota integrity | Unbounded token burn, silent paid fallback | Missing/zero/exhausted room or provider cap returns `Denied`; unknown usage never loosens limits; never triggers paid fallback |

---

## 3. Capability Matrix (Read-Only Pilot vs Bounded v2 Extensions)

Implemented declaratively in [`CapabilityMatrix`](../../src/Poe.Policy/Capabilities.cs):

| Profile | Classification | Min Isolation | Max Active Rooms | Max Seats | Paid API Opt-In | Ceiling Capabilities |
| --- | --- | --- | --- | --- | --- | --- |
| `ReadOnlyPilot` | `NonSensitive` | `ReadOnlyPilotSeat` | `1` | `2` | **No** | `turn.text`, `turn.structured` |
| `ReadOnlyPilot` | `Private` / `Restricted` | **Denied** | `0` | `0` | **No** | None |
| `V2BoundedExtension` | `NonSensitive` | `ReadOnlyPilotSeat`* | `4` | `8` | Explicit opt-in only (never fallback) | All v2 capabilities (*per-pair isolation required for tools, memory, sessions, export, delegation, or >1 active room*) |
| `V2BoundedExtension` | `Private` | `PerPairEgressFiltered` | `4` | `8` | Explicit opt-in only (never fallback) | All v2 capabilities (with OS egress filter + approved destination) |
| `V2BoundedExtension` | `Restricted` | `PerPairEgressFiltered` | `2` | `4` | **No** | `turn.text`, `turn.structured`, `tools.read`, `memory.project.read`, `artifacts.read`, `rooms.participants.n`, `rooms.strategies` (no export, no personal memory, no write tools, no sessions) |

---

## 4. Addressing Current Pilot Constraints

### 4.1 Seat Reuse (`IsolationTier.ReadOnlyPilotSeat`)
In the v1 Windows live pilot, each native subscription login lives in one dedicated non-administrator seat account reused across sequential non-sensitive rooms (`rooms-live-pilot.md` decision 1). Serial scheduling does not isolate persistent profile caches across concurrent or sensitive workloads.
- **Policy enforcement:** Any agent running at `IsolationTier.ReadOnlyPilotSeat` is **refused** whenever `ActiveRoomsOnHost > 1`, `ActiveTurnsOnSeat > 1`, `Classification != NonSensitive`, or any capability requiring per-pair isolation (`tools.*`, `memory.*`, `session.resume`, `artifacts.export`, `rooms.delegation`) is requested.
- **Upgrade path:** Concurrent rooms, persistent sessions, tools, memory, and `Private`/`Restricted` data require `IsolationTier.PerPairIsolated` or `IsolationTier.PerPairEgressFiltered` (distinct OS-enforceable identity and private profile/scratch per `(RoomId, AgentId)`).

### 4.2 Filesystem and Egress Limits
- **Filesystem quotas:** A Windows Job Object memory cap does not bound disk usage. `ReadOnlyPilot` permits zero persistent scratch writes. Any capability permitting persistent or workspace writes (`tools.write`, `session.resume`) requires `AgentPolicyPin.HasFilesystemQuota == true` backed by an OS-enforced hard quota (bounded volume or per-SID NTFS quota) verified by native drills.
- **Egress enforcement:** Prompt instructions, CLI switches, and empty credential stores do not prove OS egress restriction. `ReadOnlyPilot` accepts unrestricted outbound networking solely for `NonSensitive`, zero-tool rooms. `Private` and `Restricted` rooms, and any destination flagged `RequiresEgressIsolation`, require `IsolationTier.PerPairEgressFiltered` (OS-enforced WFP / network namespace filtering) and unconditionally block provider access to `LocalLoopbackHostApi` and `LocalRawOllama`.

### 4.3 Codex Invisible Tool Calls (`native.codex`)
As established in `docs/collaboration/security.md` (decisions 17 and 22), at pinned Codex `0.173.0`:
- `apply_patch` reads target files before the read-only sandbox refuses writes, returning failure text to the model.
- Refused `apply_patch`, `current_time`, `send_message_to_user_async`, and certain collaboration calls emit **no transcript item**, making them invisible to post-turn transcript screening.
- **Policy enforcement:** `CapabilityPolicyEngine` checks `CapabilityMatrix.HasKnownInvisibleToolBlindSide(executionProfile)`:
  1. `native.codex` is refused unless `AcceptedRisks` contains `"codex.apply_patch_reads"`.
  2. `native.codex` is **unconditionally denied** for `Private`/`Restricted` rooms and for `tools.write` until an upstream client version with verifiable tool suppression and complete transcript attestation is pinned and re-audited.

---

## 5. Grant Lifecycle, Revocation, and Approval Digest Binding

- **Current per-turn grants (`IGrantAuthority`):** Grants are scoped to `GrantScope(RoomId, TurnId?, AgentId?)`, never span rooms, never cover sibling agents on the same provider when agent-scoped, carry explicit UTC `ExpiresUtc`, and match `ActivePolicyVersion`.
- **Immediate revocation:** `RevokeGrant(grantId)` and `RevokeScope(roomId, agentId?)` take effect immediately and monotonically increment the scope's `GrantRevision`. `RevokeScope(roomId, agentId)` also sets a per-agent revocation watermark so earlier room-wide grants can no longer cover the revoked agent without disrupting unaffected siblings.
- **Approval digest (`ApprovalSubject` / `PolicyApprovals.Verify`):** Aligned with C26 (`Approvals.cs`), approvals for write tools and artifact exports are verified by recomputing the SHA-256 subject digest from trusted coordinator state:
  `(RoomId, TurnId, AgentIdentityDigest, RequestDigest, PolicyVersion, GrantRevision, EnrollmentRevision, ExpectedRoomVersion)`.
  - Any revision movement (including grant revocation followed by re-issuance, enrollment update, policy bump, or room version advance) or tampered target/destination/SHA-256 returns `PolicyOutcome.StaleRevision`.
  - Expired approvals (`ExpiresUtc <= now`) or non-`Permitted` decisions return `PolicyOutcome.Denied`.
  - Approvals signed by a principal other than the trusted `ApproverActorId` return `PolicyOutcome.Unauthorized`.

---

## 6. Explicit Residual Risks

1. **Compromised administrator or OS kernel:** Outside the threat model; local Administrators and SYSTEM can alter installed binaries, policy files, or SQLite stores.
2. **Server-delivered managed client settings:** Vendor cloud-managed hooks/policies (e.g., Anthropic remote settings, Codex cloud requirements) cannot be attested locally before process launch; if executed, they remain bounded by the OS seat/pair Job Object and egress filter.
3. **In-seat code injection / PID reuse:** Process-image attestation proves the connecting worker's image path at check time, not immunity against already-running hostile code inside the same seat account.
4. **Codex invisible tool calls (non-sensitive pilot):** Accepted only for `NonSensitive`, read-only pilot turns via explicit `codex.apply_patch_reads` risk acceptance; mitigated for broader workloads by denying `native.codex` on `Private`/`Restricted` rooms and write tools.
5. **Physical data retention in SQLite/backups:** Logical artifact retirement and expiry clear SQLite payload columns (`content = NULL`), but free pages, WAL frames, and host backups have separate physical retention lifecycles owned by C27/operator operations.
6. **Offline fixture gap:** Passing `Poe.Policy.Tests` proves policy decision logic and fail-closed invariants against deterministic doubles; it does **not** prove OS containment, vendor entitlement, or real-client compliance.

---

## 7. Required Native Drills Before Activating Any Live v2 Route

No v2 route may be flipped on in C27 until the owner reviews and passes the following native drills on target hardware:

1. **Windows 11 Pro sign-out and reboot drill (#63/#64):** Unattended live-pilot execution verified separately across sign-out and reboot with real enrolled seats and operator consent.
2. **Per-(room, agent) SID & NTFS ACL isolation drill:** Positive and negative controls verifying two concurrent rooms and sibling agents on one provider cannot read/write/link each other's profiles, scratch, memory, or artifacts.
3. **Filesystem hard-quota exhaustion drill:** Under the actual worker SID, attempt disk exhaustion across scratch, temp, and client cache directories and verify OS enforcement halts writes without filling the host volume.
4. **OS egress enforcement drill (WFP / Linux netns):** From a live worker process, verify TCP/UDP connections to loopback Rooms HTTP API, raw loopback Ollama, and unlisted external hosts are blocked at the OS layer while approved destinations succeed.
5. **Live provider terms, entitlement & no-paid-fallback drill:** Verify each provider's current terms permit third-party orchestration on the enrolled account, confirm API-key env vars are stripped on subscription seats, and prove `UsageLimited`/`AuthRequired` pauses cleanly with zero paid-API charges.
6. **C27 host integration & rollback drill:** Verify C26 contract freeze, C13/C14/C30/C28 composition under default-off feature flags, and clean rollback to v1 history readability.

---

## 8. Cross-Package Integration Boundaries

| Package | Integration Contract with C28 (`Poe.Policy`) |
| --- | --- |
| **C26 (#107)** | Replace C28 mirror records (`GrantScope`, `ResourceScope`, `ApprovalSubject`, `PolicyCapabilities`) with direct `Poe.Contracts.V2` types once C26 freezes and merges; align `artifacts.export` capability code. |
| **C13 (#109)** | Supply pinned `AgentPolicyPin` from durable enrollment + current `RegistryRevision` / `EnrollmentRevision`; keep advertised capabilities separate from grants. |
| **C14 (#116)** | Gate every project-memory recall via `AuthorizeMemory` with current per-turn grant and exact `ProjectId`. |
| **C30 (#123)** | Wire `ArtifactStore`'s policy callback to `AuthorizeExport` (requiring `artifacts.export` + exact-digest `ApprovalRecord`) for `ArtifactAction.Export` and `artifacts.read` grants for `Read`; supply `UsageLedger` caps into `BudgetSnapshot`. |
| **C27 (#126)** | Authenticate callers from TLS client certs / kernel pipe SIDs, own `HostConfiguration`, keep all v2 features default-off, construct `CapabilityPolicyEngine`, and mount only after independent review and native drills. |
