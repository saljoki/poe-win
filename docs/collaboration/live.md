# Unified Interactive Sessions Beyond Claude (C25)

This document describes the C25 provider-independent interactive session manager (`src/Poe.Live`) for Poe for Windows (`#121`).

## 1. Architecture & Legacy Isolation

- **Separate component (`Poe.Live`):** C25 introduces a standalone `Poe.Live` assembly that manages provider-independent interactive sessions across supported official interfaces (`InteractiveProtocolKind`: `SyntheticFixture`, `ClaudeRemoteControl`, `CodexAppServer`, `ApprovedAgentProtocol`).
- **Legacy `LiveLane` unchanged:** `src/PoeWin/LiveLane.cs` and existing live accounts remain completely untouched until reviewed C27 integration. `LiveInventorySnapshot.LegacyLiveLaneIsolated` explicitly reports this separation.
- **Disabled by default:** `LiveFeatureOptions.Default` sets `Enabled = false` and `AllowRealOfficialInterfaces = false`. When disabled, all lifecycle mutations fail closed with `ContractException(ErrorCode.Denied)` without invoking any adapter.

## 2. Security & Policy Boundaries

- **Official interfaces only:** Browser scraping, cookie replay, and unauthenticated or public listeners are strictly forbidden. `InteractiveSessionManager` accepts only `LocalStdio` or `LoopbackAuthenticated` endpoints; if an adapter reports `PublicListener` or `UnauthenticatedListener`, the session is immediately stopped/cleaned up and launch/reconnect fails closed (`Denied`).
- **Operator authorization & digest-bound approval:**
  - All inventory and lifecycle calls require an authenticated non-system operator `Caller`.
  - Sessions are strictly owner-scoped (`OwnerOperatorId == caller.ActorId`); cross-operator inspect, probe, reconnect, stop, or reconcile attempts fail closed (`Denied`).
  - Launches require a single-use, non-expired, non-future-dated `InteractiveSessionApproval` whose SHA-256 `BindingDigest` matches the exact `(Protocol, ProviderId, ProviderAccountRef, AgentId, RoomId, ProjectId, ExecutionProfile, NormalizedWorkspacePath)` tuple. Because `InteractiveSessionApproval.Create` only records caller intent and verifies `ApproverActorId == Caller.ActorId`, C24/C27 hosts MUST mint approvals from a distinct operator confirmation step rather than automatically.
- **C28 Policy & identity enforcement (`IPolicyEngine.AuthorizeSession`):**
  - Both `LaunchAsync` and `ReconnectAsync` verify exact `InteractiveSessionBinding`-vs-`AgentPolicyPin` identity (`AgentId`, `ProviderId`, `ExecutionProfile`, and non-null pinned `ProviderAccountRef`), enforce `BillingMode.ExplicitPaidApi` opt-in (`PaidApiExplicitOptIn == true`), and evaluate C28 `AuthorizeSession` with `binding.AgentId`, pinned identity digest, enrollment revision, policy version, classification, and live `session.resume` grant.
  - `ReadOnlyPilot`, `Restricted` classification, stale policy versions (`StaleRevision`), missing/revoked grants, and unverified provider terms/entitlement/isolation fail closed.
- **Real official provider gate (protocol-enforced):** Every protocol other than `InteractiveProtocolKind.SyntheticFixture` (as well as any adapter reporting `IsRealProvider == true`) requires `AllowRealOfficialInterfaces == true` (contradictory `Enabled == false && AllowRealOfficialInterfaces == true` is rejected), `SupportsOfficialInteractiveSession == true`, non-`Fixture` billing, `Terms == TermsAttestation.Permitted`, `Entitlement == Entitlement.Permitted`, and `Isolation >= IsolationTier.PerPairIsolated` on both launch and reconnect—regardless of what `adapter.IsRealProvider` claims. Unenrolled stubs (`UnenrolledOfficialAdapter`) fail closed until real provider support and owner enrollment are verified.
- **No credential/account/workspace sharing:** Workspace paths reject UNC (`\\`/`//`), Win32 device prefixes, filesystem roots, trailing spaces/dots, dangling symlinks, and symlink cycles (>32 hops), and iteratively canonicalize every path component (including chained relative/absolute symlinks). While a session holds resources (`Launching`, `Running`, `Reconnecting`, `Stopping`, or `Unknown`), no other session may bind the same `(ProviderId, ProviderAccountRef)` (case-insensitive), `AgentId`, or overlapping/nested canonical workspace path, and total reserved sessions are bounded by `MaxConcurrentSessions` (default `4`, max `16`).
- **Bounded adapter calls, cancellation, expiry, & `Unknown` recovery:**
  - Every adapter call (`LaunchAsync`, `ProbeAsync`, `ReconnectAsync`, `StopAsync`, expiry reaping, and failure cleanup) is strictly bounded by `LiveFeatureOptions.EffectiveAdapterTimeout` (default 15 seconds, max 5 minutes) using both a cancelled token and `Task.WaitAsync`, so a hung adapter never wedges a session in `Launching`/`Stopping` and always settles cleanly into `Unknown`.
  - When reconnect fails (`Succeeded == false`, no new handle) and cleanup of the prior handle is verified (`CleanupVerified == true`), the session settles as `Faulted` (`reconnect.failed`) and releases its reservations.
  - When launch, reconnect, probe, expiry reap, or stop is interrupted, times out, faults, or leaves cleanup unverified, the session transitions to `InteractiveSessionState.Unknown`, permanently disallows reconnect, and **retains concurrency, account, agent, and workspace reservations**.
  - Recovery from `Unknown`: if an internal handle is still known, the owner retries `StopAsync` until `CleanupVerified == true` (`Stopped`); if no handle was ever returned (handle-less `Unknown`), the owner verifies out-of-band that no orphaned process remains and invokes explicit owner-only `ReconcileUnknown` (`Unknown` -> `Faulted`, releasing reservations) or restarts the host.
- **Zero handle/secret leakage:** Opaque `NativeHandle` values remain strictly internal to `InteractiveSessionManager` and never appear in `InteractiveSessionDescriptor` or `ToString()` output; adapter diagnostics across ALL paths (including failed launches) are screened across their full raw length (before 200-char truncation) for control characters, credentials/cookies/tokens, and echoed native handles/prefixes, replacing matches with `"redacted"`.

## 3. Integration Requirements (C24 / C27 / C19)

- **C24 Live surface:** `LiveInventorySnapshot` projects `Enabled`, `ActiveSessions`, `UnknownSessions`, `DisabledReason`, and safe `InteractiveSessionDescriptor` entries for C24's `LiveSummary` panel without exposing native handles. `LegacyLiveLaneIsolated` is a static contract label confirming `Poe.Live` does not invoke legacy `LiveLane`.
- **C27 host composition (`#126`, Codex):**
  - Wire `InteractiveSessionManager` with `IPolicyEngine` and explicit `LiveFeatureOptions` (keeping `Enabled = false` and `AllowRealOfficialInterfaces = false` by default).
  - Mint `InteractiveSessionApproval` strictly from a distinct operator confirmation action.
  - **Persistence & restart reconciliation:** `InteractiveSessionManager` keeps session state in memory only; a host restart forgets `Running` and `Unknown` reservations. Before enabling real interactive adapters, C27 must persist active/unknown session leases or block fresh launches until orphaned processes are reconciled.
  - **C19 coordination:** C27 must ensure an agent/account cannot run a C19 resumable turn session and a C25 interactive session concurrently.
  - Register real official provider adapters only after verifying official protocol support, provider terms/entitlement, OS containment, argv/env/I/O/transcript review, and explicit owner approval.

## 4. Limitations & Real Adapter Protocol Requirements

- **In-memory lifecycle manager only:** This PR implements the lifecycle manager, synthetic test adapter, and fail-closed unenrolled stub. No real transport, child process launch, prompt relay, or transcript surface exists yet; argv/env hygiene, credential forwarding, prompt auto-approval, I/O bounds, and transcript retention must be reviewed when each real adapter lands. Terminal sessions are not pruned from the in-memory dictionary.
- **Claude Remote Control (future real adapter):** Local sessions communicate outbound over HTTPS via Anthropic's API (no inbound port), require claude.ai subscription login (not `ExplicitPaidApi`), default server mode to 32 sessions sharing one directory (adapter must enforce one session per workspace), and allow control from any device signed into that Claude account (requires explicit owner decision).
- **Codex App Server (future real adapter):** Must use the default `LocalStdio` transport only; the experimental WebSocket transport (which allows unauthenticated non-loopback listeners by default) must never be enabled.


### Session recovery requirements

Reject raw dot and parent components before lexical path normalization. Pass the reserved canonical workspace to launch and reconnect. A timed-out or cancelled launch keeps its reservation while a result is outstanding. The host observes a late result and stops a returned handle. Failed cleanup keeps the handle for a stop retry. C24 must require explicit operator confirmation of independent cleanup before reconciling a handle-less Unknown session. Public status uses host-controlled codes only. Provider diagnostics and verification prose are never forwarded.

Adapters must complete launch after cancellation and report any native handle created. If an adapter never completes, only a host restart can clear the in-memory reservation. First fence the adapter and independently verify that any orphan has stopped. A restart alone cannot verify cleanup.
