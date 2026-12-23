using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Runtime.Remote;

/// <summary>
/// C31: the worker's side (#127). It runs one local <see cref="IProviderAdapter"/> for one pinned host, one connection at a
/// time, over streams the caller supplies. It trusts the host to choose the work and nothing more: every grant is checked
/// here and recorded before the provider starts. The provider's sign-in stays inside the adapter on this machine.
/// </summary>
public sealed class RemoteWorker : IAsyncDisposable
{
    readonly RemoteWorkerOptions options;
    readonly IProviderAdapter provider;
    readonly RemoteWorkerStore? store;
    readonly CancellationTokenSource stopping = new();
    readonly SemaphoreSlim serving = new(1, 1);
    int running;

    RemoteWorker(RemoteWorkerOptions options, IProviderAdapter provider, RemoteWorkerStore? store, ImmutableArray<RemoteRun> recovered)
    {
        this.options = options;
        this.provider = provider;
        this.store = store;
        Recovered = recovered;
    }

    /// <summary>Runs the previous process left open. Each is now Unknown and its grant can never be used again.</summary>
    public ImmutableArray<RemoteRun> Recovered { get; }
    public ImmutableArray<RemoteRun> Runs() => Store.Runs();
    internal RemoteWorkerStore Store => store ?? throw new ContractException(ErrorCode.Denied);

    public static RemoteWorker Open(RemoteWorkerOptions options, IProviderAdapter provider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(options.ContainsCredential);
        options.Limits.Validate();
        if (options.WorkerId == Guid.Empty || options.EnrollmentRevision < 1 || !RemoteIdentity.IsSha256(options.HostCertificateSha256) ||
            !RemoteIdentity.TextOnly(options.Ceiling)) throw new ArgumentException("The worker's enrolment is incomplete.");
        if (!options.Enabled) return new(options, provider, null, []);
        if (options.Certificate is not { HasPrivateKey: true }) throw new ArgumentException("The worker needs its certificate's private key.");
        var store = RemoteWorkerStore.Open(options.DatabasePath, options.Clock, out var recovered);
        return new(options, provider, store, recovered);
    }

    /// <summary>Serves one connection to the pinned host until it ends, stops whatever it was running, and returns the fixed
    /// code that says why it ended. Reconnecting is the caller's decision.</summary>
    public async Task<string> RunAsync(Stream transport, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (store is null) { await transport.DisposeAsync(); return RemoteCodes.Disabled; }
        if (!serving.Wait(0)) { await transport.DisposeAsync(); return RemoteCodes.Busy; }
        try { return stopping.IsCancellationRequested ? RemoteCodes.WorkerStopped : await ServeAsync(transport, cancellation); }
        catch (RemoteFault fault) { return cancellation.IsCancellationRequested || stopping.IsCancellationRequested ? RemoteCodes.WorkerStopped : fault.Code; }
        finally { await transport.DisposeAsync(); serving.Release(); }
    }

    async Task<string> ServeAsync(Stream transport, CancellationToken cancellation)
    {
        using var late = new CancellationTokenSource(options.Limits.Handshake, options.Clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(late.Token, cancellation, stopping.Token);
        AgentRegistration agent;
        ProviderHealth health;
        try
        {
            // On the pool, so a provider that blocks before its first await cannot outlast the bound.
            agent = await Task.Run(() => provider.DiscoverAsync(bound.Token)).WaitAsync(bound.Token);
            agent.Validate();
            health = await Task.Run(() => provider.HealthAsync(bound.Token)).WaitAsync(bound.Token);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return cancellation.IsCancellationRequested || stopping.IsCancellationRequested ? RemoteCodes.WorkerStopped : RemoteCodes.ProviderUnavailable;
        }
        if (agent is not { Enabled: true, PolicyStatus: Entitlement.Permitted }) return RemoteCodes.ProviderUnavailable;

        using var wire = await RemoteLink.AuthenticateAsync(transport, options.Certificate, asHost: false,
            pin => pin == options.HostCertificateSha256, options.Limits, options.Clock, bound.Token);
        using var onCancel = cancellation.UnsafeRegister(_ => wire.Close(RemoteCodes.WorkerStopped), null);
        using var onStop = stopping.Token.UnsafeRegister(_ => wire.Close(RemoteCodes.WorkerStopped), null);
        await wire.SendAsync(FrameKind.WorkerHello, Wire.Encode(new WorkerHello(options.WorkerId, options.EnrollmentRevision, agent, health)));
        var (_, body) = await wire.ReadAsync(kind => kind == FrameKind.HostHello ? RemoteFrames.MaxHello : -1, bound.Token, RemoteCodes.HandshakeTimeout);
        var hello = RemoteFrames.Decode<HostHello>(body);
        if (hello.WorkerId != options.WorkerId || hello.EnrollmentRevision != options.EnrollmentRevision) return RemoteCodes.EnrollmentMismatch;

        var runs = new Dictionary<Guid, Run>();
        var beat = wire.BeatAsync();
        try
        {
            while (true)
            {
                (var kind, body) = await wire.ReadAsync(RemoteFrames.FromHost);
                foreach (var ended in runs.Where(entry => entry.Value.Reported.IsCompleted).Select(entry => entry.Key).ToList()) runs.Remove(ended);
                if (kind == FrameKind.Dispatch) await AcceptAsync(wire, agent, RemoteFrames.Decode<DispatchFrame>(body), runs);
                // A cancel may cross the result it was meant for, so one with nothing to stop is ignored.
                else if (kind == FrameKind.Cancel && RemoteFrames.Decode<CancelFrame>(body) is var cancel &&
                    runs.TryGetValue(cancel.AttemptId, out var run) && run.GrantSha == cancel.GrantSha256) run.Stop(expired: false);
            }
        }
        catch (RemoteFault fault) { wire.Close(fault.Code); }
        finally
        {
            wire.Close(RemoteCodes.LinkClosed);
            foreach (var run in runs.Values) run.Stop(expired: false);
            // Each is bounded by StopGrace, whatever its provider does.
            await Task.WhenAll(runs.Values.Select(run => run.Reported));
            await beat;
        }
        return wire.Reason;
    }

    async Task AcceptAsync(RemoteLink wire, AgentRegistration agent, DispatchFrame dispatch, Dictionary<Guid, Run> runs)
    {
        var grant = dispatch.Grant;
        string grantSha = grant.Sha256();
        string? refusal = Check(grant, dispatch.Request, agent, out var request);
        // The provider may still be busy with a run this process gave up waiting for. Its place is not free until it ends.
        if (refusal is null && Volatile.Read(ref running) >= options.Limits.MaxInFlightPerWorker) refusal = RemoteCodes.Busy;
        try { refusal = Store.Begin(grant, refusal, options.Limits); }
        catch (ContractException) { refusal = RemoteCodes.StoreUnavailable; }
        if (refusal is not null)
        {
            await wire.SendAsync(FrameKind.Refusal, Wire.Encode(new RefusalFrame(grant.AttemptId, grantSha, refusal)));
            return;
        }
        Interlocked.Increment(ref running);
        var run = new Run(grantSha);
        run.Reported = ExecuteAsync(wire, grant, run, request!);
        runs.Add(grant.AttemptId, run);
    }

    // Every field of the grant against this worker, this request and this clock. Null accepts it.
    string? Check(RemoteGrant grant, byte[] encoded, AgentRegistration agent, out TurnRequest? request)
    {
        request = null;
        var now = options.Clock.GetUtcNow();
        if (grant.WorkerId != options.WorkerId || grant.EnrollmentRevision != options.EnrollmentRevision) return RemoteCodes.GrantMismatch;
        if (RemoteFrames.Sha256(encoded) != grant.RequestSha256) return RemoteCodes.RequestMismatch;
        try { request = Wire.Decode<TurnRequest>(encoded); }
        catch (ContractException) { return RemoteCodes.RequestMismatch; }
        if (request.RoomId != grant.RoomId || request.TurnId != grant.TurnId || request.AgentId != grant.AgentId || grant.AgentId != agent.AgentId)
            return RemoteCodes.GrantMismatch;
        if (!RemoteIdentity.TextOnly(grant.Budget) || grant.Budget.MaxOutputTokens > options.Ceiling.MaxOutputTokens ||
            grant.Budget.MaxWallSeconds > options.Ceiling.MaxWallSeconds) return RemoteCodes.BudgetRefused;
        if (grant.ExpiresUtc > request.DeadlineUtc || grant.ExpiresUtc - grant.IssuedUtc > TimeSpan.FromSeconds(grant.Budget.MaxWallSeconds))
            return RemoteCodes.GrantMismatch;
        if (grant.IssuedUtc > now + options.Limits.ClockSkew) return RemoteCodes.ClockSkew;
        if (grant.ExpiresUtc <= now) return RemoteCodes.GrantExpired;
        if (request.AllowedCapabilities.Any(c => c != Capability.StructuredResponse || !agent.Capabilities.Contains(c))) return RemoteCodes.CapabilityRefused;
        return null;
    }

    async Task ExecuteAsync(RemoteLink wire, RemoteGrant grant, Run run, TurnRequest request)
    {
        // The wall limit still holds if this machine's clock is behind the host's.
        var limit = grant.ExpiresUtc - options.Clock.GetUtcNow();
        var wall = TimeSpan.FromSeconds(grant.Budget.MaxWallSeconds);
        using var expiry = new CancellationTokenSource(limit <= TimeSpan.Zero ? TimeSpan.Zero : limit < wall ? limit : wall, options.Clock);
        using var onExpiry = expiry.Token.UnsafeRegister(_ => run.Stop(expired: true), null);
        // Losing the host stops the provider: nobody is left to receive its answer.
        using var onClose = wire.Closed.UnsafeRegister(_ => run.Stop(expired: false), null);
        // Recording the run took time. If it was stopped or ran out meanwhile, the provider never starts and there is nothing to
        // confirm. Otherwise it starts on the pool, so one that blocks before its first await cannot hold up the frame that would
        // cancel it.
        var work = run.Cancelled || run.Expired ? Task.FromResult(Stop(TurnStatus.Cancelled, null))
            : Task.Run(() => provider.InvokeAsync(request, run.Token), CancellationToken.None);
        // The place is freed when the provider ends, however long after this run was reported. A late fault is observed and dropped.
        var freed = work.ContinueWith(ended => { _ = ended.Exception; Interlocked.Decrement(ref running); }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        await ((Task)work).WaitAsync(run.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!work.IsCompleted) await ((Task)work).WaitAsync(options.Limits.StopGrace, options.Clock).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        var result = work.IsCompleted ? await JudgeAsync(work, run, grant.Budget) : Stop(TurnStatus.Unknown, RemoteCodes.StopUnconfirmed);
        // Before the result is sent, so the host's next grant does not find the place still taken.
        if (work.IsCompleted) await freed;
        if (Encode(grant, run, result).Length > options.Limits.MaxResultBytes) result = Stop(TurnStatus.Failed, RemoteCodes.ResultTooLarge, result.Usage);

        // Recorded before it is reported. If the report is lost the host settles Unknown and this record keeps the grant spent.
        try { Store.Finish(grant.AttemptId, result.Status, result.DiagnosticCode); }
        catch (ContractException) { result = Stop(TurnStatus.Unknown, RemoteCodes.StoreUnavailable); }
        try { await wire.SendAsync(FrameKind.Result, Encode(grant, run, result)); }
        catch (RemoteFault) { }
    }

    static byte[] Encode(RemoteGrant grant, Run run, TurnResult result) => Wire.Encode(new ResultFrame(grant.AttemptId, run.GrantSha, result));

    async Task<TurnResult> JudgeAsync(Task<TurnResult> work, Run run, WorkBudget budget)
    {
        TurnResult result;
        try
        {
            result = await work;
            result.Validate();
        }
        // The provider let this run's own stop escape, which is how an adapter confirms one (see IPeerAgent in C15).
        catch (OperationCanceledException e) when (run.Token.IsCancellationRequested && e.CancellationToken == run.Token) { result = Stop(TurnStatus.Cancelled, null); }
        // Any other failure leaves its effect unknown, and its text was never screened.
        catch (Exception e) when (e is not OutOfMemoryException) { return Stop(TurnStatus.Unknown, RemoteCodes.ProviderDiagnostic); }
        string? code = result.DiagnosticCode;
        if (RemoteIdentity.Sensitive(options.ContainsCredential, [code])) code = RemoteCodes.ProviderDiagnostic;
        if (result.Status == TurnStatus.Unknown) return Stop(TurnStatus.Unknown, code, result.Usage);
        if (run.Cancelled) return result.Status == TurnStatus.Cancelled ? Stop(TurnStatus.Cancelled, null, result.Usage) : Stop(TurnStatus.Failed, RemoteCodes.FinishedLate, result.Usage);
        if (run.Expired) return Stop(TurnStatus.TimedOut, RemoteCodes.Deadline, result.Usage);
        // Nobody asked for a stop, so there is none to confirm.
        if (result.Status == TurnStatus.Cancelled) return Stop(TurnStatus.Unknown, RemoteCodes.ProviderDiagnostic, result.Usage);
        if (result.Status != TurnStatus.Success) return Stop(result.Status, code, result.Usage);
        if (result.Usage?.OutputTokens > budget.MaxOutputTokens) return Stop(TurnStatus.Failed, RemoteCodes.BudgetExceeded, result.Usage);
        if (RemoteIdentity.Sensitive(options.ContainsCredential, [result.Answer, .. result.Disagreements]))
            return Stop(TurnStatus.Failed, RemoteCodes.ResultSensitive, result.Usage);
        return result with { DiagnosticCode = code };
    }

    static TurnResult Stop(TurnStatus status, string? code, TokenUsage? usage = null) => new(status, null, usage, code, []);

    /// <summary>Ends the connection, gives the provider a bounded time to stop, then closes the records.</summary>
    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        await serving.WaitAsync();
        store?.Dispose();
        serving.Release();
    }

    // The provider sees one token, and only this class cancels it, so a stop it confirms can be told from one it invented.
    sealed class Run(string grantSha)
    {
        readonly CancellationTokenSource stop = new();
        internal string GrantSha => grantSha;
        internal CancellationToken Token => stop.Token;
        internal Task Reported { get; set; } = Task.CompletedTask;
        internal volatile bool Cancelled, Expired;

        internal void Stop(bool expired)
        {
            if (expired) Expired = true; else Cancelled = true;
            _ = QuietlyAsync();
        }

        // CancelAsync runs the provider's callbacks on the pool, where one that throws or blocks holds up nothing here.
        async Task QuietlyAsync()
        {
            try { await stop.CancelAsync(); }
            catch (Exception e) when (e is not OutOfMemoryException) { }
        }
    }
}
