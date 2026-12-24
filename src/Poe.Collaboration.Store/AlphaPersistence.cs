using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;

namespace Poe.Collaboration.Store;

public sealed partial class SqliteRoomStore
{
    const int AlphaRoomLimit = 32;
    const int AlphaNoteLimit = 32;
    const int AlphaControlLimit = 96;
    // Each committed resume can add one system pause. Allow both, all operator notes, up to
    // four events per dispatch, and the opening and terminal batches. Keep a final reserve
    // so an operator can always cancel and an in-flight claim can always settle or recover.
    const int AlphaEventLimit = 384;
    const int AlphaEventBytes = 128 * 1024;
    int alphaAttached;

    static bool AlphaSchemaExists(Queries q) =>
        q.Number("SELECT EXISTS(SELECT 1 FROM sqlite_schema WHERE type='table' AND name='alpha_format')") != 0;

    internal Task AttachAlphaAsync(CancellationToken cancellation)
    {
        Require(Interlocked.CompareExchange(ref alphaAttached, 1, 0) == 0, ErrorCode.Unavailable);
        try
        {
            return Transaction(cancellation, true, q =>
            {
                if (!AlphaSchemaExists(q)) ApplySchema(q, "alpha-rooms.sql");
                Require(q.Number("SELECT count(*) FROM alpha_format WHERE version=1") == 1, ErrorCode.UnsupportedVersion);
                Require(q.Number("""
                    SELECT count(*) FROM sqlite_schema WHERE
                      (type='table' AND name IN ('alpha_rooms','alpha_events','alpha_receipts','alpha_quarantine'))
                      OR (type='index' AND name IN ('alpha_owner_rooms','alpha_host_slot') AND tbl_name='alpha_rooms')
                      OR (type='trigger' AND name IN ('alpha_events_replace','alpha_events_update','alpha_events_delete') AND tbl_name='alpha_events')
                      OR (type='trigger' AND name='alpha_guard_legacy_slot' AND tbl_name='rooms')
                    """) == 10, ErrorCode.Unavailable);
                ApplySchema(q, "alpha-holds.sql");
                Require(q.Number("""
                    SELECT count(*) FROM sqlite_schema WHERE
                      (type='table' AND name IN ('alpha_holds','alpha_releases'))
                      OR (type='index' AND name IN ('alpha_holds_account','alpha_holds_seat') AND tbl_name='alpha_holds')
                      OR (type='trigger' AND name IN ('alpha_holds_update','alpha_holds_delete') AND tbl_name='alpha_holds')
                      OR (type='trigger' AND name IN ('alpha_releases_replace','alpha_releases_update','alpha_releases_delete')
                          AND tbl_name='alpha_releases')
                    """) == 9, ErrorCode.Unavailable);
                return true;
            });
        }
        catch
        {
            Interlocked.Exchange(ref alphaAttached, 0);
            throw;
        }
    }

    static byte[] AlphaEncode<T>(T data) => JsonSerializer.SerializeToUtf8Bytes(data);
    static T AlphaDecode<T>(object value) where T : class
    {
        try { return JsonSerializer.Deserialize<T>((byte[])value) ?? throw new ContractException(ErrorCode.Unavailable); }
        catch (JsonException) { throw new ContractException(ErrorCode.Unavailable); }
    }

    static string AlphaDigest<T>(T payload) => Convert.ToHexStringLower(SHA256.HashData(AlphaEncode(payload)));

    static AlphaRoomSnapshot AlphaLoad(Queries q, Guid owner, Guid roomId, long version = AlphaEventLimit,
        CancellationToken ct = default)
    {
        var row = q.One("SELECT data FROM alpha_rooms WHERE owner=$1 AND id=$2", owner, roomId)
            ?? throw new ContractException(ErrorCode.NotFound);
        var config = AlphaDecode<AlphaRoomCreate>(row[0]);
        var events = ImmutableArray.CreateBuilder<PeerEvent>();
        foreach (var entry in q.Rows("SELECT data FROM alpha_events WHERE room=$1 AND seq<=$2 ORDER BY seq", roomId, version))
        {
            ct.ThrowIfCancellationRequested();
            var decoded = AlphaDecode<PeerEvent>(entry[0]);
            Require(Enum.IsDefined(decoded.Kind), ErrorCode.UnsupportedVersion);
            events.Add(decoded);
        }
        var history = events.ToImmutable();
        var state = PeerState.Fold(history);
        Require(config.RoomId == roomId && state.Room.RoomId == roomId, ErrorCode.Unavailable);
        return new(owner, config with { Brief = state.Room.Brief, Budget = state.Room.Budget }, state, history);
    }

    static AlphaRoomSnapshot? AlphaReplay(Queries q, Guid owner, string scope, Guid key, string digest, CancellationToken ct)
    {
        var row = q.One("SELECT digest,room,version FROM alpha_receipts WHERE owner=$1 AND scope=$2 AND key=$3", owner, scope, key);
        if (row is null) return null;
        Require((string)row[0] == digest, ErrorCode.Conflict);
        return AlphaLoad(q, owner, Guid.Parse((string)row[1]), (long)row[2], ct);
    }

    static void AlphaReceipt(Queries q, string scope, Guid key, string digest, AlphaRoomSnapshot result) =>
        q.Execute("INSERT INTO alpha_receipts VALUES($1,$2,$3,$4,$5,$6)", result.OwnerId, scope, key, digest,
            result.Room.RoomId, result.State.Version);

    internal Task<AlphaRoomSnapshot> AlphaCreateAsync(Guid owner, AlphaRoomCreate config, Guid key, DateTimeOffset now,
        CancellationToken ct) => Transaction(ct, true, q =>
    {
        string digest = AlphaDigest(config);
        if (AlphaReplay(q, owner, "", key, digest, ct) is { } replay) return replay;
        var prior = q.One("SELECT owner FROM alpha_rooms WHERE id=$1", config.RoomId);
        if (prior is not null) throw new ContractException((string)prior[0] == owner.ToString("D") ? ErrorCode.Conflict : ErrorCode.NotFound);
        Require(q.Number("SELECT count(*) FROM alpha_rooms") < AlphaRoomLimit, ErrorCode.TooLarge);
        q.Execute("INSERT INTO alpha_rooms VALUES($1,$2,$3,0)", config.RoomId, owner, AlphaEncode(config));
        var room = new PeerRoom(config.RoomId, [.. config.Participants.Select(p => p.AgentId)], config.Brief, config.Budget);
        AlphaWrite(q, config.RoomId, new(1, PeerEventKind.Drafted, now, Room: room));
        var saved = AlphaLoad(q, owner, config.RoomId, ct: ct);
        AlphaReceipt(q, "", key, digest, saved);
        return saved;
    });

    internal Task<AlphaRoomSnapshot> AlphaGetAsync(Guid owner, Guid roomId, CancellationToken ct) =>
        Transaction(ct, false, q => AlphaLoad(q, owner, roomId, ct: ct));

    internal Task<ImmutableArray<AlphaRoomSnapshot>> AlphaListAsync(Guid owner, CancellationToken ct) => Transaction(ct, false, q =>
    {
        var ids = q.Rows("""
            SELECT r.id FROM alpha_rooms r
            WHERE r.owner=$1 ORDER BY r.rowid DESC
            """, owner).Select(row => Guid.Parse((string)row[0])).ToArray();
        return ids.Select(id => AlphaLoad(q, owner, id, ct: ct)).ToImmutableArray();
    });

    static string CommandDigest(long version, AlphaRoomCommand command, string? note) => AlphaDigest(new { version, command, note });

    internal Task<(AlphaRoomSnapshot Snapshot, bool Replay)> AlphaCheckCommandAsync(Guid owner, Guid roomId, long version, Guid key,
        AlphaRoomCommand command, string? note, CancellationToken ct) => Transaction(ct, false, q =>
    {
        var state = AlphaLoad(q, owner, roomId, ct: ct);
        var replay = AlphaReplay(q, owner, roomId.ToString("D"), key, CommandDigest(version, command, note), ct);
        if (replay is not null) return (replay, true);
        AlphaCheckCommand(q, state, version, command);
        return (state, false);
    });

    static void AlphaCheckCommand(Queries q, AlphaRoomSnapshot snapshot, long version, AlphaRoomCommand command)
    {
        Require(snapshot.State.Version == version, ErrorCode.StaleVersion);
        var state = snapshot.State.State;
        bool allowed = command switch
        {
            AlphaRoomCommand.EditBrief or AlphaRoomCommand.Start => state == PeerRoomState.Draft,
            AlphaRoomCommand.Pause => state == PeerRoomState.Running,
            AlphaRoomCommand.Resume => state == PeerRoomState.Paused && snapshot.State.OpenClaim is null,
            AlphaRoomCommand.Cancel => state is PeerRoomState.Draft or PeerRoomState.Running or PeerRoomState.Paused,
            AlphaRoomCommand.Steer => state is PeerRoomState.Running or PeerRoomState.Paused,
            _ => false
        };
        Require(allowed, ErrorCode.InvalidState);
        if (command == AlphaRoomCommand.Start)
        {
            Require(!string.IsNullOrWhiteSpace(snapshot.Room.Brief));
            Require(!snapshot.Room.Participants.Any(seat => AlphaSeatQuarantined(q, snapshot.Room, seat.AgentId)), ErrorCode.Denied);
            Require(!AlphaHostBusy(q, snapshot.Room.RoomId), ErrorCode.HostBusy);
        }
        if (command is AlphaRoomCommand.EditBrief or AlphaRoomCommand.Steer)
            Require(snapshot.Events.Count(e => e.Kind is PeerEventKind.BriefEdited or PeerEventKind.Steered) < AlphaNoteLimit, ErrorCode.TooLarge);
        if (command is AlphaRoomCommand.Pause or AlphaRoomCommand.Resume)
            Require(snapshot.Events.Count(e => e.Reason == PeerReasons.Operator &&
                e.Kind is PeerEventKind.Paused or PeerEventKind.Resumed) < AlphaControlLimit, ErrorCode.TooLarge);
    }

    internal Task<(AlphaRoomSnapshot Snapshot, bool Changed)> AlphaCommandAsync(Guid owner, Guid roomId, long version, Guid key,
        AlphaRoomCommand command, string? note, DateTimeOffset now, CancellationToken ct) => Transaction(ct, true, q =>
    {
        var prior = AlphaLoad(q, owner, roomId, ct: ct);
        var scope = roomId.ToString("D");
        var digest = CommandDigest(version, command, note);
        if (AlphaReplay(q, owner, scope, key, digest, ct) is { } replay) return (replay, false);

        AlphaCheckCommand(q, prior, version, command);
        var room = prior.State.Room;
        if (command == AlphaRoomCommand.Start && prior.Room.DeadlineMinutes > 0)
            room = room with { Budget = room.Budget with { DeadlineUtc = now.AddMinutes(prior.Room.DeadlineMinutes) } };
        if (command is AlphaRoomCommand.Start or AlphaRoomCommand.Resume)
            Require(room.Budget.DeadlineUtc > now && room.Budget.DeadlineUtc - now <= TimeSpan.FromHours(1), ErrorCode.InvalidState);
        ImmutableArray<PeerEvent> batch = command switch
        {
            AlphaRoomCommand.EditBrief => [new(0, PeerEventKind.BriefEdited, now, Reason: PeerReasons.Operator, Text: note)],
            AlphaRoomCommand.Start => PeerCoordinator.OpeningEvents(room, now),
            AlphaRoomCommand.Pause => [new(0, PeerEventKind.Paused, now, Reason: PeerReasons.Operator)],
            AlphaRoomCommand.Resume => [new(0, PeerEventKind.Resumed, now, Reason: PeerReasons.Operator)],
            AlphaRoomCommand.Cancel => [new(0, PeerEventKind.Cancelled, now, Reason: PeerReasons.Operator)],
            AlphaRoomCommand.Steer => [new(0, PeerEventKind.Steered, now, Reason: PeerReasons.Operator, Text: note)],
            _ => throw new ContractException(ErrorCode.InvalidInput)
        };
        var result = AlphaAppend(q, prior, batch);
        AlphaReceipt(q, scope, key, digest, result);
        return (result, true);
    });

    static bool AlphaHostBusy(Queries q, Guid roomId) => q.Number("""
        SELECT EXISTS(SELECT 1 FROM alpha_rooms WHERE id!=$1 AND holds=1)
            OR EXISTS(SELECT 1 FROM rooms WHERE holds=1)
            OR EXISTS(SELECT 1 FROM turns WHERE disposition=$2)
        """, roomId, (int)ClaimDisposition.Acquired) != 0;

    static void AlphaWrite(Queries q, Guid roomId, PeerEvent entry)
    {
        var bytes = AlphaEncode(entry with { Disagreements = entry.Disagreements.IsDefault ? [] : entry.Disagreements });
        Require(bytes.Length <= AlphaEventBytes, ErrorCode.TooLarge);
        q.Execute("INSERT INTO alpha_events VALUES($1,$2,$3)", roomId, entry.Sequence, bytes);
    }

    static AlphaRoomSnapshot AlphaAppend(Queries q, AlphaRoomSnapshot prior, ImmutableArray<PeerEvent> batch)
    {
        var roomId = prior.Room.RoomId;
        Require(!batch.IsDefaultOrEmpty && prior.Events.Length + batch.Length <= AlphaEventLimit, ErrorCode.TooLarge);
        var appended = batch.Select((entry, index) => entry with
        {
            Sequence = prior.State.Version + index + 1,
            Disagreements = entry.Disagreements.IsDefault ? [] : entry.Disagreements
        }).ToImmutableArray();
        var events = prior.Events.AddRange(appended);
        var state = PeerState.Fold(events);
        bool holds = state.State is PeerRoomState.Running or PeerRoomState.Paused || state.OpenClaim.HasValue;
        if (holds) Require(!AlphaHostBusy(q, roomId), ErrorCode.HostBusy);
        foreach (var entry in appended)
        {
            AlphaWrite(q, roomId, entry);
            AlphaRecordHold(q, prior.Room, state, entry);
        }
        q.Execute("UPDATE alpha_rooms SET holds=$1 WHERE id=$2 AND owner=$3", holds ? 1 : 0, roomId, prior.OwnerId);
        return new(prior.OwnerId, prior.Room with { Brief = state.Room.Brief, Budget = state.Room.Budget }, state, events);
    }

    static Guid AlphaAccount(AlphaRoomCreate room, Guid seat)
    {
        if (room.AccountIds.IsDefaultOrEmpty) return seat;
        for (int index = 0; index < room.Participants.Length; index++)
            if (room.Participants[index].AgentId == seat) return room.AccountIds[index];
        throw new ContractException(ErrorCode.Unavailable);
    }

    // #176: a seat is held by any unreleased hold on the seat or its account, or by a legacy index row that no retained
    // settlement explains (never released).
    static bool AlphaSeatQuarantined(Queries q, AlphaRoomCreate config, Guid seat)
    {
        var account = AlphaAccount(config, seat);
        return q.Number($"SELECT EXISTS(SELECT 1 FROM alpha_holds h WHERE (h.seat=$1 OR h.account=$2) AND {AlphaUnreleased})",
            seat, account) != 0 || AlphaUnexplained(q, seat, account);
    }

    // Keep the old seat (0) and account (1) rows so a rollback still enforces every
    // hold. Reason rows are ordered by precedence: usage (2), sign-in (3),
    // uncertain execution (4). An older usage stop must never hide an Unknown.
    // alpha_holds names the settlement itself, so a release (#176) applies to that one hold only.
    static void AlphaRecordHold(Queries q, AlphaRoomCreate config, PeerState state, PeerEvent entry)
    {
        if (entry is not { Kind: PeerEventKind.Settled, ItemId: { } itemId,
            Status: TurnStatus.Unknown or TurnStatus.UsageLimited or TurnStatus.AuthRequired }) return;
        var seat = state[itemId].Item.To;
        var account = AlphaAccount(config, seat);
        q.Execute("INSERT OR IGNORE INTO alpha_quarantine VALUES(0,$1)", seat);
        q.Execute("INSERT OR IGNORE INTO alpha_quarantine VALUES(1,$1)", account);
        if (entry.Status == TurnStatus.UsageLimited)
            q.Execute("INSERT OR IGNORE INTO alpha_quarantine VALUES(2,$1)", account);
        if (entry.Status == TurnStatus.AuthRequired)
            q.Execute("INSERT OR IGNORE INTO alpha_quarantine VALUES(3,$1)", account);
        if (entry.Status == TurnStatus.Unknown)
            q.Execute("INSERT OR IGNORE INTO alpha_quarantine VALUES(4,$1)", account);
        q.Execute("INSERT OR IGNORE INTO alpha_holds VALUES($1,$2,$3,$4,$5,$6)", config.RoomId, entry.Sequence, seat, account,
            (long)AlphaReason(entry.Status.Value), entry.AtUtc.UtcTicks);
    }

    internal Task<TurnStatus?> AlphaAccountHoldAsync(Guid account, CancellationToken ct) => Transaction<TurnStatus?>(ct, false, q =>
    {
        long reason = AlphaUnexplained(q, null, account) ? (long)AlphaHoldReason.Unknown
            : q.Number($"SELECT coalesce(max(reason),0) FROM alpha_holds h WHERE h.account=$1 AND {AlphaUnreleased}", account);
        return reason switch
        {
            (long)AlphaHoldReason.Unknown => TurnStatus.Unknown,
            (long)AlphaHoldReason.AuthRequired => TurnStatus.AuthRequired,
            (long)AlphaHoldReason.UsageLimited => TurnStatus.UsageLimited,
            _ => null
        };
    });

    internal bool AlphaCanDispatch(Guid owner, Guid roomId, Guid seat) => Transaction(CancellationToken.None, false, q =>
    {
        var row = q.One("SELECT data FROM alpha_rooms WHERE owner=$1 AND id=$2 AND holds=1", owner, roomId);
        if (row is null) return false;
        var room = AlphaDecode<AlphaRoomCreate>(row[0]);
        return room.Participants.Any(p => p.AgentId == seat) && !AlphaSeatQuarantined(q, room, seat);
    }).GetAwaiter().GetResult();

    // schedule must only compute: it runs inside the transaction.
    internal Task AlphaRecoverAsync(Func<AlphaRoomCreate, PeerState, PeerSchedule?> schedule, DateTimeOffset now, CancellationToken ct) => Transaction(ct, true, q =>
    {
        // Earlier Alpha builds only indexed Unknown. Rebuild missing holds from
        // retained history, including cancelled rooms, before admitting any work.
        var rooms = q.Rows("SELECT owner,id,holds FROM alpha_rooms").ToArray();
        foreach (var row in rooms)
        {
            var prior = AlphaLoad(q, Guid.Parse((string)row[0]), Guid.Parse((string)row[1]), ct: ct);
            foreach (var entry in prior.Events) AlphaRecordHold(q, prior.Room, prior.State, entry);
            if ((long)row[2] == 0) continue;
            var recovery = PeerCoordinator.RecoveryEvents(prior.State, now, state => schedule(prior.Room, state));
            if (!recovery.IsEmpty) AlphaAppend(q, prior, recovery);
        }
        return true;
    });

    internal Task AlphaPauseForHostStopAsync(Func<AlphaRoomCreate, PeerState, PeerSchedule?> schedule, DateTimeOffset now, CancellationToken ct) => Transaction(ct, true, q =>
    {
        var row = q.One("SELECT owner,id FROM alpha_rooms WHERE holds=1");
        if (row is null) return true;
        var prior = AlphaLoad(q, Guid.Parse((string)row[0]), Guid.Parse((string)row[1]), ct: ct);
        Require(prior.State.OpenClaim is null, ErrorCode.InvalidState);
        var stop = PeerCoordinator.RecoveryEvents(prior.State, now, state => schedule(prior.Room, state));
        if (!stop.IsEmpty) AlphaAppend(q, prior, stop);
        return true;
    });

    internal IPeerLog BindAlphaLog(Guid owner, Guid roomId) => new AlphaLog(this, owner, roomId);

    sealed class AlphaLog(SqliteRoomStore store, Guid owner, Guid boundRoom) : IPeerLog
    {
        public async Task<ImmutableArray<PeerEvent>> ReadAsync(Guid roomId, CancellationToken ct)
        {
            Require(roomId == boundRoom, ErrorCode.NotFound);
            return (await store.AlphaGetAsync(owner, roomId, ct)).Events;
        }

        public Task<long> AppendAsync(Guid roomId, long expectedVersion, ImmutableArray<PeerEvent> events, CancellationToken ct) =>
            store.Transaction(ct, true, q =>
            {
                Require(roomId == boundRoom, ErrorCode.NotFound);
                var prior = AlphaLoad(q, owner, roomId, ct: ct);
                Require(prior.State.Version == expectedVersion, ErrorCode.StaleVersion);
                return AlphaAppend(q, prior, events).State.Version;
            });
    }
}
