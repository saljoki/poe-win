using Poe.Contracts;

namespace Poe.Collaboration.Store;

public sealed partial class SqliteRoomStore
{
    // Reads the original claim and its current room in one snapshot. This lookup can never claim a turn.
    // Without a version the room may have moved on: a message posted during a turn does not end it.
    public Task<Room?> FindActiveTurnAsync(Guid roomId, long? roomVersion, Guid turnId, Guid agentId,
        string requestSha256, CancellationToken cancellation) => Transaction<Room?>(cancellation, false, q =>
    {
        if (roomId == Guid.Empty || turnId == Guid.Empty || agentId == Guid.Empty || roomVersion < 1 ||
            requestSha256 is not { Length: 64 }) return null;
        var row = q.One("""
            SELECT r.data FROM rooms r JOIN turns t ON t.room=r.id
            WHERE r.id=$1 AND t.id=$2 AND t.agent=$3 AND t.digest=$4 AND t.disposition=$5 AND t.interrupted=0
            """, roomId, turnId, agentId, requestSha256, (int)ClaimDisposition.Acquired);
        if (row is null) return null;
        var room = Decode<Room>(row[0]);
        return room.RoomId == roomId && (roomVersion is null || room.Version == roomVersion) && room.State == RoomState.Running ? room : null;
    });

    // Whether any room, whatever its state, has a claimed turn without an outcome. 0 is Acquired, written out so that SQLite
    // can answer from the one_live_turn index.
    public Task<bool> HasOpenTurnAsync(CancellationToken cancellation) =>
        Transaction(cancellation, false, q => q.Number("SELECT EXISTS(SELECT 1 FROM turns WHERE disposition=0)") != 0);
}
