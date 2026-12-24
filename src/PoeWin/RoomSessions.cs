using Poe.Contracts;
using Poe.Sessions;

namespace PoeWin;

// The host's saved provider conversations (C19). One exists only because the host opened it for one seat in one room,
// and only this class knows which. A turn for any other seat or room is a fresh, unsaved turn. The registry keeps the
// provider's own conversation ID and gives it to nobody but the adapter of a turn it admitted.
internal sealed class RoomSessions : IDisposable
{
    internal const string DatabaseFile = "saved-sessions.sqlite";
    // A start without SavedSessions does not open the file.
    internal const string StartAgain = "Another program is probably using it. Close that program, then start again with SavedSessions on. " +
        "No other start erases the ID.";
    readonly SessionRegistry registry;
    readonly NativeSessionTurns turns;
    readonly Dictionary<(Guid Room, Guid Agent), (Guid Session, SessionBinding Binding)> seats = [];

    RoomSessions(SessionRegistry registry, NativeSessionTurns turns) { this.registry = registry; this.turns = turns; }

    // authorize is C28's answer. It is asked before every saved turn, the first one included. With no enablement every
    // turn is fresh, whatever has been opened.
    internal static RoomSessions Open(string directory, IEnumerable<NativeResumeEnablement> enablements,
        Func<ResumeAuthorization, bool> authorize, TimeProvider clock)
    {
        var registry = SessionRegistry.Open(RoomHostFiles.PreparePrivateDatabasePath(directory, DatabaseFile), clock);
        try
        {
            // The seats above are not kept across a restart, so nothing can name an earlier session again. End them
            // here, so the file holds no conversation ID that no room uses.
            if (!registry.CloseAll().Erased) throw new IOException("The ID of an earlier conversation cannot be erased from the " +
                "saved-session file. " + StartAgain);
            return new(registry, new(registry, enablements, authorize, clock));
        }
        catch { registry.Dispose(); throw; }
    }

    internal void OpenSeat(SessionBinding binding, SessionPolicy policy)
    {
        lock (seats)
        {
            if (seats.ContainsKey((binding.RoomId, binding.AgentId))) throw new ContractException(ErrorCode.Conflict);
            seats.Add((binding.RoomId, binding.AgentId), (registry.OpenSession(binding, policy), binding));
        }
    }

    // binding describes the seat as it is now. If its account, provider or profile has changed since the session was
    // opened, the registry refuses the turn.
    internal Task<TurnResult> RunAsync(INativeSessionAdapter adapter, SessionBinding binding, TurnRequest request, CancellationToken cancellation)
    {
        Guid? session;
        lock (seats) session = seats.TryGetValue((request.RoomId, request.AgentId), out var seat) ? seat.Session : null;
        return turns.RunAsync(adapter, binding, session, request, cancellation);
    }

    // Each of these ends its sessions for good. The answer is false while the file still holds the ID of an ended
    // conversation. Calling again tries again, and so does the next Open.
    internal bool EndRoom(Guid room) => End(key => key.Room == room, registry.Close);
    internal bool RemoveSeat(Guid room, Guid agent) => End(key => key == (room, agent), registry.Revoke);

    // After a sign-out or a credential change. The registry ends every session of the account, named here or not.
    internal bool SignedOut(string account)
    {
        lock (seats)
        {
            var ended = registry.RevokeAccount(account);
            foreach (var key in seats.Where(s => s.Value.Binding.ProviderAccountRef == account).Select(s => s.Key).ToArray()) seats.Remove(key);
            return ended.Erased;
        }
    }

    bool End(Func<(Guid Room, Guid Agent), bool> which, Func<Guid, SessionsEnded> end)
    {
        lock (seats)
        {
            foreach (var key in seats.Keys.Where(which).ToArray())
            {
                end(seats[key].Session);
                seats.Remove(key);
            }
            return registry.EraseForgotten();
        }
    }

    internal SessionView? Find(Guid room, Guid agent)
    {
        lock (seats) return seats.TryGetValue((room, agent), out var seat) ? registry.Find(seat.Session) : null;
    }

    public void Dispose() => registry.Dispose();
}
