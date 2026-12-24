using System.Collections.Immutable;
using System.Text.Json;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Store;
using Poe.Contracts;

// The Alpha half of the drill. The predecessor has no Alpha types, so Run.ps1 leaves this file out of its build.
static class AlphaRooms
{
    // Every request keeps its key and data. The seed phase performs them; the forward phase must get the original
    // receipt back from each one, with no turn dispatched.
    internal static async Task RunAsync(SqliteRoomStore store, Caller caller, ImmutableArray<(Guid Agent, Guid Account)> seats,
        string proof, bool seed)
    {
        int turns = 0, key = 100;
        var uncertain = Fixture(21);
        var service = new AlphaRoomService(store, new AllowTurns(), (_, room) => room.Participants.Select(p => new Seat(p.AgentId, work =>
        {
            turns++;
            return work.RoomId == uncertain && work.Item.To == seats[1].Agent
                ? new(TurnStatus.Unknown, null, [], [], "fixture.uncertain")
                : new(TurnStatus.Success, $"{work.Item.Kind} by {p.Role}", [$"{p.Role} disagrees"], []);
        })), _ => false);

        async Task<AlphaRoomSnapshot> Create(Guid id, int count) => Keep($"alpha-receipt-{++key}", await service.CreateAsync(caller,
            new(id, "Rollback fixture", [.. seats.Take(count).Select((s, i) => new Participant(s.Agent, $"Seat {i + 1}"))], "Synthetic brief",
                new(7, 1, 1, 0, DateTimeOffset.UnixEpoch), Revisions: [.. Enumerable.Repeat(1L, count)], DeadlineMinutes: 60,
                AccountIds: [.. seats.Take(count).Select(s => s.Account)]), Fixture(key), default));
        async Task<AlphaRoomSnapshot> Send(AlphaRoomSnapshot room, AlphaRoomCommand command, string? note = null) => Keep($"alpha-receipt-{++key}",
            await service.CommandAsync(caller, room.Room.RoomId, room.State.Version, Fixture(key), command, note, default));
        async Task<AlphaRoomSnapshot> Settle(Guid id, string name)
        {
            while (await service.StepAsync(caller, id, default)) { }
            return Keep(name, await service.GetAsync(caller, id, default));
        }
        AlphaRoomSnapshot Keep(string name, AlphaRoomSnapshot room)
        {
            var path = Path.Combine(proof, name);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { room.OwnerId, room.Room, room.Events });
            if (seed) File.WriteAllBytes(path, bytes);
            else Require(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(path)), $"{name} changed");
            return room;
        }

        var draft = await Create(Fixture(20), 3);
        var edited = await Send(draft, AlphaRoomCommand.EditBrief, "Edited brief");
        var started = await Send(edited, AlphaRoomCommand.Start);
        var paused = await Send(started, AlphaRoomCommand.Pause);
        var steered = await Send(paused, AlphaRoomCommand.Steer, "Operator note");
        await Send(steered, AlphaRoomCommand.Resume);
        var completed = await Settle(Fixture(20), "alpha-completed");
        Require(completed.State is { State: PeerRoomState.Completed, Items.Count: 5 } &&
            completed.State.Items[^1] is { Item.Kind: PeerWorkKind.Synthesis, Status: TurnStatus.Success } &&
            completed.State.Items.All(item => item.Disagreements.Length == 1), "the three-seat room completed with dissent and a synthesis");

        await Send(await Create(uncertain, 2), AlphaRoomCommand.Start);
        var held = await Settle(uncertain, "alpha-held");
        Require(held.State is { State: PeerRoomState.Paused, StateReason: PeerReasons.TurnUnknown } &&
            await service.GetHoldAsync(seats[1].Account, default) == TurnStatus.Unknown, "the Unknown turn paused its room and holds its account");
        Require(turns == (seed ? 7 : 0), $"unexpected number of Alpha turns: {turns}");
        if (seed) return;

        // The documented step before a rollback. It frees the host slot; the account stays held.
        var cancelled = await service.CommandAsync(caller, uncertain, held.State.Version, Fixture(200), AlphaRoomCommand.Cancel, null, default);
        Require(cancelled.State.State == PeerRoomState.Cancelled &&
            await service.GetHoldAsync(seats[1].Account, default) == TurnStatus.Unknown, "cancelling the uncertain room released its account");
    }

    static Guid Fixture(int value) => Guid.Parse($"00000000-0000-4000-8000-{value:D12}");

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    sealed class Seat(Guid agentId, Func<PeerWork, PeerOutcome> run) : IPeerAgent
    {
        public Guid AgentId => agentId;
        public Task<PeerOutcome> RunAsync(PeerWork work, CancellationToken cancellation) => Task.FromResult(run(work));
    }

    sealed class AllowTurns : IPeerPolicy
    {
        public ImmutableArray<string> Effective(Guid roomId, Guid agentId) => [];
        public bool AuthorizeDispatch(Guid roomId, Guid agentId, WorkItem item, ImmutableArray<string> effective) => true;
        public bool AuthorizeDelegation(Guid roomId, Guid delegator, Guid delegatee, ImmutableArray<string> delegated) => false;
    }
}
