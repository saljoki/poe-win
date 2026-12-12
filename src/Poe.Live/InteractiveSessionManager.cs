using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Poe.Contracts;
using Poe.Policy;

namespace Poe.Live;

/// <summary>
/// Provider-independent interactive session manager (C25).
/// Separate from legacy PoeWin LiveLane (which stays untouched).
/// Enforces:
/// - Default-off feature flag and default-off real official provider gate.
/// - Operator authentication, owner-only lifecycle controls, and single-use digest-bound launch approval.
/// - C28 IPolicyEngine.AuthorizeSession verification + strict Binding-vs-AgentPin identity/account/billing checks on both launch and reconnect.
/// - Strict per-account (case-insensitive), per-agent, and non-overlapping canonical workspace isolation.
/// - Fail-closed Unknown state when launch/reconnect/stop cleanup cannot be verified (retaining reservations
///   and preserving the internal handle for operator stop retry while permanently disallowing reconnect).
/// - Zero native handle or credential exposure in inventory descriptors or diagnostics.
/// </summary>
public sealed class InteractiveSessionManager
{
    readonly Lock gate = new();
    readonly LiveFeatureOptions options;
    readonly IPolicyEngine policyEngine;
    readonly TimeProvider clock;
    readonly Dictionary<InteractiveProtocolKind, IInteractiveSessionAdapter> adapters = [];
    readonly Dictionary<Guid, ManagedSession> sessions = [];
    readonly Dictionary<Guid, DateTimeOffset> usedApprovals = [];

    public bool IsEnabled => options.Enabled;

    public InteractiveSessionManager(
        IPolicyEngine policyEngine,
        IEnumerable<IInteractiveSessionAdapter> adapters,
        LiveFeatureOptions? options = null,
        TimeProvider? clock = null)
    {
        this.policyEngine = policyEngine ?? throw new ArgumentNullException(nameof(policyEngine));
        ArgumentNullException.ThrowIfNull(adapters);

        this.options = options ?? LiveFeatureOptions.Default;
        this.options.Validate();
        this.clock = clock ?? TimeProvider.System;

        foreach (var adapter in adapters)
        {
            if (adapter is null) throw new ContractException(ErrorCode.InvalidInput);
            if (!Enum.IsDefined(adapter.Protocol)) throw new ContractException(ErrorCode.InvalidInput);
            if (!this.adapters.TryAdd(adapter.Protocol, adapter))
                throw new ContractException(ErrorCode.Conflict);
        }
    }

    public LiveInventorySnapshot GetInventory(Caller caller)
    {
        LiveValidation.ValidateOperator(caller);
        lock (gate)
        {
            if (!options.Enabled)
            {
                return new LiveInventorySnapshot(
                    Enabled: false,
                    RealOfficialInterfacesAllowed: false,
                    LegacyLiveLaneIsolated: true,
                    DisabledReason: "Unified interactive sessions (C25) are disabled by default.",
                    ActiveSessions: 0,
                    UnknownSessions: 0,
                    Sessions: []);
            }

            var owned = sessions.Values
                .Where(s => s.OwnerOperatorId == caller.ActorId)
                .OrderBy(s => s.CreatedUtc)
                .ThenBy(s => s.SessionId)
                .Select(ToDescriptor)
                .ToImmutableArray();

            int active = owned.Count(s => s.State is InteractiveSessionState.Launching or InteractiveSessionState.Running or InteractiveSessionState.Reconnecting or InteractiveSessionState.Stopping);
            int unknown = owned.Count(s => s.State == InteractiveSessionState.Unknown);

            return new LiveInventorySnapshot(
                Enabled: true,
                RealOfficialInterfacesAllowed: options.AllowRealOfficialInterfaces,
                LegacyLiveLaneIsolated: true,
                DisabledReason: "",
                ActiveSessions: active,
                UnknownSessions: unknown,
                Sessions: owned);
        }
    }

    public InteractiveSessionDescriptor? Inspect(Caller caller, Guid sessionId)
    {
        LiveValidation.ValidateOperator(caller);
        if (sessionId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        lock (gate)
        {
            RequireEnabled();
            if (!sessions.TryGetValue(sessionId, out var session))
                return null;
            if (session.OwnerOperatorId != caller.ActorId)
                throw new ContractException(ErrorCode.Denied);
            return ToDescriptor(session);
        }
    }

    public async Task<InteractiveSessionDescriptor> LaunchAsync(
        InteractiveSessionLaunchRequest request,
        CancellationToken cancellation = default)
    {
        RequireEnabled();
        if (request is null || request.Binding is null || request.Approval is null || request.AgentPin is null)
            throw new ContractException(ErrorCode.InvalidInput);

        LiveValidation.ValidateOperator(request.Caller);
        request.Binding.Validate();
        request.Approval.Validate();
        if (request.TurnId == Guid.Empty || request.Ttl <= TimeSpan.Zero || request.Ttl > TimeSpan.FromHours(12))
            throw new ContractException(ErrorCode.InvalidInput);

        ValidateBindingMatchesPin(request.Binding, request.AgentPin);

        DateTimeOffset now = UtcNow();
        string bindingDigest = request.Binding.ComputeDigest();

        if (request.Approval.ApproverActorId != request.Caller.ActorId ||
            request.Approval.ApprovedUtc > now ||
            request.Approval.ExpiresUtc <= now ||
            !FixedTimeHexEquals(request.Approval.BindingDigest, bindingDigest))
            throw new ContractException(ErrorCode.Denied);

        IInteractiveSessionAdapter adapter;
        lock (gate)
        {
            RequireEnabled();
            if (!adapters.TryGetValue(request.Binding.Protocol, out adapter!))
                throw new ContractException(ErrorCode.Denied);
        }

        ValidateBillingAndRealProviderGates(adapter, request.AgentPin);

        Guid sessionId = Guid.NewGuid();
        DateTimeOffset expiresUtc = now + request.Ttl;

        VerifyPolicyForSession(
            caller: request.Caller,
            binding: request.Binding,
            turnId: request.TurnId,
            classification: request.Classification,
            policyVersion: request.PolicyVersion,
            agentPin: request.AgentPin,
            expectedDigest: request.ExpectedAgentIdentityDigest,
            expectedEnrollmentRevision: request.ExpectedEnrollmentRevision,
            configuredFeatures: request.ConfiguredFeatures,
            sessionId: sessionId,
            revision: 1,
            expiresUtc: expiresUtc,
            runtimeAdvertisement: request.RuntimeAdvertisement);

        // Atomically verify cancellation, approval freshness & single-use, concurrency cap, and isolation.
        ManagedSession session;
        lock (gate)
        {
            RequireEnabled();
            cancellation.ThrowIfCancellationRequested();

            DateTimeOffset reserveNow = UtcNow();
            if (request.Approval.ExpiresUtc <= reserveNow)
                throw new ContractException(ErrorCode.Denied);
            PruneExpiredApprovalsLocked(reserveNow);
            if (usedApprovals.ContainsKey(request.Approval.ApprovalId))
                throw new ContractException(ErrorCode.Conflict);

            int reservedCount = sessions.Values.Count(HoldsResources);
            if (reservedCount >= options.MaxConcurrentSessions)
                throw new ContractException(ErrorCode.HostBusy);

            string canonicalWorkspace = request.Binding.NormalizedWorkspacePath;
            foreach (var existing in sessions.Values)
            {
                if (!HoldsResources(existing)) continue;
                if (existing.Binding.AgentId == request.Binding.AgentId)
                    throw new ContractException(ErrorCode.Conflict);
                if (existing.Binding.ProviderId == request.Binding.ProviderId &&
                    string.Equals(existing.Binding.ProviderAccountRef, request.Binding.ProviderAccountRef, StringComparison.OrdinalIgnoreCase))
                    throw new ContractException(ErrorCode.Conflict);
                if (LiveValidation.PathsOverlap(existing.CanonicalWorkspacePath, canonicalWorkspace))
                    throw new ContractException(ErrorCode.Conflict);
            }

            usedApprovals.Add(request.Approval.ApprovalId, request.Approval.ExpiresUtc);
            session = new ManagedSession(
                sessionId,
                request.Caller.ActorId,
                request.Binding,
                canonicalWorkspace,
                bindingDigest,
                adapter,
                reserveNow,
                expiresUtc);
            sessions.Add(sessionId, session);
        }

        Task<AdapterLaunchResult>? launch = null;
        AdapterLaunchResult result;
        try
        {
            result = await RunBoundedAsync(
                ct => launch = adapter.LaunchAsync(new AdapterLaunchContext(sessionId,
                    request.Binding with { WorkspacePath = session.CanonicalWorkspacePath }, expiresUtc), ct),
                cancellation);
            if (result is null)
                throw new InvalidOperationException("Adapter returned null launch result.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            lock (gate)
            {
                session.State = InteractiveSessionState.Unknown;
                session.NativeHandle = null;
                session.Revision++;
                session.UpdatedUtc = UtcNow();
                session.StatusNote = "launch.cancelled_cleanup_unverified";
                session.LateLaunchPending = launch is not null;
            }
            if (launch is not null) _ = ObserveLateLaunchAsync(session, launch);
            throw;
        }
        catch (TimeoutException)
        {
            lock (gate)
            {
                session.State = InteractiveSessionState.Unknown;
                session.NativeHandle = null;
                session.Revision++;
                session.UpdatedUtc = UtcNow();
                session.StatusNote = "launch.timeout_cleanup_unverified";
                session.LateLaunchPending = launch is not null;
            }
            if (launch is not null) _ = ObserveLateLaunchAsync(session, launch);
            throw new ContractException(ErrorCode.Unavailable);
        }
        catch (ContractException)
        {
            lock (gate)
            {
                session.State = InteractiveSessionState.Faulted;
                session.NativeHandle = null;
                session.Revision++;
                session.UpdatedUtc = UtcNow();
                session.StatusNote = "launch.denied";
            }
            throw;
        }
        catch (Exception)
        {
            lock (gate)
            {
                session.State = InteractiveSessionState.Unknown;
                session.NativeHandle = null;
                session.Revision++;
                session.UpdatedUtc = UtcNow();
                session.StatusNote = "launch.fault_cleanup_unverified";
            }
            throw new ContractException(ErrorCode.Unavailable);
        }

        bool validEndpoint = LiveValidation.IsAllowedEndpointKind(result.EndpointKind);
        bool validHandle = LiveValidation.IsValidNativeHandle(result.NativeHandle);

        if (!result.Succeeded || !validEndpoint || !validHandle)
        {
            if (validHandle)
            {
                await CleanupHandlesAsync(session, adapter, [result.NativeHandle!],
                    !validEndpoint ? "launch.forbidden_endpoint" : "launch.failed",
                    forceUnknown: false);
            }
            else
            {
                lock (gate)
                {
                    session.State = result.Succeeded ? InteractiveSessionState.Unknown : InteractiveSessionState.Faulted;
                    session.NativeHandle = null;
                    session.Revision++;
                    session.UpdatedUtc = UtcNow();
                    session.StatusNote = !validEndpoint
                        ? "launch.forbidden_endpoint"
                        : LiveValidation.SanitizeNote(result.Diagnostic, "launch.failed", result.NativeHandle);
                }
            }
            throw new ContractException(!validEndpoint ? ErrorCode.Denied : ErrorCode.Unavailable);
        }

        if (cancellation.IsCancellationRequested)
        {
            await CleanupHandlesAsync(session, adapter, [result.NativeHandle!], "launch.cancelled_after_start", forceUnknown: false);
            cancellation.ThrowIfCancellationRequested();
        }

        if (session.ExpiresUtc <= UtcNow())
        {
            await CleanupHandlesAsync(session, adapter, [result.NativeHandle!], "launch.expired_before_ready", forceUnknown: false);
            throw new ContractException(ErrorCode.Denied);
        }

        lock (gate)
        {
            session.NativeHandle = result.NativeHandle;
            session.EndpointKind = result.EndpointKind;
            session.State = InteractiveSessionState.Running;
            session.Revision++;
            session.UpdatedUtc = UtcNow();
            session.StatusNote = LiveValidation.SanitizeNote(result.Diagnostic, "running", result.NativeHandle);
            return ToDescriptor(session);
        }
    }

    public async Task<InteractiveSessionDescriptor> ProbeStatusAsync(
        Caller caller,
        Guid sessionId,
        CancellationToken cancellation = default)
    {
        RequireEnabled();
        LiveValidation.ValidateOperator(caller);
        if (sessionId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);

        ManagedSession session;
        IInteractiveSessionAdapter adapter;
        string handle;
        long observedRevision;
        bool expired;

        lock (gate)
        {
            RequireEnabled();
            session = RequireOwnedSessionLocked(caller, sessionId);
            if (session.State != InteractiveSessionState.Running || session.NativeHandle is null)
                return ToDescriptor(session);

            adapter = session.Adapter;
            handle = session.NativeHandle;
            expired = session.ExpiresUtc <= UtcNow();
            if (expired)
            {
                session.State = InteractiveSessionState.Stopping;
                session.Revision++;
                session.UpdatedUtc = UtcNow();
            }
            observedRevision = session.Revision;
        }

        if (expired)
        {
            await ReapExpiredSessionAsync(session, adapter, handle);
            lock (gate) return ToDescriptor(session);
        }

        AdapterProbeResult probe;
        try
        {
            probe = await RunBoundedAsync(ct => adapter.ProbeAsync(sessionId, handle, ct), cancellation);
            if (probe is null)
                throw new InvalidOperationException("Adapter returned null probe result.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            lock (gate)
            {
                if (session.Revision == observedRevision && session.State == InteractiveSessionState.Running)
                {
                    session.State = InteractiveSessionState.Unknown;
                    session.Revision++;
                    session.UpdatedUtc = UtcNow();
                    session.StatusNote = "probe.timeout_unknown";
                }
                return ToDescriptor(session);
            }
        }
        catch (Exception)
        {
            lock (gate)
            {
                if (session.Revision == observedRevision && session.State == InteractiveSessionState.Running)
                {
                    // Retain NativeHandle internally so operator can still StopAsync to recover/reclaim.
                    session.State = InteractiveSessionState.Unknown;
                    session.Revision++;
                    session.UpdatedUtc = UtcNow();
                    session.StatusNote = "probe.failed_unknown";
                }
                return ToDescriptor(session);
            }
        }

        lock (gate)
        {
            if (session.Revision != observedRevision || session.State != InteractiveSessionState.Running)
                return ToDescriptor(session);

            if (probe.Unverified)
            {
                // Retain NativeHandle internally so StopAsync can terminate the process cleanly.
                session.State = InteractiveSessionState.Unknown;
                session.Revision++;
                session.StatusNote = LiveValidation.SanitizeNote(probe.Diagnostic, "probe.unverified", handle);
            }
            else if (!probe.Alive)
            {
                session.State = InteractiveSessionState.Stopped;
                session.NativeHandle = null;
                session.Revision++;
                session.StatusNote = LiveValidation.SanitizeNote(probe.Diagnostic, "stopped", handle);
            }
            else
            {
                session.StatusNote = LiveValidation.SanitizeNote(probe.Diagnostic, "running", handle);
            }
            session.UpdatedUtc = UtcNow();
            return ToDescriptor(session);
        }
    }

    public async Task<InteractiveSessionDescriptor> ReconnectAsync(
        InteractiveSessionReconnectRequest request,
        CancellationToken cancellation = default)
    {
        RequireEnabled();
        if (request is null || request.Binding is null || request.AgentPin is null)
            throw new ContractException(ErrorCode.InvalidInput);

        LiveValidation.ValidateOperator(request.Caller);
        request.Binding.Validate();
        if (request.SessionId == Guid.Empty || request.ExpectedRevision < 1 || request.TurnId == Guid.Empty)
            throw new ContractException(ErrorCode.InvalidInput);

        // Enforce exact Binding-vs-AgentPin match on reconnect (prevents cross-agent policy bypass!).
        ValidateBindingMatchesPin(request.Binding, request.AgentPin);

        string candidateDigest = request.Binding.ComputeDigest();
        DateTimeOffset now = UtcNow();

        ManagedSession session;
        IInteractiveSessionAdapter adapter;
        DateTimeOffset expiresUtc;
        long revisionForPolicy;

        lock (gate)
        {
            RequireEnabled();
            session = RequireOwnedSessionLocked(request.Caller, request.SessionId);

            if (!FixedTimeHexEquals(session.BindingDigest, candidateDigest))
                throw new ContractException(ErrorCode.Denied);

            if (session.Revision != request.ExpectedRevision)
                throw new ContractException(ErrorCode.StaleRevision);

            if (session.State != InteractiveSessionState.Running || session.NativeHandle is null)
                throw new ContractException(ErrorCode.InvalidState);

            if (session.ExpiresUtc <= now)
                throw new ContractException(ErrorCode.Denied);

            adapter = session.Adapter;
            expiresUtc = session.ExpiresUtc;
            revisionForPolicy = session.Revision;
        }

        ValidateBillingAndRealProviderGates(adapter, request.AgentPin);

        VerifyPolicyForSession(
            caller: request.Caller,
            binding: request.Binding,
            turnId: request.TurnId,
            classification: request.Classification,
            policyVersion: request.PolicyVersion,
            agentPin: request.AgentPin,
            expectedDigest: request.ExpectedAgentIdentityDigest,
            expectedEnrollmentRevision: request.ExpectedEnrollmentRevision,
            configuredFeatures: request.ConfiguredFeatures,
            sessionId: request.SessionId,
            revision: revisionForPolicy,
            expiresUtc: expiresUtc,
            runtimeAdvertisement: request.RuntimeAdvertisement);

        // Atomically re-check cancellation, expiry, revision, and state, then transition Running -> Reconnecting.
        string oldHandle;
        lock (gate)
        {
            RequireEnabled();
            cancellation.ThrowIfCancellationRequested();
            if (session.ExpiresUtc <= UtcNow())
                throw new ContractException(ErrorCode.Denied);
            if (session.Revision != request.ExpectedRevision || session.State != InteractiveSessionState.Running || session.NativeHandle is null)
                throw new ContractException(ErrorCode.Conflict);
            session.State = InteractiveSessionState.Reconnecting;
            session.Revision++;
            session.UpdatedUtc = UtcNow();
            oldHandle = session.NativeHandle;
        }

        AdapterReconnectResult result;
        try
        {
            result = await RunBoundedAsync(
                ct => adapter.ReconnectAsync(request.SessionId, oldHandle,
                    request.Binding with { WorkspacePath = session.CanonicalWorkspacePath }, ct),
                cancellation);
            if (result is null)
                throw new InvalidOperationException("Adapter returned null reconnect result.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Attempt bounded best-effort stop on oldHandle, but stay Unknown so any mid-reconnect rotated process cannot collide.
            await CleanupHandlesAsync(session, adapter, [oldHandle], "reconnect.cancelled", forceUnknown: true);
            throw;
        }
        catch (TimeoutException)
        {
            await CleanupHandlesAsync(session, adapter, [oldHandle], "reconnect.timeout", forceUnknown: true);
            throw new ContractException(ErrorCode.Unavailable);
        }
        catch (Exception)
        {
            // Attempt bounded best-effort stop on oldHandle to avoid leaking it, while keeping Unknown to protect reservations.
            await CleanupHandlesAsync(session, adapter, [oldHandle], "reconnect.fault", forceUnknown: true);
            throw new ContractException(ErrorCode.Unavailable);
        }

        bool validEndpoint = LiveValidation.IsAllowedEndpointKind(result.EndpointKind);
        bool validHandle = LiveValidation.IsValidNativeHandle(result.NewNativeHandle);

        if (!result.Succeeded || !validEndpoint || !validHandle)
        {
            var handlesToStop = validHandle && !string.Equals(result.NewNativeHandle, oldHandle, StringComparison.Ordinal)
                ? new[] { result.NewNativeHandle!, oldHandle }
                : new[] { oldHandle };
            // Force Unknown ONLY if a new handle was claimed/returned in an invalid form (cleanup unverifiable).
            // When !result.Succeeded and NewNativeHandle is null (e.g. session_gone), verified cleanup of oldHandle settles Faulted.
            bool forceUnknown = !validHandle && (result.Succeeded || result.NewNativeHandle is not null);
            await CleanupHandlesAsync(session, adapter, handlesToStop,
                !validEndpoint ? "reconnect.forbidden_endpoint" : "reconnect.failed",
                forceUnknown: forceUnknown);
            throw new ContractException(!validEndpoint ? ErrorCode.Denied : ErrorCode.Unavailable);
        }

        if (cancellation.IsCancellationRequested)
        {
            var handlesToStop = !string.Equals(result.NewNativeHandle, oldHandle, StringComparison.Ordinal)
                ? new[] { result.NewNativeHandle!, oldHandle }
                : new[] { oldHandle };
            await CleanupHandlesAsync(session, adapter, handlesToStop, "reconnect.cancelled_after_start", forceUnknown: false);
            cancellation.ThrowIfCancellationRequested();
        }

        if (session.ExpiresUtc <= UtcNow())
        {
            await CleanupHandlesAsync(session, adapter, [result.NewNativeHandle!], "reconnect.expired_before_ready", forceUnknown: false);
            throw new ContractException(ErrorCode.Denied);
        }

        lock (gate)
        {
            session.NativeHandle = result.NewNativeHandle;
            session.EndpointKind = result.EndpointKind;
            session.State = InteractiveSessionState.Running;
            session.ReconnectCount++;
            session.Revision++;
            session.UpdatedUtc = UtcNow();
            session.StatusNote = LiveValidation.SanitizeNote(result.Diagnostic, "reconnected", oldHandle, result.NewNativeHandle);
            return ToDescriptor(session);
        }
    }

    public async Task<InteractiveSessionDescriptor> StopAsync(
        InteractiveSessionStopRequest request,
        CancellationToken cancellation = default)
    {
        RequireEnabled();
        if (request is null) throw new ContractException(ErrorCode.InvalidInput);
        LiveValidation.ValidateOperator(request.Caller);
        if (request.SessionId == Guid.Empty || request.ExpectedRevision < 1 ||
            string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 200 ||
            request.Reason.Any(char.IsControl))
            throw new ContractException(ErrorCode.InvalidInput);

        ManagedSession session;
        IInteractiveSessionAdapter adapter;
        string nativeHandle;

        lock (gate)
        {
            RequireEnabled();
            cancellation.ThrowIfCancellationRequested();

            session = RequireOwnedSessionLocked(request.Caller, request.SessionId);
            if (session.Revision != request.ExpectedRevision)
                throw new ContractException(ErrorCode.StaleRevision);

            if (session.State is InteractiveSessionState.Stopped or InteractiveSessionState.Faulted)
                return ToDescriptor(session);

            if (session.State is not (InteractiveSessionState.Running or InteractiveSessionState.Unknown))
                throw new ContractException(ErrorCode.InvalidState);

            if (session.NativeHandle is null)
            {
                // Unknown with no known handle: cannot verify cleanup via adapter; operator must call ReconcileUnknown
                // after out-of-band verification (or restart the host).
                return ToDescriptor(session);
            }

            session.State = InteractiveSessionState.Stopping;
            session.Revision++;
            session.UpdatedUtc = UtcNow();
            adapter = session.Adapter;
            nativeHandle = session.NativeHandle;
        }

        AdapterStopResult stopResult;
        try
        {
            stopResult = await RunBoundedAsync(
                ct => adapter.StopAsync(request.SessionId, nativeHandle, request.Reason, ct),
                cancellation);
            if (stopResult is null)
                throw new InvalidOperationException("Adapter returned null stop result.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            lock (gate)
            {
                // Keep NativeHandle internally so operator can retry StopAsync to verify cleanup and reclaim slot.
                session.State = InteractiveSessionState.Unknown;
                session.Revision++;
                session.UpdatedUtc = UtcNow();
                session.StatusNote = "stop.cancelled_cleanup_unverified";
            }
            throw;
        }
        catch (TimeoutException)
        {
            lock (gate)
            {
                session.State = InteractiveSessionState.Unknown;
                session.Revision++;
                session.UpdatedUtc = UtcNow();
                session.StatusNote = "stop.timeout_cleanup_unverified";
                return ToDescriptor(session);
            }
        }
        catch (Exception)
        {
            lock (gate)
            {
                // Keep NativeHandle internally so operator can retry StopAsync after transient adapter failure.
                session.State = InteractiveSessionState.Unknown;
                session.Revision++;
                session.UpdatedUtc = UtcNow();
                session.StatusNote = "stop.fault_cleanup_unverified";
                return ToDescriptor(session);
            }
        }

        lock (gate)
        {
            session.Revision++;
            session.UpdatedUtc = UtcNow();
            if (stopResult.CleanupVerified)
            {
                session.NativeHandle = null;
                session.State = InteractiveSessionState.Stopped;
                session.StatusNote = LiveValidation.SanitizeNote(stopResult.Diagnostic, "stopped", nativeHandle);
            }
            else
            {
                // Retain NativeHandle internally so a later StopAsync retry can re-attempt verified termination.
                session.State = InteractiveSessionState.Unknown;
                session.StatusNote = LiveValidation.SanitizeNote(stopResult.Diagnostic, "stop.cleanup_unverified", nativeHandle);
            }
            return ToDescriptor(session);
        }
    }

    /// <summary>
    /// Explicit owner-only reconciliation for a handle-less <see cref="InteractiveSessionState.Unknown"/> session
    /// (for example after a cancelled or timed-out launch where no adapter handle was ever returned).
    /// Transitions the session to <see cref="InteractiveSessionState.Faulted"/> and releases its reservations.
    /// Refuses sessions that still hold an internal handle (use <see cref="StopAsync"/> to verify cleanup instead).
    /// </summary>
    public InteractiveSessionDescriptor ReconcileUnknown(InteractiveSessionReconcileRequest request)
    {
        RequireEnabled();
        if (request is null) throw new ContractException(ErrorCode.InvalidInput);
        LiveValidation.ValidateOperator(request.Caller);
        if (request.SessionId == Guid.Empty || request.ExpectedRevision < 1 ||
            string.IsNullOrWhiteSpace(request.VerificationNote) || request.VerificationNote.Length > 200 ||
            request.VerificationNote.Any(char.IsControl))
            throw new ContractException(ErrorCode.InvalidInput);

        lock (gate)
        {
            RequireEnabled();
            var session = RequireOwnedSessionLocked(request.Caller, request.SessionId);
            if (session.Revision != request.ExpectedRevision)
                throw new ContractException(ErrorCode.StaleRevision);
            if (session.State != InteractiveSessionState.Unknown || session.NativeHandle is not null || session.LateLaunchPending)
                throw new ContractException(ErrorCode.InvalidState);

            session.State = InteractiveSessionState.Faulted;
            session.Revision++;
            session.UpdatedUtc = UtcNow();
            session.StatusNote = LiveValidation.SanitizeNote(request.VerificationNote, "reconciled.operator_verified");
            return ToDescriptor(session);
        }
    }

    async Task ObserveLateLaunchAsync(ManagedSession session, Task<AdapterLaunchResult> launch)
    {
        try
        {
            var result = await launch.ConfigureAwait(false);
            if (result is not null && LiveValidation.IsValidNativeHandle(result.NativeHandle))
                await CleanupHandlesAsync(session, session.Adapter, [result.NativeHandle!], "launch.late", forceUnknown: false);
        }
        catch (Exception)
        {
            // No verified cleanup. Keep Unknown and require independent operator confirmation.
        }
        finally
        {
            lock (gate) session.LateLaunchPending = false;
        }
    }

    async Task<T> RunBoundedAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken callerCancellation)
    {
        TimeSpan timeout = options.EffectiveAdapterTimeout;
        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(callerCancellation);
        opCts.CancelAfter(timeout);
        try
        {
            // Wait on the linked token so caller cancellation reaches the adapter before disposal.
            return await operation(opCts.Token).WaitAsync(timeout, clock, opCts.Token);
        }
        catch (OperationCanceledException) when (!callerCancellation.IsCancellationRequested && opCts.IsCancellationRequested)
        {
            throw new TimeoutException("Interactive session adapter call exceeded timeout.");
        }
    }

    async Task ReapExpiredSessionAsync(ManagedSession session, IInteractiveSessionAdapter adapter, string handle)
    {
        bool verified = false;
        try
        {
            var res = await RunBoundedAsync(
                ct => adapter.StopAsync(session.SessionId, handle, "session.expired", ct),
                CancellationToken.None);
            verified = res is not null && res.CleanupVerified;
        }
        catch
        {
            verified = false;
        }

        lock (gate)
        {
            session.Revision++;
            session.UpdatedUtc = UtcNow();
            if (verified)
            {
                session.NativeHandle = null;
                session.State = InteractiveSessionState.Stopped;
                session.StatusNote = "session.expired_stopped";
            }
            else
            {
                session.State = InteractiveSessionState.Unknown;
                session.StatusNote = "session.expired_cleanup_unverified";
            }
        }
    }

    async Task CleanupHandlesAsync(
        ManagedSession session,
        IInteractiveSessionAdapter adapter,
        string[] handles,
        string note,
        bool forceUnknown)
    {
        bool allVerified = true;
        string? unverifiedHandle = null;
        foreach (var h in handles)
        {
            bool ok = false;
            try
            {
                var stopRes = await RunBoundedAsync(
                    ct => adapter.StopAsync(session.SessionId, h, note, ct),
                    CancellationToken.None);
                ok = stopRes is not null && stopRes.CleanupVerified;
            }
            catch
            {
                ok = false;
            }
            if (!ok)
            {
                allVerified = false;
                unverifiedHandle ??= h;
            }
        }

        lock (gate)
        {
            bool becomesFaulted = !forceUnknown && allVerified;
            session.NativeHandle = becomesFaulted ? null : unverifiedHandle;
            session.State = becomesFaulted ? InteractiveSessionState.Faulted : InteractiveSessionState.Unknown;
            session.Revision++;
            session.UpdatedUtc = UtcNow();
            session.StatusNote = allVerified && !forceUnknown ? note : $"{note}_cleanup_unverified";
        }
    }

    static void ValidateBindingMatchesPin(InteractiveSessionBinding binding, AgentPolicyPin pin)
    {
        if (binding.AgentId != pin.AgentId ||
            binding.ProviderId != pin.ProviderId ||
            !string.Equals(binding.ExecutionProfile, pin.ExecutionProfile, StringComparison.Ordinal) ||
            !string.Equals(pin.ProviderAccountRef, binding.ProviderAccountRef, StringComparison.Ordinal))
            throw new ContractException(ErrorCode.Denied);
    }

    void ValidateBillingAndRealProviderGates(IInteractiveSessionAdapter adapter, AgentPolicyPin pin)
    {
        if (pin.Billing == BillingMode.ExplicitPaidApi && !pin.PaidApiExplicitOptIn)
            throw new ContractException(ErrorCode.Denied);

        // Enforce the real official provider gate for EVERY protocol other than SyntheticFixture,
        // never trusting an adapter's self-reported IsRealProvider == false to bypass real-interface gates.
        if (adapter.IsRealProvider || adapter.Protocol != InteractiveProtocolKind.SyntheticFixture)
        {
            if (!options.AllowRealOfficialInterfaces ||
                !adapter.SupportsOfficialInteractiveSession ||
                pin.Billing == BillingMode.Fixture ||
                pin.Terms != TermsAttestation.Permitted ||
                pin.Entitlement != Entitlement.Permitted ||
                pin.Isolation < IsolationTier.PerPairIsolated)
                throw new ContractException(ErrorCode.Denied);
        }
    }

    void VerifyPolicyForSession(
        Caller caller,
        InteractiveSessionBinding binding,
        Guid turnId,
        Classification classification,
        string policyVersion,
        AgentPolicyPin agentPin,
        string expectedDigest,
        long expectedEnrollmentRevision,
        ImmutableArray<string> configuredFeatures,
        Guid sessionId,
        long revision,
        DateTimeOffset expiresUtc,
        RuntimeCapabilityAdvertisement? runtimeAdvertisement)
    {
        // Defense-in-depth: bind Handle.AgentId from binding.AgentId (not agentPin.AgentId).
        var policyBinding = new Poe.Policy.SessionBinding(
            SessionId: sessionId,
            RoomId: binding.RoomId,
            AgentId: binding.AgentId,
            Revision: revision,
            ExpiresUtc: expiresUtc);

        var eval = policyEngine.AuthorizeSession(new SessionAuthorizationRequest(
            Caller: caller,
            ProjectId: binding.ProjectId,
            RoomId: binding.RoomId,
            TurnId: turnId,
            Classification: classification,
            PolicyVersion: policyVersion,
            AgentPin: agentPin,
            ExpectedAgentIdentityDigest: expectedDigest,
            ExpectedEnrollmentRevision: expectedEnrollmentRevision,
            ConfiguredFeatures: configuredFeatures,
            Handle: policyBinding,
            ExpectedSessionRevision: revision,
            RuntimeAdvertisement: runtimeAdvertisement));

        if (!eval.IsPermitted)
        {
            throw eval.Outcome switch
            {
                PolicyOutcome.StaleRevision => new ContractException(ErrorCode.StaleRevision),
                PolicyOutcome.Unauthorized => new ContractException(ErrorCode.Unauthorized),
                _ => new ContractException(ErrorCode.Denied)
            };
        }
    }

    void PruneExpiredApprovalsLocked(DateTimeOffset now)
    {
        if (usedApprovals.Count < 64) return;
        foreach (var id in usedApprovals.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToArray())
            usedApprovals.Remove(id);
    }

    ManagedSession RequireOwnedSessionLocked(Caller caller, Guid sessionId)
    {
        if (!sessions.TryGetValue(sessionId, out var session))
            throw new ContractException(ErrorCode.NotFound);
        if (session.OwnerOperatorId != caller.ActorId)
            throw new ContractException(ErrorCode.Denied);
        return session;
    }

    void RequireEnabled()
    {
        if (!options.Enabled)
            throw new ContractException(ErrorCode.Denied);
    }

    DateTimeOffset UtcNow()
    {
        var now = clock.GetUtcNow();
        return now.Offset == TimeSpan.Zero ? now : now.ToUniversalTime();
    }

    static bool HoldsResources(ManagedSession s) =>
        s.State is InteractiveSessionState.Launching
            or InteractiveSessionState.Running
            or InteractiveSessionState.Reconnecting
            or InteractiveSessionState.Stopping
            or InteractiveSessionState.Unknown;

    static bool FixedTimeHexEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left), Encoding.ASCII.GetBytes(right));

    static InteractiveSessionDescriptor ToDescriptor(ManagedSession s) => new(
        SessionId: s.SessionId,
        OwnerOperatorId: s.OwnerOperatorId,
        Protocol: s.Binding.Protocol,
        ProviderId: s.Binding.ProviderId,
        ProviderAccountRef: s.Binding.ProviderAccountRef,
        AgentId: s.Binding.AgentId,
        RoomId: s.Binding.RoomId,
        ProjectId: s.Binding.ProjectId,
        ExecutionProfile: s.Binding.ExecutionProfile,
        EndpointKind: s.EndpointKind,
        State: s.State,
        Revision: s.Revision,
        ReconnectCount: s.ReconnectCount,
        CreatedUtc: s.CreatedUtc,
        UpdatedUtc: s.UpdatedUtc,
        ExpiresUtc: s.ExpiresUtc,
        StatusNote: s.StatusNote);

    sealed class ManagedSession(
        Guid sessionId,
        Guid ownerOperatorId,
        InteractiveSessionBinding binding,
        string canonicalWorkspacePath,
        string bindingDigest,
        IInteractiveSessionAdapter adapter,
        DateTimeOffset createdUtc,
        DateTimeOffset expiresUtc)
    {
        public Guid SessionId { get; } = sessionId;
        public Guid OwnerOperatorId { get; } = ownerOperatorId;
        public InteractiveSessionBinding Binding { get; } = binding;
        public string CanonicalWorkspacePath { get; } = canonicalWorkspacePath;
        public string BindingDigest { get; } = bindingDigest;
        public IInteractiveSessionAdapter Adapter { get; } = adapter;
        public DateTimeOffset CreatedUtc { get; } = createdUtc;
        public DateTimeOffset ExpiresUtc { get; } = expiresUtc;
        public DateTimeOffset UpdatedUtc { get; set; } = createdUtc;
        public InteractiveSessionState State { get; set; } = InteractiveSessionState.Launching;
        public InteractiveEndpointKind EndpointKind { get; set; } = InteractiveEndpointKind.LocalStdio;
        public long Revision { get; set; } = 1;
        public int ReconnectCount { get; set; }
        public string? NativeHandle { get; set; }
        public bool LateLaunchPending { get; set; }
        public string StatusNote { get; set; } = "launching";
    }
}
