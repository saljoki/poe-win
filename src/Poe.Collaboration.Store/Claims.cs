using System.Collections.Immutable;
using System.Security.Cryptography;
using Poe.Contracts;

namespace Poe.Collaboration.Store;

public sealed partial class SqliteRoomStore
{
    private Room TurnEvent(Queries q, Room room, EventKind kind, TurnSummary summary) =>
        Record(q, room, new(room.RoomId, room.Version + 1, clock.GetUtcNow(), kind, null, null, summary, null));

    public Task<TurnClaim> ClaimAsync(TurnRequest request, long expectedVersion, CancellationToken cancellation) => Transaction(cancellation, true, q =>
    {
        Required(request).Validate();
        var room = Load(q, request.RoomId);
        var digest = Digest(request);
        RoomTransitions.RequireClaim(room.State);
        var row = q.One("SELECT digest,disposition FROM turns WHERE room=$1 AND id=$2", room.RoomId, request.TurnId);
        if (row != null)
        {
            Require((string)row[0] == digest, ErrorCode.Conflict);
            var disposition = (ClaimDisposition)(long)row[1];
            return new TurnClaim(disposition == ClaimDisposition.Acquired ? ClaimDisposition.InProgress : disposition, room);
        }
        if (fixtureLimits != null) Require(HasFixtureGrant(q, room.RoomId), ErrorCode.HostBusy);
        Expected(room, expectedVersion);
        Require(room.Participants.Any(p => p.AgentId == request.AgentId && p.Role == request.Role) && room.Mode == request.Mode, ErrorCode.Denied);
        Require(q.Number("SELECT count(*) FROM turns WHERE room=$1 AND disposition=$2", room.RoomId, (int)ClaimDisposition.Acquired) == 0, ErrorCode.InvalidState);
        q.Execute("INSERT INTO turns(room,id,agent,round,digest,disposition) VALUES($1,$2,$3,$4,$5,$6)",
            room.RoomId, request.TurnId, request.AgentId, request.Round, digest, (int)ClaimDisposition.Acquired);
        room = TurnEvent(q, room, EventKind.TurnClaimed, new(request.TurnId, request.AgentId, request.Round, null, null, null, []));
        return new TurnClaim(ClaimDisposition.Acquired, room);
    });

    private static string CompletionDigest(TurnResult result, MessageWrite? message)
    {
        // Two complete versioned JSON envelopes, length-delimited by LF (never a literal JSON control).
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Wire.Encode(result));
        hash.AppendData("\n"u8);
        if (message != null) hash.AppendData(Wire.Encode(message));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    public Task<Room> CompleteAsync(Guid roomId, Guid turnId, TurnResult result, MessageWrite? message, CancellationToken cancellation) =>
        Transaction(cancellation, true, q =>
        {
            Id(turnId);
            var room = Load(q, roomId);
            var digest = CompletionDigest(result, message);
            var row = q.One("SELECT disposition,agent,round,completion,ack,interrupted FROM turns WHERE room=$1 AND id=$2", roomId, turnId)
                ?? throw new ContractException(ErrorCode.NotFound);
            var disposition = (ClaimDisposition)(long)row[0];
            if (disposition != ClaimDisposition.Acquired)
            {
                Require(disposition == ClaimDisposition.Completed && row[3] is string existing && existing == digest, ErrorCode.Conflict);
                return Decode<Room>(row[4]);
            }
            Require((result.Status == TurnStatus.Success) == (message != null));
            var agent = Guid.Parse((string)row[1]);
            var round = checked((int)(long)row[2]);
            // Rule 2.6 as amended by Amendment 3: an interrupted or late Unknown stays Unknown.
            if (room.State != RoomState.Running || (long)row[5] != 0)
                result = result.Status == TurnStatus.Unknown
                    ? new(TurnStatus.Unknown, null, result.Usage, result.DiagnosticCode, [])
                    : new(TurnStatus.Cancelled, null, result.Usage, null, []);
            else if (message != null)
            {
                Require(message.SenderKind == SenderKind.Agent && message.SenderId == agent &&
                    message.TurnId == turnId && result.Answer == message.Content);
                room = Post(q, room, message);
            }
            room = TurnEvent(q, room, EventKind.TurnCompleted, new(turnId, agent, round, result.Status, result.DiagnosticCode, result.Usage, result.Disagreements));
            q.Execute("UPDATE turns SET disposition=$1,completion=$2,ack=$3 WHERE room=$4 AND id=$5",
                (int)ClaimDisposition.Completed, digest, Wire.Encode(room), roomId, turnId);
            if (fixtureLimits != null)
            {
                if (result.Status == TurnStatus.Unknown) QuarantineFixtureTurn(q, roomId, turnId);
                ReleaseDrainedFixtureRoom(q, roomId);
            }
            return room;
        });
    public Task<Room> RecordDecisionAsync(ActionDecision decision, CancellationToken cancellation) => Transaction(cancellation, true, q =>
    {
        Required(decision).Validate();
        var room = Load(q, decision.RoomId);
        var bytes = Wire.Encode(decision);
        var history = q.Rows("SELECT data,ack FROM decision_history WHERE room=$1 AND key=$2 ORDER BY approval_seq DESC",
            room.RoomId, decision.IdempotencyKey).ToArray();
        foreach (var row in history)
            if (bytes.AsSpan().SequenceEqual((byte[])row[0])) return Decode<Room>(row[1]);
        bool resolving = history.Length > 0;
        if (resolving)
        {
            var previous = Decode<ActionDecision>(history[0][0]);
            Require(previous.Decision == PolicyDecision.WaitingApproval && decision.Decision is PolicyDecision.Permitted or PolicyDecision.Denied &&
                decision.DecisionId != previous.DecisionId && decision.TurnId == previous.TurnId && decision.RequestSha256 == previous.RequestSha256 &&
                decision.PolicyVersion == previous.PolicyVersion, ErrorCode.Conflict);
        }
        Expected(room, decision.ExpectedRoomVersion);
        Require(decision.PolicyVersion == room.PolicyVersion, ErrorCode.Denied);
        Require(q.Number("SELECT EXISTS(SELECT 1 FROM turns WHERE room=$1 AND id=$2)", room.RoomId, decision.TurnId) != 0, ErrorCode.NotFound);
        room = Record(q, room, new(room.RoomId, room.Version + 1, clock.GetUtcNow(), EventKind.ActionDecided, null, null, null, System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(decision.Decision.ToString())));
        q.Execute(resolving ? "INSERT INTO decision_resolutions VALUES($1,$2,$3,$4,$5)" : "INSERT INTO decisions VALUES($1,$2,$3,$4,$5)", room.RoomId, decision.IdempotencyKey, bytes, room.Version, Wire.Encode(room));
        return room;
    });
    public Task<ActionDecision?> FindDecisionAsync(Guid roomId, Guid requestIdempotencyKey, CancellationToken cancellation) => Transaction(cancellation, false, q =>
    {
        Id(roomId);
        Id(requestIdempotencyKey);
        var r = q.One("SELECT data FROM decision_history WHERE room=$1 AND key=$2 ORDER BY approval_seq DESC LIMIT 1", roomId, requestIdempotencyKey);
        return r == null ? null : Decode<ActionDecision>(r[0]);
    });
    public Task<EffectClaim> ClaimApprovedActionAsync(Caller caller, ToolRequest request, CancellationToken cancellation) => Transaction(cancellation, true, q =>
    {
        Required(caller);
        var digest = Required(request).ComputeDigest();
        var room = Load(q, request.RoomId);
        var prior = q.One("SELECT actor,digest,disposition,result FROM effects WHERE room=$1 AND key=$2", room.RoomId, request.IdempotencyKey);
        if (prior != null)
        {
            Require((string)prior[0] == caller.ActorId.ToString("D") && (string)prior[1] == digest, ErrorCode.Conflict);
            var saved = (ClaimDisposition)(long)prior[2];
            return new EffectClaim(saved == ClaimDisposition.Acquired ? ClaimDisposition.InProgress : saved, null,
                prior[3] is byte[] bytes ? Wire.Decode<ToolResult>(bytes) : null);
        }
        // Historical receipts remain readable after migration; concurrent fixtures cannot acquire new effects.
        Require(fixtureLimits == null, ErrorCode.Denied);
        Require(caller.ActorId == request.AgentId && room.Participants.Any(p => p.AgentId == request.AgentId), ErrorCode.Denied);
        var row = q.One("SELECT data,approval_seq FROM decision_history WHERE room=$1 AND key=$2 ORDER BY approval_seq DESC LIMIT 1", room.RoomId, request.IdempotencyKey)
            ?? throw new ContractException(ErrorCode.Denied);
        var d = Decode<ActionDecision>(row[0]);
        Require(d.RequestSha256 == digest && d.TurnId == request.TurnId && d.PolicyVersion == room.PolicyVersion &&
            d.Decision == PolicyDecision.Permitted && d.ExpiresUtc > clock.GetUtcNow(), ErrorCode.Denied);
        Require(room.Version == (long)row[1], ErrorCode.StaleVersion);
        Require(room.State == RoomState.Running && q.Number("SELECT count(*) FROM turns WHERE room=$1 AND id=$2 AND agent=$3 AND disposition=$4 AND interrupted=0",
            room.RoomId, request.TurnId, request.AgentId, (int)ClaimDisposition.Acquired) == 1, ErrorCode.Denied);
        var token = Guid.NewGuid();
        q.Execute("INSERT INTO effects VALUES($1,$2,$3,$4,$5,$6,NULL)", room.RoomId, request.IdempotencyKey, caller.ActorId, digest, token, (int)ClaimDisposition.Acquired);
        return new EffectClaim(ClaimDisposition.Acquired, token, null);
    });
    public Task CompleteActionAsync(Guid roomId, Guid requestIdempotencyKey, Guid claimToken, ToolResult result, CancellationToken cancellation) =>
        Transaction(cancellation, true, q =>
        {
            Id(roomId);
            Id(requestIdempotencyKey);
            Id(claimToken);
            var bytes = Wire.Encode(result);
            var row = q.One("SELECT token,disposition,result FROM effects WHERE room=$1 AND key=$2", roomId, requestIdempotencyKey)
                ?? throw new ContractException(ErrorCode.NotFound);
            Require((string)row[0] == claimToken.ToString("D"), ErrorCode.Denied);
            if ((ClaimDisposition)(long)row[1] != ClaimDisposition.Acquired)
            {
                Require((ClaimDisposition)(long)row[1] == ClaimDisposition.Completed && ((byte[])row[2]).AsSpan().SequenceEqual(bytes), ErrorCode.Conflict);
                return true;
            }
            q.Execute("UPDATE effects SET disposition=$1,result=$2 WHERE room=$3 AND key=$4", (int)ClaimDisposition.Completed, bytes, roomId, requestIdempotencyKey);
            return true;
        });

    public Task<ImmutableArray<Guid>> RecoverIncompleteAsync(CancellationToken cancellation) => Transaction(cancellation, true, q =>
    {
        var pending = q.Rows("""
            SELECT room FROM turns WHERE disposition=$1 UNION SELECT room FROM effects WHERE disposition=$1 ORDER BY room
            """, (int)ClaimDisposition.Acquired).Select(r => Guid.Parse((string)r[0])).ToImmutableArray();
        foreach (var id in pending)
        {
            cancellation.ThrowIfCancellationRequested();
            var room = Load(q, id);
            var row = q.One("SELECT id,agent,round FROM turns WHERE room=$1 AND disposition=$2", id, (int)ClaimDisposition.Acquired);
            if (row != null)
            {
                room = TurnEvent(q, room, EventKind.TurnCompleted, new(Guid.Parse((string)row[0]), Guid.Parse((string)row[1]), checked((int)(long)row[2]),
                    TurnStatus.Unknown, RoomReasons.RecoveredUnknown, null, []));
                q.Execute("UPDATE turns SET disposition=$1 WHERE room=$2 AND disposition=$3", (int)ClaimDisposition.RecoveredUnknown, id, (int)ClaimDisposition.Acquired);
                if (fixtureLimits != null) QuarantineFixtureTurn(q, id, Guid.Parse((string)row[0]));
            }
            q.Execute("UPDATE effects SET disposition=$1,result=$2 WHERE room=$3 AND disposition=$4", (int)ClaimDisposition.RecoveredUnknown,
                Wire.Encode(new ToolResult(ToolStatus.Unknown, null, RoomReasons.RecoveredUnknown)), id, (int)ClaimDisposition.Acquired);
            if (RoomTransitions.HoldsSlot(room.State)) State(q, room, new(RoomState.Paused, RoomReasons.RecoveredUnknown));
        }
        return pending;
    });

    // Operator-authorized caller supplies a fresh protected destination stream. Its commit/publish is separate.
    // Each line is a bounded, independently decodable v1 envelope; the first is the room at the snapshot version.
    public Task ExportAsync(Guid roomId, Stream destination, CancellationToken cancellation) => Transaction(cancellation, false, q =>
    {
        var room = Load(q, roomId);
        void Line(byte[] bytes) { cancellation.ThrowIfCancellationRequested(); destination.Write(bytes); destination.WriteByte((byte)'\n'); }
        Line(Wire.Encode(room));
        foreach (var row in q.Rows("SELECT data FROM events WHERE room=$1 AND seq<=$2 ORDER BY seq", roomId, room.Version))
            Line(Wire.Encode(Decode<RoomEvent>(row[0])));
        return true;
    });
}
