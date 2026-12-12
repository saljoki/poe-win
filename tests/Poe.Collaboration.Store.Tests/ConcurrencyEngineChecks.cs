using System.Collections.Immutable;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Contracts.V2;

internal static class ConcurrencyEngineChecks
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    sealed class FixturePolicy : IRoomPolicy
    {
        public Task<PolicyDecision> AuthorizeTurnAsync(Caller caller, Room room, AgentRegistration agent, TurnRequest request, CancellationToken ct) =>
            Task.FromResult(PolicyDecision.Permitted);
        public Task<PolicyDecision> AuthorizeToolAsync(Caller caller, ToolRequest request, CancellationToken ct) =>
            Task.FromResult(PolicyDecision.Denied);
    }

    sealed class Seat(FixtureSeat pin) : IProviderAdapter
    {
        internal AgentRegistration Registration { get; } = new(pin.AgentId, pin.ProviderId, "independent-fixture",
            [Capability.StructuredResponse], "fixture.synthetic", true, Entitlement.Permitted);
        internal AgentRegistration? Discovered;
        internal readonly TaskCompletionSource<TurnRequest> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<CancellationToken> Interrupted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<TurnResult> Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => Task.FromResult(Discovered ?? Registration);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => Task.FromResult(ProviderHealth.Ready);
        public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            using var registration = ct.Register(() => Interrupted.TrySetResult(ct));
            Entered.TrySetResult(request);
            return await Finish.Task.WaitAsync(Bound);
        }
    }

    // Lose the first two completion acknowledgements for one room. All durable operations use the real store.
    sealed class CompletionFault(SqliteRoomStore store, bool afterCommit) : IRoomStore
    {
        internal Guid RoomId;
        internal Guid UnreadableRoom;
        internal Exception ReadError = new Microsoft.Data.Sqlite.SqliteException("fixture read failed", 10);
        internal readonly List<(Guid Turn, Guid? Message, TurnResult Result)> Attempts = [];
        public async Task<Room> CompleteAsync(Guid roomId, Guid turnId, TurnResult result, MessageWrite? message, CancellationToken ct)
        {
            if (roomId != RoomId) return await store.CompleteAsync(roomId, turnId, result, message, ct);
            Attempts.Add((turnId, message?.MessageId, result));
            if (Attempts.Count <= 2 && !afterCommit) throw new IOException("fixture failure before commit");
            var room = await store.CompleteAsync(roomId, turnId, result, message, ct);
            if (Attempts.Count <= 2) throw new IOException("fixture lost acknowledgement after commit");
            return room;
        }
        public Task<Room> CreateAsync(Caller c, CreateRoom i, Room r, CancellationToken ct) => store.CreateAsync(c,i,r,ct);
        public Task<Inventory<Room>> ListAsync(Guid? id, int limit, CancellationToken ct) => store.ListAsync(id,limit,ct);
        public Task<Room> GetAsync(Guid id, CancellationToken ct) => id == UnreadableRoom
            ? throw ReadError : store.GetAsync(id,ct);
        public Task<Room> AppendAsync(Guid id, long version, MutationIdentity m, ImmutableArray<EventWrite> e, CancellationToken ct) => store.AppendAsync(id,version,m,e,ct);
        public Task<Page<RoomEvent>> ReadAsync(Guid id, long after, int limit, CancellationToken ct) => store.ReadAsync(id,after,limit,ct);
        public Task<TurnClaim> ClaimAsync(TurnRequest request, long version, CancellationToken ct) => store.ClaimAsync(request,version,ct);
        public Task<Room> RecordDecisionAsync(ActionDecision d, CancellationToken ct) => store.RecordDecisionAsync(d,ct);
        public Task<ActionDecision?> FindDecisionAsync(Guid id, Guid key, CancellationToken ct) => store.FindDecisionAsync(id,key,ct);
        public Task<EffectClaim> ClaimApprovedActionAsync(Caller c, ToolRequest r, CancellationToken ct) => store.ClaimApprovedActionAsync(c,r,ct);
        public Task CompleteActionAsync(Guid id, Guid key, Guid token, ToolResult result, CancellationToken ct) => store.CompleteActionAsync(id,key,token,result,ct);
        public Task<ImmutableArray<Guid>> RecoverIncompleteAsync(CancellationToken ct) => store.RecoverIncompleteAsync(ct);
    }

    internal static async Task Run(Action<bool,string> check)
    {
        foreach (var (afterCommit, batchFault) in new[] { (false, false), (true, false), (false, true) })
        {
            var directory = FixtureDirectory.Create();
            try { await RunPair(directory.FullName, afterCommit, batchFault, check); }
            finally { directory.Delete(true); }
        }

        await RunCancellationCases(check);
    }

    static async Task<Room> StartRoom(RoomService engine, SqliteRoomStore store, Caller caller, string title,
        FixtureSeat first, FixtureSeat second)
    {
        var room = await engine.CreateRoomAsync(caller, new(Guid.NewGuid(), null, title, RoomMode.Roundtable,
            [new(first.AgentId, "author"), new(second.AgentId, "reviewer")],
            RoomLimits.Pilot with { MaxRounds = 1, MaxTurns = 2 }, Classification.NonSensitive), default);
        room = await engine.PostMessageAsync(caller, room.RoomId,
            new(room.Version, Guid.NewGuid(), [], MessageKind.Question, null, title), default);
        var admission = await store.AdmitAsync(new(room.RoomId, [first.AgentId, second.AgentId], 1), default);
        if (admission.Outcome != AdmissionOutcome.Admitted) throw new Exception("fixture admission failed: " + admission.Reason);
        return await engine.CommandAsync(caller, room.RoomId, RoomAction.Start, new(room.Version, Guid.NewGuid()), default);
    }

    static async Task RunCancellationCases(Action<bool, string> check)
    {
        using var adapterStop = new CancellationTokenSource();
        adapterStop.Cancel();
        (string Name, bool OwnsToken, Action<TaskCompletionSource<TurnResult>, CancellationToken> Finish)[] cases =
        [
            ("tokenless OperationCanceledException", false, (reply, _) => reply.SetException(new OperationCanceledException())),
            ("tokenless TaskCanceledException", false, (reply, _) => reply.SetException(new TaskCanceledException())),
            ("cancelled completion source", false, (reply, _) => reply.SetCanceled()),
            ("adapter-owned token", false, (reply, _) => reply.SetException(new OperationCanceledException(adapterStop.Token))),
            ("dispatch token", true, (reply, token) => reply.SetCanceled(token))
        ];
        foreach (var (name, ownsToken, finish) in cases)
        {
            var directory = FixtureDirectory.Create();
            try
            {
                var caller = new Caller(Guid.NewGuid());
                FixtureSeat first = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
                FixtureSeat second = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
                var author = new Seat(first);
                var reviewer = new Seat(second);
                using var store = SqliteRoomStore.OpenForFixtureConcurrency(directory.FullName, new(2, 2, 2, 1, [first, second]));
                var engine = RoomService.CreateForFixtureConcurrency(store, new FixturePolicy(),
                    [(author.Registration, author), (reviewer.Registration, reviewer)],
                    "fixture-v1", c => c == caller, _ => false, 2, store.IsFixtureSeatEnrolled);
                var room = await StartRoom(engine, store, caller, "cancellation provenance", first, second);
                check(await engine.StepFixtureBatchAsync(caller, [room.RoomId], default) == 1, name + " starts a fixture turn");
                try
                {
                    var request = await author.Entered.Task.WaitAsync(Bound);
                    room = await store.GetAsync(room.RoomId, default);
                    await engine.CommandAsync(caller, room.RoomId, RoomAction.Pause, new(room.Version, Guid.NewGuid()), default);
                    var dispatchToken = await author.Interrupted.Task.WaitAsync(Bound);
                    finish(author.Finish, dispatchToken);
                    await engine.DrainFixtureTurnsAsync(caller, default).WaitAsync(Bound);

                    var events = (await store.ReadAsync(room.RoomId, 0, 100, default)).Items;
                    var receipt = events.Single(e => e.Kind == EventKind.TurnCompleted).Turn!;
                    check(receipt.TurnId == request.TurnId &&
                        receipt.Status == (ownsToken ? TurnStatus.Cancelled : TurnStatus.Unknown) &&
                        receipt.DiagnosticCode == (ownsToken ? null : "provider.diagnostic") &&
                        events.All(e => e.Message?.SenderKind != SenderKind.Agent),
                        name + " settles the paused turn with its verified status and no agent reply");
                    var inventory = await store.ListFixtureRoomsAsync(default);
                    var admission = await store.AdmitAsync(new(room.RoomId, [first.AgentId, second.AgentId], 1), default);
                    check(inventory.Contains(room.RoomId) == !ownsToken &&
                        admission.Outcome == (ownsToken ? AdmissionOutcome.Admitted : AdmissionOutcome.Refused),
                        name + " releases capacity only with the dispatch token");
                }
                finally
                {
                    author.Finish.TrySetResult(new(TurnStatus.Unknown, null, null, "fixture.uncertain", []));
                    await engine.DrainFixtureTurnsAsync(caller, default).WaitAsync(Bound);
                }
            }
            finally { directory.Delete(true); }
        }
    }

    static async Task RunPair(string directory, bool afterCommit, bool batchFault, Action<bool,string> check)
    {
        var caller = new Caller(Guid.NewGuid());
        var pins = Enumerable.Range(0,6).Select(_ => new FixtureSeat(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid())).ToImmutableArray();
        var seats = pins.Select(pin => new Seat(pin)).ToArray();
        using var store = SqliteRoomStore.OpenForFixtureConcurrency(directory, new(3,3,2,1,pins));
        var fault = new CompletionFault(store, afterCommit);
        var policy = new FixturePolicy();
        var registrations = seats.Select(s => (s.Registration,(IProviderAdapter)s)).ToArray();
        var engine = RoomService.CreateForFixtureConcurrency(fault,policy,registrations,"fixture-v1",c=>c==caller,_=>false,2,store.IsFixtureSeatEnrolled);

        if (afterCommit)
        {
            var first = seats[0];
            foreach (var denied in new[] {
                first.Registration with { ExecutionProfile="native.claude" },
                first.Registration with { ExecutionProfile="fixture.unenrolled" },
                first.Registration with { Capabilities=[Capability.StructuredResponse,Capability.ReadOnlyTools] },
                first.Registration with { Enabled=false },
                first.Registration with { PolicyStatus=Entitlement.Unknown }
            })
            {
                try
                {
                    RoomService.CreateForFixtureConcurrency(fault,policy,[(denied,first)],"fixture-v1",c=>c==caller,_=>false,2,store.IsFixtureSeatEnrolled);
                    throw new Exception("accepted a noneligible registration in concurrent fixture mode");
                }
                catch (ContractException e) when (e.Code==ErrorCode.Denied) { }
            }
            check(first.Calls==0,"fixture concurrency requires an enabled, permitted, structured-only fixture.synthetic registration");
        }

        Task<Room> Start(string title, int first) => StartRoom(engine, store, caller, title, pins[first], pins[first + 1]);
        var a = await Start("first room brief",0);
        var b = await Start("second room brief",2);
        fault.RoomId = a.RoomId;
        if (batchFault)
        {
            // Start only A, then observe that its task has finished without polling away its receipt.
            check(await engine.StepFixtureBatchAsync(caller,[a.RoomId],default)==1,
                "the batch starts a turn whose completion write will fail");
            await seats[0].Entered.Task.WaitAsync(Bound);
            var drained = engine.DrainFixtureTurnsAsync(caller,default);
            seats[0].Finish.SetResult(new(TurnStatus.Unknown,null,null,"fixture.uncertain",[]));
            // This settles only the task barrier. The next poll remains responsible for surfacing the stored failure.
            try { await drained.WaitAsync(Bound); throw new Exception("expected a completion-write failure"); }
            catch (IOException) { }
            fault.UnreadableRoom = b.RoomId;
            try
            {
                await engine.StepFixtureBatchAsync(caller,[b.RoomId],default);
                throw new Exception("a poll lost one or both fixture errors");
            }
            catch (AggregateException e)
            {
                check(e.InnerExceptions.Count==2 && e.InnerExceptions.OfType<IOException>().Count()==1 &&
                    e.InnerExceptions.OfType<Microsoft.Data.Sqlite.SqliteException>().Single().SqliteErrorCode==10,
                    "a later SQLite fault cannot mask an earlier background settlement failure");
            }
            check(fault.Attempts.Count==3 && fault.Attempts.Distinct().Count()==1,
                "the poll retries the exact omitted completion once before reporting both errors");

            var c = await Start("third room brief", 4);
            // A was the last dispatch. Put the recoverable fault first in the next round's rotation.
            var ordered = new[] { (RoomId: b.RoomId, Seat: seats[2]), (RoomId: c.RoomId, Seat: seats[4]) }
                .OrderBy(entry => entry.RoomId.CompareTo(a.RoomId) <= 0).ThenBy(entry => entry.RoomId).ToArray();
            fault.UnreadableRoom = ordered[0].RoomId;
            var readError = new IOException("recoverable fixture read failed");
            fault.ReadError = readError;
            var healthy = ordered[1];
            healthy.Seat.Finish.SetResult(Success("healthy room"));
            try
            {
                await engine.StepFixtureBatchAsync(caller, [b.RoomId, c.RoomId], default);
                throw new Exception("a recoverable fixture read error was not reported");
            }
            catch (IOException error) when (ReferenceEquals(error, readError)) { }
            await engine.DrainFixtureTurnsAsync(caller,default).WaitAsync(Bound);
            var healthyLog = (await store.ReadAsync(healthy.RoomId, 0, 100, default)).Items;
            check(healthyLog.Count(e => e.Kind == EventKind.TurnCompleted && e.Turn?.Status == TurnStatus.Success) == 1 &&
                healthy.Seat.Calls == 1 && ordered[0].Seat.Calls == 0,
                "a recoverable read fault in the first room leaves the next healthy room free to dispatch and settle");
            return;
        }
        var aStep = engine.StepAsync(caller,a.RoomId,default);
        var aRequest = await seats[0].Entered.Task.WaitAsync(Bound);
        var bStep = engine.StepAsync(caller,b.RoomId,default);
        var bRequest = await seats[2].Entered.Task.WaitAsync(Bound);
        bool OnlyOwnBrief(TurnRequest request, Room room) => request.RoomId == room.RoomId &&
            request.Context.Messages.Length == 1 && request.Context.Messages[0].RoomId == room.RoomId &&
            request.Context.Messages[0].Content == room.Title;
        check(!await engine.StepAsync(caller,a.RoomId,default) && !await engine.StepAsync(caller,b.RoomId,default) &&
            OnlyOwnBrief(aRequest,a) && OnlyOwnBrief(bRequest,b) && aRequest.TurnId != bRequest.TurnId,
            "two real room claims overlap with separate briefs and no duplicate dispatch");

        if (!afterCommit)
        {
            var current = await engine.GetRoomAsync(caller,a.RoomId,default);
            await engine.CommandAsync(caller,a.RoomId,RoomAction.Pause,new(current.Version,Guid.NewGuid()),default);
            await seats[0].Interrupted.Task.WaitAsync(Bound);
            check(!seats[2].Interrupted.Task.IsCompleted, "pausing the first room interrupts only its own in-flight participant");
        }
        TurnResult Success(string answer) => new(TurnStatus.Success,answer,new(2,1),null,[]);
        seats[0].Finish.SetResult(afterCommit ? Success("first room answer") : new(TurnStatus.Unknown,null,new(2,1),"fixture.uncertain",[]));
        try { await aStep.WaitAsync(Bound); throw new Exception("fixture completion unexpectedly acknowledged"); }
        catch (IOException) { }
        var spare = await Start("third admitted room",4);
        seats[4].Finish.SetResult(Success("third reply"));
        check(!await engine.StepAsync(caller,spare.RoomId,default).WaitAsync(Bound) && seats[4].Calls==0,
            "an unacknowledged completion reserves a slot alongside another running turn");
        await engine.CommandAsync(caller,spare.RoomId,RoomAction.Cancel,new(spare.Version,Guid.NewGuid()),default);
        seats[2].Finish.SetResult(Success("second room answer"));
        seats[3].Finish.SetResult(Success("second room review"));
        check(await bStep.WaitAsync(Bound) && await engine.StepAsync(caller,b.RoomId,default).WaitAsync(Bound) &&
            fault.Attempts.Count == 2 && seats[0].Calls == 1 && seats[2].Calls == 1 && seats[3].Calls == 1 &&
            (await store.GetAsync(b.RoomId,default)).State == RoomState.Completed,
            "the second room finishes both turns without retrying the first room's outstanding write");

        if (afterCommit)
        {
            // The completion is durable, so pausing releases the store lease even though the engine
            // has not received the acknowledgement. A polling host no longer sees either room.
            var current = await engine.GetRoomAsync(caller,a.RoomId,default);
            await engine.CommandAsync(caller,a.RoomId,RoomAction.Pause,new(current.Version,Guid.NewGuid()),default);
            var inventory = await store.ListFixtureRoomsAsync(default);
            check(inventory.IsEmpty && await engine.StepFixtureBatchAsync(caller,inventory,default)==0 &&
                fault.Attempts.Count==3 && seats.Sum(seat=>seat.Calls)==3,
                "an empty fixture batch reconciles the omitted paused room's exact receipt without a new dispatch");
        }
        else await engine.PauseForHostStopAsync(caller,a.RoomId,default);

        var aLog = (await store.ReadAsync(a.RoomId,0,100,default)).Items;
        var bLog = (await store.ReadAsync(b.RoomId,0,100,default)).Items;
        var outcome = aLog.Single(e=>e.Kind==EventKind.TurnCompleted).Turn!;
        var replies = aLog.Where(e=>e.Message?.SenderKind==SenderKind.Agent).Select(e=>e.Message!).ToArray();
        check(fault.Attempts.Count==3 && fault.Attempts.Distinct().Count()==1 &&
            outcome.TurnId==aRequest.TurnId && outcome.Status==(afterCommit?TurnStatus.Success:TurnStatus.Unknown) &&
            replies.Length==(afterCommit?1:0) && (!afterCommit || replies[0].MessageId==fault.Attempts[0].Message) &&
            aLog.Count(e=>e.Kind==EventKind.TurnClaimed)==1 && bLog.Count(e=>e.Kind==EventKind.TurnCompleted)==2 &&
            (await store.RecoverIncompleteAsync(default)).IsEmpty,
            afterCommit ? "lost committed acknowledgement reuses the first room's exact turn and message once"
                        : "failed pre-commit write retries Unknown for its paused room without a replay");

        if (afterCommit)
        {
            var c = await Start("fresh discovery fixture",2);
            seats[2].Discovered = seats[2].Registration with { Capabilities=[Capability.StructuredResponse,Capability.ReadOnlyTools] };
            await engine.StepAsync(caller,c.RoomId,default).WaitAsync(Bound);
            var denied = (await store.ReadAsync(c.RoomId,0,100,default)).Items.Single(e=>e.Kind==EventKind.TurnCompleted);
            check(denied.Turn?.Status==TurnStatus.Denied && seats[2].Calls==1,
                "an adapter advertising additional tools at dispatch is denied without another fixture call");
        }
    }
}
