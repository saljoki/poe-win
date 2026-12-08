using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Contracts.V2;

internal static partial class Program
{
    static FixtureSeat NewSeat(Guid provider, Guid? account = null) =>
        new(Guid.NewGuid(), provider, account ?? Guid.NewGuid());

    static Room FixtureDraft(SqliteRoomStore db, string title, FixtureSeat first, FixtureSeat second,
        Classification classification = Classification.NonSensitive, Guid[]? providers = null)
    {
        var input = Input() with
        {
            Title = title, Classification = classification,
            Participants = [new(first.AgentId, "author"), new(second.AgentId, "critic")]
        };
        var routes = providers ?? new[] { first.ProviderId, second.ProviderId }.Distinct().ToArray();
        var room = db.CreateAsync(Operator, input, Proposal() with { AllowedProviderIds = [.. routes] }, None).GetAwaiter().GetResult();
        return Append(db, room, "post", Text(title + " brief"));
    }

    static AdmissionDecision Admit(SqliteRoomStore db, Room room, int slots = 1) =>
        db.AdmitAsync(new AdmissionRequest(room.RoomId, [.. room.Participants.Select(p => p.AgentId)], slots), None)
            .GetAwaiter().GetResult();

    static void ExpectAdmission(AdmissionDecision decision, Room room, AdmissionOutcome expected, string name, int slots = 1)
    {
        decision.Validate();
        Check(decision.RoomId == room.RoomId && decision.Outcome == expected &&
            decision.GrantedSlots == (expected == AdmissionOutcome.Admitted ? slots : 0), name);
    }

    static void FixtureAdmissions()
    {
        InFixture(dir =>
        {
            using var ordinary = new SqliteRoomStore(dir.FullName);
            var room = Create(ordinary);
            ExpectAdmission(Admit(ordinary, room), room, AdmissionOutcome.Refused,
                "the ordinary store constructor leaves fixture admission disabled");
        });
        InFixture(dir =>
        {
            var p = Guid.NewGuid();
            var shared = NewSeat(p);
            var firstOnly = NewSeat(p);
            var headOnly = NewSeat(p);
            var tailA = NewSeat(Guid.NewGuid());
            var tailB = NewSeat(Guid.NewGuid());
            var limits = new FixtureConcurrencyLimits(3, 3, 2, 3, [shared, firstOnly, headOnly, tailA, tailB]);
            using var db = SqliteRoomStore.OpenForFixtureConcurrency(dir.FullName, limits);
            var holder = FixtureDraft(db, "held admission", shared, firstOnly);
            var head = FixtureDraft(db, "first waiter", shared, headOnly);
            var tail = FixtureDraft(db, "second waiter", tailA, tailB);
            var overflow = FixtureDraft(db, "queue overflow", tailA, tailB);
            Refuses(() => Start(db, holder), ErrorCode.HostBusy, "fixture Draft requires admission before starting");
            ExpectAdmission(Admit(db, holder), holder, AdmissionOutcome.Admitted, "fixture reserves an available room");
            ExpectAdmission(Admit(db, head), head, AdmissionOutcome.Queued, "a shared seat queues its room despite spare room slots");
            ExpectAdmission(Admit(db, tail), tail, AdmissionOutcome.Queued, "a disjoint room waits behind the blocked FIFO head");
            ExpectAdmission(Admit(db, tail), tail, AdmissionOutcome.Queued, "polling a queued room cannot bypass the head");
            ExpectAdmission(Admit(db, overflow), overflow, AdmissionOutcome.Refused, "a full fixture queue refuses a new room");
            Check(db.GetAsync(head.RoomId, None).Result.State == RoomState.Draft &&
                db.GetAsync(tail.RoomId, None).Result.State == RoomState.Draft &&
                db.GetAsync(holder.RoomId, None).Result.Version == holder.Version, "queueing and granting leave durable room state and version alone");

            var cancelled = Append(db, head, "cancel", new StateWrite(RoomState.Cancelled, RoomReasons.OperatorCancel));
            ExpectAdmission(Admit(db, tail), tail, AdmissionOutcome.Admitted, "cancelling the blocked head admits the next disjoint room");
            ExpectAdmission(Admit(db, overflow), overflow, AdmissionOutcome.Queued, "cancelling a queued room frees queue capacity");
            db.WithdrawAdmissionAsync(tail.RoomId, None).GetAwaiter().GetResult();
            ExpectAdmission(Admit(db, overflow), overflow, AdmissionOutcome.Admitted, "withdrawal releases the unstarted seat reservation");
            Check(db.GetAsync(cancelled.RoomId, None).Result.State == RoomState.Cancelled &&
                db.GetAsync(overflow.RoomId, None).Result.State == RoomState.Draft, "admission never starts or revives a room");
        });
        FixtureCapacityAndRoutes();
        FixtureFifoOrder();
        FixtureAdmissionRace();
        FixtureStoppedClaim();
        FixtureRecoveredClaim();
    }

    static void FixtureCapacityAndRoutes() => InFixture(dir =>
    {
        var p = Guid.NewGuid();
        var a = NewSeat(p);
        var b = NewSeat(p);
        var c = NewSeat(p);
        var d = NewSeat(p);
        var e = NewSeat(Guid.NewGuid());
        var f = NewSeat(Guid.NewGuid());
        var limits = new FixtureConcurrencyLimits(3, 2, 2, 1, [a, b, c, d, e, f]);
        using var db = SqliteRoomStore.OpenForFixtureConcurrency(dir.FullName, limits);
        var first = FixtureDraft(db, "two seats on one provider", a, b);
        var sameProvider = FixtureDraft(db, "two other accounts on the same provider", c, d);
        var disjoint = FixtureDraft(db, "independent providers", e, f);
        var privateRoom = FixtureDraft(db, "private", a, b, Classification.Private);
        var wrongProvider = FixtureDraft(db, "incorrect enrolled route", a, b, providers: [e.ProviderId]);
        ExpectAdmission(Admit(db, privateRoom), privateRoom, AdmissionOutcome.Refused, "sensitive classification receives no fixture admission");
        ExpectAdmission(Admit(db, wrongProvider), wrongProvider, AdmissionOutcome.Refused, "a durable room provider mismatch receives no fixture admission");
        var wrongSeats = new AdmissionRequest(first.RoomId, [a.AgentId, c.AgentId], 1);
        ExpectAdmission(db.AdmitAsync(wrongSeats, None).GetAwaiter().GetResult(), first, AdmissionOutcome.Refused,
            "fixture admission is bound to the durable participant IDs");
        ExpectAdmission(Admit(db, first, 3), first, AdmissionOutcome.Refused, "an impossible slot request never enters the queue");
        ExpectAdmission(Admit(db, first, 2), first, AdmissionOutcome.Admitted, "two seats on one provider count once against its per-room provider cap", 2);
        ExpectAdmission(Admit(db, first, 1), first, AdmissionOutcome.Refused, "a conflicting retry cannot shrink an existing grant");
        ExpectAdmission(Admit(db, disjoint), disjoint, AdmissionOutcome.Queued, "requested slots consume real capacity even across disjoint providers");
        db.WithdrawAdmissionAsync(disjoint.RoomId, None).GetAwaiter().GetResult();
        db.WithdrawAdmissionAsync(first.RoomId, None).GetAwaiter().GetResult();

        ExpectAdmission(Admit(db, first), first, AdmissionOutcome.Admitted, "a withdrawn room may acquire a smaller grant");
        ExpectAdmission(Admit(db, sameProvider), sameProvider, AdmissionOutcome.Queued, "provider capacity applies across different agents and accounts");
        db.WithdrawAdmissionAsync(first.RoomId, None).GetAwaiter().GetResult();
        ExpectAdmission(Admit(db, sameProvider), sameProvider, AdmissionOutcome.Admitted, "releasing a provider room makes its capacity reusable");
    });

    static void FixtureFifoOrder() => InFixture(dir =>
    {
        var seats = Enumerable.Range(0, 6).Select(_ => NewSeat(Guid.NewGuid())).ToArray();
        var limits = new FixtureConcurrencyLimits(1, 3, 2, 3, [.. seats]);
        using var db = SqliteRoomStore.OpenForFixtureConcurrency(dir.FullName, limits);
        var active = FixtureDraft(db, "room capacity holder", seats[0], seats[1]);
        var oldest = FixtureDraft(db, "older room", seats[2], seats[3]);
        var newest = FixtureDraft(db, "newer room", seats[4], seats[5]);
        ExpectAdmission(Admit(db, active), active, AdmissionOutcome.Admitted, "room admission uses one of three available turn slots");
        ExpectAdmission(Admit(db, oldest), oldest, AdmissionOutcome.Queued, "the room ceiling queues even with independent seats and free slots");
        ExpectAdmission(Admit(db, newest), newest, AdmissionOutcome.Queued, "a second independent room joins the queue");
        db.WithdrawAdmissionAsync(active.RoomId, None).GetAwaiter().GetResult();
        ExpectAdmission(Admit(db, newest), newest, AdmissionOutcome.Queued, "polling first after release cannot jump ahead of an older ticket");
        ExpectAdmission(Admit(db, oldest), oldest, AdmissionOutcome.Admitted, "the oldest waiting room gets the next admission");
        db.WithdrawAdmissionAsync(oldest.RoomId, None).GetAwaiter().GetResult();
        ExpectAdmission(Admit(db, newest), newest, AdmissionOutcome.Admitted, "the next ticket advances after the oldest room releases");
    });

    static void FixtureAdmissionRace() => InFixture(dir =>
    {
        // The candidate rooms have distinct agent IDs and spare global/provider capacity. Only the shared account conflicts.
        var provider = Guid.NewGuid();
        var a = NewSeat(provider);
        var b = NewSeat(provider);
        var c = NewSeat(provider, a.AccountId);
        var d = NewSeat(provider);
        var limits = new FixtureConcurrencyLimits(2, 3, 0, 2, [a, b, c, d]);
        using var db = SqliteRoomStore.OpenForFixtureConcurrency(dir.FullName, limits);
        var left = FixtureDraft(db, "first account contender", a, b);
        var right = FixtureDraft(db, "second account contender", c, d);
        ExpectAdmission(Admit(db, left, 3), left, AdmissionOutcome.Refused,
            "a two-seat room cannot reserve three slots even when the host has them");
        using var ready = new Barrier(2);
        Task<AdmissionDecision> Contend(Room room) => Task.Factory.StartNew(() =>
        {
            if (!ready.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("fixture admission race");
            return Admit(db, room);
        }, None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var outcomes = Task.WhenAll(Contend(left), Contend(right)).WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        var admitted = outcomes.Single(x => x.Outcome == AdmissionOutcome.Admitted);
        var refused = outcomes.Single(x => x.Outcome == AdmissionOutcome.Refused);
        Check(admitted.RoomId != refused.RoomId && admitted.GrantedSlots == 1 && refused.GrantedSlots == 0,
            "racing distinct agents cannot reserve one account twice with zero queue capacity");
        var winner = admitted.RoomId == left.RoomId ? left : right;
        var loser = refused.RoomId == left.RoomId ? left : right;
        ExpectAdmission(Admit(db, winner), winner, AdmissionOutcome.Admitted, "repeating the winner's admission is idempotent");
        db.WithdrawAdmissionAsync(winner.RoomId, None).GetAwaiter().GetResult();
        ExpectAdmission(Admit(db, loser), loser, AdmissionOutcome.Admitted, "the previously refused account can be admitted after withdrawal");
    });

    static void FixtureStoppedClaim() => InFixture(dir =>
    {
        var a = NewSeat(Guid.NewGuid());
        var b = NewSeat(Guid.NewGuid());
        var c = NewSeat(Guid.NewGuid());
        var d = NewSeat(Guid.NewGuid());
        var limits = new FixtureConcurrencyLimits(1, 1, 1, 1, [a, b, c, d]);
        using var db = SqliteRoomStore.OpenForFixtureConcurrency(dir.FullName, limits);
        var holder = FixtureDraft(db, "claimed fixture turn", a, b);
        var waiter = FixtureDraft(db, "waiting for cleanup", c, d);
        ExpectAdmission(Admit(db, holder, 2), holder, AdmissionOutcome.Refused,
            "a two-seat room cannot reserve two slots when the host limit is one");
        ExpectAdmission(Admit(db, holder), holder, AdmissionOutcome.Admitted, "a room can claim the only room grant");
        holder = Start(db, holder);
        var turn = Request(holder) with { AgentId = a.AgentId };
        holder = db.ClaimAsync(turn, holder.Version, None).GetAwaiter().GetResult().Room;
        holder = Append(db, holder, "pause", new StateWrite(RoomState.Paused, RoomReasons.OperatorPause));
        ExpectAdmission(Admit(db, waiter), waiter, AdmissionOutcome.Queued, "pausing cannot reassign the room grant before the in-flight claim settles");
        holder = db.CompleteAsync(holder.RoomId, turn.TurnId, new TurnResult(TurnStatus.Unknown, null, null, "fixtureStopped", []),
            null, None).GetAwaiter().GetResult();
        Refuses(() => db.WithdrawAdmissionAsync(holder.RoomId, None).GetAwaiter().GetResult(), ErrorCode.HostBusy,
            "withdrawing a paused room cannot bypass unverified cleanup");
        Refuses(() => db.ConfirmFixtureCleanupAsync(holder.RoomId, Guid.NewGuid(), None).GetAwaiter().GetResult(), ErrorCode.NotFound,
            "a different turn cannot acknowledge fixture cleanup");
        Refuses(() => db.ConfirmFixtureCleanupAsync(waiter.RoomId, turn.TurnId, None).GetAwaiter().GetResult(), ErrorCode.NotFound,
            "cleanup acknowledgement is scoped to its own room");
        ExpectAdmission(Admit(db, waiter), waiter, AdmissionOutcome.Queued, "an unverified completion retains the grant after the participant returns");
        using var before = new MemoryStream();
        db.ExportAsync(holder.RoomId, before, None).GetAwaiter().GetResult();
        db.ConfirmFixtureCleanupAsync(holder.RoomId, turn.TurnId, None).GetAwaiter().GetResult();
        using var after = new MemoryStream();
        db.ExportAsync(holder.RoomId, after, None).GetAwaiter().GetResult();
        Check(before.ToArray().AsSpan().SequenceEqual(after.ToArray()) &&
            Events(db, holder).Items.Last().Turn?.Status == TurnStatus.Unknown, "confirming cleanup preserves the original Unknown receipt and immutable history");
        ExpectAdmission(Admit(db, waiter), waiter, AdmissionOutcome.Admitted, "exact fixture cleanup releases the queued room");
        db.ConfirmFixtureCleanupAsync(holder.RoomId, turn.TurnId, None).GetAwaiter().GetResult();
        ExpectAdmission(Admit(db, waiter), waiter, AdmissionOutcome.Admitted, "replayed cleanup cannot release the next room's grant");
        Refuses(() => Start(db, holder), ErrorCode.HostBusy, "a Paused room needs a new admission to resume");
        Check(db.GetAsync(waiter.RoomId, None).Result.State == RoomState.Draft, "releasing quarantined capacity does not start the admitted room");
        waiter = Start(db, waiter);
        var stopped = Request(waiter) with { AgentId = c.AgentId };
        waiter = db.ClaimAsync(stopped, waiter.Version, None).GetAwaiter().GetResult().Room;
        waiter = Append(db, waiter, "cancel", new StateWrite(RoomState.Cancelled, RoomReasons.OperatorCancel));
        ExpectAdmission(Admit(db, holder), holder, AdmissionOutcome.Queued, "a cancelled room still holds its unsettled participant claim");
        waiter = db.CompleteAsync(waiter.RoomId, stopped.TurnId, Success("late synthetic result"),
            Answer(stopped, "late synthetic result"), None).GetAwaiter().GetResult();
        var final = Events(db, waiter).Items;
        Check(final[^1].Turn?.Status == TurnStatus.Cancelled && final.All(e => e.Message?.Content != "late synthetic result"),
            "a verified late completion settles without publishing after cancellation");
        ExpectAdmission(Admit(db, holder), holder, AdmissionOutcome.Admitted, "verified settlement releases capacity without a cleanup acknowledgement");
    });

    static void FixtureRecoveredClaim() => InFixture(dir =>
    {
        var seats = Enumerable.Range(0, 6).Select(_ => NewSeat(Guid.NewGuid())).ToArray();
        var limits = new FixtureConcurrencyLimits(1, 2, 2, 2, [.. seats]);
        Room owner, first, second;
        TurnRequest turn;
        using (var db = SqliteRoomStore.OpenForFixtureConcurrency(dir.FullName, limits))
        {
            owner = FixtureDraft(db, "open turn at restart", seats[0], seats[1]);
            first = FixtureDraft(db, "first persisted waiter", seats[2], seats[3]);
            second = FixtureDraft(db, "second persisted waiter", seats[4], seats[5]);
            ExpectAdmission(Admit(db, owner), owner, AdmissionOutcome.Admitted, "recovery fixture admits its original room");
            owner = Start(db, owner);
            turn = Request(owner) with { AgentId = seats[0].AgentId };
            db.ClaimAsync(turn, owner.Version, None).GetAwaiter().GetResult();
            ExpectAdmission(Admit(db, first), first, AdmissionOutcome.Queued, "first waiter is queued behind the open claim");
            ExpectAdmission(Admit(db, second), second, AdmissionOutcome.Queued, "second waiter is queued behind the first");
        }
        using var reopened = SqliteRoomStore.OpenForFixtureConcurrency(dir.FullName, limits);
        Check(reopened.RecoverIncompleteAsync(None).Result.SequenceEqual([owner.RoomId]) &&
            reopened.RecoverIncompleteAsync(None).Result.IsEmpty, "startup recovers the fixture's open claim exactly once");
        var receipt = Events(reopened, owner).Items.Single(e => e.Kind == EventKind.TurnCompleted).Turn;
        Check(receipt?.TurnId == turn.TurnId && receipt.Status == TurnStatus.Unknown && receipt.DiagnosticCode == RoomReasons.RecoveredUnknown &&
            reopened.GetAsync(owner.RoomId, None).Result.State == RoomState.Paused, "recovered Unknown pauses only the interrupted room and preserves its turn ID");
        ExpectAdmission(Admit(reopened, first), first, AdmissionOutcome.Queued, "restart leaves the recovered turn's seats quarantined");
        reopened.ConfirmFixtureCleanupAsync(owner.RoomId, turn.TurnId, None).GetAwaiter().GetResult();
        ExpectAdmission(Admit(reopened, second), second, AdmissionOutcome.Queued, "queue order survives a restart and explicit cleanup");
        ExpectAdmission(Admit(reopened, first), first, AdmissionOutcome.Admitted, "the oldest durable waiter receives the recovered room capacity");
    });
}
