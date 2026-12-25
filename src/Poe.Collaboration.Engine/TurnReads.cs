using Poe.Contracts;

namespace Poe.Collaboration.Engine;

// What the host asks for the room tools of a turn in flight, again on every read.
public sealed partial class RoomService
{
    /// <summary>Whether everything that allowed this turn to start still does, for the room as it is now.</summary>
    public Task<bool> StillPermitsAsync(Caller caller,Room room,TurnRequest request,CancellationToken cancellation)
    { Authorize(caller); return Permits(caller,room,request,cancellation); }

    /// <summary>A message of the room by id, if this turn's context was allowed to hold it: one that was dropped only for its
    /// size is found, one that arrived later is not. Every other id gives null, whatever the reason.</summary>
    public async Task<Message?> ReadForTurnAsync(Caller caller,Guid roomId,Guid turnId,Guid messageId,CancellationToken cancellation)
    {
        Authorize(caller);
        ActiveTurn? turn;
        await gate.WaitAsync(cancellation);
        try { turn=activeTurns.GetValueOrDefault(roomId); }
        finally { gate.Release(); }
        if (turn is null || turn.Request.TurnId!=turnId) return null;
        // turn.Room is the version the context was built from.
        await foreach (var message in Roundtable.Visible(History(turn.Room,cancellation),turn.Request.AgentId,turn.Cutoff,turn.Request.Purpose))
            // The prompt refuses text that looks like a credential, and so does this.
            if (message.MessageId==messageId) return Sensitive(message.Content)?null:message;
        return null;
    }
}
