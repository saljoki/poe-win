# Personal Knowledge Scope and Memory Management (C29)

This document describes the C29 personal memory architecture, threat boundaries, and integration points for Poe for Windows (`#117`).

## 1. Design Principles & Boundaries

- **Disabled by default:** Both `PersonalMemoryFeatureOptions.Default` (`src/Poe.Memory.Personal`) and `MemoryFeatureOptions.Default` (`src/Poe.Collaboration.Web/Features/Memory`) default to `Enabled = false`. When disabled, `PersonalMemoryStore` touches no files on disk, all store operations and `/api/v1/collaboration/memory/**` endpoints fail closed (`Denied` / HTTP `403`, `memory.feature_disabled`), and C24 keeps `#surface-memory-mount` unmounted and hidden.
- **No competing project store (C14 reuse):** C14 (`Poe.Memory.ProjectMemory`, SQLite `application_id = PME1`) remains the sole authority for project-scoped memory. C29 adds a dedicated, physically separate personal store (`Poe.Memory.Personal.PersonalMemoryStore`, SQLite `application_id = PMP1`) and composes both through `ScopedMemoryCoordinator`.
- **Zero personal-to-project bleed:**
  - `PersonalStorageGuard.RequireSeparateDirectories` refuses relative paths, identical/nested personal and project directories, and symlinked directory aliasing on either side.
  - `PersonalMemoryStore` refuses opening a C14 `PME1` database and vice versa.
  - `ScopedMemoryCoordinator.SearchScope(KnowledgeScope.Project, ...)` and `RecallProjectContext(...)` query exclusively C14 `ProjectMemory` and never access personal storage.
  - `ScopedMemoryCoordinator.SharePersonalNoteToProject(...)` fails closed (`Denied`); personal notes are never automatically promoted or shared to work projects.
- **No implicit connected-account ingestion:**
  - `PersonalProvenance` allowlists only `OperatorDirect`, `ApprovedRoomExcerpt`, and `ApprovedDecision` with `ExplicitOperatorApproval == true` and `ApprovedByOperatorId == caller.ActorId`.
  - Any non-empty `ExternalAccountSource` or call to `IngestFromConnectedAccount(...)` fails closed (`Denied`).

## 2. Four-Gate Personal Recall Authorization

Agent recall (`PersonalMemoryStore.RecallForAgent`) enforces four independent fail-closed gates:

1. **Feature gate:** `PersonalMemoryFeatureOptions.Enabled == true`.
2. **Persisted operator consent:** Stored per operator in SQLite `consent` table (default `Granted = false`). `RevokeConsent` atomically revokes all active provider disclosures in the same transaction so re-granting consent never silently restores prior provider permissions, while preserving the owner's ability to inspect, export, and permanently delete their own stored notes.
3. **Provider-specific disclosure policy & note disclosure mode:**
   - Notes default to `PersonalDisclosureMode.LocalOnly` (never disclosed to any provider/agent).
   - Notes opted into `ApprovedProvidersOnly` are disclosed only to providers explicitly allowed in `provider_disclosures` (default-deny), within `MaxClassification`, `AllowedKinds`, `ExpiresUtcDay > today`, and optional per-note `AllowedProviderIds`.
   - `RevokeProviderDisclosure` and `RevokeAllProviderDisclosures` immediately revoke disclosure with monotonic revision increments.
4. **C28 Policy enforcement (`IPolicyEngine.AuthorizeMemory`):**
   - Evaluates `ResourceKind.MemoryPersonal` (`ResourceEffect.Read`) with authoritative persisted `PersonalScopeConsentGranted`, requiring `V2BoundedExtension` (never `ReadOnlyPilot`), non-`Restricted` classification, valid pinned agent identity digest, and a live `memory.personal.read` grant bound to `(RoomId, TurnId, AgentId)` and `OwnerAgentId == AgentPin.AgentId`.

Recalled packets (`PersonalRecallPacket`) enforce strict post-loop byte budgets (`<= BudgetBytes <= RoomLimits.Pilot.ContextBytes`), mark every snippet `Trust = "untrusted"`, and **withhold unresolved conflicting notes** (`WithheldConflictingCount`) so contradictory instructions never leak to agents.

## 3. Lifecycle, Conflicts, Credentials, Export & Delete

- **Conflicting notes:** Active non-superseded notes sharing a canonical `TopicKey` are automatically flagged `ConflictState.Conflicting` with `ConflictingNoteIds`. `ResolveConflict` resolves conflicts atomically inside a single SQLite transaction, verifying exact optimistic `expectedVersion` checks on both the winning note and every superseded note, rejecting partial multi-way resolutions (verifying exactly one active retained note remains on the topic key), and supporting idempotency keys.
- **Optimistic concurrency & tombstones:** Updates and deletes require `expectedVersion >= 1`. `DeleteNote` and `Expire()` record permanent tombstones in `retired` so deleted/expired note IDs cannot be resurrected.
- **Credential screening:** Title, body, topic key, and conflict resolution text are screened fail-closed for secret/token/private-key formats on write AND re-screened defense-in-depth across all note fields (`Title`, `Body`, `TopicKey`, `ResolutionReason`) on inspect, search, export, and recall.
- **Local storage hardening:** `PersonalStorageGuard.ClaimPrivateDirectory` enforces absolute fixed paths, refuses symlinks/reparse points (including dangling symlinks and symlinked ancestors) on the directory chain and SQLite sidecars, enforces owner-only Unix modes / protected Windows ACLs, and holds an exclusive `.lock` lease.

## 4. Web API & UI Mount (`src/Poe.Collaboration.Web/Features/Memory/**`)

- **Endpoints (`MemoryEndpoints.MapMemoryFeature`):** Mounted under `/api/v1/collaboration/memory/**` with loopback-only peer/Host/Scheme validation, authenticated non-system operator checks, `Origin` + `X-Poe-Operator: 1` CSRF protection on all `POST`/`PUT`/`DELETE` routes, `X-Poe-Confirm-Delete: 1` confirmation header on `DELETE`, streaming 64 KiB body cap (including chunked bodies), duplicate query/JSON property rejection, unknown property rejection, `schemaVersion: 1` envelope validation, and strict CSP/nosniff/no-store/DENY headers.
- **UI component (`memory-ui.mjs`):** Pure DOM (`createElement` / `textContent` / `replaceChildren` only; zero HTML string parsing, zero inline scripts/handlers, zero external URLs). Integrates with C24's `registerMemoryFeature(createMemoryFeature())` inside `#surface-memory-mount`, synchronously clears list/export state on scope switch with generation tokens and per-refresh `AbortController` to prevent async cross-scope bleed, verifies all conflicting siblings before resolving, preserves one idempotency key per unresolved ambiguous POST mutation (`MemoryMutationTracker`), preserves form focus and unsaved edits across unchanged refreshes, and cleans up cleanly on `unmount()`.

## 5. Integration Requirements for C27 Host Composition

To wire C29 into the V2 host (when explicitly opted in by the owner):

1. Provision a private personal memory directory separate from the C14 project memory directory (`PersonalStorageGuard.RequireSeparateDirectories`).
2. Construct `PersonalMemoryStore.OpenPrivateDirectory(...)` and `ScopedMemoryCoordinator` with `PersonalMemoryFeatureOptions(Enabled: false)` by default, enabling only when explicit operator opt-in is configured.
3. Implement `IMemoryManagementService` bridging `ScopedMemoryCoordinator` + `PersonalMemoryStore` and register `app.MapMemoryFeature(origin, service, authenticate, options)`.
4. Serve `memory-ui.mjs` from the loopback origin under the same strict CSP and register it via `registerMemoryFeature(createMemoryFeature())` when the memory surface is enabled.

## 6. Limitations

- Offline verification uses local SQLite and loopback HTTP/Chromium fixtures; live provider enrollment and host composition remain gated on C27 and owner approval.
- Windows ACL verification in `PersonalStorageGuard` requires running on a Windows machine; Linux CI validates Unix `0700` mode and symlink/dangling-symlink refusal.
