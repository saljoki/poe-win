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
        TaskCompletionSource release) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => Task.FromResult(registration);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => Task.FromResult(ProviderHealth.Ready);
        public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            calls.Enqueue(request.RoomId);
            await release.Task.WaitAsync(ct);
            return Success("fixture result");
        }
    }

    private static void FixtureScheduleChecks() => InFixture(dir =>
    {
        var calls = new ConcurrentQueue<Guid>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var routes = Enumerable.Range(0, 8).Select(_ => NewSeat(Guid.NewGuid())).ToImmutableArray();
        using var db = SqliteRoomStore.OpenForFixtureConcurrency(dir.FullName, new(4, 4, 4, 1, routes));
        var registrations = routes.Select(route =>
        {
            var registration = new AgentRegistration(route.AgentId, route.ProviderId, "fixture-v1",
                [Capability.StructuredResponse], "fixture.synthetic", true, Entitlement.Permitted);
            return (registration, (IProviderAdapter)new SchedulingSeat(registration, calls, release));
        }).ToArray();
        var service = RoomService.CreateForFixtureConcurrency(db, new SchedulingPolicy(), registrations,
            "fixture-v1", c => c == Operator, _ => false, 2);

        for (int i = 0; i < routes.Length; i += 2)
        {
            var room = FixtureDraft(db, "Batch " + i, routes[i], routes[i + 1]);
            Check(Admit(db, room).GrantedSlots == 1, "batch fixture reserves room " + i);
            Start(db, room);
        }
        var inventory = db.ListFixtureRoomsAsync(None).Result.Order().ToImmutableArray();
        Check(inventory.Length == 4, "batch inventory lists each admitted active room");
        var supplied = inventory.Take(3).Reverse().ToImmutableArray();
        var one = service.StepFixtureBatchAsync(Operator, supplied, None);
        try
        {
            Check(SpinWait.SpinUntil(() => calls.Count == 2, TimeSpan.FromSeconds(5)),
                "one bounded fixture cycle starts two independent rooms");
            Refuses(() => service.StepFixtureBatchAsync(Operator, supplied, None).GetAwaiter().GetResult(), ErrorCode.HostBusy,
                "overlapping fixture cycle cannot start an additional round");
        }
        finally { release.TrySetResult(); }
        Check(one.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() == 2 &&
            calls.ToHashSet().SetEquals(inventory.Take(2)), "first round visits its bounded sorted prefix once");
        Check(service.StepFixtureBatchAsync(Operator, supplied, None).WaitAsync(TimeSpan.FromSeconds(5)).Result == 2 &&
            calls.Count(id => id == inventory[2]) == 1 && !calls.Contains(inventory[3]),
            "next cycle rotates through the later room without touching the omitted room");
    });
}
