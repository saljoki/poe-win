using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Poe.Contracts;

namespace Poe.Sessions;

// Everything a native session is bound to. A session resumes only under an identical binding: same provider, same
// provider account, same agent, same room and same execution profile. No field comes from the provider.
public sealed record SessionBinding(Guid ProviderId, string ProviderAccountRef, Guid AgentId, Guid RoomId, string ExecutionProfile)
{
    internal void Validate()
    {
        if (ProviderId == Guid.Empty || AgentId == Guid.Empty || RoomId == Guid.Empty ||
            ProviderAccountRef is not { Length: > 0 and <= 128 } || ExecutionProfile is not { Length: > 0 and <= 64 } ||
            ProviderAccountRef.Any(char.IsControl) || ExecutionProfile.Any(char.IsControl))
            throw new ContractException(ErrorCode.InvalidInput);
    }
    internal string Fingerprint() => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new[] { ProviderId.ToString("D"), ProviderAccountRef, AgentId.ToString("D"), RoomId.ToString("D"), ExecutionProfile })));
}

// The operator's authorization for one session. Resume is never implied: the host opens a session explicitly.
public sealed record SessionPolicy(TimeSpan Ttl, int MaxTurns, bool FreshFallbackAllowed)
{
    internal void Validate()
    {
        if (Ttl <= TimeSpan.Zero || Ttl > TimeSpan.FromDays(7) || MaxTurns is < 1 or > 64) throw new ContractException(ErrorCode.InvalidInput);
    }
}

public enum SessionState { Active = 1, InTurn = 2, Unknown = 3, Interrupted = 4, Revoked = 5, Closed = 6 }
public enum TurnEnding { Success, Failed, Cancelled, Unknown }

// How a turn starts. Resume and Fresh are admitted turns of this session: the session is InTurn and the turn must be
// settled with CompleteTurn (Fresh is the session's first native conversation). FreshFallback is not admitted: the
// session cannot resume, its policy allows an unrelated fresh turn instead, nothing is recorded and there is nothing to
// settle here. Refused means no turn at all.
public enum TurnStartKind { Resume, Fresh, Refused, FreshFallback }
public sealed record TurnStart(TurnStartKind Kind, [property: System.Text.Json.Serialization.JsonIgnore] string? NativeHandle, string Code)
{
    // The native handle must never appear in logs or results.
    public override string ToString() => $"TurnStart {{ Kind = {Kind}, Code = {Code} }}";
}

// What ending sessions did. Sessions is how many ended now, and they stay ended whatever Erased says. Erased is false while a
// conversation ID the registry has forgotten can still be read from its files, because another connection is reading them or
// the disk refused; EraseForgotten, any later ending and the next Open try again.
public readonly record struct SessionsEnded(int Sessions, bool Erased);

public sealed record SessionView(Guid SessionId, SessionState State, int Turns, DateTimeOffset ExpiresUtc, Guid? OpenTurn);

/// <summary>
/// C19 durable registry of provider sessions. Opaque to callers: the native handle is stored here and handed only to the
/// launcher of a turn that the registry admitted. A turn that ends Unknown, Cancelled or with a crash makes the session
/// non-resumable, so an interrupted native conversation is never replayed. The Rooms host uses it only with the
/// SavedSessions flag, for the synthetic room's fixture client. No real client is given it.
/// </summary>
public sealed class SessionRegistry : IDisposable
{
    const string Owner = "poe-sessions", Schema = "1";
    static readonly string[] Objects = ["meta", "notes", "sessions"];
    readonly SqliteConnection connection;
    readonly TimeProvider clock;
    readonly object gate = new();

    SessionRegistry(SqliteConnection connection, TimeProvider clock) { this.connection = connection; this.clock = clock; }

    public static SessionRegistry Open(string path, TimeProvider? clock = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new ContractException(ErrorCode.InvalidInput);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 5 }.ToString());
        connection.Open();
        try
        {
            Owned(connection);
            // A forgotten conversation ID is overwritten, not only unlinked.
            Exec(connection, "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA secure_delete=ON;");
            using (var tx = connection.BeginTransaction())
            {
                Exec(connection, """
                    CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
                    CREATE TABLE IF NOT EXISTS sessions(session_id TEXT PRIMARY KEY, fingerprint TEXT NOT NULL, account TEXT NOT NULL,
                        native_handle TEXT, state INTEGER NOT NULL, turns INTEGER NOT NULL, max_turns INTEGER NOT NULL,
                        fresh_fallback INTEGER NOT NULL, created_utc TEXT NOT NULL, expires_utc TEXT NOT NULL, open_turn TEXT) WITHOUT ROWID;
                    CREATE TABLE IF NOT EXISTS notes(seq INTEGER PRIMARY KEY AUTOINCREMENT, agent_id TEXT NOT NULL, room_id TEXT NOT NULL,
                        text TEXT NOT NULL, turn_id TEXT NOT NULL, sources TEXT NOT NULL, created_utc TEXT NOT NULL);
                    INSERT OR IGNORE INTO meta VALUES ('owner', 'poe-sessions');
                    INSERT OR IGNORE INTO meta VALUES ('schema', '1');
                    """, tx);
                tx.Commit();
            }
            // Crash recovery: a turn open when the process stopped is Unknown; that session is never resumed.
            Exec(connection, $"UPDATE sessions SET state = {(int)SessionState.Unknown}, open_turn = NULL, native_handle = NULL WHERE state = {(int)SessionState.InTurn}");
            var registry = new SessionRegistry(connection, clock ?? TimeProvider.System);
            // Also finishes for a process that stopped after it ended a session and before it erased the ID.
            registry.EraseForgotten();
            return registry;
        }
        catch { connection.Dispose(); throw; }
    }

    static void Owned(SqliteConnection connection)
    {
        var names = new List<string>();
        using (var list = Cmd(connection, "SELECT type, name FROM sqlite_master"))
        using (var r = list.ExecuteReader())
            while (r.Read())
            {
                if (r.GetString(1).StartsWith("sqlite_", StringComparison.Ordinal)) continue;
                if (r.GetString(0) != "table") throw new InvalidDataException("Not a session registry.");
                names.Add(r.GetString(1));
            }
        if (names.Count == 0) return;
        if (!names.Order(StringComparer.Ordinal).SequenceEqual(Objects)) throw new InvalidDataException("Not a session registry.");
        using var marker = Cmd(connection, "SELECT (SELECT value FROM meta WHERE key='owner'), (SELECT value FROM meta WHERE key='schema')");
        using var row = marker.ExecuteReader();
        if (!row.Read() || row.IsDBNull(0) || row.GetString(0) != Owner || row.IsDBNull(1) || row.GetString(1) != Schema)
            throw new InvalidDataException("Not a supported session registry.");
    }

    static SqliteCommand Cmd(SqliteConnection c, string sql, SqliteTransaction? tx = null) { var x = c.CreateCommand(); x.CommandText = sql; x.Transaction = tx; return x; }
    static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null) { using var x = Cmd(c, sql, tx); x.ExecuteNonQuery(); }
    static string T(DateTimeOffset t) => t.UtcDateTime.ToString("O");
    static DateTimeOffset P(string s) => DateTimeOffset.Parse(s, null, System.Globalization.DateTimeStyles.RoundtripKind);

    /// <summary>Opens a new session explicitly. The native handle arrives later, from the first admitted turn.</summary>
    public Guid OpenSession(SessionBinding binding, SessionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(binding); ArgumentNullException.ThrowIfNull(policy);
        binding.Validate(); policy.Validate();
        var id = Guid.NewGuid();
        var now = clock.GetUtcNow();
        lock (gate)
        {
            using var insert = Cmd(connection, """
                INSERT INTO sessions(session_id, fingerprint, account, state, turns, max_turns, fresh_fallback, created_utc, expires_utc)
                VALUES ($id, $fp, $account, 1, 0, $max, $fresh, $now, $exp)
                """);
            insert.Parameters.AddWithValue("$id", id.ToString("D"));
            insert.Parameters.AddWithValue("$fp", binding.Fingerprint());
            insert.Parameters.AddWithValue("$account", binding.ProviderAccountRef);
            insert.Parameters.AddWithValue("$max", policy.MaxTurns);
            insert.Parameters.AddWithValue("$fresh", policy.FreshFallbackAllowed ? 1 : 0);
            insert.Parameters.AddWithValue("$now", T(now));
            insert.Parameters.AddWithValue("$exp", T(now + policy.Ttl));
            insert.ExecuteNonQuery();
        }
        return id;
    }

    /// <summary>
    /// Admits one turn on a named session. Resume only when everything matches and the session is resumable; Fresh only
    /// when the session's policy explicitly allows it; otherwise Refused. There is no lookup by "latest session".
    /// </summary>
    public TurnStart BeginTurn(Guid sessionId, SessionBinding binding, Guid turnId)
    {
        ArgumentNullException.ThrowIfNull(binding);
        binding.Validate();
        if (turnId == Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        var now = clock.GetUtcNow();
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            using var q = Cmd(connection, "SELECT fingerprint, native_handle, state, turns, max_turns, fresh_fallback, expires_utc FROM sessions WHERE session_id = $id", tx);
            q.Parameters.AddWithValue("$id", sessionId.ToString("D"));
            using var r = q.ExecuteReader();
            if (!r.Read()) return new(TurnStartKind.Refused, null, "session.unknown");
            string fingerprint = r.GetString(0); string? handle = r.IsDBNull(1) ? null : r.GetString(1);
            var state = (SessionState)r.GetInt32(2); int turns = r.GetInt32(3), max = r.GetInt32(4); bool fresh = r.GetInt32(5) == 1;
            var expires = P(r.GetString(6));
            r.Close();
            // Identity first: a mismatch is refused outright, never answered with a fresh session under someone else's record.
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(fingerprint), Convert.FromHexString(binding.Fingerprint())))
                return new(TurnStartKind.Refused, null, "session.binding-mismatch");
            string? why = state switch {
                SessionState.Revoked => "session.revoked", SessionState.Closed => "session.closed",
                SessionState.Unknown => "session.unknown-outcome", SessionState.Interrupted => "session.interrupted",
                SessionState.InTurn => "session.turn-open", _ => null }
                ?? (now >= expires ? "session.expired" : turns >= max ? "session.turn-limit" : null);
            if (why is not null)
            {
                // A session that cannot resume may be replaced by an unrelated fresh turn, but only if its policy allows it and
                // it was not ended on purpose (revoked or closed) or in use. That turn is not admitted to this session.
                bool fallback = fresh && why is not ("session.revoked" or "session.closed" or "session.turn-open");
                return new(fallback ? TurnStartKind.FreshFallback : TurnStartKind.Refused, null, why);
            }
            using var mark = Cmd(connection, "UPDATE sessions SET state = 2, open_turn = $turn WHERE session_id = $id AND state = 1", tx);
            mark.Parameters.AddWithValue("$turn", turnId.ToString("D"));
            mark.Parameters.AddWithValue("$id", sessionId.ToString("D"));
            if (mark.ExecuteNonQuery() != 1) return new(TurnStartKind.Refused, null, "session.turn-open");
            tx.Commit();
            // The first turn of a session has no native conversation yet: it starts one and reports its handle on completion.
            return new(handle is null ? TurnStartKind.Fresh : TurnStartKind.Resume, handle, handle is null ? "session.first-turn" : "session.resume");
        }
    }

    /// <summary>
    /// Settles the open turn. Success keeps the session resumable and, on the session's first success, records the native
    /// handle (opaque, at most 256 characters). Failed keeps the session resumable but never records a handle. Unknown and
    /// Cancelled end resumption and forget the handle: they may have left native state behind. If the files still hold it
    /// afterwards, the next ending or Open erases it. A turn whose session was revoked or closed meanwhile cannot be
    /// settled (Conflict).
    /// </summary>
    public void CompleteTurn(Guid sessionId, Guid turnId, TurnEnding ending, string? nativeHandle)
    {
        // A conversation another session records is never recorded again: the turn is settled Unknown and Conflict thrown.
        if (SettleTurn(sessionId, turnId, ending, nativeHandle) != Settlement.Settled) throw new ContractException(ErrorCode.Conflict);
    }

    internal enum Settlement { Settled, Aliased, Conflict }

    /// <summary>
    /// Settles the admitted turn in one write transaction (BEGIN IMMEDIATE), so the check that no other session records
    /// this conversation and the recording itself are atomic, across threads and across processes sharing the file. A
    /// successful turn reporting a conversation another session already holds (in any letter case) settles Unknown
    /// instead: Aliased. A turn that is no longer the session's open turn settles nothing: Conflict.
    /// </summary>
    internal Settlement SettleTurn(Guid sessionId, Guid turnId, TurnEnding ending, string? nativeHandle)
    {
        if (nativeHandle is not null && (nativeHandle.Length is 0 or > 256 || nativeHandle.Any(char.IsControl))) throw new ContractException(ErrorCode.InvalidInput);
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: false);
            bool aliased = false;
            if (ending == TurnEnding.Success && nativeHandle is not null)
            {
                using var held = Cmd(connection, "SELECT count(*) FROM sessions WHERE native_handle = $h COLLATE NOCASE AND session_id <> $id", tx);
                held.Parameters.AddWithValue("$h", nativeHandle); held.Parameters.AddWithValue("$id", sessionId.ToString("D"));
                aliased = Convert.ToInt64(held.ExecuteScalar()) > 0;
            }
            using var update = Cmd(connection, """
                UPDATE sessions SET state = $state, open_turn = NULL, turns = turns + 1,
                    native_handle = CASE WHEN $state <> 1 THEN NULL WHEN $success = 1 AND native_handle IS NULL THEN $handle ELSE native_handle END
                WHERE session_id = $id AND state = 2 AND open_turn = $turn AND (native_handle IS NULL OR $state <> 1 OR $handle IS NULL OR native_handle = $handle)
                """, tx);
            var state = aliased ? SessionState.Unknown : ending switch {
                TurnEnding.Success => SessionState.Active, TurnEnding.Failed => SessionState.Active,
                TurnEnding.Cancelled => SessionState.Interrupted, _ => SessionState.Unknown };
            update.Parameters.AddWithValue("$state", (int)state);
            update.Parameters.AddWithValue("$success", ending == TurnEnding.Success ? 1 : 0);
            update.Parameters.AddWithValue("$handle", (object?)nativeHandle ?? DBNull.Value);
            update.Parameters.AddWithValue("$id", sessionId.ToString("D"));
            update.Parameters.AddWithValue("$turn", turnId.ToString("D"));
            int rows = update.ExecuteNonQuery();
            tx.Commit();
            if (state != SessionState.Active) EraseForgotten();
            return rows != 1 ? Settlement.Conflict : aliased ? Settlement.Aliased : Settlement.Settled;
        }
    }

    /// <summary>
    /// Hands back an admitted turn that never launched (C28 refused, the caller stopped, the deadline passed). The session
    /// returns to exactly how it was: no turn is counted and the recorded conversation is kept. Only the admitted turn of
    /// an InTurn session can be released.
    /// </summary>
    internal bool ReleaseTurn(Guid sessionId, Guid turnId)
    {
        lock (gate)
        {
            using var update = Cmd(connection, "UPDATE sessions SET state = 1, open_turn = NULL WHERE session_id = $id AND state = 2 AND open_turn = $turn");
            update.Parameters.AddWithValue("$id", sessionId.ToString("D"));
            update.Parameters.AddWithValue("$turn", turnId.ToString("D"));
            return update.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>
    /// Re-reads an admitted turn immediately before launch: the session must still be InTurn with this very turn, under
    /// the identical binding, unexpired, and hold the same recorded conversation (or none). Returns a refusal code or null.
    /// </summary>
    internal string? Recheck(Guid sessionId, SessionBinding binding, Guid turnId, string? expectedHandle)
    {
        var now = clock.GetUtcNow();
        lock (gate)
        {
            using var q = Cmd(connection, "SELECT fingerprint, native_handle, state, open_turn, expires_utc FROM sessions WHERE session_id = $id");
            q.Parameters.AddWithValue("$id", sessionId.ToString("D"));
            using var r = q.ExecuteReader();
            if (!r.Read()) return "session.unknown";
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(r.GetString(0)), Convert.FromHexString(binding.Fingerprint())))
                return "session.binding-mismatch";
            var state = (SessionState)r.GetInt32(2);
            if (state != SessionState.InTurn || r.IsDBNull(3) || r.GetString(3) != turnId.ToString("D"))
                return state switch { SessionState.Revoked => "session.revoked", SessionState.Closed => "session.closed", _ => "session.turn-changed" };
            if (now >= P(r.GetString(4))) return "session.expired";
            string? handle = r.IsDBNull(1) ? null : r.GetString(1);
            return string.Equals(handle, expectedHandle, StringComparison.Ordinal) ? null : "session.turn-changed";
        }
    }

    public SessionsEnded Revoke(Guid sessionId) => SetState("session_id = $v", sessionId.ToString("D"), SessionState.Revoked);
    /// <summary>Revokes every session of one provider account, for example after sign-out or a credential change.</summary>
    public SessionsEnded RevokeAccount(string providerAccountRef) => SetState("account = $v", providerAccountRef, SessionState.Revoked);
    public SessionsEnded Close(Guid sessionId) => SetState("session_id = $v AND state <> 5", sessionId.ToString("D"), SessionState.Closed);
    /// <summary>Closes every session that is not already revoked, for a host that starts without the IDs of its earlier ones.</summary>
    public SessionsEnded CloseAll() => SetState("session_id <> $v AND state NOT IN (5, 6)", "", SessionState.Closed);

    /// <summary>
    /// Empties the write-ahead log into the database, where a forgotten ID is already overwritten. Until then the log, and
    /// perhaps the database, still hold it. True once neither does. A checkpoint that another connection blocks reports that
    /// in its result, not as an error.
    /// </summary>
    public bool EraseForgotten()
    {
        lock (gate)
        {
            try
            {
                using var checkpoint = Cmd(connection, "PRAGMA wal_checkpoint(TRUNCATE)");
                return Convert.ToInt64(checkpoint.ExecuteScalar()) == 0;
            }
            catch (SqliteException) { return false; }
        }
    }

    SessionsEnded SetState(string where, string value, SessionState state)
    {
        lock (gate)
        {
            int ended;
            using (var tx = connection.BeginTransaction(deferred: false))
            {
                // Revoking also marks a session that is already closed. That one is not counted, because it had ended before.
                using var count = Cmd(connection, $"SELECT count(*) FROM sessions WHERE {where} AND state NOT IN (5, 6)", tx);
                count.Parameters.AddWithValue("$v", value);
                ended = Convert.ToInt32(count.ExecuteScalar());
                // Revocation and closing forget the native handle and end any open turn at once.
                using var update = Cmd(connection, $"UPDATE sessions SET state = {(int)state}, native_handle = NULL, open_turn = NULL WHERE {where}", tx);
                update.Parameters.AddWithValue("$v", value);
                update.ExecuteNonQuery();
                tx.Commit();
            }
            // Even when nothing ended now: an earlier ending may not have been erased yet.
            return new(ended, EraseForgotten());
        }
    }

    public SessionView? Find(Guid sessionId)
    {
        lock (gate)
        {
            using var q = Cmd(connection, "SELECT state, turns, expires_utc, open_turn FROM sessions WHERE session_id = $id");
            q.Parameters.AddWithValue("$id", sessionId.ToString("D"));
            using var r = q.ExecuteReader();
            return r.Read() ? new(sessionId, (SessionState)r.GetInt32(0), r.GetInt32(1), P(r.GetString(2)), r.IsDBNull(3) ? null : Guid.Parse(r.GetString(3))) : null;
        }
    }

    // ---- Private agent notes ----

    public const int MaxNoteChars = 2048, MaxNotesPerAgentRoom = 64;

    /// <summary>
    /// Stores a private note for one agent in one room, with provenance: the turn that wrote it and the room messages it
    /// draws on. Only the same agent in the same room can read it. A credential is refused before anything is stored.
    /// </summary>
    // visible is the context the agent was given for that turn: every source must be a message in it, so provenance can
    // only name what the agent could actually read.
    public void AddNote(Guid agentId, Guid roomId, Guid turnId, string text, IReadOnlyCollection<Guid> sourceMessageIds, ContextSnapshot visible,
        Func<string, bool> containsCredential)
    {
        if (agentId == Guid.Empty || roomId == Guid.Empty || turnId == Guid.Empty || text is not { Length: > 0 and <= MaxNoteChars } ||
            sourceMessageIds is null || sourceMessageIds.Count > 32 || sourceMessageIds.Contains(Guid.Empty) || visible is null || visible.Messages.IsDefault ||
            visible.Messages.Contains(null!) || containsCredential is null) throw new ContractException(ErrorCode.InvalidInput);
        // A source must be in the agent's context, from this room, and visible to this agent: a context that carries someone
        // else's private message does not let the agent cite it.
        if (sourceMessageIds.Any(id => !visible.Messages.Any(m => m.MessageId == id && m.RoomId == roomId && TranscriptCompactor.Visible(m, agentId))))
            throw new ContractException(ErrorCode.Denied);
        if (containsCredential(text)) throw new ContractException(ErrorCode.Denied);
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            using var count = Cmd(connection, "SELECT count(*) FROM notes WHERE agent_id = $a AND room_id = $r", tx);
            count.Parameters.AddWithValue("$a", agentId.ToString("D")); count.Parameters.AddWithValue("$r", roomId.ToString("D"));
            if (Convert.ToInt64(count.ExecuteScalar()) >= MaxNotesPerAgentRoom) throw new ContractException(ErrorCode.TooLarge);
            using var insert = Cmd(connection, "INSERT INTO notes(agent_id, room_id, text, turn_id, sources, created_utc) VALUES ($a, $r, $t, $turn, $s, $now)", tx);
            insert.Parameters.AddWithValue("$a", agentId.ToString("D")); insert.Parameters.AddWithValue("$r", roomId.ToString("D"));
            insert.Parameters.AddWithValue("$t", text); insert.Parameters.AddWithValue("$turn", turnId.ToString("D"));
            insert.Parameters.AddWithValue("$s", JsonSerializer.Serialize(sourceMessageIds.Distinct().Order()));
            insert.Parameters.AddWithValue("$now", T(clock.GetUtcNow()));
            insert.ExecuteNonQuery();
            tx.Commit();
        }
    }

    public IReadOnlyList<AgentNote> Notes(Guid agentId, Guid roomId)
    {
        lock (gate)
        {
            using var q = Cmd(connection, "SELECT text, turn_id, sources, created_utc FROM notes WHERE agent_id = $a AND room_id = $r ORDER BY seq");
            q.Parameters.AddWithValue("$a", agentId.ToString("D")); q.Parameters.AddWithValue("$r", roomId.ToString("D"));
            using var r = q.ExecuteReader();
            var notes = new List<AgentNote>();
            while (r.Read())
                notes.Add(new(agentId, roomId, r.GetString(0), Guid.Parse(r.GetString(1)), JsonSerializer.Deserialize<Guid[]>(r.GetString(2))!, P(r.GetString(3))));
            return notes;
        }
    }

    public void Dispose() { lock (gate) connection.Dispose(); }
}

public sealed record AgentNote(Guid AgentId, Guid RoomId, string Text, Guid TurnId, IReadOnlyList<Guid> SourceMessageIds, DateTimeOffset CreatedUtc);
