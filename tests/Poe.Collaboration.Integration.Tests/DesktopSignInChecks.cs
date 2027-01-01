using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;
using PoeWin;

internal static partial class DesktopRoundtableChecks
{
    // The real attended seat, its hold record and the store. Only the platform, catalogue and two process calls are stand-ins.
    sealed class AttendedBench : IDisposable
    {
        internal readonly Fixture Fixture = new();
        internal readonly OfflineClient Client;
        internal bool Enrolled = true;
        DesktopRoundtable? current;

        internal AttendedBench()
        {
            SeatUsageHoldFile.Initialize(Fixture.DirectoryPath, Key);
            Client = new(Key.AccountSid);
        }

        SeatHoldKey Key => Fixture.Codex.HoldKey;
        internal Guid Agent => Fixture.Codex.AgentId;
        internal SeatUsageHoldState Record() => SeatUsageHoldFile.Open(Fixture.DirectoryPath, Key).Read();
        // While this is open, the seat cannot write its record.
        internal FileStream TakeRecord() => new(Path.Combine(Fixture.DirectoryPath, Key.Id + ".hold.json.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        // A new seat for each host, as after closing and reopening Poe.
        internal async Task<DesktopRoundtable> OpenAsync(TimeProvider? clock = null)
        {
            var now = DateTimeOffset.UtcNow;
            var pin = Fixture.Codex.Enrollment.Approved;
            var record = SeatUsageHoldFile.Open(Fixture.DirectoryPath, Key);
            Client.Started = record.Recorder(Client).Started;
            var seat = AttendedSeats.ForCheck(new(NativeFamily.Codex, pin.AgentId, pin.ProviderId, pin.ModelId,
                @"C:\Programs\Stand-in\codex.exe", new(NativeFamily.Codex, "test", now.AddMinutes(-1), now.AddDays(1), true, ["chatgpt"])),
                Key.AccountSid, record,
                (request, ct) => current!.ApproveTurnAsync(Owner, request, ct), SecretScan.Matches,
                Client, Client, new(true, _ => "test", _ => [FirstHash], _ => null));
            return current = await DesktopRoundtable.OpenAsync(Fixture.DirectoryPath, Owner,
                [Fixture.Claude.Enrollment, new(seat, pin, SecondHash, () => Enrolled, Fixture.DirectoryPath, Client)],
                (source, ct) => Task.FromResult(Fixture.Snapshot), default, clock);
        }

        // One turn of a new review, which the owner then cancels.
        internal async Task<AlphaRoomSnapshot> TurnAsync(DesktopRoundtable host)
        {
            var draft = await Create(host, await SingleAsync(host, Fixture, await Codex(host)));
            await Command(host, draft, AlphaRoomCommand.Start);
            await host.StepAsync(Owner, draft.Room.RoomId, default);
            var room = await host.GetAsync(Owner, draft.Room.RoomId, default);
            await Command(host, room, AlphaRoomCommand.Cancel);
            return room;
        }

        internal async Task ReviewAsync(DesktopRoundtable host, string name)
        {
            int turns = Client.Turns;
            var draft = await Create(host, await SingleAsync(host, Fixture, await Codex(host)));
            await Command(host, draft, AlphaRoomCommand.Start);
            while (await host.StepAsync(Owner, draft.Room.RoomId, default)) { }
            Check((await host.GetAsync(Owner, draft.Room.RoomId, default)).State.State == PeerRoomState.Completed && Client.Turns == turns + 2 &&
                Record() is { Held: false, Pending.Count: 0 }, name);
        }

        public void Dispose() => Fixture.Dispose();
    }

    static async Task<DesktopSeatView> Codex(DesktopRoundtable host) =>
        (await host.AgentsAsync(Owner, default)).Single(s => s.Provider == NativeSeatProvider.Codex);

    // #176 owner decision: a failed sign-in must not remove an account permanently.
    static async Task SignInHoldAsync()
    {
        using var bench = new AttendedBench { Client = { SignedOut = true } };
        var (fixture, client, pin) = (bench.Fixture, bench.Client, bench.Fixture.Codex.Enrollment.Approved);
        Task<DesktopRoundtable> Open(TimeProvider? clock = null) => bench.OpenAsync(clock);
        async Task<(Guid Room, long Event)> SignedOutTurn(DesktopRoundtable host)
        {
            var draft = await Create(host, await SingleAsync(host, fixture, await Codex(host)));
            await Command(host, draft, AlphaRoomCommand.Start);
            await host.StepAsync(Owner, draft.Room.RoomId, default);
            var room = await host.GetAsync(Owner, draft.Room.RoomId, default);
            Check(room.State.State == PeerRoomState.Paused && room.State.StateReason == PeerReasons.AuthRequired && client.Turns == 0,
                "a signed-out reviewer stops before the turn starts");
            await Refused(() => Command(host, room, AlphaRoomCommand.Resume), ErrorCode.Denied, "a review stopped by sign-in cannot be resumed");
            await Command(host, room, AlphaRoomCommand.Cancel);
            return (draft.Room.RoomId, room.Events.Last(e => e.Status == TurnStatus.AuthRequired).Sequence);
        }

        (Guid Room, long Event) first;
        using (var host = await Open())
        {
            first = await SignedOutTurn(host);
            client.SignedOut = false;
            var held = await Codex(host);
            Check(held is { Held: true, Availability: NativeSeatAvailability.AuthRequired, ReleasableHold: null, Diagnostic: NativeSeats.AuthCode },
                "a sign-in hold is not offered for release before Poe is reopened");
            await Refused(() => host.ReleaseHoldAsync(Owner, pin.AgentId, first.Room, first.Event, AlphaHoldReason.AuthRequired, default), ErrorCode.InvalidState,
                "a sign-in cannot be confirmed before Poe is reopened");
        }
        using (var host = await Open(new EarlierClock()))
        {
            Check(await Codex(host) is { Held: true, ReleasableHold: null, Diagnostic: AlphaHoldRecovery.ClockBehind },
                "a clock set back before the hold gets no offer that the store would refuse");
            await Refused(() => host.ReleaseHoldAsync(Owner, pin.AgentId, first.Room, first.Event, AlphaHoldReason.AuthRequired, default), ErrorCode.InvalidState,
                "a release dated before its hold is refused");
        }
        using (var host = await Open())
        {
            var held = await Codex(host);
            Check(held is { Held: true, Availability: NativeSeatAvailability.AuthRequired, ReleasableHold: { } offered } &&
                (offered.RoomId, offered.Sequence) == first && client.Probes == 1, "reopening offers exactly that hold and starts no client");
            await Refused(() => SingleAsync(host, fixture, held), ErrorCode.Denied, "a held reviewer gets no review before the owner confirms");
            await Refused(() => host.ReleaseHoldAsync(new(Guid.NewGuid()), pin.AgentId, first.Room, first.Event, AlphaHoldReason.AuthRequired, default),
                ErrorCode.Unauthorized, "only the owner confirms a sign-in");
            await Refused(() => host.ReleaseHoldAsync(Owner, Guid.NewGuid(), first.Room, first.Event, AlphaHoldReason.AuthRequired, default), ErrorCode.Denied,
                "an unknown reviewer cannot be confirmed");
            await Refused(() => host.ReleaseHoldAsync(Owner, fixture.Claude.AgentId, first.Room, first.Event, AlphaHoldReason.AuthRequired, default), ErrorCode.Denied,
                "one reviewer's confirmation does not release another's hold");
            await Refused(() => host.ReleaseHoldAsync(Owner, pin.AgentId, first.Room, first.Event + 1, AlphaHoldReason.AuthRequired, default), ErrorCode.NotFound,
                "a confirmation names the event that recorded the hold");
            bench.Enrolled = false;
            Check(await Codex(host) is { Held: true, ReleasableHold: null, Diagnostic: DesktopRoundtable.EnrollmentChanged },
                "a changed enrollment withdraws the offer and says why");
            await Refused(() => host.ReleaseHoldAsync(Owner, pin.AgentId, first.Room, first.Event, AlphaHoldReason.AuthRequired, default), ErrorCode.InvalidState,
                "a sign-in cannot be confirmed while the reviewer is not ready");
            bench.Enrolled = true;
            Check(await Codex(host) is { ReleasableHold: not null }, "refused confirmations leave the hold in place");
            await host.ReleaseHoldAsync(Owner, pin.AgentId, first.Room, first.Event, AlphaHoldReason.AuthRequired, default);
            Check(await Codex(host) is { Held: false, Availability: NativeSeatAvailability.Ready, ReleasableHold: null } && client.Probes == 1,
                "the owner's confirmation releases the hold without starting a client");
            await Refused(() => host.ReleaseHoldAsync(Owner, pin.AgentId, first.Room, first.Event, AlphaHoldReason.AuthRequired, default), ErrorCode.StaleVersion,
                "a released hold cannot be released twice");
        }
        (Guid Room, long Event) second;
        client.SignedOut = true;
        using (var host = await Open())
        {
            Check(await Codex(host) is { Held: false, Availability: NativeSeatAvailability.Ready }, "the release survives a restart");
            second = await SignedOutTurn(host);
            Check(client.Probes == 2 && await Codex(host) is { Held: true }, "a sign-in that still fails holds the reviewer again");
        }
        client.SignedOut = false;
        using (var host = await Open())
        {
            await Refused(() => host.ReleaseHoldAsync(Owner, pin.AgentId, first.Room, first.Event, AlphaHoldReason.AuthRequired, default), ErrorCode.StaleVersion,
                "an earlier confirmation does not release a later hold");
            await host.ReleaseHoldAsync(Owner, pin.AgentId, second.Room, second.Event, AlphaHoldReason.AuthRequired, default);
            var draft = await Create(host, await SingleAsync(host, fixture, await Codex(host)));
            await Command(host, draft, AlphaRoomCommand.Start);
            while (await host.StepAsync(Owner, draft.Room.RoomId, default)) { }
            var done = await host.GetAsync(Owner, draft.Room.RoomId, default);
            Check(done.State.State == PeerRoomState.Completed && client.Probes == 4 && client.Turns == 2 && fixture.Turns.Count == 0,
                "after signing in again, the reviewer completes a new review and each turn checks the sign-in");
        }
    }

    sealed class EarlierClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddHours(-1);
    }

    // The owner alone releases a hold, by its own kind and for the event that the window showed, once and without starting a client.
    static async Task ReleaseAsync(DesktopRoundtable host, AttendedBench bench, string held, (Guid Room, long Event) hold, AlphaHoldReason reason)
    {
        Task Release(AlphaHoldReason kind, Guid? agent = null, long later = 0, Caller? caller = null) =>
            host.ReleaseHoldAsync(caller ?? Owner, agent ?? bench.Agent, hold.Room, hold.Event + later, kind, default);
        var (record, probes, turns) = (bench.Record(), bench.Client.Probes, bench.Client.Turns);
        await Refused(() => Release(reason, caller: new(Guid.NewGuid())), ErrorCode.Unauthorized, held + ": only the owner releases it");
        await Refused(() => Release(reason, Guid.NewGuid()), ErrorCode.Denied, held + ": an unknown reviewer cannot be released");
        await Refused(() => Release(reason, bench.Fixture.Claude.AgentId), ErrorCode.Denied, held + ": another reviewer's release does not reach it");
        await Refused(() => Release(reason, later: 1), hold.Room == Guid.Empty ? ErrorCode.InvalidInput : ErrorCode.NotFound, held + ": a release names its event");
        foreach (var other in Enum.GetValues<AlphaHoldReason>().Where(r => r != reason))
            await Refused(() => Release(other), ErrorCode.Denied, $"{held}: a release for {other} does not fit it");
        Check(await Codex(host) is { Held: true, ReleasableHold: { } offered } && (offered.RoomId, offered.Sequence, offered.Reason) == (hold.Room, hold.Event, reason) &&
            bench.Record() is var kept && kept.Held == record.Held && kept.Pending.SequenceEqual(record.Pending), held + ": refused releases change nothing, and it is still offered");
        await Release(reason);
        Check(await Codex(host) is { Held: false, Availability: NativeSeatAvailability.Ready, ReleasableHold: null } &&
            bench.Record() is { Held: false, Pending.Count: 0 } && (bench.Client.Probes, bench.Client.Turns) == (probes, turns),
            held + ": the release clears the seat's record too and starts no client");
        await Refused(() => Release(reason), ErrorCode.StaleVersion, held + ": it cannot be released twice");
        await bench.ReviewAsync(host, held + ": after the release the reviewer completes a new review");
    }

    // A usage limit holds the reviewer until the owner says that it has reset. That needs no restart.
    static async Task UsageHoldAsync()
    {
        using var bench = new AttendedBench();
        bench.Client.Turn = _ => Task.FromResult(TurnStatus.UsageLimited);
        using (var host = await bench.OpenAsync())
        {
            var room = await bench.TurnAsync(host);
            var held = await Codex(host);
            Check(room.State is { State: PeerRoomState.Paused, StateReason: PeerReasons.UsageLimited } && bench.Record().Held &&
                held is { Held: true, Availability: NativeSeatAvailability.UsageHeld, ReleasableHold.Reason: AlphaHoldReason.UsageLimited },
                "a usage limit stops the review, holds the reviewer and is offered for release in the same run");
            await Refused(() => SingleAsync(host, bench.Fixture, held), ErrorCode.Denied, "a reviewer held for a usage limit gets no review");
            bench.Client.Turn = null;
            await ReleaseAsync(host, bench, "a usage limit", (room.Room.RoomId, room.Events.Last(e => e.Status == TurnStatus.UsageLimited).Sequence),
                AlphaHoldReason.UsageLimited);
        }
        using var reopened = await bench.OpenAsync();
        Check(await Codex(reopened) is { Held: false, Availability: NativeSeatAvailability.Ready }, "the release of a usage limit survives a restart");
    }

    // The owner stopped the turn that met the limit, so only the seat's own record has it.
    static async Task SeatLimitAsync()
    {
        using var bench = new AttendedBench();
        using var host = await bench.OpenAsync();
        var limited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bench.Client.Turn = async ct =>
        {
            limited.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return TurnStatus.UsageLimited;
        };
        var draft = await Create(host, await SingleAsync(host, bench.Fixture, await Codex(host)));
        await Command(host, draft, AlphaRoomCommand.Start);
        var step = host.StepAsync(Owner, draft.Room.RoomId, default);
        await limited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Check(await Codex(host) is { Held: false, ReleasableHold: null }, "a running turn is not a hold");
        await Command(host, await host.GetAsync(Owner, draft.Room.RoomId, default), AlphaRoomCommand.Cancel);
        await step.WaitAsync(TimeSpan.FromSeconds(10));
        var room = await host.GetAsync(Owner, draft.Room.RoomId, default);
        Check(room.State.State == PeerRoomState.Cancelled && !room.Events.Any(e => e.Status == TurnStatus.UsageLimited) && bench.Record().Held &&
            await Codex(host) is { Held: true, ReleasableHold: { Reason: AlphaHoldReason.UsageLimited, Sequence: 0 } only } && only.RoomId == Guid.Empty,
            "a limit that only the seat's record has is offered without a room");
        bench.Client.Turn = null;
        await ReleaseAsync(host, bench, "a limit in the seat's record only", (Guid.Empty, 0), AlphaHoldReason.UsageLimited);
    }

    // Poe enables a reviewer when it first opens with it, if it is ready then. Otherwise that waits for a later start.
    static async Task FirstOpenedNotReadyAsync()
    {
        using var bench = new AttendedBench { Enrolled = false };
        using (var first = await bench.OpenAsync())
            Check(await Codex(first) is { Availability: NativeSeatAvailability.Denied, Held: false }, "a reviewer whose enrollment cannot be verified at the first start is not ready");
        bench.Enrolled = true;
        using var host = await bench.OpenAsync();
        Check(await Codex(host) is { Availability: NativeSeatAvailability.Ready, Revision: 2 }, "that reviewer is enabled at the next start");
        await bench.ReviewAsync(host, "that reviewer then completes a review");
    }

    // The click is the time of the reset, and a reset comes after its limit. With a clock set back before the limit the window
    // therefore offers nothing that the host would refuse, and says why. In the seat's record only, or in the store too.
    static async Task UsageClockAsync(bool inSeat)
    {
        using var bench = new AttendedBench();
        (Guid Room, long Event) hold = default;
        string limit = inSeat ? "a limit in the seat's record only" : "a usage limit";
        if (inSeat)
        {
            var (record, launch) = (SeatUsageHoldFile.Open(bench.Fixture.DirectoryPath, bench.Fixture.Codex.HoldKey), Guid.NewGuid());
            record.TryBegin(Guid.NewGuid(), launch);
            record.End(launch, usageLimited: true);
        }
        else
        {
            bench.Client.Turn = _ => Task.FromResult(TurnStatus.UsageLimited);
            using var first = await bench.OpenAsync();
            var room = await bench.TurnAsync(first);
            hold = (room.Room.RoomId, room.Events.Last(e => e.Status == TurnStatus.UsageLimited).Sequence);
            bench.Client.Turn = null;
        }
        using (var early = await bench.OpenAsync(new EarlierClock()))
        {
            Check(await Codex(early) is { Held: true, Availability: NativeSeatAvailability.UsageHeld, ReleasableHold: null, Diagnostic: AlphaHoldRecovery.ClockBehind },
                limit + ": a clock set back before it gets no offer, and the reason is the clock");
            await Refused(() => early.ReleaseHoldAsync(Owner, bench.Agent, hold.Room, hold.Event, AlphaHoldReason.UsageLimited, default),
                inSeat ? ErrorCode.InvalidState : ErrorCode.Denied, limit + ": a release dated before it is refused");
            Check(bench.Record().Held, limit + ": the refused release leaves the seat held");
        }
        using var host = await bench.OpenAsync();
        await ReleaseAsync(host, bench, limit + ", with the clock right again", hold, AlphaHoldReason.UsageLimited);
    }

    // #176 owner decision of 1 January 2027: a lost turn holds the reviewer until Poe itself has confirmed that the client is no
    // longer running and the owner then releases it. The turn stays Unknown and is never sent again.
    static async Task UnknownHoldAsync()
    {
        using var bench = new AttendedBench();
        var client = bench.Client;
        client.Turn = _ => Task.FromResult(TurnStatus.Unknown);
        (Guid Room, long Event) hold;
        async Task Stays(DesktopRoundtable host, string name)
        {
            Check(await Codex(host) is { Held: true, Availability: NativeSeatAvailability.Unknown, ReleasableHold: null, Diagnostic: AlphaHoldRecovery.ClientUnconfirmed },
                name + " is not offered for release");
            await Refused(() => host.ReleaseHoldAsync(Owner, bench.Agent, hold.Room, hold.Event, AlphaHoldReason.Unknown, default), ErrorCode.InvalidState,
                name + " cannot be released");
            Check(bench.Record().Pending.Count == 1, name + " keeps its launch in the seat's record");
        }
        using (var host = await bench.OpenAsync())
        {
            var room = await bench.TurnAsync(host);
            hold = (room.Room.RoomId, room.Events.Last(e => e.Status == TurnStatus.Unknown).Sequence);
            await Stays(host, "a turn lost in this run");
            client.Running.Remove(client.Last);
            await Stays(host, "a turn lost in this run, with its client gone,");
            client.Running.Add(client.Last);
        }
        client.Turn = null;
        using (var host = await bench.OpenAsync())
        {
            await Stays(host, "a lost turn whose client still runs after Poe is reopened");
            client.Running.Remove(client.Last);
            await ReleaseAsync(host, bench, "a lost turn", hold, AlphaHoldReason.Unknown);
            var stopped = await host.GetAsync(Owner, hold.Room, default);
            Check(stopped.State.State == PeerRoomState.Cancelled && stopped.Events.Single(e => e.Sequence == hold.Event).Status == TurnStatus.Unknown && client.Turns == 3,
                "a lost turn stays unknown after the release and is not sent again");
        }
        using var reopened = await bench.OpenAsync();
        Check(await Codex(reopened) is { Held: false, Availability: NativeSeatAvailability.Ready }, "the release of a lost turn survives a restart");
    }

    // The seat could not save the end of a turn, so its record still has the launch. Poe is then reopened, and the launch ends with
    // the hold that the turn left, or by itself if the turn left none.
    static async Task LeftoverLaunchAsync(TurnStatus stop, AlphaHoldReason reason)
    {
        using var bench = new AttendedBench();
        var client = bench.Client;
        FileStream? taken = null;
        client.SignedOut = stop == TurnStatus.AuthRequired;
        if (client.SignedOut) client.DuringProbe = () => taken = bench.TakeRecord();
        client.Turn = _ => { taken = bench.TakeRecord(); return Task.FromResult(stop); };
        (Guid Room, long Event) hold;
        using (var host = await bench.OpenAsync())
        {
            AlphaRoomSnapshot room;
            try { room = await bench.TurnAsync(host); }
            finally { taken?.Dispose(); }
            hold = stop == TurnStatus.Success ? default : (room.Room.RoomId, room.Events.Last(e => e.Status == stop).Sequence);
            Check(bench.Record() is { Held: false, Pending.Count: 1 } && await Codex(host) is { Held: true, ReleasableHold: null },
                $"a launch left by {stop}: the reviewer stays held until Poe is reopened");
        }
        (client.SignedOut, client.DuringProbe, client.Turn) = (false, null, null);
        using var reopened = await bench.OpenAsync();
        client.Running.Add(client.Last);
        Check(await Codex(reopened) is { Held: true, ReleasableHold: null, Diagnostic: AlphaHoldRecovery.ClientUnconfirmed },
            $"a launch left by {stop}: nothing is offered for release while its client still runs");
        await Refused(() => reopened.ReleaseHoldAsync(Owner, bench.Agent, hold.Room, hold.Event, reason, default), ErrorCode.InvalidState,
            $"a launch left by {stop}: nothing is released while its client still runs");
        client.Running.Remove(client.Last);
        await ReleaseAsync(reopened, bench, $"a launch left by {stop}", hold, reason);
    }

    // A seat without a hold record of its own: nothing could clear the seat, so a usage limit and an unknown result stay held.
    static async Task OtherHoldsStayAsync(TurnStatus status, NativeSeatAvailability shown)
    {
        using var fixture = new Fixture();
        AlphaRoomSnapshot room;
        using (var host = await fixture.OpenAsync())
        {
            var draft = await Create(host, await SingleAsync(host, fixture, (await host.AgentsAsync(Owner, default))[0]));
            await Command(host, draft, AlphaRoomCommand.Start);
            fixture.Claude.Run = (_, _) => Task.FromResult(new TurnResult(status, null, null, null, []));
            await host.StepAsync(Owner, draft.Room.RoomId, default);
            room = await host.GetAsync(Owner, draft.Room.RoomId, default);
        }
        using var reopened = await fixture.OpenAsync();
        var settled = room.Events.Last(e => e.Status == status).Sequence;
        await Refused(() => reopened.ReleaseHoldAsync(Owner, fixture.Claude.AgentId, room.Room.RoomId, settled, AlphaHoldReason.AuthRequired, default),
            ErrorCode.Denied, $"confirming a sign-in does not release a hold for {status}");
        await Refused(() => reopened.ReleaseHoldAsync(Owner, fixture.Claude.AgentId, room.Room.RoomId, settled, Enum.Parse<AlphaHoldReason>($"{status}"), default),
            ErrorCode.Denied, $"a hold for {status} is not released without the seat's own record");
        var held = (await reopened.AgentsAsync(Owner, default))[0];
        Check(held.Held && held.Availability == shown && held.ReleasableHold is null, $"a hold for {status} is not offered for release");
    }

    // Here both reviewers have a hold record of their own, so only the account of the hold keeps one from releasing the other's.
    static async Task OtherReviewerAsync()
    {
        using var fixture = new Fixture();
        foreach (var seat in new[] { fixture.Claude, fixture.Codex }) SeatUsageHoldFile.Initialize(fixture.DirectoryPath, seat.HoldKey);
        Task<DesktopRoundtable> Open() => fixture.OpenAsync([fixture.Claude.Enrollment with { HoldDirectory = fixture.DirectoryPath },
            fixture.Codex.Enrollment with { HoldDirectory = fixture.DirectoryPath }]);
        AlphaRoomSnapshot room;
        using (var host = await Open())
        {
            var draft = await Create(host, await SingleAsync(host, fixture, (await host.AgentsAsync(Owner, default))[0]));
            await Command(host, draft, AlphaRoomCommand.Start);
            fixture.Claude.Run = (_, _) => Task.FromResult(new TurnResult(TurnStatus.AuthRequired, null, null, null, []));
            await host.StepAsync(Owner, draft.Room.RoomId, default);
            room = await host.GetAsync(Owner, draft.Room.RoomId, default);
        }
        using var reopened = await Open();
        Task Release(Seat seat) => reopened.ReleaseHoldAsync(Owner, seat.AgentId, room.Room.RoomId,
            room.Events.Last(e => e.Status == TurnStatus.AuthRequired).Sequence, AlphaHoldReason.AuthRequired, default);
        await Refused(() => Release(fixture.Codex), ErrorCode.Denied, "a ready reviewer's release does not reach another reviewer's hold");
        Check((await reopened.AgentsAsync(Owner, default))[0] is { Held: true, ReleasableHold: not null }, "the refused release leaves the other reviewer held");
        await Release(fixture.Claude);
        Check((await reopened.AgentsAsync(Owner, default)).All(s => !s.Held), "the held reviewer's own release succeeds");
    }
}
