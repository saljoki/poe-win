using System.Collections.Immutable;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Contracts.V2;

internal static partial class Program
{
    static void AdmissionGuardChecks()
    {
        DrainingReservations(sharedAccount: true);
        DrainingReservations(sharedAccount: false);
        RunningReservations();
        AdmissionInputs();
    }

    static void DrainingReservations(bool sharedAccount) => InFixture(dir =>
    {
        var holder = NewSeat(Guid.NewGuid());
        var partner = NewSeat(holder.ProviderId);
        var contender = sharedAccount ? NewSeat(Guid.NewGuid(), holder.AccountId) : NewSeat(holder.ProviderId);
        var extra = NewSeat(Guid.NewGuid());
        var limits = new FixtureConcurrencyLimits(3, 3, 3, 1, [holder, partner, contender, extra]);
        using var db = SqliteRoomStore.OpenForFixtureConcurrency(dir.FullName, limits);
        var first = FixtureDraft(db, "holder", holder, partner);
        var second = FixtureDraft(db, "waiting", contender, extra);
        var resource = sharedAccount ? "account alias" : "provider";
        Admit(db, first);
        first = Start(db, first);
        var turn = Request(first) with { AgentId = holder.AgentId };
        first = db.ClaimAsync(turn, first.Version, None).Result.Room;
        Append(db, first, "pause", new StateWrite(RoomState.Paused, RoomReasons.OperatorPause));
        Check(db.ListFixtureRoomsAsync(None).Result.Contains(first.RoomId), "draining room remains in the scheduler inventory");
        ExpectAdmission(Admit(db, second), second, AdmissionOutcome.Queued, $"draining room retains its {resource} with spare capacity");
        db.CompleteAsync(first.RoomId, turn.TurnId, new(TurnStatus.Unknown, null, null, "fixtureUnverified", []), null, None).Wait();
        ExpectAdmission(Admit(db, second), second, AdmissionOutcome.Queued, $"Unknown keeps the {resource} reserved");
        db.ConfirmFixtureCleanupAsync(first.RoomId, turn.TurnId, None).Wait();
        ExpectAdmission(Admit(db, second), second, AdmissionOutcome.Admitted, $"verified cleanup releases the {resource}");
    });

    static void RunningReservations() => InFixture(dir =>
    {
        var a = NewSeat(Guid.NewGuid());
        var b = NewSeat(Guid.NewGuid());
        using var db = SqliteRoomStore.OpenForFixtureConcurrency(dir.FullName, new(2, 2, 2, 2, [a, b]));
        var room = FixtureDraft(db, "running", a, b);
        Admit(db, room);
        room = Start(db, room);
        Refuses(() => db.WithdrawAdmissionAsync(room.RoomId, None).GetAwaiter().GetResult(), ErrorCode.HostBusy,
            "a running room cannot withdraw its reservation");
        var turn = Request(room) with { AgentId = a.AgentId };
        room = db.ClaimAsync(turn, room.Version, None).Result.Room;

        var action = new ToolRequest("fixture.read", room.RoomId, a.AgentId, turn.TurnId,
            ImmutableDictionary<string, string>.Empty, ToolEffect.Read, Guid.NewGuid());
        var approval = new ActionDecision(Guid.NewGuid(), room.RoomId, turn.TurnId, action.IdempotencyKey,
            action.ComputeDigest(), room.PolicyVersion, room.Version, Operator.ActorId, DateTimeOffset.UtcNow.AddHours(1),
            PolicyDecision.Permitted);
        db.RecordDecisionAsync(approval, None).GetAwaiter().GetResult();
        Refuses(() => db.ClaimApprovedActionAsync(new(a.AgentId), action, None).GetAwaiter().GetResult(), ErrorCode.Denied,
            "a valid approved tool effect is still refused on the concurrent store");

        room = db.CompleteAsync(room.RoomId, turn.TurnId, new(TurnStatus.Unknown, null, null, "uncertain", []), null, None).Result;
        Refuses(() => db.ClaimAsync(Request(room) with { AgentId = a.AgentId }, room.Version, None).GetAwaiter().GetResult(),
            ErrorCode.HostBusy, "running with a quarantined reservation cannot claim another turn");
        Refuses(() => db.ConfirmFixtureCleanupAsync(room.RoomId, turn.TurnId, None).GetAwaiter().GetResult(),
            ErrorCode.HostBusy, "a running room cannot confirm its own cleanup");
        room = SystemAppend(db, room, "transition", new StateWrite(RoomState.Paused, RoomReasons.TurnUnknown));
        Refuses(() => Start(db, room), ErrorCode.HostBusy, "an unverified reservation cannot restart the room");
        ExpectAdmission(Admit(db, room), room, AdmissionOutcome.Refused, "readmission explicitly refuses a quarantined room");
    });

    static void AdmissionInputs() => InFixture(dir =>
    {
        var a = NewSeat(Guid.NewGuid());
        var b = NewSeat(a.ProviderId);
        var limits = new FixtureConcurrencyLimits(1, 1, 1, 1, [a, b]);
        foreach (var invalid in new[] { limits with { MaxRooms = 0 }, limits with { MaxRooms = 9 },
            limits with { MaxSlots = 0 }, limits with { MaxSlots = 9 }, limits with { MaxQueued = -1 },
            limits with { MaxQueued = 129 }, limits with { MaxRoomsPerProvider = 0 }, limits with { MaxRoomsPerProvider = 9 },
            limits with { Seats = [a, a with { AccountId = Guid.NewGuid() }] } })
            Refuses(() => { using var rejected = SqliteRoomStore.OpenForFixtureConcurrency(dir.FullName, invalid); },
                ErrorCode.InvalidInput, "invalid fixture inventory or capacity is refused during open");

        using var db = SqliteRoomStore.OpenForFixtureConcurrency(dir.FullName, limits);
        var stranger = NewSeat(a.ProviderId);
        var missing = FixtureDraft(db, "unknown seat", a, stranger);
        ExpectAdmission(Admit(db, missing), missing, AdmissionOutcome.Refused, "a matching provider alone cannot enroll an unknown agent");
        foreach (var state in new[] { RoomState.Cancelled, RoomState.Completed, RoomState.Failed })
        {
            var closed = FixtureDraft(db, "closed room", a, b);
            if (state == RoomState.Cancelled)
                closed = Append(db, closed, "cancel", new StateWrite(state, RoomReasons.OperatorCancel));
            else
            {
                Admit(db, closed);
                closed = Start(db, closed);
                closed = SystemAppend(db, closed, "transition", new StateWrite(state,
                    state == RoomState.Completed ? RoomReasons.TurnPlanFinished : RoomReasons.InternalError));
            }
            ExpectAdmission(Admit(db, closed), closed, AdmissionOutcome.Refused, $"a {state} room cannot reacquire capacity");
        }
        var live = FixtureDraft(db, "new work", a, b);
        ExpectAdmission(Admit(db, live), live, AdmissionOutcome.Admitted, "refused rooms consume no queue or admission capacity");
    });
}
