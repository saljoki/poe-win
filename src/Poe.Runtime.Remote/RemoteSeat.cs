using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Policy;

namespace Poe.Runtime.Remote;

// The host's adapter for one agent on one worker. It either refuses before the attempt is recorded, or records it, sends one
// grant and settles it once. It never retries, never falls back to another worker and never throws once an attempt exists.
internal sealed class RemoteSeat(RemoteHost host, Guid workerId, AgentRegistration registration) : IProviderAdapter
{
    readonly RemoteHostOptions options = host.Options;

    // The host's own registration, never the worker's description of itself.
    public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Task.FromResult(registration with { Enabled = registration.Enabled && Enrolled() });
    }

    // Unavailable with no connection. Otherwise what the worker reported when it connected; reconnect to refresh it.
    public Task<ProviderHealth> HealthAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Task.FromResult(!Enrolled() ? ProviderHealth.Denied : host.Link(workerId, registration.AgentId)?.Hello.Health ?? ProviderHealth.Unavailable);
    }

    bool Enrolled()
    {
        if (host.Enter() is not null) return false;
        try { return host.Store.Find(workerId) is { Enabled: true, Revoked: false } worker && Allows(worker); }
        catch (ContractException) { return false; }
        finally { host.Exit(); }
    }

    bool Allows(WorkerEnrollment worker) => worker.Agents.Contains(new(registration.AgentId, registration.ProviderId, registration.ModelId));

    public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken cancellation)
    {
        if (request is null) throw new ContractException(ErrorCode.InvalidInput);
        request.Validate();
        if (host.Enter() is { } closed) return Stop(TurnStatus.Denied, closed);
        try { return await RunAsync(request, cancellation); }
        finally { host.Exit(); }
    }

    async Task<TurnResult> RunAsync(TurnRequest request, CancellationToken cancellation)
    {
        // Nothing is recorded yet, so a cancellation here may escape as one.
        cancellation.ThrowIfCancellationRequested();
        if (request.AgentId != registration.AgentId || !registration.Enabled || registration.PolicyStatus != Entitlement.Permitted)
            return Stop(TurnStatus.Denied, RemoteCodes.AgentRefused);
        WorkerEnrollment? worker;
        try { worker = host.Store.Find(workerId); }
        catch (ContractException) { return Stop(TurnStatus.Denied, RemoteCodes.StoreUnavailable); }
        if (worker is null || !Allows(worker)) return Stop(TurnStatus.Denied, RemoteCodes.AgentRefused);
        if (worker.Revoked) return Stop(TurnStatus.Denied, RemoteCodes.WorkerRevoked);
        if (!worker.Enabled) return Stop(TurnStatus.Denied, RemoteCodes.WorkerDisabled);
        if (host.Link(workerId, registration.AgentId) is not { } link || link.Enrollment.Revision != worker.Revision)
            return Stop(TurnStatus.Denied, RemoteCodes.WorkerOffline);
        // Enrolled by the operator and offered by the worker. A tool or streaming capability can never be either.
        if (request.AllowedCapabilities.Any(c => !worker.Capabilities.Contains(c) || !link.Hello.Agent.Capabilities.Contains(c)))
            return Stop(TurnStatus.Denied, RemoteCodes.CapabilityRefused);
        if (RemoteIdentity.Sensitive(options.ContainsCredential, [request.Role, request.Context.TruncationNotice, .. request.Context.Messages.Select(m => m.Content)]))
            return Stop(TurnStatus.Denied, RemoteCodes.RequestSensitive);

        var now = options.Clock.GetUtcNow();
        var expires = now.AddSeconds(options.Budget.MaxWallSeconds);
        if (request.DeadlineUtc < expires) expires = request.DeadlineUtc;
        if (expires <= now) return Stop(TurnStatus.TimedOut, RemoteCodes.Deadline);
        byte[] encoded = Wire.Encode(request);
        if (Claim(request) is not { } claim) return Stop(TurnStatus.Denied, RemoteCodes.ClaimMissing);
        // The checks above leave at most the one capability a worker can be enrolled for.
        string needed = request.AllowedCapabilities.IsEmpty ? PolicyCapabilities.TurnText : RoomProjection.Code(request.AllowedCapabilities[0]);
        var scope = new RemoteTurnScope(workerId, worker.Revision, request.RoomId, request.TurnId, request.AgentId, claim,
            RemoteFrames.Sha256(encoded), options.Budget, expires, needed);
        if (Authorize(scope) is not { } grantRevision) return Stop(TurnStatus.Denied, RemoteCodes.PolicyDenied);
        var grant = new RemoteGrant(Guid.NewGuid(), workerId, worker.Revision, request.RoomId, request.TurnId, request.AgentId, claim,
            scope.RequestSha256, options.Budget, now, expires);
        string grantSha = grant.Sha256();
        // The host's own checks may have taken a while. Still nothing is recorded.
        cancellation.ThrowIfCancellationRequested();
        try
        {
            if (host.Store.Begin(grant, grantSha, grantRevision, options.Limits) is { } refusal)
                return Stop(refusal == RemoteCodes.Deadline ? TurnStatus.TimedOut : TurnStatus.Denied, refusal);
        }
        catch (ContractException) { return Stop(TurnStatus.Denied, RemoteCodes.StoreUnavailable); }

        // From here the attempt exists. Every path below ends in exactly one settlement.
        TurnResult result;
        try { result = await ExecuteAsync(link, grant, grantSha, encoded, cancellation); }
        catch (Exception e) when (e is not OutOfMemoryException) { result = Stop(TurnStatus.Unknown, RemoteCodes.Internal); }
        if (result.Status == TurnStatus.Success && (Claim(request) != claim || Authorize(scope) != grantRevision))
            result = Stop(TurnStatus.Denied, RemoteCodes.AuthorityChanged, result.Usage);
        // Asked last because those checks take time too. A turn that finished despite its cancel is spent, so it must not look like
        // a confirmed stop.
        if (result.Status == TurnStatus.Success && cancellation.IsCancellationRequested)
            result = Stop(TurnStatus.Failed, RemoteCodes.FinishedLate, result.Usage);
        try
        {
            var settled = host.Store.Settle(grant, grantSha, result.Status, result.DiagnosticCode);
            if (settled.First && settled.Status == result.Status) return result;
            // The answer came too late, or something else, such as a revocation, had settled the attempt. The record stands and
            // the answer is dropped.
            return Stop(settled.Status == TurnStatus.Success ? TurnStatus.Unknown : settled.Status, settled.Code, settled.First ? result.Usage : null);
        }
        // An answer that cannot be recorded is not published. The next start finds the attempt open and settles it.
        catch (ContractException) { return Stop(TurnStatus.Unknown, RemoteCodes.StoreUnavailable); }
    }

    async Task<TurnResult> ExecuteAsync(HostLink link, RemoteGrant grant, string grantSha, byte[] request, CancellationToken cancellation)
    {
        // Nothing has been sent, so both of these are certain.
        if (options.Clock.GetUtcNow() >= grant.ExpiresUtc) return Stop(TurnStatus.TimedOut, RemoteCodes.Deadline);
        if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled, null);
        if (link.Expect(grant.AttemptId, grantSha) is not { } answer) return Stop(TurnStatus.Denied, RemoteCodes.WorkerOffline);
        try { await link.Wire.SendAsync(FrameKind.Dispatch, Wire.Encode(new DispatchFrame(grant, request))); }
        // Some of it may have arrived, and the worker may be running it.
        catch (RemoteFault) { return Stop(TurnStatus.Unknown, RemoteCodes.DispatchUncertain); }

        using var expiry = new CancellationTokenSource(Positive(grant.ExpiresUtc - options.Clock.GetUtcNow()), options.Clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, expiry.Token);
        Heard heard;
        try { heard = await answer.WaitAsync(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Ask for a stop, then wait a bounded time to learn what happened. A failed send ends the connection and so the wait.
            try { await link.Wire.SendAsync(FrameKind.Cancel, Wire.Encode(new CancelFrame(grant.AttemptId, grantSha))); }
            catch (RemoteFault) { }
            try { heard = await answer.WaitAsync(options.Limits.StopGrace + options.Limits.Write, options.Clock); }
            catch (TimeoutException)
            {
                // A worker that will not say whether it stopped gets no more work until it has reconnected.
                link.Wire.Close(RemoteCodes.StopUnconfirmed);
                return Stop(TurnStatus.Unknown, RemoteCodes.StopUnconfirmed);
            }
        }
        return Judge(heard, grant, cancellation.IsCancellationRequested, options.Clock.GetUtcNow() >= grant.ExpiresUtc || expiry.IsCancellationRequested);
    }

    // Turns what the worker said into an outcome the host may record. Only a timely, screened, in-budget Success keeps its text.
    TurnResult Judge(Heard heard, RemoteGrant grant, bool cancelled, bool expired)
    {
        if (heard.Lost is { } lost) return Stop(TurnStatus.Unknown, lost);
        if (heard.Refusal is { } refusal) return Stop(refusal == RemoteCodes.GrantReplayed ? TurnStatus.Unknown : TurnStatus.Denied, refusal);
        var result = heard.Result!;
        // The code reaches the operator and the record, so it is screened like any other text from the worker.
        string? code = RemoteCodes.Evidence(result.DiagnosticCode);
        if (RemoteIdentity.Sensitive(options.ContainsCredential, [code])) code = RemoteCodes.ProviderDiagnostic;
        if (result.Status == TurnStatus.Unknown) return Stop(TurnStatus.Unknown, code, result.Usage);
        // Before the cancel: a caller's token usually fires at the deadline as well, and time that ran out is not a stop anyone chose.
        if (expired) return Stop(TurnStatus.TimedOut, RemoteCodes.Deadline, result.Usage);
        // Cancelled only when the host asked for a stop and the provider confirmed it: a host may put a cancelled turn back in its
        // queue. A stop it did not ask for is not one it can call confirmed.
        if (result.Status == TurnStatus.Cancelled)
            return cancelled ? Stop(TurnStatus.Cancelled, null, result.Usage) : Stop(TurnStatus.Unknown, RemoteCodes.ProviderDiagnostic, result.Usage);
        if (result.Status != TurnStatus.Success) return Stop(result.Status, code, result.Usage);
        if (result.Usage?.OutputTokens > grant.Budget.MaxOutputTokens) return Stop(TurnStatus.Failed, RemoteCodes.BudgetExceeded, result.Usage);
        if (RemoteIdentity.Sensitive(options.ContainsCredential, [result.Answer, .. result.Disagreements]))
            return Stop(TurnStatus.Failed, RemoteCodes.ResultSensitive, result.Usage);
        return result with { DiagnosticCode = code };
    }

    // Host code, but nothing it throws may start or publish anything.
    Guid? Claim(TurnRequest request)
    {
        try { return options.Authority.ClaimToken(request) is { } token && token != Guid.Empty ? token : null; }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    // The policy's grant revision when it permits this turn with the capability it needs, otherwise null.
    long? Authorize(RemoteTurnScope scope)
    {
        try
        {
            return options.Authority.Authorize(scope) is { IsPermitted: true, EffectiveCapabilities.IsDefault: false } decision &&
                decision.EffectiveCapabilities.Contains(scope.Capability) ? decision.GrantRevision : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    static TimeSpan Positive(TimeSpan value) => value > TimeSpan.Zero ? value : TimeSpan.Zero;
    static TurnResult Stop(TurnStatus status, string? code, TokenUsage? usage = null) => new(status, null, usage, code, []);
}
