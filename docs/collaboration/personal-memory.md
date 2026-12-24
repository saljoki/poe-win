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
- **Optimistic concurrency, secure wipe & tombstones:** Updates and deletes require `expectedVersion >= 1`. Every open enforces `PRAGMA secure_delete=ON`, `PRAGMA synchronous=EXTRA`, `PRAGMA foreign_keys=ON`, `PRAGMA journal_mode=DELETE` (file-backed) and `PRAGMA temp_store=MEMORY` with explicit read-back checks, and enables FTS5 `secure-delete=1` on `personal_words`. That overwrites the rows that are freed, but not every copy: SQLite can leave an older one when it moves rows between pages, and the search index can keep a deleted word to mark where one of its pages begins. So `DeleteNote`, `Expire()`, `UpdateNote` and `ResolveConflict` also record in their own transaction that a wipe is owed (`wipe_owed`), and then rebuild the index and `VACUUM` the file. The cost grows with the notes that are left: one Linux run took about a second with 1,000 notes of 3,000 characters. While another program is reading the file, the change itself is refused and the note stays as it was. If the change is made but the wipe after it is refused, `ForgottenTextErased` is false, and the next such change, `Expire()` or open tries again. Nothing is rewritten when no text was removed. `DeleteNote` and `Expire()` record tombstones in `retired` so deleted/expired note IDs cannot be reused within the live store.
- **Backup-restore anti-rollback limit:** Tombstones, consent state, and provider disclosure rules are stored inside the single local `personal-memory.sqlite` file without an external generation anchor. Restoring an older copy of `personal-memory.sqlite` from raw file backups would restore previously deleted notes, granted consent, and provider disclosure rules. See **Operator Decisions** below for the required mitigation before live opt-in.
- **Provenance & idempotency notes:** For `ApprovedRoomExcerpt` and `ApprovedDecision` notes, `SourceRoomId` and `SourceMessageId` are caller-asserted by the host adapter and not cross-checked against room transcripts inside `PersonalMemoryStore`. The Rooms host has no such check yet, so it accepts only `OperatorDirect` and refuses the other two with 403. `idempotency_receipts` retains `(note_id, request_digest)` for `CreateNote` and `ResolveConflict` for as long as that text is stored. Updating, resolving, deleting or expiring the note removes them in the same transaction, because a digest lets a reader of the file confirm a guess at the text; a later retry then gets a conflict. The digest leaves out the approval time, which the host sets on arrival, so a retried `CreateNote` returns the first note; web consent and disclosure DTO `idempotencyKey` fields are validated at the HTTP boundary and are not deduplicated by `PersonalMemoryStore`.
- **Credential screening:** Title, body, topic key, and conflict resolution text are screened fail-closed for secret/token/private-key/password/Bearer formats (including zero-width-space stripping) on write AND re-screened defense-in-depth across all note fields (`Title`, `Body`, `TopicKey`, `ResolutionReason`) on inspect, search, export, and recall.
- **Local storage hardening:** `PersonalStorageGuard.ClaimPrivateDirectory` enforces absolute fixed paths, refuses symlinks/reparse points (including dangling symlinks and symlinked ancestors) on the directory chain and SQLite sidecars, enforces owner-only Unix modes / protected Windows ACLs, and holds an exclusive `.lock` lease.

## 4. Web API & UI Mount (`src/Poe.Collaboration.Web/Features/Memory/**`)

- **Endpoints (`MemoryEndpoints.MapMemoryFeature`):** Mounted under `/api/v1/collaboration/memory/**` with loopback-only peer/Host/Scheme validation, authenticated non-system operator checks, `Origin` + `X-Poe-Operator: 1` CSRF protection on all `POST`/`PUT`/`DELETE` routes, `X-Poe-Confirm-Delete: 1` confirmation header on `DELETE`, streaming 64 KiB body cap (including chunked bodies), duplicate query/JSON property rejection, unknown property rejection, `schemaVersion: 1` envelope validation, and strict CSP/nosniff/no-store/DENY headers.
- **UI component (`memory-ui.mjs`):** Pure DOM (`createElement` / `textContent` / `replaceChildren` only; zero HTML string parsing, zero inline scripts/handlers, zero external URLs). Integrates with C24's `registerMemoryFeature(createMemoryFeature())` inside `#surface-memory-mount`, synchronously clears list/export state on scope switch with generation tokens and per-refresh `AbortController` to prevent async cross-scope bleed, verifies all conflicting siblings before resolving, preserves one idempotency key per unresolved ambiguous POST mutation (`MemoryMutationTracker`), preserves form focus and unsaved edits across unchanged refreshes, and cleans up cleanly on `unmount()`. Each workspace refresh also re-reads the state and the list while the page is visible, so a note deleted or expired elsewhere leaves it within seconds. A shown export is compared with a new one at each refresh and cleared when it is out of date. If the workspace cannot be reached, the page is hidden and an unsaved note is kept. An answer of 401 or 403, or a disabled feature, ends the page. The Rooms host refuses a wrong certificate in the TLS handshake, before it can answer, so the page cannot tell that from a lost connection: the notes are hidden, but stay in the page's memory until the tab is closed or reloaded.

## 5. On the Rooms Host

The Rooms host mounts personal memory for the synthetic room behind the `PersonalMemory` flag, which is off by default (`#126`). [Release and rollback](release.md#keep-personal-notes-on-the-synthetic-host) has the operator's steps. Without the flag the host creates no folder, opens no store, maps no memory route and serves the page unchanged.

- **Storage (`RoomsMemory`):** `PersonalMemoryStore.OpenPrivateDirectory(...)` on a private `personal-memory` folder beside the room data. `PersonalStorageGuard.RequireSeparateDirectories` checks it against both project memory folders. A second host on the same folder is refused. A call waits at most five seconds for a file that another program uses, and then fails without changing anything. Once the host is stopping, calls that still wait for their turn are refused at once, so a locked file cannot use up the time that the stop needs to pause the rooms.
- **API (`PersonalMemoryService`):** the production `IMemoryManagementService` over `PersonalMemoryStore`. It accepts only the exact names and `yyyy-MM-dd` days of the API. The host has no `ProjectMemory`, so the state lists only the personal scope, the project scope is refused, and `ScopedMemoryCoordinator` is not used.
- **Page:** the host serves `memory-ui.mjs` and a small `register.mjs` under the page's own CSP. The Project tab appears only when the host lists that scope. Notes that lost a conflict stay in the list, marked, so the operator can delete them.
- **Expiry:** `Expire()` runs at startup and then hourly. It also pays a wipe that an earlier change still owes. A failure of either is logged as event 5130. While text is not erased, `/state` answers `forgottenTextErased: false` and the page says so. That includes the wait before a normal sweep: a note is hidden at 00:00 UTC on its retention day and stays in the file for up to an hour, whoever owns it. The page says that a note is permanently deleted only when `/state`, read after the delete, says that the text is erased.

**No agent recall.** The host never calls `RecallForAgent`, and no turn receives a note. Recall still needs:

1. a live C28 `memory.personal.read` grant for the turn that asks;
2. a provider that the operator has allowed, matched to the identity of the real seat;
3. the owner's decision on backups and rollback in section 6.

CI runs the endpoint checks and `memory-ui.test.mjs`. `memory-browser.mjs` needs a browser and is run by hand.

## 6. Operator Decisions & Limitations

- **Backup exclusion / rollback protection (Operator decision required before live opt-in):** Because `personal-memory.sqlite` stores notes, tombstones, consent, and provider disclosure rules in one file, operators MUST exclude the personal memory directory from automated raw file backups (or rotate/purge backup copies upon deletion/revocation), or wait for a C27 external high-water generation/lineage anchor (analogous to C14's separate control store) before enabling live personal memory.
- **Offline scope:** Offline verification uses local SQLite and loopback HTTP/Chromium fixtures. The host mounts personal memory for the synthetic room only; live provider enrollment and agent recall remain gated on owner approval.
- **Platform coverage:** Windows CI exercises protected-ACL accept and inherited/foreign-ACE refusal in `PersonalStorageGuard`; Linux CI validates Unix `0700` mode, symlink/dangling-symlink sidecar refusal, and sidecar directory refusal.
