using System.Security.Cryptography;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Runtime.Windows.Collaboration;
using Poe.Tools.Host;
using Poe.Tools.Mcp;

namespace PoeWin;

// The room tools of the live seats in the two-seat pilot rooms (#118): the grant of each turn and the messages it may read.
// The host makes one only when Features.Tools and the owner's approval (SeatTools.LiveApproved) are both on.
internal sealed class PilotRoomTools : IAsyncDisposable
{
    internal const string ReceiptFile = "seat-tool-receipts.sqlite";

    readonly RoomTools tools;
    readonly Caller actor;
    readonly SqliteRoomStore store;
    readonly RoomService engine;
    readonly Dictionary<Guid, Guid> providers;

    // For the seats' launchers.
    internal SeatToolTurn Open { get; }

    PilotRoomTools(RoomTools tools, Caller actor, IReadOnlyList<SeatActivation> seats, SqliteRoomStore store, RoomService engine)
    {
        (this.tools, this.actor, this.store, this.engine) = (tools, actor, store, engine);
        providers = seats.ToDictionary(a => a.Seat.AgentId, a => a.Seat.ProviderId);
        Open = tools.ForSeats(Grant);
    }

    internal static async Task<PilotRoomTools> StartAsync(string data, Caller actor, IReadOnlyList<SeatActivation> seats, SqliteRoomStore store, RoomService engine) =>
        new(await RoomTools.StartAsync(data, ReceiptFile, TimeProvider.System, default), actor, seats, store, engine);

    SeatToolGrant? Grant(TurnRequest turn)
    {
        string digest = Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(turn)));
        if (!providers.TryGetValue(turn.AgentId, out var provider) || Allowed(turn, digest) is not { } room) return null;
        // The broker wants a project. The pilot reads nothing by project, so a room without one is its own.
        var binding = new TurnBinding(actor, room.RoomId, room.ProjectId ?? room.RoomId, turn.AgentId, provider, turn.TurnId, room.PolicyVersion);
        return new(binding, () => Allowed(turn, digest) is { } now
            ? PilotTools.Grant(binding, now.Classification, turn.AllowedCapabilities, PilotTools.Allowlist) : null, new Source(engine, actor, turn.TurnId));
    }

    // The room as it is now, while it runs, the turn still holds its claim and the policy still permits both. The store, the
    // policy and a seat's registration answer at once, so nothing here waits. If one of them fails, nothing is allowed.
    Room? Allowed(TurnRequest turn, string digest)
    {
        try
        {
            var room = store.FindActiveTurnAsync(turn.RoomId, null, turn.TurnId, turn.AgentId, digest, default).GetAwaiter().GetResult();
            return room is not null && engine.StillPermitsAsync(actor, room, turn, default).GetAwaiter().GetResult() ? room : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    // The engine knows what the turn's context was allowed to hold, so the blind first round stays blind here too.
    sealed class Source(RoomService engine, Caller actor, Guid turnId) : IRoomReadSource
    {
        public Task<Message?> MessageAsync(Guid roomId, Guid messageId, CancellationToken cancellation) =>
            engine.ReadForTurnAsync(actor, roomId, turnId, messageId, cancellation);
    }

    public ValueTask DisposeAsync() => tools.DisposeAsync();
}

// The host's offline checks only; production passes none. StandIn answers for a seat instead of the Windows request, so no
// client can start, and Features.Tools may then be on without the owner's approval.
internal sealed record PilotSeatHooks(Func<WindowsSeat, TurnRequest, SeatTools?, CancellationToken, Task<TurnResult>>? StandIn = null,
    Func<IProviderAdapter, IProviderAdapter>? Decorate = null);
