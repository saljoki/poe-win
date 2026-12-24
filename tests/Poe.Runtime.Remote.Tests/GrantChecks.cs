using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Policy;

namespace Poe.Runtime.Remote.Tests;

// What a grant binds, who decides it, and what is refused before anything runs.
internal static class GrantChecks
{
    // A genuine host connection driven by the test, to send a worker grants no genuine host would issue.
    internal static async Task<(Rogue Host, Task<string> Running)> PlayHostAsync(RemoteWorker worker)
    {
        var duplex = new Duplex();
        var running = worker.RunAsync(duplex.Worker, default);
        var host = await Rogue.AsHostAsync(duplex.Host, Certificates.Host);
        await host.SendAsync(FrameKind.HostHello, new HostHello(Rig.A, 1));
        await host.ReadAsync<WorkerHello>(FrameKind.WorkerHello);
        return (host, running);
    }

    internal static async Task WorkerChecksEveryField()
    {
        await using var rig = new Rig();
        var (host, running) = await PlayHostAsync(rig.Worker);
        using var _ = host;
        async Task Refused(string code, Func<RemoteGrant, RemoteGrant> change, string what, Func<TurnRequest, byte[]>? encode = null, TurnRequest? request = null)
        {
            request ??= rig.Turn();
            var bytes = (encode ?? (r => Wire.Encode(r)))(request);
            var grant = change(rig.Grant(request, bytes));
            await host.SendAsync(FrameKind.Dispatch, new DispatchFrame(grant, bytes));
            var refusal = await host.ReadAsync<RefusalFrame>(FrameKind.Refusal);
            Expect.Same(code, refusal.Code, what);
            Expect.That(refusal.AttemptId == grant.AttemptId && refusal.GrantSha256 == grant.Sha256(), what + ": the refusal names another grant");
            Expect.Same(0, rig.Provider.Runs, what + ": provider runs");
            Expect.That(rig.Worker.Runs().IsEmpty, what + ": recorded a run");
        }

        await Refused(RemoteCodes.GrantMismatch, g => g with { WorkerId = Rig.B }, "another worker");
        await Refused(RemoteCodes.GrantMismatch, g => g with { EnrollmentRevision = 2 }, "another enrolment revision");
        await Refused(RemoteCodes.GrantMismatch, g => g with { RoomId = Guid.NewGuid() }, "another room");
        await Refused(RemoteCodes.GrantMismatch, g => g with { TurnId = Guid.NewGuid() }, "another turn");
        await Refused(RemoteCodes.GrantMismatch, g => g with { AgentId = Guid.NewGuid() }, "another agent");
        var elsewhere = rig.Turn() with { AgentId = Guid.NewGuid() };
        await Refused(RemoteCodes.GrantMismatch, g => g, "an agent this worker does not run", request: elsewhere);
        await Refused(RemoteCodes.GrantMismatch, g => g with { AgentId = Rig.AgentId }, "a request for an agent the grant does not name", request: elsewhere);
        await Refused(RemoteCodes.RequestMismatch, g => g with { RequestSha256 = new string('0', 64) }, "another request digest");
        await Refused(RemoteCodes.RequestMismatch, g => g with { RequestSha256 = RemoteFrames.Sha256(Wire.Encode(rig.Turn())) }, "a digest of another request");
        await Refused(RemoteCodes.RequestMismatch, g => g, "an unreadable request", _ => "{}"u8.ToArray());
        await Refused(RemoteCodes.BudgetRefused, g => g with { Budget = Rig.Budget with { MaxOutputTokens = Rig.Budget.MaxOutputTokens + 1 } }, "more output than the worker allows");
        await Refused(RemoteCodes.BudgetRefused, g => g with { Budget = Rig.Budget with { MaxWallSeconds = Rig.Budget.MaxWallSeconds + 1 } }, "more time than the worker allows");
        await Refused(RemoteCodes.BudgetRefused, g => g with { Budget = Rig.Budget with { MaxToolCalls = 1 } }, "a tool call");
        await Refused(RemoteCodes.GrantMismatch, g => g with { ExpiresUtc = g.ExpiresUtc.AddTicks(1) }, "an expiry after the request's deadline");
        await Refused(RemoteCodes.GrantMismatch, g => g with { Budget = Rig.Budget with { MaxWallSeconds = 59 } }, "a life longer than its own budget");
        await Refused(RemoteCodes.GrantExpired, g => g with { IssuedUtc = g.IssuedUtc.AddSeconds(-60), ExpiresUtc = rig.Clock.GetUtcNow() }, "a grant that expires this instant");
        await Refused(RemoteCodes.ClockSkew, g => g with { IssuedUtc = g.IssuedUtc.AddSeconds(30).AddTicks(1) }, "a grant from the future");
        await Refused(RemoteCodes.CapabilityRefused, g => g, "tools", request: rig.Turn(capabilities: [Capability.ReadOnlyTools]));
        await Refused(RemoteCodes.CapabilityRefused, g => g, "streaming", request: rig.Turn(capabilities: [Capability.StructuredResponse, Capability.Streaming]));

        // Positive control: the same frame unchanged runs, at the edge of what is allowed.
        var turn = rig.Turn();
        var good = rig.Grant(turn) with { IssuedUtc = rig.Clock.GetUtcNow().AddSeconds(30) };
        await host.SendAsync(FrameKind.Dispatch, new DispatchFrame(good, Wire.Encode(turn)));
        var result = await host.ReadAsync<ResultFrame>(FrameKind.Result);
        Expect.That(result.Outcome.Status == TurnStatus.Success && result.AttemptId == good.AttemptId && result.GrantSha256 == good.Sha256() && rig.Provider.Runs == 1, "the genuine grant did not run");

        // Empty identifiers never reach those checks: the frame itself is malformed.
        foreach (var broken in new Func<RemoteGrant, RemoteGrant>[] { g => g with { AttemptId = Guid.Empty }, g => g with { ClaimToken = Guid.Empty }, g => g with { ExpiresUtc = g.IssuedUtc } })
        {
            await using var other = new Rig();
            var (peer, ends) = await PlayHostAsync(other.Worker);
            var request = other.Turn();
            var genuine = other.Grant(request);
            string text = System.Text.Encoding.UTF8.GetString(Wire.Encode(new DispatchFrame(genuine, Wire.Encode(request))));
            var bad = broken(genuine);
            foreach (var (from, to) in new[] { (genuine.AttemptId.ToString(), bad.AttemptId.ToString()), (genuine.ClaimToken.ToString(), bad.ClaimToken.ToString()),
                (Stamp(genuine.ExpiresUtc), Stamp(bad.ExpiresUtc)) }) text = text.Replace(from, to);
            await peer.SendAsync(FrameKind.Dispatch, System.Text.Encoding.UTF8.GetBytes(text));
            Expect.Same(RemoteCodes.FrameInvalid, await Expect.Soon(ends, "malformed grant"), "a malformed grant");
            Expect.Same(0, other.Provider.Runs, "a malformed grant ran");
            peer.Dispose();
        }
        static string Stamp(DateTimeOffset at) => System.Text.Json.JsonSerializer.Serialize(at.UtcDateTime);
    }

    internal static async Task AuthorityDecides()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();
        var seat = rig.Seat();
        async Task Denied(string code, Action prepare, Action restore, string what)
        {
            var turn = rig.Turn();
            prepare();
            Expect.Stopped(await seat.InvokeAsync(turn, default), TurnStatus.Denied, code, what);
            restore();
            Expect.That(rig.Host.Attempts().IsEmpty && rig.Provider.Runs == 0, what + ": something was recorded or run");
        }
        await Denied(RemoteCodes.PolicyDenied, () => rig.Authority.Permit = false, () => rig.Authority.Permit = true, "a policy refusal");
        await Denied(RemoteCodes.PolicyDenied, () => rig.Authority.Fault = new InvalidOperationException(), () => rig.Authority.Fault = null, "a policy that throws");
        await Denied(RemoteCodes.PolicyDenied, () => rig.Authority.Outcome = PolicyOutcome.WaitingApproval, () => rig.Authority.Outcome = PolicyOutcome.Permitted, "a policy that names the capability but does not permit it yet");
        await Denied(RemoteCodes.PolicyDenied, () => rig.Authority.Effective = [PolicyCapabilities.TurnText], () => rig.Authority.Effective = [PolicyCapabilities.TurnStructured], "a policy without the capability this turn needs");
        var unclaimed = rig.Turn();
        rig.Authority.Claims.Clear();
        Expect.Stopped(await seat.InvokeAsync(unclaimed, default), TurnStatus.Denied, RemoteCodes.ClaimMissing, "a turn the host has not claimed");
        rig.Authority.Claims[unclaimed.TurnId] = Guid.Empty;
        Expect.Stopped(await seat.InvokeAsync(unclaimed, default), TurnStatus.Denied, RemoteCodes.ClaimMissing, "an empty claim");

        // The policy is asked about exactly what the worker will be granted, and again before anything is published.
        rig.Authority.Asked.Clear();
        var sent = rig.Turn(seconds: 30);
        RemoteTurnScope[] asked = [];
        rig.Provider.Answer = (_, _) => { asked = [.. rig.Authority.Asked]; return Task.FromResult(Provider.Text("ok")); };
        Expect.Same(TurnStatus.Success, (await Expect.Soon(seat.InvokeAsync(sent, default), "permitted turn")).Status, "a permitted turn");
        var attempt = rig.Attempt(sent);
        Expect.That(asked is [var scope] && scope == new RemoteTurnScope(Rig.A, 1, sent.RoomId, sent.TurnId, sent.AgentId, attempt.ClaimToken, attempt.RequestSha256, Rig.Budget, sent.DeadlineUtc, PolicyCapabilities.TurnStructured),
            "the policy was asked about something else");
        Expect.Same(2, rig.Authority.Asked.Count, "policy decisions for one turn");
        // A long deadline is cut to the budget's wall time.
        var longTurn = rig.Turn(seconds: 600);
        await Expect.Soon(seat.InvokeAsync(longTurn, default), "long turn");
        Expect.Same(longTurn.DeadlineUtc.AddSeconds(-480), rig.Attempt(longTurn).ExpiresUtc, "expiry of a long turn");

        // Authority that changes while the worker is busy withholds the answer.
        async Task Changed(Action<TurnRequest> change, Action restore, string what)
        {
            var turn = rig.Turn();
            rig.Provider.Answer = (_, _) => { change(turn); return Task.FromResult(Provider.Text("withheld")); };
            Expect.Stopped(await Expect.Soon(seat.InvokeAsync(turn, default), what), TurnStatus.Denied, RemoteCodes.AuthorityChanged, what);
            Expect.That(rig.Attempt(turn) is { Status: TurnStatus.Denied, Code: RemoteCodes.AuthorityChanged }, what + ": record");
            restore();
        }
        await Changed(_ => rig.Authority.Permit = false, () => rig.Authority.Permit = true, "policy withdrawn during the turn");
        await Changed(_ => rig.Authority.Revision = 8, () => rig.Authority.Revision = 7, "a new grant revision during the turn");
        await Changed(turn => rig.Authority.Claims.TryRemove(turn.TurnId, out _), () => { }, "a claim closed during the turn");
        await Changed(turn => rig.Authority.Claims[turn.TurnId] = Guid.NewGuid(), () => { }, "a claim replaced during the turn");
    }

    // C28's own engine, asked the way the desktop's RoomTurnAuthority asks it.
    sealed class Engine(FixturePolicyService policy, Guid room, ImmutableArray<string> granted) : IRemoteTurnAuthority
    {
        readonly AgentPolicyPin pin = FixturePolicyService.CreateSyntheticPin(Rig.AgentId, Rig.ProviderId, advertised: granted);
        internal void Grant() => policy.Grants.Issue(new(room, null, Rig.AgentId), granted, [], FixturePolicyService.DefaultPolicyVersion, policy.Clock.GetUtcNow().AddHours(1));
        internal void Withdraw() => policy.Grants.RevokeScope(room, Rig.AgentId);
        public Guid? ClaimToken(TurnRequest request) => request.TurnId;
        public PolicyEvaluation Authorize(RemoteTurnScope scope) => policy.Engine.AuthorizeTurn(new(policy.Operator, policy.ProjectId, scope.RoomId, scope.TurnId, 1, 1,
            RoomMode.Roundtable, Classification.NonSensitive, FixturePolicyService.DefaultPolicyVersion, 2, 1, 1, 1, 1, pin, pin.ComputeIdentityDigest(), 1, [pin.ProviderId],
            granted, granted, new(100_000, 0, 100_000, 0, 1000, scope.Budget.MaxOutputTokens, 0, scope.Budget.MaxWallSeconds, false)));
    }

    internal static async Task PolicyEngineDecides()
    {
        // The first pair is what the desktop issues for its rooms, and the kind of turn it asks for.
        ImmutableArray<string> desktop = PolicyCapabilities.Canonical([PolicyCapabilities.ParticipantsN, PolicyCapabilities.TurnStructured]), text = [PolicyCapabilities.TurnText];
        foreach (var (granted, asked, permitted) in new (ImmutableArray<string>, ImmutableArray<Capability>, bool)[]
            { (desktop, [Capability.StructuredResponse], true), (desktop, [], false), (text, [], true), (text, [Capability.StructuredResponse], false) })
        {
            string what = $"[{string.Join(", ", granted)}] and a turn that asks for [{string.Join(", ", asked)}]";
            await using var rig = new Rig();
            var room = Guid.NewGuid();
            var engine = new Engine(new(initialUtc: rig.Clock.GetUtcNow()), room, granted);
            await rig.Host.DisposeAsync();
            rig.Host = RemoteHost.Open(rig.HostOptions(rig.Folder.File("host.sqlite")) with { Authority = engine });
            await rig.ConnectAsync();
            Expect.Stopped(await rig.Seat().InvokeAsync(rig.Turn(room, capabilities: asked), default), TurnStatus.Denied, RemoteCodes.PolicyDenied, "no grant yet: " + what);
            engine.Grant();
            var result = await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(room, capabilities: asked), default), what);
            if (!permitted) { Expect.Stopped(result, TurnStatus.Denied, RemoteCodes.PolicyDenied, what); continue; }
            Expect.Same("synthetic answer", result.Answer, what);
            rig.Provider.Answer = (_, _) => { engine.Withdraw(); return Task.FromResult(Provider.Text("withheld")); };
            Expect.Stopped(await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(room, capabilities: asked), default), what), TurnStatus.Denied, RemoteCodes.AuthorityChanged, "a grant withdrawn during the turn");
        }
    }

    internal static async Task CapabilityMatching()
    {
        await using var rig = new Rig();
        int runs = 0;
        async Task Refused(IProviderAdapter seat, TurnRequest request, string code, string what)
        {
            Expect.Stopped(await seat.InvokeAsync(request, default), TurnStatus.Denied, code, what);
            Expect.That(rig.Host.Attempts().Length == runs && rig.Provider.Runs == runs, what + ": something was recorded or run");
        }
        await rig.ConnectAsync();
        await Refused(rig.Host.Seat(Rig.A, Rig.Agent with { ModelId = "another-model" }), rig.Turn(), RemoteCodes.AgentRefused, "a model the worker is not enrolled for");
        await Refused(rig.Host.Seat(Rig.A, Rig.Agent with { ProviderId = Guid.NewGuid() }), rig.Turn(), RemoteCodes.AgentRefused, "a provider the worker is not enrolled for");
        var other = Guid.NewGuid();
        await Refused(rig.Host.Seat(Rig.A, Rig.Agent with { AgentId = other }), rig.Turn() with { AgentId = other }, RemoteCodes.AgentRefused, "an agent the worker is not enrolled for");
        await Refused(rig.Seat(), rig.Turn() with { AgentId = other }, RemoteCodes.AgentRefused, "a request for another seat");
        await Refused(rig.Host.Seat(Rig.A, Rig.Agent with { Enabled = false }), rig.Turn(), RemoteCodes.AgentRefused, "a seat the host has disabled");
        await Refused(rig.Host.Seat(Rig.B, Rig.Agent), rig.Turn(), RemoteCodes.AgentRefused, "a worker nobody enrolled");
        // Enrolled, offered and granted, but absent from the host's own registration of the agent. Plain text needs none of them.
        var local = rig.Host.Seat(Rig.A, Rig.Agent with { Capabilities = [] });
        await Refused(local, rig.Turn(), RemoteCodes.CapabilityRefused, "a capability the host has not registered");
        rig.Authority.Effective = [PolicyCapabilities.TurnText];
        runs++;
        Expect.Same(TurnStatus.Success, (await Expect.Soon(local.InvokeAsync(rig.Turn(capabilities: []), default), "local plain turn")).Status, "plain text on a seat registered without capabilities");
        rig.Authority.Effective = [PolicyCapabilities.TurnStructured];
        runs++;
        Expect.Same(TurnStatus.Success, (await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(), default), "registered turn")).Status, "a capability all three sides have");
        await Refused(rig.Seat(), rig.Turn(capabilities: [Capability.ReadOnlyTools]), RemoteCodes.CapabilityRefused, "tools");
        await Refused(rig.Seat(), rig.Turn(capabilities: [Capability.StructuredResponse, Capability.Streaming]), RemoteCodes.CapabilityRefused, "streaming");

        // Enrolled for the capability, but the worker does not offer it.
        await rig.Worker.DisposeAsync();
        await Expect.Until(() => !rig.Connected(), "worker gone");
        rig.Provider.Registration = Rig.Agent with { Capabilities = [] };
        rig.Worker = rig.OpenWorker(rig.Folder.File("worker.sqlite"));
        var session = await rig.ConnectAsync();
        await Refused(rig.Seat(), rig.Turn(), RemoteCodes.CapabilityRefused, "a capability the worker does not offer");
        // A turn that asks for no capability is plain text, which the policy must grant as well.
        await Refused(rig.Seat(), rig.Turn(capabilities: []), RemoteCodes.PolicyDenied, "plain text the policy does not grant");
        rig.Authority.Effective = [PolicyCapabilities.TurnText];
        runs++;
        Expect.Same(TurnStatus.Success, (await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(capabilities: []), default), "plain turn")).Status, "a turn that needs no capability");

        // Offered by the worker, but the operator did not enrol it.
        rig.Host.Enroll(Rig.A, RemoteIdentity.Pin(Certificates.WorkerA), [Rig.Enrolled], []);
        rig.Host.SetEnabled(Rig.A, true);
        await Expect.Soon(session.Worker, "old revision ends");
        rig.Provider.Registration = Rig.Agent;
        var second = rig.OpenWorker(rig.Folder.File("second.sqlite"), o => o with { EnrollmentRevision = 2 });
        await rig.ConnectAsync(second);
        await Refused(rig.Seat(), rig.Turn(), RemoteCodes.CapabilityRefused, "a capability the operator did not enrol");
        await second.DisposeAsync();
    }

    internal static async Task RoomsStayApart()
    {
        await using var rig = new Rig(host: Rig.Limits with { MaxInFlightPerWorker = 2 }, worker: Rig.Limits with { MaxInFlightPerWorker = 2 });
        Guid roomOne = Guid.NewGuid(), roomTwo = Guid.NewGuid();

        // A request that quotes another room is refused by the contract before anything else happens.
        var mixed = rig.Turn(roomOne) with { RoomId = roomTwo };
        try { await rig.Seat().InvokeAsync(mixed, default); throw new InvalidOperationException("a request quoting another room was accepted"); }
        catch (ContractException e) { Expect.Same(ErrorCode.InvalidInput, e.Code, "a request quoting another room"); }

        // One claim cannot serve two rooms.
        var session = await rig.ConnectAsync();
        TurnRequest first = rig.Turn(roomOne), second = rig.Turn(roomTwo);
        rig.Authority.Claims[second.TurnId] = rig.Authority.Claims[first.TurnId];
        Expect.Same(TurnStatus.Success, (await Expect.Soon(rig.Seat().InvokeAsync(first, default), "first room")).Status, "the first room's turn");
        Expect.Stopped(await rig.Seat().InvokeAsync(second, default), TurnStatus.Denied, RemoteCodes.ClaimUsed, "the same claim in another room");

        // Two rooms at once on one worker: each gets its own answer.
        rig.Provider.Answer = (request, _) => Task.FromResult(Provider.Text("for " + request.RoomId));
        first = rig.Turn(roomOne); second = rig.Turn(roomTwo);
        var answers = await Expect.Soon(Task.WhenAll(rig.Seat().InvokeAsync(first, default), rig.Seat().InvokeAsync(second, default)), "two rooms");
        Expect.That(answers[0].Answer == "for " + roomOne && answers[1].Answer == "for " + roomTwo, "an answer reached the wrong room");
        await Expect.Soon(rig.Worker.DisposeAsync().AsTask(), "worker shutdown");
        await Expect.Soon(session.Host, "worker left");

        // A worker holding work from two rooms tries to answer one with the other's grant. Neither answer is taken.
        foreach (bool swapAttempt in new[] { true, false })
        {
            var duplex = new Duplex();
            var link = rig.Host.RunLinkAsync(duplex.Host, default);
            using var rogue = await Rogue.JoinAsync(rig, duplex);
            await Expect.Until(() => rig.Connected(), "rogue joined");
            first = rig.Turn(roomOne); second = rig.Turn(roomTwo);
            var one = rig.Seat().InvokeAsync(first, default);
            var grantOne = (await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch)).Grant;
            var two = rig.Seat().InvokeAsync(second, default);
            var grantTwo = (await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch)).Grant;
            await rogue.SendAsync(FrameKind.Result, new ResultFrame(swapAttempt ? grantTwo.AttemptId : grantOne.AttemptId, swapAttempt ? grantOne.Sha256() : grantTwo.Sha256(), Provider.Text("swapped")));
            Expect.Same(RemoteCodes.ResultRefused, await Expect.Soon(link, "swapped answer"), "a swapped answer");
            Expect.Stopped(await Expect.Soon(one, "room one"), TurnStatus.Unknown, RemoteCodes.ResultRefused, "room one after a swapped answer");
            Expect.Stopped(await Expect.Soon(two, "room two"), TurnStatus.Unknown, RemoteCodes.ResultRefused, "room two after a swapped answer");
        }
    }
}
