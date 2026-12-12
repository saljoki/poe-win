using System.Collections.Concurrent;
using System.Collections.Immutable;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Store;
using Poe.Contracts;

internal static partial class Program
{
    private sealed class SchedulingPolicy : IRoomPolicy
    {
        public Task<PolicyDecision> AuthorizeTurnAsync(Caller caller, Room room, AgentRegistration agent, TurnRequest request, CancellationToken ct)
            => Task.FromResult(PolicyDecision.Permitted);
        public Task<PolicyDecision> AuthorizeToolAsync(Caller caller, ToolRequest request, CancellationToken ct)
            => Task.FromResult(PolicyDecision.Denied);
    }

    private sealed class SchedulingSeat(AgentRegistration registration, ConcurrentQueue<Guid> calls,
        ConcurrentDictionary<Guid, TaskCompletionSource<TurnResult>> replies) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => Task.FromResult(registration);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => Task.FromResult(ProviderHealth.Ready);
        public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            calls.Enqueue(request.RoomId);
            // Deliberately ignore cancellation so the engine must keep this seat reserved.
            return await replies[request.RoomId].Task;
        }
    }

    private static (AgentRegistration Registration, IProviderAdapter Adapter)[] SchedulingRegistrations(
        ImmutableArray<FixtureSeat> routes, ConcurrentQueue<Guid> calls,
        ConcurrentDictionary<Guid, TaskCompletionSource<TurnResult>> replies) =>
        routes.Select(route =>
        {
            var registration = new AgentRegistration(route.AgentId, route.ProviderId, "fixture-v1",
                [Capability.StructuredResponse], "fixture.synthetic", true, Entitlement.Permitted);
            return (registration, (IProviderAdapter)new SchedulingSeat(registration, calls, replies));
        }).ToArray();

    private static void SerialServiceUsesOneSlot() => InFixture(dir =>
    {
        var calls = new ConcurrentQueue<Guid>();
        var replies = new ConcurrentDictionary<Guid, TaskCompletionSource<TurnResult>>();
        var routes = Enumerable.Range(0, 4).Select(_ => NewSeat(Guid.NewGuid())).ToImmutableArray();
        using var db = SqliteRoomStore.OpenForFixtureConcurrency(dir.FullName, new(2, 2, 2, 1, routes));
        var registrations = SchedulingRegistrations(routes, calls, replies);
        var serial = new RoomService(db, new SchedulingPolicy(), registrations, "fixture-v1", c => c == Operator, _ => false);
        var rooms = new List<Room>();
        for (int i = 0; i < 4; i += 2)
        {
            var room = FixtureDraft(db, "Serial " + i, routes[i], routes[i + 1]);
            Admit(db, room);
            rooms.Add(Start(db, room));
            replies[room.RoomId] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        replies[rooms[1].RoomId].SetResult(Success("second"));
        var first = serial.StepAsync(Operator, rooms[0].RoomId, None);
        try
        {
            var bound = TimeSpan.FromSeconds(5);
            Check(SpinWait.SpinUntil(() => calls.Count == 1, bound) &&
                !serial.StepAsync(Operator, rooms[1].RoomId, None).WaitAsync(bound).GetAwaiter().GetResult() &&
                calls.Count == 1, "default coordinator stays serial even when the store admits two rooms");
        }
        finally
        {
            replies[rooms[0].RoomId].SetResult(Success("first"));
            first.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
    });

    private static void FixtureScheduleChecks() => InFixture(dir =>
    {
        var calls = new ConcurrentQueue<Guid>();
        var replies = new ConcurrentDictionary<Guid, TaskCompletionSource<TurnResult>>();
        var routes = Enumerable.Range(0, 8).Select(_ => NewSeat(Guid.NewGuid())).ToImmutableArray();
        using var db = SqliteRoomStore.OpenForFixtureConcurrency(dir.FullName, new(4, 4, 4, 1, routes));
        var registrations = SchedulingRegistrations(routes, calls, replies);
        var service = RoomService.CreateForFixtureConcurrency(db, new SchedulingPolicy(), registrations,
            "fixture-v1", c => c == Operator, _ => false, 2, db.IsFixtureSeatEnrolled);

        for (int i = 0; i < routes.Length; i += 2)
        {
            var room = FixtureDraft(db, "Batch " + i, routes[i], routes[i + 1]);
            Check(Admit(db, room).GrantedSlots == 1, "batch fixture reserves room " + i);
            replies[room.RoomId] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Start(db, room);
        }
        var inventory = db.ListFixtureRoomsAsync(None).Result.Order().ToImmutableArray();
        Check(inventory.Length == 4, "batch inventory lists each admitted active room");
        var supplied = inventory.Reverse().ToImmutableArray();
        var bound = TimeSpan.FromSeconds(5);
        int Poll() => service.StepFixtureBatchAsync(Operator, supplied, None).WaitAsync(bound).GetAwaiter().GetResult();

        // The same provider set can hide a swapped agent/provider mapping if only room-wide routes are checked.
        var swapped = registrations.Select((entry, i) => (entry.Registration with {
            ProviderId = registrations[(i + 1) % registrations.Length].Registration.ProviderId }, entry.Adapter));
        Refuses(() => RoomService.CreateForFixtureConcurrency(db, new SchedulingPolicy(), swapped,
            "fixture-v1", c => c == Operator, _ => false, 2, db.IsFixtureSeatEnrolled), ErrorCode.Denied,
            "the engine refuses a per-agent provider mismatch before any provider runs");

        var serial = new RoomService(db, new SchedulingPolicy(), registrations, "fixture-v1", c => c == Operator, _ => false);
        Refuses(() => serial.StepFixtureBatchAsync(Operator, supplied, None).GetAwaiter().GetResult(),
            ErrorCode.Denied, "the ordinary coordinator cannot run a batch");
        Refuses(() => serial.DrainFixtureTurnsAsync(Operator, None).GetAwaiter().GetResult(),
            ErrorCode.Denied, "the ordinary coordinator cannot drain fixture work");
        foreach (int badLimit in new[] { 0, 9 })
        {
            try
            {
                RoomService.CreateForFixtureConcurrency(db, new SchedulingPolicy(), registrations,
                    "fixture-v1", c => c == Operator, _ => false, badLimit, db.IsFixtureSeatEnrolled);
                throw new Exception("invalid coordinator bound accepted");
            }
            catch (ArgumentOutOfRangeException) { Check(true, "coordinator enforces the 1–8 limit"); }
        }
        foreach (ImmutableArray<Guid> invalid in new ImmutableArray<Guid>[] {
            default, [Guid.Empty], [inventory[0], inventory[0]], [.. Enumerable.Range(0, 9).Select(_ => Guid.NewGuid())] })
            Refuses(() => service.StepFixtureBatchAsync(Operator, invalid, None).GetAwaiter().GetResult(),
                ErrorCode.InvalidInput, "malformed batch refuses before dispatch");
        Refuses(() => service.StepFixtureBatchAsync(new(Guid.NewGuid()), supplied, None).GetAwaiter().GetResult(),
            ErrorCode.Unauthorized, "an unauthenticated caller cannot poll synthetic rooms");
        Check(calls.IsEmpty, "refused batches and inventories launch nothing");

        try
        {
            Check(Poll() == 2 && SpinWait.SpinUntil(() => calls.Count == 2, bound) &&
                calls.ToHashSet().SetEquals(inventory.Take(2)), "a bounded round returns before either adapter settles");
            Refuses(() => service.DrainFixtureTurnsAsync(new(Guid.NewGuid()), None).WaitAsync(bound).GetAwaiter().GetResult(),
                ErrorCode.Unauthorized, "an unauthenticated caller cannot drain running fixture work");
            Check(Poll() == 0, "polling at capacity does not duplicate or overbook a turn");
            var first = db.GetAsync(inventory[0], None).Result;
            service.CommandAsync(Operator, first.RoomId, RoomAction.Cancel, new(first.Version, Guid.NewGuid()), None).WaitAsync(bound).GetAwaiter().GetResult();
            Check(Poll() == 0, "a cancelled but still executing turn keeps its own slot");
            var outstanding = service.DrainFixtureTurnsAsync(Operator, None);

            replies[inventory[1]].SetResult(Success("second room finished"));
            Check(SpinWait.SpinUntil(() => Poll() == 1, bound) &&
                SpinWait.SpinUntil(() => calls.Contains(inventory[2]), bound),
                "a later room uses the freed slot while the cancelled adapter still ignores its token");
            // A provider failure after dispatch cannot verify its cleanup.
            replies[inventory[2]].SetException(new InvalidOperationException("synthetic adapter fault"));
            Check(SpinWait.SpinUntil(() => Poll() == 1, bound) &&
                SpinWait.SpinUntil(() => calls.Contains(inventory[3]), bound),
                "the fourth room progresses despite the stalled and faulting rooms");
            var faultRoom = db.GetAsync(inventory[2], None).Result;
            var outcome = Events(db, faultRoom).Items.Single(e => e.Kind == EventKind.TurnCompleted).Turn!;
            Check(faultRoom.State == RoomState.Paused && outcome.Status == TurnStatus.Unknown &&
                outcome.DiagnosticCode == "provider.diagnostic" && Admit(db, faultRoom).Outcome == Poe.Contracts.V2.AdmissionOutcome.Refused,
                "a post-invocation fixture fault pauses and quarantines only its room");
            Check(calls.Count == 4 && calls.Distinct().Count() == 4,
                "free capacity rotates fairly before any room is repeated");
            Check(!outstanding.IsCompleted, "polling retains the stopped adapter in the drain set while it is still executing");
        }
        finally
        {
            foreach (var reply in replies.Values) reply.TrySetResult(Success("finished"));
            service.DrainFixtureTurnsAsync(Operator, None).WaitAsync(bound).GetAwaiter().GetResult();
        }
        var stopped = db.ReadAsync(inventory[0], 0, 100, None).Result.Items;
        Check(stopped.Single(e => e.Kind == EventKind.TurnCompleted).Turn?.Status == TurnStatus.Cancelled &&
            stopped.All(e => e.Message?.SenderKind != SenderKind.Agent),
            "a late reply from the cancelled room settles once without publication");
    });
}
