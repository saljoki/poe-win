using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;
using PoeWin;

internal static partial class DesktopRoundtableChecks
{
    // #176 owner decision: a failed sign-in must not remove an account permanently. The real attended seat, its account
    // hold and the store run here; only the platform, catalogue and two process calls are stand-ins.
    static async Task SignInHoldAsync()
    {
        using var fixture = new Fixture();
        var pin = fixture.Codex.Enrollment.Approved;
        var key = fixture.Codex.HoldKey;
        SeatUsageHoldFile.Initialize(fixture.DirectoryPath, key);
        var client = new OfflineClient(key.AccountSid) { SignedOut = true };
        var enrolled = true;
        DesktopRoundtable? current = null;
        // A new seat for each host, as after closing and reopening Poe.
        async Task<DesktopRoundtable> Open(TimeProvider? clock = null)
        {
            var now = DateTimeOffset.UtcNow;
            var seat = AttendedSeats.ForCheck(new(NativeFamily.Codex, pin.AgentId, pin.ProviderId, pin.ModelId,
                @"C:\Programs\Stand-in\codex.exe", new(NativeFamily.Codex, "test", now.AddMinutes(-1), now.AddDays(1), true, ["chatgpt"])),
                key.AccountSid, SeatUsageHoldFile.Open(fixture.DirectoryPath, key),
                (request, ct) => current!.ApproveTurnAsync(Owner, request, ct), SecretScan.Matches,
                client, client, new(true, _ => "test", _ => [FirstHash], _ => null));
            return current = await DesktopRoundtable.OpenAsync(fixture.DirectoryPath, Owner,
                [fixture.Claude.Enrollment, new(seat, pin, SecondHash, () => enrolled, fixture.DirectoryPath)], (source, ct) => Task.FromResult(fixture.Snapshot), default, clock);
        }
        static async Task<DesktopSeatView> Codex(DesktopRoundtable host) =>
            (await host.AgentsAsync(Owner, default)).Single(s => s.Provider == NativeSeatProvider.Codex);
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
            enrolled = false;
            Check(await Codex(host) is { Held: true, ReleasableHold: null, Diagnostic: DesktopRoundtable.EnrollmentChanged },
                "a changed enrollment withdraws the offer and says why");
            await Refused(() => host.ReleaseHoldAsync(Owner, pin.AgentId, first.Room, first.Event, AlphaHoldReason.AuthRequired, default), ErrorCode.InvalidState,
                "a sign-in cannot be confirmed while the reviewer is not ready");
            enrolled = true;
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

    // The desktop releases a sign-in hold only. A usage limit and an unknown result keep the reviewer held.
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
