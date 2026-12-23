using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Runtime.Remote.Tests;

// Cancellation, deadlines, faults, disconnection and slow peers. A confirmed stop is Cancelled; everything uncertain is Unknown.
internal static class InterruptionChecks
{
    static readonly double HostGrace = (Rig.Limits.StopGrace + Rig.Limits.Write).TotalSeconds;

    static async Task<(Rogue Peer, Task<string> Link)> RogueAsync(Rig rig)
    {
        var before = rig.Host.Link(Rig.A, Rig.AgentId);
        var duplex = new Duplex();
        var link = rig.Host.RunLinkAsync(duplex.Host, default);
        var rogue = await Rogue.JoinAsync(rig, duplex);
        await rig.Joined(before);
        return (rogue, link);
    }

    internal static async Task CancelAcknowledged()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();
        var seat = rig.Seat();

        // Before anything is recorded a cancellation simply escapes.
        using (var early = new CancellationTokenSource())
        {
            early.Cancel();
            try { await seat.InvokeAsync(rig.Turn(), early.Token); throw new InvalidOperationException("a cancelled turn started"); }
            catch (OperationCanceledException e) { Expect.Same(early.Token, e.CancellationToken, "the token of an early cancel"); }
            Expect.That(rig.Host.Attempts().IsEmpty, "a cancelled turn was recorded");
        }

        // A provider may confirm by letting the cancellation escape or by returning Cancelled.
        foreach (var confirm in new Func<TurnRequest, CancellationToken, Task<TurnResult>>[]
        {
            Provider.UntilStopped,
            async (_, token) => { await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }); return new(TurnStatus.Cancelled, null, new(5, 1), null, []); }
        })
        {
            rig.Provider.Answer = confirm;
            int before = rig.Provider.Runs;
            var turn = rig.Turn();
            using var cancel = new CancellationTokenSource();
            var pending = seat.InvokeAsync(turn, cancel.Token);
            await Expect.Until(() => rig.Provider.Runs == before + 1, "run");
            Expect.That(!pending.IsCompleted, "the turn ended early");
            cancel.Cancel();
            Expect.Stopped(await Expect.Soon(pending, "confirmed stop"), TurnStatus.Cancelled, null, "a confirmed stop");
            Expect.That(rig.Attempt(turn) is { Status: TurnStatus.Cancelled } && rig.Worker.Runs()[^1].Status == TurnStatus.Cancelled, "the records of a confirmed stop");
            Expect.That(rig.Connected(), "a confirmed stop ended the connection");

            // The host may put this turn back in its queue. It needs a new claim; the old one is spent.
            rig.Provider.Answer = (_, _) => Task.FromResult(Provider.Text("resumed"));
            Expect.Stopped(await seat.InvokeAsync(turn, default), TurnStatus.Denied, RemoteCodes.ClaimUsed, "a stopped turn under its old claim");
            rig.Authority.Claims[turn.TurnId] = Guid.NewGuid();
            Expect.Same("resumed", (await Expect.Soon(seat.InvokeAsync(turn, default), "resumed turn")).Answer, "a stopped turn under a new claim");
        }

        // A cancel for another grant, or for an attempt this worker does not have, stops nothing.
        await using var other = new Rig();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        other.Provider.Answer = async (_, token) => { await release.Task.WaitAsync(token); return Provider.Text("undisturbed"); };
        var (host, _) = await GrantChecks.PlayHostAsync(other.Worker);
        var request = other.Turn();
        var grant = other.Grant(request);
        await host.SendAsync(FrameKind.Dispatch, new DispatchFrame(grant, Wire.Encode(request)));
        await Expect.Until(() => other.Provider.Runs == 1, "run");
        await host.SendAsync(FrameKind.Cancel, new CancelFrame(grant.AttemptId, new string('0', 64)));
        await host.SendAsync(FrameKind.Cancel, new CancelFrame(Guid.NewGuid(), grant.Sha256()));
        // Refused only after both cancels have been read, so they have had their chance by then.
        await host.SendAsync(FrameKind.Dispatch, new DispatchFrame(grant, Wire.Encode(request)));
        await host.ReadAsync<RefusalFrame>(FrameKind.Refusal);
        release.SetResult();
        Expect.Same("undisturbed", (await host.ReadAsync<ResultFrame>(FrameKind.Result)).Outcome.Answer, "a run after cancels meant for others");
        host.Dispose();
    }

    internal static async Task CancelNotAcknowledged()
    {
        // The worker never answers.
        await using (var rig = new Rig())
        {
            var (rogue, link) = await RogueAsync(rig);
            var turn = rig.Turn();
            using var cancel = new CancellationTokenSource();
            var pending = rig.Seat().InvokeAsync(turn, cancel.Token);
            var grant = (await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch)).Grant;
            cancel.Cancel();
            var asked = await rogue.ReadAsync<CancelFrame>(FrameKind.Cancel);
            Expect.That(asked.AttemptId == grant.AttemptId && asked.GrantSha256 == grant.Sha256(), "the cancel names another attempt");
            await rig.Clock.Armed(HostGrace, "host grace");
            rig.Clock.Advance(HostGrace - 1);
            Expect.That(!pending.IsCompleted && rig.Attempt(turn).Status is null, "the host gave up early");
            rig.Clock.Advance(1);
            Expect.Stopped(await Expect.Soon(pending, "unconfirmed stop"), TurnStatus.Unknown, RemoteCodes.StopUnconfirmed, "an unconfirmed stop");
            Expect.Same(RemoteCodes.StopUnconfirmed, await Expect.Soon(link, "link"), "the connection of a worker that will not stop");
            rig.Authority.Claims[turn.TurnId] = Guid.NewGuid();
            Expect.Stopped(await rig.Seat().InvokeAsync(turn, default), TurnStatus.Denied, RemoteCodes.WorkerOffline, "a retry after an unconfirmed stop");
            rogue.Dispose();
        }

        // The worker answers, but its provider ignores the stop. Its place stays taken until it really ends.
        await using (var rig = new Rig())
        {
            await rig.ConnectAsync();
            TaskCompletionSource listening = new(TaskCreationOptions.RunContinuationsAsynchronously), release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Provider.Answer = async (_, token) =>
            {
                token.Register(() => throw new InvalidOperationException("a callback that throws"));
                listening.SetResult();
                await release.Task;
                return Provider.Text("too late");
            };
            var turn = rig.Turn();
            using var cancel = new CancellationTokenSource();
            var pending = rig.Seat().InvokeAsync(turn, cancel.Token);
            await Expect.Soon(listening.Task, "run");
            cancel.Cancel();
            await rig.Clock.Armed(Rig.Limits.StopGrace.TotalSeconds, "worker grace");
            rig.Clock.Advance(Rig.Limits.StopGrace);
            Expect.Stopped(await Expect.Soon(pending, "stubborn provider"), TurnStatus.Unknown, RemoteCodes.StopUnconfirmed, "a provider that ignores its stop");
            Expect.That(rig.Worker.Runs() is [{ Status: TurnStatus.Unknown, Code: RemoteCodes.StopUnconfirmed }], "the worker's record of a stubborn provider");
            rig.Authority.Claims[turn.TurnId] = Guid.NewGuid();
            Expect.Stopped(await rig.Seat().InvokeAsync(turn, default), TurnStatus.Denied, RemoteCodes.TurnUsed, "a retry after an unconfirmed stop");
            Expect.Stopped(await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(), default), "busy"), TurnStatus.Denied, RemoteCodes.Busy, "work for a worker whose provider is still running");
            Expect.Same(1, rig.Provider.Runs, "provider runs");
            release.SetResult();
            rig.Provider.Answer = (_, _) => Task.FromResult(Provider.Text("free again"));
            TurnResult? next = null;
            await Expect.Until(() => (next = rig.Seat().InvokeAsync(rig.Turn(), default).GetAwaiter().GetResult()).DiagnosticCode != RemoteCodes.Busy, "the place freed");
            Expect.Same("free again", next!.Answer, "work once the provider ended");
        }

        // The provider ends on some other cancellation, a time limit of its own for example. That confirms nothing about this stop.
        await using (var rig = new Rig())
        {
            await rig.ConnectAsync();
            rig.Provider.Answer = async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { });
                throw new OperationCanceledException(new CancellationToken(true));
            };
            using var cancel = new CancellationTokenSource();
            var pending = rig.Seat().InvokeAsync(rig.Turn(), cancel.Token);
            await Expect.Until(() => rig.Provider.Runs == 1, "run");
            cancel.Cancel();
            Expect.Stopped(await Expect.Soon(pending, "another cancellation"), TurnStatus.Unknown, RemoteCodes.ProviderDiagnostic, "a stop that ended on another cancellation");
        }
    }

    internal static async Task FinishedAfterCancel()
    {
        await using var rig = new Rig();
        var session = await rig.ConnectAsync();
        rig.Provider.Answer = async (_, token) => { await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }); return Provider.Text("finished anyway"); };
        var turn = rig.Turn();
        using (var cancel = new CancellationTokenSource())
        {
            var pending = rig.Seat().InvokeAsync(turn, cancel.Token);
            await Expect.Until(() => rig.Provider.Runs == 1, "run");
            cancel.Cancel();
            Expect.Stopped(await Expect.Soon(pending, "finished late"), TurnStatus.Failed, RemoteCodes.FinishedLate, "a provider that finished after its cancel");
        }
        Expect.That(rig.Worker.Runs() is [{ Status: TurnStatus.Failed, Code: RemoteCodes.FinishedLate }], "the worker's record");
        // It was not a confirmed stop, so the turn is spent.
        rig.Authority.Claims[turn.TurnId] = Guid.NewGuid();
        Expect.Stopped(await rig.Seat().InvokeAsync(turn, default), TurnStatus.Denied, RemoteCodes.TurnUsed, "a retry of a finished turn");
        await rig.Worker.DisposeAsync();
        await Expect.Soon(session.Host, "worker left");

        // The host does not rely on the worker for this: one that sends its text anyway has it dropped.
        var (rogue, _) = await RogueAsync(rig);
        using var stop = new CancellationTokenSource();
        var other = rig.Seat().InvokeAsync(rig.Turn(), stop.Token);
        var grant = (await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch)).Grant;
        stop.Cancel();
        await rogue.ReadAsync<CancelFrame>(FrameKind.Cancel);
        await rogue.SendAsync(FrameKind.Result, new ResultFrame(grant.AttemptId, grant.Sha256(), Provider.Text("sent anyway")));
        Expect.Stopped(await Expect.Soon(other, "sent anyway"), TurnStatus.Failed, RemoteCodes.FinishedLate, "text sent after a cancel");
        rogue.Dispose();
    }

    internal static async Task Deadlines()
    {
        // Both sides stop at the grant's expiry.
        await using (var rig = new Rig())
        {
            await rig.ConnectAsync();
            rig.Provider.Answer = Provider.UntilStopped;
            var turn = rig.Turn(seconds: 45);
            var pending = rig.Seat().InvokeAsync(turn, default);
            await Expect.Until(() => rig.Provider.Runs == 1, "run");
            await rig.Clock.Armed(45, "both expiries", 2);
            rig.Clock.Advance(45);
            Expect.Stopped(await Expect.Soon(pending, "deadline"), TurnStatus.TimedOut, RemoteCodes.Deadline, "a turn past its deadline");
            Expect.That(rig.Worker.Runs() is [{ Status: not null and not TurnStatus.Success }], "the worker's record of a timeout");
            Expect.That(rig.Connected(), "a timeout ended the connection");
            Expect.Stopped(await rig.Seat().InvokeAsync(rig.Turn(seconds: 0), default), TurnStatus.TimedOut, RemoteCodes.Deadline, "a turn already past its deadline");
            Expect.Same(1, rig.Host.Attempts().Length, "attempts recorded");
        }

        // An answer delayed on the wire counts if it is still in time, and not if it is late.
        foreach (int delay in new[] { 44, 45 })
        {
            await using var rig = new Rig();
            var session = await rig.ConnectAsync();
            session.Duplex.ToHost.Hold();
            var pending = rig.Seat().InvokeAsync(rig.Turn(seconds: 45), default);
            await Expect.Until(() => rig.Worker.Runs() is [{ Status: TurnStatus.Success }], "answered");
            rig.Clock.Advance(delay);
            Expect.That(!pending.IsCompleted, "the host answered for a worker it had not heard");
            // Past the deadline the host asks for a stop, and only then hears the answer.
            if (delay == 45) await rig.Clock.Armed(HostGrace, "host grace");
            session.Duplex.ToHost.Release();
            var result = await Expect.Soon(pending, "delayed answer");
            if (delay == 44) Expect.Same("synthetic answer", result.Answer, "an answer a second before the deadline");
            else Expect.Stopped(result, TurnStatus.TimedOut, RemoteCodes.Deadline, "an answer that arrives at the deadline");
        }

        // A complete, genuine-looking answer that arrives at the deadline is too late, whatever the worker says.
        await using (var rig = new Rig())
        {
            var (rogue, _) = await RogueAsync(rig);
            var turn = rig.Turn();
            var pending = rig.Seat().InvokeAsync(turn, default);
            var grant = (await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch)).Grant;
            await rig.Clock.Armed(60, "host expiry");
            rig.Clock.Advance(60);
            await rogue.ReadAsync<CancelFrame>(FrameKind.Cancel);
            await rogue.SendAsync(FrameKind.Result, new ResultFrame(grant.AttemptId, grant.Sha256(), Provider.Text("late")));
            Expect.Stopped(await Expect.Soon(pending, "late answer"), TurnStatus.TimedOut, RemoteCodes.Deadline, "an answer at the deadline");

            // And one that never answers leaves the outcome Unknown, not TimedOut.
            pending = rig.Seat().InvokeAsync(rig.Turn(), default);
            await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch);
            await rig.Clock.Armed(60, "host expiry");
            rig.Clock.Advance(60);
            await rig.Clock.Armed(HostGrace, "host grace");
            rig.Clock.Advance(HostGrace);
            Expect.Stopped(await Expect.Soon(pending, "silent at the deadline"), TurnStatus.Unknown, RemoteCodes.StopUnconfirmed, "a worker silent at the deadline");
            rogue.Dispose();
        }

        // The worker's own wall limit holds when its clock is behind the host's.
        await using (var rig = new Rig())
        {
            rig.Provider.Answer = Provider.UntilStopped;
            var (host, _) = await GrantChecks.PlayHostAsync(rig.Worker);
            var turn = rig.Turn(seconds: 300);
            var issued = rig.Clock.GetUtcNow().AddSeconds(30);
            await host.SendAsync(FrameKind.Dispatch, new DispatchFrame(rig.Grant(turn) with { IssuedUtc = issued, ExpiresUtc = issued.AddSeconds(120) }, Wire.Encode(turn)));
            await Expect.Until(() => rig.Provider.Runs == 1, "run");
            await rig.Clock.Armed(120, "worker wall limit");
            rig.Clock.Advance(120);
            Expect.Same(TurnStatus.TimedOut, (await host.ReadAsync<ResultFrame>(FrameKind.Result)).Outcome.Status, "the worker's wall limit");
            host.Dispose();
        }
    }

    internal static async Task ProviderFaults()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();
        foreach (var (answer, code, what) in new (Func<TurnRequest, CancellationToken, Task<TurnResult>>, string?, string)[]
        {
            (async (_, _) => { await Task.Yield(); throw new InvalidOperationException("private " + Rig.Secret); }, RemoteCodes.ProviderDiagnostic, "a provider that throws"),
            ((_, _) => throw new ContractException(ErrorCode.Denied), RemoteCodes.ProviderDiagnostic, "a provider that throws at once"),
            ((_, _) => Task.FromResult<TurnResult>(null!), RemoteCodes.ProviderDiagnostic, "no result"),
            ((_, _) => null!, RemoteCodes.ProviderDiagnostic, "no task"),
            ((_, _) => Task.FromResult(new TurnResult(TurnStatus.Success, null, null, null, [])), RemoteCodes.ProviderDiagnostic, "a success with no answer"),
            ((_, _) => Task.FromResult(new TurnResult(TurnStatus.Unknown, "text", null, "provider.x", [])), RemoteCodes.ProviderDiagnostic, "an Unknown with text"),
            ((_, _) => Task.FromResult(new TurnResult(TurnStatus.Failed, null, null, null, default)), RemoteCodes.ProviderDiagnostic, "an uninitialised list"),
            ((_, _) => throw new OperationCanceledException(new CancellationToken(true)), RemoteCodes.ProviderDiagnostic, "a cancellation of its own"),
            ((_, token) => throw new OperationCanceledException(token), RemoteCodes.ProviderDiagnostic, "our token before we cancelled it"),
            // Cancelled means a stop somebody asked for and the provider confirmed. Nobody asked.
            ((_, _) => Task.FromResult(new TurnResult(TurnStatus.Cancelled, null, null, null, [])), RemoteCodes.ProviderDiagnostic, "a cancellation nobody asked for"),
            ((_, _) => Task.FromResult(new TurnResult(TurnStatus.Unknown, null, null, "provider.cleanup", [])), "provider.cleanup", "an Unknown of its own"),
            ((_, _) => Task.FromResult(new TurnResult(TurnStatus.Unknown, null, null, null, [])), null, "an Unknown without a code"),
        })
        {
            rig.Provider.Answer = answer;
            var turn = rig.Turn();
            Expect.Stopped(await Expect.Soon(rig.Seat().InvokeAsync(turn, default), what), TurnStatus.Unknown, code, what);
            Expect.That(rig.Worker.Runs()[^1] is var run && run.Status == TurnStatus.Unknown && run.Code == code, $"{what}: the worker recorded {run.Status} {run.Code}");
            rig.Authority.Claims[turn.TurnId] = Guid.NewGuid();
            Expect.Stopped(await rig.Seat().InvokeAsync(turn, default), TurnStatus.Denied, RemoteCodes.TurnUsed, what + ", retried");
        }
        // The host applies the last rule itself.
        var (rogue, _) = await RogueAsync(rig);
        var pending = rig.Seat().InvokeAsync(rig.Turn(), default);
        var grant = (await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch)).Grant;
        await rogue.SendAsync(FrameKind.Result, new ResultFrame(grant.AttemptId, grant.Sha256(), new(TurnStatus.Cancelled, null, null, null, [])));
        Expect.Stopped(await Expect.Soon(pending, "unrequested cancel"), TurnStatus.Unknown, RemoteCodes.ProviderDiagnostic, "an unrequested cancel at the host");
        rogue.Dispose();
    }

    // Runs one turn over a damaged connection and checks what must be true however far it got.
    static async Task<TurnStatus> SurvivesAsync(Rig rig, Action<Duplex> damage, string what)
    {
        int runs = rig.Provider.Runs, attempts = rig.Host.Attempts().Length;
        var session = rig.Start(rig.Worker, damage);
        var joined = Expect.Until(() => rig.Connected() || session.Host.IsCompleted, what + ": join");
        await rig.Clock.Drive(joined, 1, what + ": join");
        await joined;
        var turn = rig.Turn();
        var pending = rig.Seat().InvokeAsync(turn, default);
        await rig.Clock.Drive(pending, 5, what + ": turn");
        var result = await pending;
        session.Duplex.Cut();
        await Expect.Soon(session.Host, what + ": host end");
        await Expect.Soon(session.Worker, what + ": worker end");

        int ran = rig.Provider.Runs - runs;
        Expect.That(ran is 0 or 1, what + ": the provider ran twice");
        var recorded = rig.Host.Attempts().Skip(attempts).ToArray();
        Expect.That(recorded.Length <= 1 && rig.Host.Attempts().All(a => a.Status is not null), what + ": an attempt was left open");
        Expect.That(recorded.All(a => a.TurnId == turn.TurnId && a.Status == result.Status && a.Code == result.DiagnosticCode), what + ": the caller and the record disagree");
        Expect.That(rig.Worker.Runs().Length == rig.Provider.Runs && rig.Worker.Runs().All(r => r.Status is not null), what + ": the worker's records are wrong");
        if (result.Status == TurnStatus.Success) Expect.That(ran == 1 && recorded.Length == 1 && result.Answer == "synthetic answer", what + ": a success that was not one");
        else
        {
            Expect.Stopped(result, result.Status, result.DiagnosticCode, what);
            // A refusal promises that nothing ran.
            if (result.Status == TurnStatus.Denied) Expect.That(ran == 0, what + ": a refused turn ran");
            else Expect.That(result.Status is TurnStatus.Unknown or TurnStatus.TimedOut, $"{what}: ended as {result.Status}");
        }
        return result.Status;
    }

    // Cuts the connection after every few bytes of a whole session, in each direction: during the TLS handshake, the greetings,
    // the grant, the run and the result, at every frame boundary and inside every frame.
    internal static async Task DisconnectThroughoutASession()
    {
        await using var rig = new Rig();
        var edges = new List<long>[] { [], [] };
        Duplex? whole = null;
        Expect.Same(TurnStatus.Success, await SurvivesAsync(rig, d =>
        {
            whole = d;
            d.ToWorker.Tamper = chunk => { edges[0].Add(d.ToWorker.Written); return [chunk]; };
            d.ToHost.Tamper = chunk => { edges[1].Add(d.ToHost.Written); return [chunk]; };
        }, "an undamaged session"), "an undamaged session");
        var seen = new Dictionary<TurnStatus, int>();
        for (int direction = 0; direction < 2; direction++)
        {
            long total = direction == 0 ? whole!.ToWorker.Written : whole!.ToHost.Written;
            var cuts = new SortedSet<long>();
            for (long at = 0; at <= total; at += 19) cuts.Add(at);
            foreach (long edge in edges[direction]) cuts.UnionWith([Math.Max(0, edge - 1), edge, edge + 1]);
            foreach (long at in cuts)
            {
                var status = await SurvivesAsync(rig, d => (direction == 0 ? d.ToWorker : d.ToHost).CutAfter = at, $"cut after {at} of {total} bytes to the {(direction == 0 ? "worker" : "host")}");
                seen[status] = seen.GetValueOrDefault(status) + 1;
            }
        }
        // The sweep reached both sides of the moment a turn becomes uncertain.
        Expect.That(seen.GetValueOrDefault(TurnStatus.Denied) > 20 && seen.GetValueOrDefault(TurnStatus.Unknown) > 20, "the sweep missed a phase: " + string.Join(", ", seen));
    }

    // Repeats, reorders, drops and flips each chunk in turn. TLS turns every one into a lost connection or a stall.
    internal static async Task AlteredTransport()
    {
        await using var rig = new Rig();
        // How many chunks a session writes each way depends on the platform's TLS. The clock stands still here, so there are no
        // beats among them and the last one each way carries the grant or the answer.
        int[] chunks = [0, 0];
        var whole = rig.Start(rig.Worker, d =>
        {
            d.ToWorker.Tamper = chunk => { chunks[0]++; return [chunk]; };
            d.ToHost.Tamper = chunk => { chunks[1]++; return [chunk]; };
        });
        await rig.Joined(null, orEnded: whole.Host);
        Expect.Same(TurnStatus.Success, (await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(), default), "whole")).Status, "an undamaged session");
        whole.Duplex.Cut();
        await Expect.Soon(Task.WhenAll(whole.Host, whole.Worker), "whole session end");

        var seen = new Dictionary<TurnStatus, int>();
        foreach (bool toWorker in new[] { true, false })
        foreach (var (kind, change) in new (string, Func<byte[], byte[], IEnumerable<byte[]>>)[]
        {
            ("repeated", (chunk, _) => [chunk, chunk]),
            ("dropped", (_, _) => []),
            ("flipped", (chunk, _) => [[.. chunk[..^1], (byte)(chunk[^1] ^ 1)]]),
            ("reordered", (chunk, next) => [next, chunk]),
        })
            for (int target = 0; target < chunks[toWorker ? 0 : 1]; target++)
            {
                int index = 0;
                byte[]? waiting = null;
                string what = $"{kind} chunk {target} to the {(toWorker ? "worker" : "host")}";
                var status = await SurvivesAsync(rig, d => (toWorker ? d.ToWorker : d.ToHost).Tamper = chunk =>
                {
                    int current = index++;
                    if (kind == "reordered")
                    {
                        if (current == target) { waiting = chunk; return []; }
                        if (waiting is { } earlier) { waiting = null; return change(earlier, chunk); }
                        return [chunk];
                    }
                    return current == target ? change(chunk, []) : [chunk];
                }, what);
                Expect.That(index > target, what + ": the session never got that far");
                // A chunk repeated after the answer it belongs to is the one change that can come too late to matter.
                Expect.That(kind == "repeated" || status != TurnStatus.Success, what + ": succeeded");
                seen[status] = seen.GetValueOrDefault(status) + 1;
            }
        Expect.That(seen.ContainsKey(TurnStatus.Denied) && seen.ContainsKey(TurnStatus.Unknown), "the alterations missed a phase: " + string.Join(", ", seen));
        Expect.Same(TurnStatus.Success, await SurvivesAsync(rig, _ => { }, "an undamaged session"), "an undamaged session afterwards");
    }

    internal static async Task SlowPeers()
    {
        var limits = Rig.Limits with { Idle = TimeSpan.FromSeconds(30) };
        double handshake = limits.Handshake.TotalSeconds, write = limits.Write.TotalSeconds;

        // Nobody speaks, over a stream that honours cancellation and over one that ignores it and even its own closing.
        foreach (bool deaf in new[] { false, true })
        {
            await using var rig = new Rig();
            var duplex = new Duplex();
            duplex.ToHost.Deaf = duplex.ToWorker.Deaf = deaf;
            var host = rig.Host.RunLinkAsync(duplex.Host, default);
            await rig.Clock.Armed(handshake, "host handshake");
            rig.Clock.Advance(handshake);
            Expect.Same(RemoteCodes.HandshakeTimeout, await Expect.Soon(host, "host handshake"), "a silent worker");
            duplex = new Duplex();
            duplex.ToHost.Deaf = duplex.ToWorker.Deaf = deaf;
            var worker = rig.Worker.RunAsync(duplex.Worker, default);
            await rig.Clock.Armed(handshake, "worker handshake");
            rig.Clock.Advance(handshake);
            Expect.Same(RemoteCodes.HandshakeTimeout, await Expect.Soon(worker, "worker handshake"), "a silent host");
        }
        // The limit covers the greeting as well as TLS.
        await using (var rig = new Rig())
        {
            var duplex = new Duplex();
            var host = rig.Host.RunLinkAsync(duplex.Host, default);
            using var rogue = await Rogue.AsWorkerAsync(duplex.Worker, Certificates.WorkerA);
            await rogue.ReadAsync<HostHello>(FrameKind.HostHello);
            rig.Clock.Advance(handshake);
            Expect.Same(RemoteCodes.HandshakeTimeout, await Expect.Soon(host, "greeting"), "a worker that never greets");
        }
        // Silence, and one byte at a time, which must not count as life.
        foreach (bool trickle in new[] { false, true })
        {
            await using var rig = new Rig(host: limits);
            var (rogue, link) = await RogueAsync(rig);
            await rig.Clock.Armed(30, "idle");
            var pending = rig.Seat().InvokeAsync(rig.Turn(), default);
            await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch);
            for (int i = 0; i < 3; i++)
            {
                if (trickle) await rogue.TrickleAsync(i);
                Expect.That(!link.IsCompleted, "the host gave up early");
                rig.Clock.Advance(10);
            }
            Expect.Same(RemoteCodes.PeerTimeout, await Expect.Soon(link, "idle"), trickle ? "a trickling worker" : "a silent worker");
            Expect.Stopped(await Expect.Soon(pending, "idle"), TurnStatus.Unknown, RemoteCodes.PeerTimeout, "work held by a silent worker");
            rogue.Dispose();
        }
        // A peer that stops reading.
        foreach (bool deaf in new[] { false, true })
        {
            await using var rig = new Rig();
            var session = await rig.ConnectAsync();
            session.Duplex.ToWorker.Deaf = deaf;
            session.Duplex.ToWorker.Block();
            var turn = rig.Turn();
            var pending = rig.Seat().InvokeAsync(turn, default);
            await rig.Clock.Armed(write, "write");
            rig.Clock.Advance(write);
            Expect.Stopped(await Expect.Soon(pending, "blocked write"), TurnStatus.Unknown, RemoteCodes.DispatchUncertain, "a worker that stopped reading");
            Expect.Same(RemoteCodes.WriteTimeout, await Expect.Soon(session.Host, "blocked write"), "the connection");
            Expect.Same(0, rig.Provider.Runs, "provider runs");
            session.Duplex.Cut();
        }
        // Positive control: beats keep a quiet connection alive far beyond the idle limit.
        await using (var rig = new Rig(host: limits, worker: limits))
        {
            var session = await rig.ConnectAsync();
            for (int i = 0; i < 12; i++)
            {
                // Both beat timers and both idle timers are set for this step before time moves.
                await rig.Clock.Armed(10, "beats", 2);
                await rig.Clock.Armed(30, "idle limits", 2);
                rig.Clock.Advance(10);
            }
            Expect.That(!session.Host.IsCompleted && !session.Worker.IsCompleted, "a quiet connection was dropped");
            Expect.Same(TurnStatus.Success, (await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(), default), "after quiet")).Status, "a turn after two quiet minutes");
        }
    }
}
