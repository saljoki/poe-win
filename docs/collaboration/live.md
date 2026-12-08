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
  - Sessions are strictly owner-scoped (`OwnerOperatorId == caller.ActorId`); cross-operator inspect, probe, reconnect, or stop attempts fail closed (`Denied`).
  - Launches require a single-use, non-expired, non-future-dated `InteractiveSessionApproval` whose SHA-256 `BindingDigest` matches the exact `(Protocol, ProviderId, ProviderAccountRef, AgentId, RoomId, ProjectId, ExecutionProfile, NormalizedWorkspacePath)` tuple.
- **C28 Policy & identity enforcement (`IPolicyEngine.AuthorizeSession`):**
  - Both `LaunchAsync` and `ReconnectAsync` verify exact `InteractiveSessionBinding`-vs-`AgentPolicyPin` identity (`AgentId`, `ProviderId`, `ExecutionProfile`, and non-null pinned `ProviderAccountRef`), enforce `BillingMode.ExplicitPaidApi` opt-in (`PaidApiExplicitOptIn == true`), and evaluate C28 `AuthorizeSession` with `binding.AgentId`, pinned identity digest, enrollment revision, policy version, classification, and live `session.resume` grant.
  - `ReadOnlyPilot`, `Restricted` classification, stale policy versions (`StaleRevision`), missing/revoked grants, and unverified provider terms/entitlement/isolation fail closed.
- **Real official provider gate:** Real provider adapters (`IsRealProvider == true`) additionally require `AllowRealOfficialInterfaces == true` (contradictory `Enabled == false && AllowRealOfficialInterfaces == true` is rejected), `SupportsOfficialInteractiveSession == true`, non-`Fixture` billing, `Terms == TermsAttestation.Permitted`, `Entitlement == Entitlement.Permitted`, and `Isolation >= IsolationTier.PerPairIsolated` on both launch and reconnect. Unenrolled stubs (`UnenrolledOfficialAdapter`) fail closed until real provider support and owner enrollment are verified.
- **No credential/account/workspace sharing:** Workspace paths reject UNC (`\\`/`//`), Win32 device prefixes, filesystem roots, trailing spaces/dots, and dangling symlinks, and resolve symlinked ancestors canonically. While a session holds resources (`Launching`, `Running`, `Reconnecting`, `Stopping`, or `Unknown`), no other session may bind the same `(ProviderId, ProviderAccountRef)` (case-insensitive), `AgentId`, or overlapping/nested canonical workspace path, and total reserved sessions are bounded by `MaxConcurrentSessions` (default `4`, max `16`).
- **Cancellation, expiry, & `Unknown` cleanup uncertainty:**
  - If launch, reconnect, or stop is interrupted or cleanup cannot be verified (`CleanupVerified == false` or adapter exception), the manager attempts best-effort handle cleanup, transitions to `InteractiveSessionState.Unknown`, permanently disallows reconnect, and **retains concurrency, account, and workspace reservations** so an unverified background process can never collide with a fresh session. When an internal handle is still known on `Unknown`, the operator may retry `StopAsync` until cleanup is verified (`Stopped`) to reclaim resources cleanly.
  - `ProbeStatusAsync` automatically stops and reaps expired `Running` sessions (`ExpiresUtc <= UtcNow`).
- **Zero handle/secret leakage:** Opaque `NativeHandle` values remain strictly internal to `InteractiveSessionManager` and never appear in `InteractiveSessionDescriptor` or `ToString()` output; adapter diagnostics are screened across their full raw length (before 200-char truncation) for control characters, credentials/cookies/tokens, and echoed native handles, replacing matches with `"redacted"`.

## 3. Integration Requirements (C24 / C27)

- **C24 Live surface:** `LiveInventorySnapshot` projects `Enabled`, `ActiveSessions`, `UnknownSessions`, `DisabledReason`, and safe `InteractiveSessionDescriptor` entries for C24's `LiveSummary` panel without exposing native handles.
- **C27 host composition:** Wire `InteractiveSessionManager` with `IPolicyEngine` and explicit `LiveFeatureOptions` (keeping `Enabled = false` and `AllowRealOfficialInterfaces = false` by default). Register real official provider adapters only after verifying official protocol support, provider terms/entitlement, OS containment, and explicit owner approval.

## 4. Limitations

- Offline tests use `SyntheticInteractiveAdapter` and `UnenrolledOfficialAdapter` fixtures with zero external network or model calls; offline success does not constitute live provider acceptance.
- Real official transports (Claude Remote Control, Codex App Server, or other approved official protocols) stay disabled until provider terms/entitlement, OS containment, and owner enrollment are verified.
