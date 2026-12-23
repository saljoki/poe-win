using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Runtime.Remote;

/// <summary>
/// C31: the host's side of opt-in remote execution (#127). It enrols workers, authenticates the connections it is handed and
/// gives existing hosts an <see cref="IProviderAdapter"/> per enrolled agent. It has no listener, socket or address: the caller
/// supplies every stream. Not routed: no Poe host creates one, and docs/collaboration/remote-workers.md lists what must
/// happen first.
/// </summary>
public sealed class RemoteHost : IAsyncDisposable
{
    readonly RemoteHostStore? store;
    readonly object gate = new();
    readonly Dictionary<(Guid Worker, Guid Agent), HostLink> links = [];
    readonly CancellationTokenSource stopping = new();
    readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int connections, active;
    bool disposed;

    RemoteHost(RemoteHostOptions options, RemoteHostStore? store, ImmutableArray<RemoteAttempt> recovered)
    {
        Options = options;
        this.store = store;
        Recovered = recovered;
    }

    internal RemoteHostOptions Options { get; }
    internal RemoteHostStore Store => store ?? throw new ContractException(ErrorCode.Denied);

    /// <summary>Attempts the previous process left open. Each has just been settled as Unknown, once, and is never run again.</summary>
    public ImmutableArray<RemoteAttempt> Recovered { get; }

    /// <summary>Opens the host's records, or, when the feature is off, returns a host that refuses everything and touches no file.</summary>
    public static RemoteHost Open(RemoteHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Authority);
        ArgumentNullException.ThrowIfNull(options.ContainsCredential);
        options.Limits.Validate();
        if (!RemoteIdentity.TextOnly(options.Budget)) throw new ArgumentException("A remote turn needs a bounded budget with no tool calls.");
        if (!options.Enabled) return new(options, null, []);
        if (options.Certificate is not { HasPrivateKey: true }) throw new ArgumentException("The host needs its certificate's private key.");
        var store = RemoteHostStore.Open(options.DatabasePath, options.Clock, out var recovered);
        return new(options, store, recovered);
    }

    public ImmutableArray<WorkerEnrollment> Workers() => Store.Workers();
    public ImmutableArray<RemoteAttempt> Attempts() => Store.Attempts();

    /// <summary>Records a new enrolment revision, switched off. Any earlier revision of the same worker stops counting at once.</summary>
    public WorkerEnrollment Enroll(Guid workerId, string certificateSha256, ImmutableArray<RemoteAgent> agents, ImmutableArray<Capability> capabilities)
    {
        var enrollment = Store.Enroll(workerId, certificateSha256, agents, capabilities);
        Drop(workerId, RemoteCodes.WorkerChanged);
        return enrollment;
    }

    public void SetEnabled(Guid workerId, bool enabled)
    {
        // Its connections close even if the change cannot be recorded.
        try { Store.SetEnabled(workerId, enabled); }
        finally { if (!enabled) Drop(workerId, RemoteCodes.WorkerDisabled); }
    }

    /// <summary>Ends the worker's current enrolment for good. When this returns its connections are closed, its open attempts are
    /// Unknown and nothing it sends can be published. If it throws, its connections are closed all the same, but the enrolment
    /// still counts and the worker may reconnect.</summary>
    public void Revoke(Guid workerId)
    {
        try { Store.Revoke(workerId); }
        finally { Drop(workerId, RemoteCodes.WorkerRevoked); }
    }

    // The record changes first, and Join checks it under the same gate, so no connection slips in between the two.
    void Drop(Guid workerId, string code)
    {
        HostLink[] dropped;
        lock (gate) dropped = [.. links.Values.Where(link => link.Enrollment.WorkerId == workerId)];
        foreach (var link in dropped) link.Wire.Close(code);
    }

    /// <summary>One enrolled agent on one worker, as an ordinary seat. A turn never moves to another worker.</summary>
    public IProviderAdapter Seat(Guid workerId, AgentRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        registration.Validate();
        if (workerId == Guid.Empty || !RemoteIdentity.TextOnly(registration.Capabilities)) throw new ContractException(ErrorCode.InvalidInput);
        return new RemoteSeat(this, workerId, registration);
    }

    // Null, or why nothing may start. A null must be paired with Exit, so the records stay open until every user is done.
    internal string? Enter()
    {
        lock (gate)
        {
            if (store is null) return RemoteCodes.Disabled;
            if (disposed) return RemoteCodes.HostStopped;
            active++;
            return null;
        }
    }

    internal void Exit()
    {
        lock (gate)
            if (--active == 0 && disposed) drained.TrySetResult();
    }

    internal HostLink? Link(Guid workerId, Guid agentId)
    {
        lock (gate) return links.GetValueOrDefault((workerId, agentId));
    }

    /// <summary>Authenticates and serves one connection until it ends, then returns the fixed code that says why. The stream is
    /// always closed. Nothing here dials, listens or reconnects.</summary>
    public async Task<string> RunLinkAsync(Stream transport, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (Enter() is { } refusal) { await transport.DisposeAsync(); return refusal; }
        try
        {
            // Counted before authentication: a peer that never finishes its handshake uses a place too, for a bounded time.
            if (Interlocked.Increment(ref connections) > Options.Limits.MaxConnections) { await transport.DisposeAsync(); return RemoteCodes.ConnectionsFull; }
            return await ServeAsync(transport, cancellation);
        }
        catch (RemoteFault fault)
        {
            return stopping.IsCancellationRequested ? RemoteCodes.HostStopped : cancellation.IsCancellationRequested ? RemoteCodes.LinkClosed : fault.Code;
        }
        catch (ContractException) { return RemoteCodes.StoreUnavailable; }
        finally { Interlocked.Decrement(ref connections); Exit(); }
    }

    async Task<string> ServeAsync(Stream transport, CancellationToken cancellation)
    {
        using var late = new CancellationTokenSource(Options.Limits.Handshake, Options.Clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(late.Token, cancellation, stopping.Token);
        WorkerEnrollment? enrollment = null;
        using var wire = await RemoteLink.AuthenticateAsync(transport, Options.Certificate, asHost: true,
            pin => (enrollment = Store.FindLive(pin)) is not null, Options.Limits, Options.Clock, bound.Token);
        using var onCancel = cancellation.UnsafeRegister(_ => wire.Close(RemoteCodes.LinkClosed), null);
        using var onStop = stopping.Token.UnsafeRegister(_ => wire.Close(RemoteCodes.HostStopped), null);
        // The certificate, not anything the peer says, decides which worker this is.
        await wire.SendAsync(FrameKind.HostHello, Wire.Encode(new HostHello(enrollment!.WorkerId, enrollment.Revision)));
        var (_, body) = await wire.ReadAsync(kind => kind == FrameKind.WorkerHello ? RemoteFrames.MaxHello : -1, bound.Token, RemoteCodes.HandshakeTimeout);
        var hello = RemoteFrames.Decode<WorkerHello>(body);
        if (hello.WorkerId != enrollment.WorkerId || hello.EnrollmentRevision != enrollment.Revision) return RemoteCodes.EnrollmentMismatch;
        if (hello.Agent is not { Enabled: true, PolicyStatus: Entitlement.Permitted } ||
            !enrollment.Agents.Contains(new(hello.Agent.AgentId, hello.Agent.ProviderId, hello.Agent.ModelId))) return RemoteCodes.AgentRefused;

        var link = new HostLink(wire, enrollment, hello);
        if (!Join(link)) return RemoteCodes.WorkerRevoked;
        var beat = wire.BeatAsync();
        try { await link.ReadAsync(Options.Limits); }
        catch (RemoteFault) { }
        finally
        {
            lock (gate)
                if (links.GetValueOrDefault(link.Key) == link) links.Remove(link.Key);
            wire.Close(RemoteCodes.LinkClosed);
            link.Abandon();
            await beat;
        }
        return wire.Reason;
    }

    // One connection per worker and agent. The newest wins, because a worker that lost its connection may be back before the
    // host has noticed the old one is dead; whatever the old one was doing becomes Unknown.
    bool Join(HostLink link)
    {
        HostLink? replaced;
        lock (gate)
        {
            if (Store.Find(link.Enrollment.WorkerId) is not { Enabled: true, Revoked: false } now || now.Revision != link.Enrollment.Revision) return false;
            links.TryGetValue(link.Key, out replaced);
            links[link.Key] = link;
        }
        replaced?.Wire.Close(RemoteCodes.LinkReplaced);
        return true;
    }

    /// <summary>Closes every connection, waits for open attempts to be settled, then closes the records. Cancel turns first if
    /// their workers should have the chance to confirm a stop; an attempt still open here ends as Unknown.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (active == 0) drained.TrySetResult();
        }
        await stopping.CancelAsync();
        await drained.Task;
        store?.Dispose();
    }
}

// What a worker said about one attempt, or that its connection ended first. Exactly one is set.
internal sealed record Heard(TurnResult? Result, string? Refusal, string? Lost);

// An authenticated worker connection and the attempts sent down it.
internal sealed class HostLink(RemoteLink wire, WorkerEnrollment enrollment, WorkerHello hello)
{
    readonly Dictionary<Guid, (string GrantSha, TaskCompletionSource<Heard> Answer)> waiting = [];
    bool ended;

    internal RemoteLink Wire => wire;
    internal WorkerEnrollment Enrollment => enrollment;
    internal WorkerHello Hello => hello;
    internal (Guid, Guid) Key => (enrollment.WorkerId, hello.Agent.AgentId);

    // Null when the connection has already ended, in which case nothing was sent.
    internal Task<Heard>? Expect(Guid attemptId, string grantSha)
    {
        var answer = new TaskCompletionSource<Heard>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (waiting)
        {
            if (ended) return null;
            waiting.Add(attemptId, (grantSha, answer));
        }
        return answer.Task;
    }

    internal async Task ReadAsync(RemoteLimits limits)
    {
        try
        {
            while (true)
            {
                var (kind, body) = await wire.ReadAsync(k => RemoteFrames.FromWorker(k, limits));
                if (kind == FrameKind.Result) { var f = RemoteFrames.Decode<ResultFrame>(body); Take(f.AttemptId, f.GrantSha256, new(f.Outcome, null, null)); }
                else if (kind == FrameKind.Refusal) { var f = RemoteFrames.Decode<RefusalFrame>(body); Take(f.AttemptId, f.GrantSha256, new(null, f.Code, null)); }
            }
        }
        catch (RemoteFault fault) { wire.Close(fault.Code); throw; }
    }

    // An answer counts once, on the connection its attempt was sent down, for the exact grant. A working worker never sends any
    // other: a late one follows a closed connection. So a stray answer ends the connection rather than being skipped.
    void Take(Guid attemptId, string grantSha, Heard heard)
    {
        TaskCompletionSource<Heard> answer;
        lock (waiting)
        {
            if (!waiting.TryGetValue(attemptId, out var expected) || expected.GrantSha != grantSha) throw new RemoteFault(RemoteCodes.ResultRefused);
            waiting.Remove(attemptId);
            answer = expected.Answer;
        }
        answer.TrySetResult(heard);
    }

    internal void Abandon()
    {
        TaskCompletionSource<Heard>[] left;
        lock (waiting)
        {
            ended = true;
            left = [.. waiting.Values.Select(entry => entry.Answer)];
            waiting.Clear();
        }
        foreach (var answer in left) answer.TrySetResult(new(null, null, wire.Reason));
    }
}
