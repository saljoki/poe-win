using Poe.Collaboration.Engine;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Policy;

namespace Poe.Runtime.Remote.Tests;

// Bounds on work, connections, history and text, and one real host driving a remote seat.
internal static class ResourceChecks
{
    internal static async Task InFlightAndConnectionLimits()
    {
        // Two workers, one attempt each, two in total. The provider holds every run until released.
        await using (var rig = new Rig(host: Rig.Limits with { MaxInFlight = 2 }))
        {
            rig.Host.Enroll(Rig.B, RemoteIdentity.Pin(Certificates.WorkerB), [Rig.Enrolled], [Capability.StructuredResponse]);
            rig.Host.SetEnabled(Rig.B, true);
            var second = rig.OpenWorker(rig.Folder.File("b.sqlite"), o => o with { Certificate = Certificates.WorkerB, WorkerId = Rig.B }, rig.ProviderB);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Provider.Answer = rig.ProviderB.Answer = async (_, _) => { await release.Task; return Provider.Text("held"); };
            await rig.ConnectAsync();
            await rig.ConnectAsync(second, Rig.B);
            var one = rig.Seat().InvokeAsync(rig.Turn(), default);
            await Expect.Until(() => rig.Provider.Runs == 1, "a runs");
            Expect.Stopped(await rig.Seat().InvokeAsync(rig.Turn(), default), TurnStatus.Denied, RemoteCodes.Busy, "a second attempt on one worker");
            var two = rig.Seat(Rig.B).InvokeAsync(rig.Turn(), default);
            await Expect.Until(() => rig.ProviderB.Runs == 1, "b runs");
            Expect.Same(2, rig.Host.Attempts().Length, "recorded attempts");
            release.SetResult();
            await Expect.Soon(Task.WhenAll(one, two), "both");
            Expect.Same(TurnStatus.Success, (await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(), default), "after")).Status, "work once a place is free");
            await second.DisposeAsync();
        }
        // The total alone.
        await using (var rig = new Rig(host: Rig.Limits with { MaxInFlight = 1 }))
        {
            rig.Host.Enroll(Rig.B, RemoteIdentity.Pin(Certificates.WorkerB), [Rig.Enrolled], [Capability.StructuredResponse]);
            rig.Host.SetEnabled(Rig.B, true);
            var second = rig.OpenWorker(rig.Folder.File("b.sqlite"), o => o with { Certificate = Certificates.WorkerB, WorkerId = Rig.B }, rig.ProviderB);
            rig.Provider.Answer = Provider.UntilStopped;
            await rig.ConnectAsync();
            await rig.ConnectAsync(second, Rig.B);
            var one = rig.Seat().InvokeAsync(rig.Turn(), default);
            await Expect.Until(() => rig.Provider.Runs == 1, "a runs");
            Expect.Stopped(await rig.Seat(Rig.B).InvokeAsync(rig.Turn(), default), TurnStatus.Denied, RemoteCodes.Busy, "an attempt over the total");
            Expect.Same(0, rig.ProviderB.Runs, "runs over the total");
            rig.Host.Revoke(Rig.A);
            await Expect.Soon(one, "a ends");
            await second.DisposeAsync();
        }
        // The worker keeps its own limit whatever the host believes.
        await using (var rig = new Rig(host: Rig.Limits with { MaxInFlightPerWorker = 2 }))
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Provider.Answer = async (_, _) => { await release.Task; return Provider.Text("held"); };
            await rig.ConnectAsync();
            var one = rig.Seat().InvokeAsync(rig.Turn(), default);
            await Expect.Until(() => rig.Provider.Runs == 1, "first");
            Expect.Stopped(await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(), default), "worker limit"), TurnStatus.Denied, RemoteCodes.Busy, "more than the worker takes");
            Expect.Same(1, rig.Provider.Runs, "runs over the worker's limit");
            Expect.Same(1, rig.Worker.Runs().Length, "runs recorded by the worker");
            release.SetResult();
            await Expect.Soon(one, "first");
        }
        // Connections, including those that never finish their handshake.
        await using (var rig = new Rig(host: Rig.Limits with { MaxConnections = 2 }))
        {
            Duplex a = new(), b = new(), c = new();
            var one = rig.Host.RunLinkAsync(a.Host, default);
            var two = rig.Host.RunLinkAsync(b.Host, default);
            Expect.Same(RemoteCodes.ConnectionsFull, await Expect.Soon(rig.Host.RunLinkAsync(c.Host, default), "third"), "a third connection");
            Expect.Same(0L, c.ToWorker.Written, "bytes sent to a refused connection");
            await rig.Clock.Armed(9, "handshakes", 2);
            rig.Clock.Advance(9);
            await Expect.Soon(Task.WhenAll(one, two), "handshakes end");
            var session = await rig.ConnectAsync();

            // One connection per worker and agent: the newest wins and the old one's work becomes Unknown.
            rig.Provider.Answer = Provider.UntilStopped;
            var pending = rig.Seat().InvokeAsync(rig.Turn(), default);
            await Expect.Until(() => rig.Provider.Runs == 1, "run");
            var duplex = new Duplex();
            var link = rig.Host.RunLinkAsync(duplex.Host, default);
            using var newer = await Rogue.JoinAsync(rig, duplex);
            Expect.Same(RemoteCodes.LinkReplaced, await Expect.Soon(session.Host, "replaced"), "the older connection");
            Expect.Stopped(await Expect.Soon(pending, "replaced"), TurnStatus.Unknown, RemoteCodes.LinkReplaced, "work on the older connection");
            Expect.That(rig.Connected(), "the newer connection did not take over");

            // And a worker process serves one connection at a time.
            await Expect.Soon(session.Worker, "older worker side");
            var first = new Duplex();
            var serving = rig.Worker.RunAsync(first.Worker, default);
            Expect.Same(RemoteCodes.Busy, await rig.Worker.RunAsync(new Duplex().Worker, default), "a second connection in one worker");
            first.Cut();
            await Expect.Soon(serving, "first");
        }
    }

    internal static async Task HistoryIsBounded()
    {
        await using (var rig = new Rig(host: Rig.Limits with { MaxHistory = 2 }))
        {
            await rig.ConnectAsync();
            TurnRequest first = rig.Turn(), second = rig.Turn();
            await Expect.Soon(rig.Seat().InvokeAsync(first, default), "first");
            await Expect.Soon(rig.Seat().InvokeAsync(second, default), "second");
            // Neither grant has expired, so neither record may go yet.
            Expect.Stopped(await rig.Seat().InvokeAsync(rig.Turn(), default), TurnStatus.Denied, RemoteCodes.HistoryFull, "work with a full history");
            rig.Clock.Advance(60);
            var third = rig.Turn();
            Expect.Same(TurnStatus.Success, (await Expect.Soon(rig.Seat().InvokeAsync(third, default), "third")).Status, "work once a record may go");
            Expect.That(rig.Host.Attempts().Select(a => a.TurnId).SequenceEqual([second.TurnId, third.TurnId]), "the oldest record was not the one removed");
        }
        // An open attempt is never removed to make room.
        await using (var rig = new Rig(host: Rig.Limits with { MaxHistory = 1, MaxInFlightPerWorker = 2 }))
        {
            var grant = rig.Grant(rig.Turn());
            Expect.Same(null, rig.Host.Store.Begin(grant, grant.Sha256(), 7, rig.HostLimits), "first");
            rig.Clock.Advance(1000);
            var next = rig.Grant(rig.Turn());
            Expect.Same(RemoteCodes.HistoryFull, rig.Host.Store.Begin(next, next.Sha256(), 7, rig.HostLimits), "an open attempt in the way");
        }
        await using (var rig = new Rig(worker: Rig.Limits with { MaxHistory = 1 }))
        {
            Expect.Same(null, rig.Worker.Store.Begin(rig.Grant(rig.Turn()), null, rig.WorkerLimits), "first");
            rig.Clock.Advance(1000);
            Expect.Same(RemoteCodes.HistoryFull, rig.Worker.Store.Begin(rig.Grant(rig.Turn()), null, rig.WorkerLimits), "an open run in the way");
        }
        await using (var rig = new Rig(worker: Rig.Limits with { MaxHistory = 1 }))
        {
            await rig.ConnectAsync();
            await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(), default), "first");
            Expect.Stopped(await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(), default), "full"), TurnStatus.Denied, RemoteCodes.HistoryFull, "a worker with a full history");
            Expect.Same(1, rig.Provider.Runs, "runs with a full history");
            rig.Clock.Advance(60);
            Expect.Same(TurnStatus.Success, (await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(), default), "room again")).Status, "work once a record may go");
            Expect.Same(1, rig.Worker.Runs().Length, "worker records");
        }
    }

    internal static async Task ResultsAreScreenedAndBounded()
    {
        TurnResult Text(string answer, string? code = null, long output = 20, params string[] doubts) => new(TurnStatus.Success, answer, new(10, output), code, [.. doubts]);
        string wide = new('\u0001', 1000);
        var cases = new (TurnResult Sent, TurnStatus Status, string? Code, string What)[]
        {
            (Text("a " + Rig.Secret), TurnStatus.Failed, RemoteCodes.ResultSensitive, "a credential in the answer"),
            (Text("clean", doubts: ["fine", "a " + Rig.Secret]), TurnStatus.Failed, RemoteCodes.ResultSensitive, "a credential in a disagreement"),
            (Text("clean", output: 1001), TurnStatus.Failed, RemoteCodes.BudgetExceeded, "more output than granted"),
            (new(TurnStatus.Failed, null, null, "provider." + Rig.Secret, []), TurnStatus.Failed, RemoteCodes.ProviderDiagnostic, "a credential in a code"),
            // Codes that mean something to a host must not come from a worker. The first puts a turn back in the queue.
            (new(TurnStatus.Denied, null, null, "attended.approval_stale", []), TurnStatus.Denied, RemoteCodes.ProviderDiagnostic, "a code that requeues a turn"),
            (new(TurnStatus.Failed, null, null, "engine.hostStopped", []), TurnStatus.Failed, RemoteCodes.ProviderDiagnostic, "the coordinator's code"),
            (new(TurnStatus.Failed, null, null, RemoteCodes.WorkerRevoked, []), TurnStatus.Failed, RemoteCodes.ProviderDiagnostic, "a code only the host may give"),
            (new(TurnStatus.UsageLimited, null, null, "provider.usage_limit", []), TurnStatus.UsageLimited, "provider.usage_limit", "a provider's own code"),
        };
        await using var rig = new Rig();
        var session = await rig.ConnectAsync();
        foreach (var (sent, status, code, what) in cases)
        {
            rig.Provider.Answer = (_, _) => Task.FromResult(sent);
            var turn = rig.Turn();
            Expect.Stopped(await Expect.Soon(rig.Seat().InvokeAsync(turn, default), what), status, code, what);
            Expect.That(rig.Attempt(turn) is var attempt && attempt.Status == status && attempt.Code == code, what + ": record");
            // The worker applies the same rules itself. It only keeps a code the host will not take, for its own operator to read.
            string? kept = sent.DiagnosticCode is { } own && !Rig.Screen(own) ? own : code;
            Expect.That(rig.Worker.Runs()[^1] is var run && run.Status == status && run.Code == kept, $"{what}: the worker recorded {run.Status} {run.Code}");
        }
        // Sixteen kilobytes of control characters are six times that once encoded.
        rig.Provider.Answer = (_, _) => Task.FromResult(Text("clean", doubts: [.. Enumerable.Range(0, 16).Select(_ => wide)]));
        Expect.Stopped(await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(), default), "too large"), TurnStatus.Failed, RemoteCodes.ResultTooLarge, "a result too large to send");
        Expect.That(rig.Worker.Runs()[^1] is { Status: TurnStatus.Failed, Code: RemoteCodes.ResultTooLarge }, "the worker's record of a result too large to send");
        Expect.That(rig.Connected(), "a refused result ended the connection");
        // The largest result the contract allows without escaping does fit.
        rig.Provider.Answer = (_, _) => Task.FromResult(Text(new string('x', Wire.MaxTextBytes), doubts: [.. Enumerable.Range(0, 16).Select(i => new string((char)('a' + i), 1024))]));
        Expect.Same(Wire.MaxTextBytes, (await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(), default), "largest")).Answer!.Length, "the largest plain result");
        await rig.Worker.DisposeAsync();
        await Expect.Soon(session.Host, "worker left");

        // The host repeats every check, because a compromised worker skips its own.
        foreach (var (sent, status, code, what) in cases)
        {
            var duplex = new Duplex();
            var link = rig.Host.RunLinkAsync(duplex.Host, default);
            using var rogue = await Rogue.JoinAsync(rig, duplex);
            await Expect.Until(() => rig.Connected(), "rogue joined");
            var turn = rig.Turn();
            var pending = rig.Seat().InvokeAsync(turn, default);
            var grant = (await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch)).Grant;
            await rogue.SendAsync(FrameKind.Result, new ResultFrame(grant.AttemptId, grant.Sha256(), sent));
            Expect.Stopped(await Expect.Soon(pending, what), status, code, what + " (host)");
            Expect.That(!(rig.Attempt(turn).Code ?? "").Contains(Rig.Secret), what + ": the host recorded the credential");
            rogue.Dispose();
            await Expect.Soon(link, "rogue left");
        }

        // Nothing sensitive is sent in the first place, and a screen that fails clears nothing.
        rig.Worker = rig.OpenWorker(rig.Folder.File("worker.sqlite"));
        await rig.ConnectAsync();
        int attempts = rig.Host.Attempts().Length;
        Expect.Stopped(await rig.Seat().InvokeAsync(rig.Turn(text: "a " + Rig.Secret), default), TurnStatus.Denied, RemoteCodes.RequestSensitive, "a credential in the room's context");
        var role = rig.Turn() with { Role = "reviewer " + Rig.Secret };
        Expect.Stopped(await rig.Seat().InvokeAsync(role, default), TurnStatus.Denied, RemoteCodes.RequestSensitive, "a credential in the role");
        var cut = rig.Turn();
        cut = cut with { Context = cut.Context with { Truncated = true, TruncationNotice = "left out: " + Rig.Secret } };
        Expect.Stopped(await rig.Seat().InvokeAsync(cut, default), TurnStatus.Denied, RemoteCodes.RequestSensitive, "a credential in the note about left-out context");
        Expect.Same(attempts, rig.Host.Attempts().Length, "a sensitive request was recorded");
        Expect.That(RemoteIdentity.Sensitive(_ => throw new InvalidOperationException(), ["clean"]), "a screen that throws cleared the text");
    }

    // The v1 room service with a real store, one local seat and one remote seat it knows nothing special about.
    internal static async Task RoomServiceUsesARemoteSeat()
    {
        await using var rig = new Rig();
        // v1 claims a turn id once and for all, so the turn id is its claim.
        rig.Authority.Lookup = request => request.TurnId;
        // v1 turns ask for no capability, which is plain text.
        rig.Authority.Effective = [PolicyCapabilities.TurnText];
        await rig.ConnectAsync();
        var localAgent = Rig.Agent with { AgentId = Guid.NewGuid(), ProviderId = Guid.NewGuid(), ExecutionProfile = "fixture.local" };
        var local = new Provider(localAgent) { Answer = (_, _) => Task.FromResult(Provider.Text("local position")) };
        rig.Provider.Answer = (_, _) => Task.FromResult(Provider.Text("remote position"));
        var data = Directory.CreateDirectory(rig.Folder.File("rooms"));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(data.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var store = new SqliteRoomStore(data.FullName, rig.Clock);
        var caller = new Caller(Guid.NewGuid());
        var service = new RoomService(store, new Permit(), [(Rig.Agent, rig.Seat()), (localAgent, local)], "fixture.1", c => c == caller, Rig.Screen, rig.Clock);
        var room = await service.CreateRoomAsync(caller, new(Guid.NewGuid(), null, "Remote seat", RoomMode.Roundtable,
            [new(Rig.AgentId, "remote"), new(localAgent.AgentId, "local")], RoomLimits.Pilot, Classification.NonSensitive), default);
        room = await service.PostMessageAsync(caller, room.RoomId, new(room.Version, Guid.NewGuid(), [], MessageKind.Question, null, "synthetic brief"), default);
        room = await service.CommandAsync(caller, room.RoomId, RoomAction.Start, new(room.Version, Guid.NewGuid()), default);
        Expect.That(await Expect.Soon(service.StepAsync(caller, room.RoomId, default), "remote turn"), "the remote turn was not dispatched");
        Expect.That(await Expect.Soon(service.StepAsync(caller, room.RoomId, default), "local turn"), "the local turn was not dispatched");
        var messages = (await service.MessagesAsync(caller, room.RoomId, 0, 50, default)).Items;
        Expect.That(messages.Select(m => m.Content).SequenceEqual(["synthetic brief", "remote position", "local position"]) && messages[1].SenderId == Rig.AgentId, "the room's messages");

        // The worker vanishes mid-turn. The room pauses, publishes nothing and does not try again by itself.
        rig.Provider.Answer = Provider.UntilStopped;
        var step = service.StepAsync(caller, room.RoomId, default);
        await Expect.Until(() => rig.Provider.Runs == 2, "second remote turn");
        await rig.Worker.DisposeAsync();
        await Expect.Soon(step, "lost worker");
        room = await service.GetRoomAsync(caller, room.RoomId, default);
        Expect.Same(RoomState.Paused, room.State, "the room after losing its worker");
        var events = (await service.EventsAsync(caller, room.RoomId, 0, 50, default)).Items;
        Expect.That(events.Any(e => e.Turn is { Status: TurnStatus.Unknown, DiagnosticCode: RemoteCodes.LinkClosed }) && events[^1].Reason == RoomReasons.TurnUnknown, "the room's record of the lost turn");
        Expect.That(!await service.StepAsync(caller, room.RoomId, default) && rig.Provider.Runs == 2, "a paused room dispatched again");
        Expect.Same(3, (await service.MessagesAsync(caller, room.RoomId, 0, 50, default)).Items.Length, "messages after the lost turn");

        // An operator cancel reaches the worker, and its confirmed stop is what the room records.
        rig.Worker = rig.OpenWorker(rig.Folder.File("worker.sqlite"));
        await rig.ConnectAsync();
        room = await service.CommandAsync(caller, room.RoomId, RoomAction.Start, new(room.Version, Guid.NewGuid()), default);
        step = service.StepAsync(caller, room.RoomId, default);
        await Expect.Until(() => rig.Provider.Runs == 3, "third remote turn");
        room = await service.GetRoomAsync(caller, room.RoomId, default);
        await service.CommandAsync(caller, room.RoomId, RoomAction.Pause, new(room.Version, Guid.NewGuid()), default);
        await Expect.Soon(step, "paused");
        Expect.Same(TurnStatus.Cancelled, rig.Host.Attempts()[^1].Status, "the attempt after an operator pause");
        Expect.That((await service.EventsAsync(caller, room.RoomId, 0, 50, default)).Items.Last(e => e.Turn is not null).Turn!.Status == TurnStatus.Cancelled, "the room after an operator pause");
    }

    sealed class Permit : IRoomPolicy
    {
        public Task<PolicyDecision> AuthorizeTurnAsync(Caller caller, Room room, AgentRegistration agent, TurnRequest request, CancellationToken cancellation) => Task.FromResult(PolicyDecision.Permitted);
        public Task<PolicyDecision> AuthorizeToolAsync(Caller caller, ToolRequest request, CancellationToken cancellation) => Task.FromResult(PolicyDecision.Denied);
    }
}
