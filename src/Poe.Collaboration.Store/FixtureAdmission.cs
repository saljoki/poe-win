using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Collaboration.Store;

public sealed record FixtureSeat(Guid AgentId, Guid ProviderId, Guid AccountId);

public sealed record FixtureConcurrencyLimits(
    int MaxRooms, int MaxSlots, int MaxQueued, int MaxRoomsPerProvider, ImmutableArray<FixtureSeat> Seats);

public sealed partial class SqliteRoomStore : IAdmissionController
{
    private readonly FixtureConcurrencyLimits? fixtureLimits;

    public bool IsFixtureSeatEnrolled(Guid agentId, Guid providerId) =>
        fixtureLimits?.Seats.Any(seat => seat.AgentId == agentId && seat.ProviderId == providerId) == true;

    // Only a fixture coordinator can opt in. The normal host still opens a one-room format-2 store.
    public static SqliteRoomStore OpenForFixtureConcurrency(
        string privateDirectory, FixtureConcurrencyLimits limits, TimeProvider? clock = null)
    {
        Required(limits);
        Require(limits.MaxRooms is >= 1 and <= 8 && limits.MaxSlots is >= 1 and <= 8
            && limits.MaxQueued is >= 0 and <= 128 && limits.MaxRoomsPerProvider is >= 1 and <= 8);
        Require(!limits.Seats.IsDefault && limits.Seats.Length is >= 2 and <= 256);
        foreach (var seat in limits.Seats)
        {
            Required(seat);
            Id(seat.AgentId);
            Id(seat.ProviderId);
            Id(seat.AccountId);
        }
        Require(limits.Seats.Select(s => s.AgentId).Distinct().Count() == limits.Seats.Length);
        return new(privateDirectory, clock, limits with { Seats = [.. limits.Seats.OrderBy(s => s.AgentId)] });
    }

    private static void InitializeFixtureAdmission(Queries q, FixtureConcurrencyLimits limits)
    {
        // Bind account aliases and all ceilings across restart. Reconfiguration needs a drained fixture store.
        string digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(limits)));
        if (q.Number("PRAGMA user_version") == Format)
        {
            Require(q.Number("SELECT count(*) FROM rooms WHERE holds=1") == 0 &&
                q.Number("SELECT count(*) FROM turns WHERE disposition=$1", (int)ClaimDisposition.Acquired) == 0 &&
                q.Number("SELECT count(*) FROM effects WHERE disposition=$1", (int)ClaimDisposition.Acquired) == 0,
                ErrorCode.HostBusy);
            // A format-2 completion can be Unknown even when its claim is marked Completed.
            // Neither normal completion nor recovery in that format can record verified cleanup.
            foreach (var row in q.Rows("SELECT data FROM events WHERE message IS NULL"))
                Require(Decode<RoomEvent>(row[0]).Turn?.Status != TurnStatus.Unknown, ErrorCode.HostBusy);
            foreach (var row in q.Rows("SELECT result FROM effects"))
                Require(Decode<ToolResult>(row[0]).Status != ToolStatus.Unknown, ErrorCode.HostBusy);
            ApplySchema(q, "fixture-admission.sql");
            q.Execute("INSERT INTO fixture_policy VALUES(1,$1)", digest);
            q.Execute("PRAGMA user_version=3");
        }
        else
        {
            var policy = q.One("SELECT digest FROM fixture_policy WHERE id=1")
                ?? throw new ContractException(ErrorCode.UnsupportedVersion);
            if (!Equals(policy[0], digest))
            {
                Require(q.Number("SELECT count(*) FROM fixture_admissions") == 0, ErrorCode.Conflict);
                q.Execute("UPDATE fixture_policy SET digest=$1 WHERE id=1", digest);
            }
        }
    }

    private static bool HasFixtureGrant(Queries q, Guid roomId) =>
        q.Number("SELECT EXISTS(SELECT 1 FROM fixture_admissions WHERE room=$1 AND state=1)", roomId) != 0;

    public Task<AdmissionDecision> AdmitAsync(AdmissionRequest request, CancellationToken cancellation) =>
        Transaction(cancellation, true, q =>
        {
            Required(request).Validate();
            var id = request.RoomId;
            AdmissionDecision Refuse(string reason) => new(id, AdmissionOutcome.Refused, reason, 0);
            if (fixtureLimits is null) return Refuse("admission.disabled");
            var room = Load(q, id);
            if (room.Classification != Classification.NonSensitive ||
                !request.AgentIds.ToHashSet().SetEquals(room.Participants.Select(s => s.AgentId)))
                return Refuse("admission.binding");
            var seats = fixtureLimits.Seats.Where(s => request.AgentIds.Contains(s.AgentId)).ToArray();
            if (seats.Length != request.AgentIds.Length ||
                !room.AllowedProviderIds.ToHashSet().SetEquals(seats.Select(s => s.ProviderId)))
                return Refuse("admission.routes");
            if (request.RequestedSlots > seats.Length || request.RequestedSlots > fixtureLimits.MaxSlots)
                return Refuse("admission.capacity");
            if (room.State is RoomState.Cancelled or RoomState.Failed or RoomState.Completed)
                return Refuse("admission.closed");

            var existing = q.One("SELECT slots,state FROM fixture_admissions WHERE room=$1", id);
            if (existing != null)
            {
                if ((long)existing[0] != request.RequestedSlots) return Refuse("admission.conflict");
                if ((long)existing[1] == 2) return Refuse("admission.cleanup");
            }
            else
            {
                q.Execute("INSERT INTO fixture_admissions(room,slots,state) VALUES($1,$2,0)", id, request.RequestedSlots);
                foreach (var seat in seats)
                    q.Execute("INSERT INTO fixture_seats VALUES($1,$2,$3,$4)", id, seat.AgentId, seat.ProviderId, seat.AccountId);
            }

            PromoteFixtureQueue(q, fixtureLimits);
            if (HasFixtureGrant(q, id))
                return new AdmissionDecision(id, AdmissionOutcome.Admitted, "admission.granted", request.RequestedSlots);
            if (existing is null && q.Number("SELECT count(*) FROM fixture_admissions WHERE state=0") > fixtureLimits.MaxQueued)
            {
                q.Execute("DELETE FROM fixture_admissions WHERE room=$1", id);
                return Refuse("admission.backlog");
            }
            return new(id, AdmissionOutcome.Queued, "admission.queued", 0);
        });

    private static void PromoteFixtureQueue(Queries q, FixtureConcurrencyLimits limits)
    {
        // A later ticket never jumps a blocked one. Stopping grants consume the same resources as running grants.
        while (q.One("SELECT room,slots FROM fixture_admissions WHERE state=0 ORDER BY ticket LIMIT 1") is { } first)
        {
            string room = (string)first[0];
            var usage = q.One("SELECT count(*),coalesce(sum(slots),0) FROM fixture_admissions WHERE state IN (1,2)")!;
            if ((long)usage[0] >= limits.MaxRooms || (long)usage[1] + (long)first[1] > limits.MaxSlots) return;
            if (q.Number("""
                SELECT EXISTS(SELECT 1 FROM fixture_seats wanted JOIN fixture_seats held
                    ON held.account=wanted.account OR held.agent=wanted.agent
                    JOIN fixture_admissions a ON a.room=held.room AND a.state IN (1,2)
                    WHERE wanted.room=$1)
                """, room) != 0) return;
            if (q.Number("""
                SELECT EXISTS(SELECT held.provider FROM fixture_seats held
                    JOIN fixture_admissions a ON a.room=held.room AND a.state IN (1,2)
                    WHERE held.provider IN (SELECT provider FROM fixture_seats WHERE room=$1)
                    GROUP BY held.provider HAVING count(DISTINCT held.room)>=$2)
                """, room, limits.MaxRoomsPerProvider) != 0) return;
            q.Execute("UPDATE fixture_admissions SET state=1 WHERE room=$1", room);
        }
    }

    // Includes interrupted, draining claims so their exact pending completion can be persisted on retry.
    public Task<ImmutableArray<Guid>> ListFixtureRoomsAsync(CancellationToken cancellation) =>
        Transaction(cancellation, false, q =>
        {
            Require(fixtureLimits != null, ErrorCode.Denied);
            return q.Rows("""
                SELECT a.room FROM fixture_admissions a JOIN rooms r ON r.id=a.room
                WHERE a.state=2 OR (a.state=1 AND r.holds=1) ORDER BY a.room
                """).Select(row => Guid.Parse((string)row[0])).ToImmutableArray();
        });

    public Task WithdrawAdmissionAsync(Guid roomId, CancellationToken cancellation) => Transaction(cancellation, true, q =>
    {
        Require(fixtureLimits != null, ErrorCode.Denied);
        var room = Load(q, roomId);
        Require(!RoomTransitions.HoldsSlot(room.State), ErrorCode.HostBusy);
        Require(q.Number("SELECT count(*) FROM fixture_admissions WHERE room=$1 AND state=2", roomId) == 0, ErrorCode.HostBusy);
        q.Execute("DELETE FROM fixture_admissions WHERE room=$1", roomId);
        PromoteFixtureQueue(q, fixtureLimits!);
        return true;
    });

    private static void QuarantineFixtureTurn(Queries q, Guid roomId, Guid turnId)
    {
        q.Execute("UPDATE fixture_admissions SET state=2 WHERE room=$1", roomId);
        q.Execute("INSERT INTO fixture_unverified(room,turn) VALUES($1,$2)", roomId, turnId);
    }

    // Called by the offline fixture owner only after it observes cleanup of this exact turn.
    public Task ConfirmFixtureCleanupAsync(Guid roomId, Guid turnId, CancellationToken cancellation) =>
        Transaction(cancellation, true, q =>
        {
            Require(fixtureLimits != null, ErrorCode.Denied);
            Id(turnId);
            var room = Load(q, roomId);
            var cleanup = q.One("SELECT confirmed FROM fixture_unverified WHERE room=$1 AND turn=$2", roomId, turnId)
                ?? throw new ContractException(ErrorCode.NotFound);
            if ((long)cleanup[0] != 0) return true;
            Require(!RoomTransitions.HoldsSlot(room.State), ErrorCode.HostBusy);
            q.Execute("UPDATE fixture_unverified SET confirmed=1 WHERE room=$1 AND turn=$2", roomId, turnId);
            ReleaseDrainedFixtureRoom(q, roomId);
            return true;
        });

    private void ReleaseDrainedFixtureRoom(Queries q, Guid roomId)
    {
        q.Execute("""
            DELETE FROM fixture_admissions WHERE room=$1 AND state=2
                AND NOT EXISTS(SELECT 1 FROM rooms WHERE id=$1 AND holds=1)
                AND NOT EXISTS(SELECT 1 FROM turns WHERE room=$1 AND disposition=$2)
                AND NOT EXISTS(SELECT 1 FROM fixture_unverified WHERE room=$1 AND confirmed=0)
            """, roomId, (int)ClaimDisposition.Acquired);
        PromoteFixtureQueue(q, fixtureLimits!);
    }
}
