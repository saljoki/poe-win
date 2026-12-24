using System.Diagnostics;
using Poe.Contracts;

namespace Poe.Runtime.Remote.Tests;

// One claim, one attempt, one settlement, whatever arrives and in whatever order.
internal static class FencingChecks
{
    internal static async Task OneClaimRunsOnce()
    {
        await using var rig = new Rig(host: Rig.Limits with { MaxInFlightPerWorker = 4 }, worker: Rig.Limits with { MaxInFlightPerWorker = 4 });
        await rig.ConnectAsync();
        var seat = rig.Seat();
        var turn = rig.Turn();
        Expect.Same(TurnStatus.Success, (await Expect.Soon(seat.InvokeAsync(turn, default), "first")).Status, "the first use of a claim");
        Expect.Stopped(await seat.InvokeAsync(turn, default), TurnStatus.Denied, RemoteCodes.ClaimUsed, "the second use of a claim");
        // Even a fresh claim does not run a turn again once it has ended any way but a confirmed stop.
        rig.Authority.Claims[turn.TurnId] = Guid.NewGuid();
        Expect.Stopped(await seat.InvokeAsync(turn, default), TurnStatus.Denied, RemoteCodes.TurnUsed, "a finished turn under a new claim");

        // The same claim presented at the same moment, many times over.
        for (int round = 0; round < 10; round++)
        {
            int before = rig.Provider.Runs;
            var contested = rig.Turn();
            using var together = new Barrier(4);
            var results = await Expect.Soon(Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () => { together.SignalAndWait(); return await seat.InvokeAsync(contested, default); }))), "contested claim");
            Expect.Same(1, results.Count(r => r.Status == TurnStatus.Success), "winners of a contested claim");
            Expect.That(results.Where(r => r.Status != TurnStatus.Success).All(r => r is { Status: TurnStatus.Denied, DiagnosticCode: RemoteCodes.ClaimUsed }), "a loser was not refused");
            Expect.Same(before + 1, rig.Provider.Runs, "runs for a contested claim");
        }
        Expect.That(rig.Host.Attempts().All(a => a.Status == TurnStatus.Success), "an attempt was left open");
    }

    internal static async Task TwoWorkersRace()
    {
        await using var rig = new Rig();
        rig.Host.Enroll(Rig.B, RemoteIdentity.Pin(Certificates.WorkerB), [Rig.Enrolled], [Capability.StructuredResponse]);
        rig.Host.SetEnabled(Rig.B, true);
        var second = rig.OpenWorker(rig.Folder.File("b.sqlite"), o => o with { Certificate = Certificates.WorkerB, WorkerId = Rig.B }, rig.ProviderB);
        await rig.ConnectAsync();
        await rig.ConnectAsync(second, Rig.B);
        rig.Provider.Answer = (_, _) => Task.FromResult(Provider.Text("from a"));
        rig.ProviderB.Answer = (_, _) => Task.FromResult(Provider.Text("from b"));
        for (int round = 0; round < 20; round++)
        {
            int before = rig.Provider.Runs + rig.ProviderB.Runs;
            var turn = rig.Turn();
            using var together = new Barrier(2);
            Task<TurnResult> Offer(Guid worker) => Task.Run(async () => { together.SignalAndWait(); return await rig.Seat(worker).InvokeAsync(turn, default); });
            var a = Offer(Rig.A);
            var b = Offer(Rig.B);
            var results = await Expect.Soon(Task.WhenAll(a, b), "two workers");
            Expect.Same(before + 1, rig.Provider.Runs + rig.ProviderB.Runs, "runs for one claim on two workers");
            var attempt = rig.Attempt(turn);
            var (won, lost) = attempt.WorkerId == Rig.A ? (results[0], results[1]) : (results[1], results[0]);
            Expect.Same(attempt.WorkerId == Rig.A ? "from a" : "from b", won.Answer, "the winner's answer");
            Expect.Stopped(lost, TurnStatus.Denied, RemoteCodes.ClaimUsed, "the losing worker");
        }
        await second.DisposeAsync();
    }

    internal static async Task RefusedResults()
    {
        await using var rig = new Rig();
        rig.Host.Enroll(Rig.B, RemoteIdentity.Pin(Certificates.WorkerB), [Rig.Enrolled], [Capability.StructuredResponse]);
        rig.Host.SetEnabled(Rig.B, true);
        async Task<(Rogue Peer, Task<string> Link)> Join(bool b = false)
        {
            var before = rig.Host.Link(b ? Rig.B : Rig.A, Rig.AgentId);
            var duplex = new Duplex();
            var link = rig.Host.RunLinkAsync(duplex.Host, default);
            var rogue = b ? await Rogue.JoinAsync(rig, duplex, Certificates.WorkerB, Rig.B) : await Rogue.JoinAsync(rig, duplex);
            await rig.Joined(before, b ? Rig.B : Rig.A);
            return (rogue, link);
        }
        ResultFrame Answer(RemoteGrant grant, string text) => new(grant.AttemptId, grant.Sha256(), Provider.Text(text));

        // Duplicate: the first answer counts, the second ends the connection and changes nothing.
        var (rogue, link) = await Join();
        var turn = rig.Turn();
        var pending = rig.Seat().InvokeAsync(turn, default);
        var grant = (await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch)).Grant;
        await rogue.SendAsync(FrameKind.Result, Answer(grant, "first"));
        await rogue.SendAsync(FrameKind.Result, Answer(grant, "second"));
        Expect.Same("first", (await Expect.Soon(pending, "duplicate")).Answer, "the published answer");
        Expect.Same(RemoteCodes.ResultRefused, await Expect.Soon(link, "duplicate"), "a duplicate answer");
        Expect.That(rig.Attempt(turn) is { Status: TurnStatus.Success }, "the record changed after a duplicate");

        // Wrong attempt, and the right attempt with another grant's digest.
        foreach (var forge in new Func<RemoteGrant, ResultFrame>[]
        {
            g => new(Guid.NewGuid(), g.Sha256(), Provider.Text("forged")),
            g => new(g.AttemptId, (g with { ClaimToken = Guid.NewGuid() }).Sha256(), Provider.Text("forged")),
            g => new(g.AttemptId, (g with { EnrollmentRevision = 2 }).Sha256(), Provider.Text("forged")),
        })
        {
            (rogue, link) = await Join();
            turn = rig.Turn();
            pending = rig.Seat().InvokeAsync(turn, default);
            grant = (await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch)).Grant;
            await rogue.SendAsync(FrameKind.Result, forge(grant));
            Expect.Stopped(await Expect.Soon(pending, "forged"), TurnStatus.Unknown, RemoteCodes.ResultRefused, "a forged answer");
            Expect.Same(RemoteCodes.ResultRefused, await Expect.Soon(link, "forged"), "the connection of a forged answer");
        }

        // Foreign: worker B answers, exactly, for an attempt that belongs to worker A. A's attempt is untouched and still answers.
        (rogue, link) = await Join();
        var (thief, thiefLink) = await Join(b: true);
        turn = rig.Turn();
        pending = rig.Seat().InvokeAsync(turn, default);
        grant = (await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch)).Grant;
        await thief.SendAsync(FrameKind.Result, Answer(grant, "stolen"));
        Expect.Same(RemoteCodes.ResultRefused, await Expect.Soon(thiefLink, "foreign"), "another worker's answer");
        Expect.That(!pending.IsCompleted && rig.Attempt(turn).Status is null, "another worker settled the attempt");
        await rogue.SendAsync(FrameKind.Result, Answer(grant, "genuine"));
        Expect.Same("genuine", (await Expect.Soon(pending, "genuine")).Answer, "the owner's answer");

        // Late: the attempt has ended, the worker reconnects and offers the answer it still holds.
        turn = rig.Turn();
        pending = rig.Seat().InvokeAsync(turn, default);
        grant = (await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch)).Grant;
        rogue.Dispose();
        Expect.Stopped(await Expect.Soon(pending, "cut"), TurnStatus.Unknown, RemoteCodes.LinkClosed, "a worker that left");
        var ended = rig.Attempt(turn);
        (rogue, link) = await Join();
        await rogue.SendAsync(FrameKind.Result, Answer(grant, "late"));
        Expect.Same(RemoteCodes.ResultRefused, await Expect.Soon(link, "late"), "a late answer");
        Expect.Same(ended, rig.Attempt(turn), "the record after a late answer");

        // A refusal is held to the same rule, and one that says the grant had already run is not a clean refusal.
        foreach (var (code, status) in new[] { (RemoteCodes.Busy, TurnStatus.Denied), (RemoteCodes.GrantReplayed, TurnStatus.Unknown) })
        {
            (rogue, link) = await Join();
            turn = rig.Turn();
            pending = rig.Seat().InvokeAsync(turn, default);
            grant = (await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch)).Grant;
            await rogue.SendAsync(FrameKind.Refusal, new RefusalFrame(grant.AttemptId, grant.Sha256(), code));
            Expect.Stopped(await Expect.Soon(pending, code), status, code, code);
            await rogue.SendAsync(FrameKind.Refusal, new RefusalFrame(grant.AttemptId, grant.Sha256(), code));
            Expect.Same(RemoteCodes.ResultRefused, await Expect.Soon(link, code), "a repeated refusal");
        }

        // The store itself settles once, for the exact grant only, whoever asks.
        var store = rig.Host.Store;
        turn = rig.Turn();
        grant = rig.Grant(turn);
        Expect.Same(null, store.Begin(grant, grant.Sha256(), 7, Rig.Limits), "begin");
        Expect.That(!store.Settle(grant, new string('0', 64), TurnStatus.Success, null, default).First && rig.Attempt(turn).Status is null, "another grant settled the attempt");
        Expect.That(store.Settle(grant, grant.Sha256(), TurnStatus.Failed, "provider.one", default).First, "the first settlement was refused");
        Expect.Same((false, TurnStatus.Failed, "provider.one"), store.Settle(grant, grant.Sha256(), TurnStatus.Success, null, default), "the second settlement");
    }

    internal static async Task WorkerRefusesReplay()
    {
        await using var rig = new Rig(worker: Rig.Limits with { MaxHistory = 2 });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.Answer = async (_, _) => { await release.Task; return Provider.Text("once"); };
        var (host, running) = await GrantChecks.PlayHostAsync(rig.Worker);
        var turn = rig.Turn();
        byte[] bytes = Wire.Encode(turn);
        var grant = rig.Grant(turn, bytes);
        var frame = new DispatchFrame(grant, bytes);
        async Task Replayed(DispatchFrame again, string what)
        {
            await host.SendAsync(FrameKind.Dispatch, again);
            Expect.Same(RemoteCodes.GrantReplayed, (await host.ReadAsync<RefusalFrame>(FrameKind.Refusal)).Code, what);
        }
        await host.SendAsync(FrameKind.Dispatch, frame);
        await Expect.Until(() => rig.Provider.Runs == 1, "first run");
        // While it is still running. "Busy" would be true as well, but it would tell the host that nothing had started.
        await Replayed(frame, "a repeat during the run");
        release.SetResult();
        Expect.Same("once", (await host.ReadAsync<ResultFrame>(FrameKind.Result)).Outcome.Answer, "the first answer");
        await Replayed(frame, "a repeat after the run");
        await Replayed(frame with { Grant = grant with { AttemptId = Guid.NewGuid() } }, "the same claim as a new attempt");
        await Replayed(frame with { Grant = grant with { AttemptId = Guid.NewGuid(), ClaimToken = Guid.NewGuid() } }, "the same turn under a new claim");
        await Replayed(frame with { Grant = grant with { WorkerId = Rig.B } }, "a repeat that is also wrong in another way");
        var another = rig.Turn();
        await Replayed(new(rig.Grant(another) with { ClaimToken = grant.ClaimToken }, Wire.Encode(another)), "the same claim for another room and turn");
        // After it has expired, "expired" would again claim that nothing ran.
        rig.Clock.Advance(61);
        await Replayed(frame, "a repeat after its expiry");

        // The record survives a restart.
        host.Dispose();
        await Expect.Soon(running, "worker end");
        await rig.Worker.DisposeAsync();
        rig.Worker = rig.OpenWorker(rig.Folder.File("worker.sqlite"));
        (host, running) = await GrantChecks.PlayHostAsync(rig.Worker);
        await Replayed(frame, "a repeat after a restart");

        // Two more runs push the first out of history. Its grant stays unusable, even if this machine's clock is set back.
        for (int i = 0; i < 2; i++)
        {
            var next = rig.Turn();
            await host.SendAsync(FrameKind.Dispatch, new DispatchFrame(rig.Grant(next), Wire.Encode(next)));
            await host.ReadAsync<ResultFrame>(FrameKind.Result);
        }
        Expect.That(rig.Worker.Runs().Length == 2 && rig.Worker.Runs().All(r => r.AttemptId != grant.AttemptId), "the first run was not removed from history");
        rig.Clock.Advance(-61);
        await host.SendAsync(FrameKind.Dispatch, frame);
        Expect.Same(RemoteCodes.GrantExpired, (await host.ReadAsync<RefusalFrame>(FrameKind.Refusal)).Code, "a forgotten grant with the clock set back");
        Expect.Same(3, rig.Provider.Runs, "provider runs");
        host.Dispose();
    }

    internal static async Task Revocation()
    {
        // During work, three ways an enrolment can stop counting. Each ends the attempt at once, without waiting for the worker.
        foreach (var (end, code) in new (Action<Rig>, string)[]
        {
            (r => r.Host.Revoke(Rig.A), RemoteCodes.WorkerRevoked),
            (r => r.Host.SetEnabled(Rig.A, false), RemoteCodes.WorkerDisabled),
            (r => r.Host.Enroll(Rig.A, RemoteIdentity.Pin(Certificates.WorkerA), [Rig.Enrolled], []), RemoteCodes.WorkerChanged),
        })
        {
            await using var rig = new Rig();
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Provider.Answer = async (request, token) => { try { return await Provider.UntilStopped(request, token); } finally { stopped.SetResult(); } };
            var session = await rig.ConnectAsync();
            var turn = rig.Turn();
            var pending = rig.Seat().InvokeAsync(turn, default);
            await Expect.Until(() => rig.Provider.Runs == 1, "run");
            end(rig);
            Expect.That(rig.Attempt(turn) is { Status: TurnStatus.Unknown } attempt && attempt.Code == code, code + ": the record when the call returned");
            Expect.Stopped(await Expect.Soon(pending, code), TurnStatus.Unknown, code, code);
            Expect.Same(code, await Expect.Soon(session.Host, code), "the connection");
            await Expect.Soon(stopped.Task, "the provider stopping");
        }

        // A worker that answers after its revocation. The bytes reach the host; the answer does not.
        await using (var rig = new Rig())
        {
            var duplex = new Duplex();
            var link = rig.Host.RunLinkAsync(duplex.Host, default);
            using var rogue = await Rogue.JoinAsync(rig, duplex);
            await Expect.Until(() => rig.Connected(), "rogue joined");
            var turn = rig.Turn();
            var pending = rig.Seat().InvokeAsync(turn, default);
            var grant = (await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch)).Grant;
            // The record alone must be enough, so it changes here without the connection being told.
            rig.Host.Store.Revoke(Rig.A);
            await rogue.SendAsync(FrameKind.Result, new ResultFrame(grant.AttemptId, grant.Sha256(), Provider.Text("after revocation")));
            Expect.Stopped(await Expect.Soon(pending, "answer after revocation"), TurnStatus.Unknown, RemoteCodes.WorkerRevoked, "an answer after revocation");
            Expect.Stopped(await rig.Seat().InvokeAsync(rig.Turn(), default), TurnStatus.Denied, RemoteCodes.WorkerRevoked, "a turn after revocation");
        }

        // The enrolment is checked again in the transaction that records an attempt, whatever the seat read a moment before.
        await using (var rig = new Rig())
        {
            string? Begin(long revision)
            {
                var grant = rig.Grant(rig.Turn()) with { EnrollmentRevision = revision };
                return rig.Host.Store.Begin(grant, grant.Sha256(), 7, Rig.Limits);
            }
            await rig.ConnectAsync();
            // Only the record changes here, so the older revision's connection is still open.
            rig.Host.Store.Enroll(Rig.A, RemoteIdentity.Pin(Certificates.WorkerA), [Rig.Enrolled], [Capability.StructuredResponse]);
            Expect.Same(RemoteCodes.WorkerDisabled, Begin(2), "a revision not yet enabled");
            rig.Host.Store.SetEnabled(Rig.A, true);
            Expect.Same(RemoteCodes.WorkerRevoked, Begin(1), "a grant for an older revision");
            Expect.Stopped(await rig.Seat().InvokeAsync(rig.Turn(), default), TurnStatus.Denied, RemoteCodes.WorkerOffline, "a turn over an older revision's connection");
            Expect.Same(null, Begin(2), "a grant for the current revision");
            rig.Host.Store.Revoke(Rig.A);
            Expect.Same(RemoteCodes.WorkerRevoked, Begin(2), "a grant for a revoked worker");
            Expect.Same(0, rig.Provider.Runs, "provider runs");
        }

        // Revoked between proving its certificate and joining: it never joins.
        await using (var rig = new Rig())
        {
            var duplex = new Duplex();
            var link = rig.Host.RunLinkAsync(duplex.Host, default);
            using var rogue = await Rogue.AsWorkerAsync(duplex.Worker, Certificates.WorkerA);
            await rogue.ReadAsync<HostHello>(FrameKind.HostHello);
            rig.Host.Revoke(Rig.A);
            await rogue.SendAsync(FrameKind.WorkerHello, new WorkerHello(Rig.A, 1, Rig.Agent, ProviderHealth.Ready));
            Expect.Same(RemoteCodes.WorkerRevoked, await Expect.Soon(link, "revoked while joining"), "a worker revoked while joining");
            Expect.That(!rig.Connected(), "a revoked worker joined");
        }

        // Enrolled again between the two: the certificate still counts, but not for this connection's revision.
        await using (var rig = new Rig())
        {
            var duplex = new Duplex();
            var link = rig.Host.RunLinkAsync(duplex.Host, default);
            using var rogue = await Rogue.AsWorkerAsync(duplex.Worker, Certificates.WorkerA);
            await rogue.ReadAsync<HostHello>(FrameKind.HostHello);
            rig.Host.Enroll(Rig.A, RemoteIdentity.Pin(Certificates.WorkerA), [Rig.Enrolled], [Capability.StructuredResponse]);
            rig.Host.SetEnabled(Rig.A, true);
            await rogue.SendAsync(FrameKind.WorkerHello, new WorkerHello(Rig.A, 1, Rig.Agent, ProviderHealth.Ready));
            Expect.Same(RemoteCodes.WorkerRevoked, await Expect.Soon(link, "enrolled again while joining"), "a worker enrolled again while joining");
            Expect.That(!rig.Connected(), "an older revision joined");
        }

        // The connection closes even when the change cannot be recorded, and the caller is told that it was not.
        foreach (var (end, code) in new (Action<Rig>, string)[] { (r => r.Host.Revoke(Rig.A), RemoteCodes.WorkerRevoked), (r => r.Host.SetEnabled(Rig.A, false), RemoteCodes.WorkerDisabled) })
        {
            await using var rig = new Rig();
            var session = await rig.ConnectAsync();
            rig.Host.Store.Dispose();
            Expect.Refused(ErrorCode.Unavailable, () => end(rig), code + " with no records");
            Expect.Same(code, await Expect.Soon(session.Host, code), "the connection after " + code + " could not be recorded");
        }

        // Revoking one worker leaves another's work alone.
        await using (var rig = new Rig())
        {
            rig.Host.Enroll(Rig.B, RemoteIdentity.Pin(Certificates.WorkerB), [Rig.Enrolled], [Capability.StructuredResponse]);
            rig.Host.SetEnabled(Rig.B, true);
            var second = rig.OpenWorker(rig.Folder.File("b.sqlite"), o => o with { Certificate = Certificates.WorkerB, WorkerId = Rig.B }, rig.ProviderB);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.ProviderB.Answer = async (_, _) => { await release.Task; return Provider.Text("unaffected"); };
            await rig.ConnectAsync();
            await rig.ConnectAsync(second, Rig.B);
            var pending = rig.Seat(Rig.B).InvokeAsync(rig.Turn(), default);
            await Expect.Until(() => rig.ProviderB.Runs == 1, "run on b");
            rig.Host.Revoke(Rig.A);
            release.SetResult();
            Expect.Same("unaffected", (await Expect.Soon(pending, "b's answer")).Answer, "the other worker's answer");
            await second.DisposeAsync();
        }
    }

    // Whichever commits first decides, and what the caller sees always matches the record.
    internal static async Task RevocationRacesResult()
    {
        int published = 0, withheld = 0;
        for (int round = 0; round < 30; round++)
        {
            await using var rig = new Rig();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Provider.Answer = async (_, _) => { await release.Task; return Provider.Text("racing"); };
            await rig.ConnectAsync();
            var turn = rig.Turn();
            var pending = rig.Seat().InvokeAsync(turn, default);
            await Expect.Until(() => rig.Provider.Runs == 1, "run");
            // The first round never answers in time and the last always does, so both outcomes are seen on any machine.
            if (round > 0) release.SetResult();
            if (round == 29) await Expect.Until(() => rig.Attempt(turn).Status is not null, "answer recorded");
            // Up to about five milliseconds, which is longer than the answer usually takes to arrive and be recorded.
            long until = Stopwatch.GetTimestamp() + round * Stopwatch.Frequency / 6000;
            while (Stopwatch.GetTimestamp() < until) Thread.SpinWait(20);
            rig.Host.Revoke(Rig.A);
            var recorded = rig.Attempt(turn);
            release.TrySetResult();
            var result = await Expect.Soon(pending, "race");
            Expect.Same(recorded, rig.Attempt(turn), "the record moved after Revoke returned");
            if (recorded.Status == TurnStatus.Success) { published++; Expect.Same("racing", result.Answer, "a recorded answer"); }
            else { withheld++; Expect.Stopped(result, TurnStatus.Unknown, RemoteCodes.WorkerRevoked, "a withheld answer"); }
        }
        Expect.That(published > 0 && withheld > 0, $"one side always won: {published} published, {withheld} withheld");
    }
}
