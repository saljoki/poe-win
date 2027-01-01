using System.Collections.Immutable;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using Poe.Runtime.Windows.Collaboration;
using PoeWin;

internal static partial class DesktopRoundtableChecks
{
    const string Patch = "diff --git a/limit.cs b/limit.cs\n@@ -1 +1 @@\n-return x < 16;\n+return x <= 16;";
    const string Finding = "The comparison now accepts 16, the first invalid value.";
    static readonly string FirstHash = new('a', 64);
    static readonly string SecondHash = new('b', 64);
    static readonly Guid OwnerId = new("b231903c-b193-4774-b76e-d1f30881f404");
    static readonly Caller Owner = new(OwnerId);

    internal static async Task RunAsync()
    {
        await JourneyAsync();
        await RefusalsAsync();
        await DispatchBoundaryAsync();
        await AttendedApprovalAsync();
        await AttendedRecoveryAsync();
        await SignInHoldAsync();
        await UsageHoldAsync();
        await SeatLimitAsync();
        await FirstOpenedNotReadyAsync();
        await UsageClockAsync(inSeat: false);
        await UsageClockAsync(inSeat: true);
        await UnknownHoldAsync();
        await LeftoverLaunchAsync(TurnStatus.UsageLimited, AlphaHoldReason.UsageLimited);
        await LeftoverLaunchAsync(TurnStatus.AuthRequired, AlphaHoldReason.AuthRequired);
        await LeftoverLaunchAsync(TurnStatus.Success, AlphaHoldReason.Unknown);
        await OtherHoldsStayAsync(TurnStatus.UsageLimited, NativeSeatAvailability.UsageHeld);
        await OtherHoldsStayAsync(TurnStatus.Unknown, NativeSeatAvailability.Unknown);
        await OtherReviewerAsync();
        await SensitiveReplyAsync();
        await InterruptedAsync(TurnStatus.Cancelled);
        await InterruptedAsync(TurnStatus.Unknown);
        await EarlyTimerAsync(roomEnds: false);
        await EarlyTimerAsync(roomEnds: true);
        await SeatTimerAsync();
        await PauseInFlightAsync();
        await RecoveredClaimAsync();
        await SingleReviewerAsync();
    }

    static async Task JourneyAsync()
    {
        using var fixture = new Fixture();
        Guid roomId;
        using (var host = await fixture.OpenAsync())
        {
            var reviewed = await fixture.PreviewAsync(host);
            roomId = reviewed.RoomId;
            Check(fixture.Turns.Count == 0 && reviewed.Snapshot.Context == Patch, "preview shows the exact source without a launch");
            await Refused(() => host.CreateAsync(Owner, reviewed with { Brief = "Changed brief" }, reviewed.ConsentDigest, default),
                ErrorCode.Denied, "brief changes invalidate consent");
            await Refused(() => host.CreateAsync(Owner, reviewed with { PeerSharing = "all" }, reviewed.ConsentDigest, default),
                ErrorCode.Denied, "peer sharing is immutable");
            await Refused(() => host.CreateAsync(Owner, reviewed with { Seats = reviewed.Seats.Reverse().ToImmutableArray() },
                reviewed.ConsentDigest, default), ErrorCode.Denied, "recipient order is bound to consent");
            await Refused(() => host.GetAsync(new(Guid.NewGuid()), roomId, default), ErrorCode.Unauthorized, "history requires the local operator");

            var draft = await Create(host, reviewed);
            var repeated = await Create(host, reviewed);
            Check(repeated.State.Version == draft.State.Version, "create is idempotent");
            await Refused(() => Command(host, draft, AlphaRoomCommand.EditBrief, "Updated brief"), ErrorCode.Denied,
                "the approved brief cannot be edited in place");
            var startKey = Guid.NewGuid();
            var running = await Command(host, draft, AlphaRoomCommand.Start, key: startKey);
            var duplicate = await Command(host, draft, AlphaRoomCommand.Start, key: startKey);
            Check(duplicate.State.Version == running.State.Version && fixture.Turns.Count == 0,
                "replayed Start creates no extra claims or launches");
            Check(await host.StepAsync(Owner, roomId, default), "the first independent assessment runs");
            running = await host.GetAsync(Owner, roomId, default);
            var paused = await Command(host, running, AlphaRoomCommand.Pause);
            Check(!await host.StepAsync(Owner, roomId, default), "paused desktop room dispatches nothing");
            var steered = await Command(host, paused, AlphaRoomCommand.Steer, "Check the boundary value.");
            await Command(host, steered, AlphaRoomCommand.Resume);

            while (await host.StepAsync(Owner, roomId, default)) { }
            var result = await host.GetAsync(Owner, roomId, default);
            var types = fixture.Turns.Select(t => t.Purpose);
            Check(types.SequenceEqual([TurnPurpose.InitialAssessment, TurnPurpose.InitialAssessment,
                TurnPurpose.PeerReply, TurnPurpose.PeerReply, TurnPurpose.Synthesis]), "two independent assessments precede peer replies and synthesis");
            Check(fixture.Turns.All(t => t.Context.Messages.Count(m => m.Content == Patch) == 1 &&
                t.AllowedCapabilities is [Capability.StructuredResponse]), "every seat sees the exact reviewed patch in a text-only turn");
            Check(fixture.Turns.Take(2).All(t => t.Context.Messages.All(m => m.SenderKind != SenderKind.Agent)),
                "assessments send no other provider's answer");
            Check(fixture.Turns.Skip(2).Take(2).All(t => t.Context.Messages.Any(m => m.MessageId == t.Context.Messages[^1].ReplyTo &&
                m.SenderKind == SenderKind.Agent && m.SenderId != t.AgentId)), "each reply addresses the other seat's assessment");
            Check(result.State.State == PeerRoomState.Completed && result.State.Items.Any(i => i.Item.Kind == PeerWorkKind.Synthesis &&
                i.Answer == "Synthesis: " + Finding), "synthesis is recorded");
            Check(fixture.Turns[1].Context.Messages.Any(m => m.Content == "Check the boundary value."), "a follow-up reaches the next turn");
        }

        using var reopened = await fixture.OpenAsync(enrollments: []);
        var history = await reopened.GetAsync(Owner, roomId, default);
        Check(history.State.Items.Any(i => i.Item.To == fixture.Claude.AgentId && i.Answer == Finding &&
            i.Disagreements.SequenceEqual(["The expected behavior at 16 needs confirmation."])), "restart retains the attributed finding and disagreement without seats");
        Check(!await reopened.StepAsync(Owner, roomId, default) && fixture.Turns.Count == 5, "completed room is never dispatched again");
    }

    static async Task RefusalsAsync()
    {
        using var fixture = new Fixture();
        using var host = await fixture.OpenAsync();
        var reviewed = await fixture.PreviewAsync(host);
        fixture.Snapshot = fixture.Snapshot with { Fingerprint = SecondHash };
        await Refused(() => Create(host, reviewed), ErrorCode.StaleVersion, "changed Git identity invalidates a reviewed patch");
        fixture.Snapshot = fixture.Snapshot with { Fingerprint = FirstHash };
        var draft = await Create(host, reviewed);
        fixture.Snapshot = fixture.Snapshot with { Context = Patch + "\nnew tracked edit" };
        await Refused(() => Command(host, draft, AlphaRoomCommand.Start), ErrorCode.StaleVersion,
            "the host checks exact snapshot text again before Start");
        fixture.Snapshot = fixture.Snapshot with { Context = string.Concat(Enumerable.Repeat("\\", 9000)) };
        await Refused(() => fixture.PreviewAsync(host), ErrorCode.TooLarge, "encoded message ceiling applies during preview");
        fixture.Snapshot = fixture.Snapshot with { Context = "credential ghp_" + new string('a', 30) };
        await Refused(() => fixture.PreviewAsync(host), ErrorCode.Denied, "credential-like snapshot text cannot be approved");
        fixture.Snapshot = fixture.Snapshot with { Context = Patch };
        fixture.Claude.Availability = NativeSeatAvailability.AuthRequired;
        await Refused(() => Command(host, draft, AlphaRoomCommand.Start), ErrorCode.Denied, "missing sign-in blocks Start");
        fixture.Claude.Availability = NativeSeatAvailability.Ready;
        await Command(host, draft, AlphaRoomCommand.Start);
        fixture.Codex.Availability = NativeSeatAvailability.UsageHeld;
        await host.StepAsync(Owner, draft.Room.RoomId, default);
        var held = await host.GetAsync(Owner, draft.Room.RoomId, default);
        Check(fixture.Turns.Count == 0 && held.State.Items.Any(i => i.Status == TurnStatus.Denied),
            "a new quota hold blocks even the first launch after Start");
    }

    static async Task DispatchBoundaryAsync()
    {
        using var fixture = new Fixture();
        var enrollment = fixture.Claude.Enrollment;
        var legacy = enrollment with { Approved = enrollment.Approved with { ExecutionProfile = "native.claude" } };
        await Refused(async () => { using var unexpected = await fixture.OpenAsync([legacy, fixture.Codex.Enrollment]); },
            ErrorCode.Denied, "the desktop cannot silently reuse an isolated worker profile");
        using var host = await fixture.OpenAsync();
        var draft = await Create(host, await fixture.PreviewAsync(host));
        await Command(host, draft, AlphaRoomCommand.Start);
        await host.StepAsync(Owner, draft.Room.RoomId, default);
        fixture.Snapshot = fixture.Snapshot with { Context = Patch + "\nchanged after the first turn" };
        await host.StepAsync(Owner, draft.Room.RoomId, default);
        var stopped = await host.GetAsync(Owner, draft.Room.RoomId, default);
        Check(fixture.Turns.Count == 1 && stopped.State.State == PeerRoomState.Paused &&
            stopped.State.OpenClaim is null && stopped.Events[^1].Reason == PeerReasons.Interrupted,
            "a modified snapshot pauses the unlaunched second reviewer even when the fingerprint is unchanged");
        await Refused(() => Command(host, stopped, AlphaRoomCommand.Resume), ErrorCode.StaleVersion,
            "resume still requires the approved snapshot");
        await host.StepAsync(Owner, draft.Room.RoomId, default);
        Check(fixture.Turns.Count == 1, "no automatic dispatch while the selection is stale");
        fixture.Snapshot = fixture.Snapshot with { Context = Patch };
        await Command(host, stopped, AlphaRoomCommand.Resume);
        await host.StepAsync(Owner, draft.Room.RoomId, default);
        var resumed = await host.GetAsync(Owner, draft.Room.RoomId, default);
        Check(fixture.Turns.Count == 2 && resumed.State.Items.Count(i => i.Status == TurnStatus.Success) == 2 &&
            resumed.Events.Last(e => e.Kind == PeerEventKind.Claimed).ItemId == stopped.Events[^1].ItemId,
            "restore and explicit resume run the same blocked item once without replaying the first answer");
    }

    static async Task AttendedApprovalAsync()
    {
        foreach (string change in new[] { "none", "snapshot", "recipient enrollment", "recipient hold" })
        {
            using var fixture = new Fixture();
            bool recipientCurrent = true;
            var codex = fixture.Codex.Enrollment with { VerifyEnrollment = () => recipientCurrent };
            using var host = await fixture.OpenAsync([fixture.Claude.Enrollment, codex]);
            var draft = await Create(host, await fixture.PreviewAsync(host));
            await Command(host, draft, AlphaRoomCommand.Start);
            TurnRequest? attempted = null;
            int modelCalls = 0;
            fixture.Claude.Run = async (request, ct) =>
            {
                attempted = request;
                Check(!await host.ApproveTurnAsync(new(Guid.NewGuid()), request, ct), "approval requires the desktop owner");
                Check(!await host.ApproveTurnAsync(Owner, request with { Role = "Another role" }, ct),
                    "approval refuses a changed request for the same claim");
                Check(await host.ApproveTurnAsync(Owner, request, ct), "the exact in-flight request may start the sign-in probe");

                if (change == "snapshot") fixture.Snapshot = fixture.Snapshot with { Context = Patch + "\nnew edit during sign-in" };
                if (change == "recipient enrollment") recipientCurrent = false;
                if (change == "recipient hold") fixture.Codex.Availability = NativeSeatAvailability.UsageHeld;
                bool approved = await host.ApproveTurnAsync(Owner, request, ct);
                Check(approved == (change == "none"), "the second approval checks " + change);
                if (!approved) return new(TurnStatus.Denied, null, null, AttendedSeats.ApprovalStaleCode, []);
                modelCalls++;
                return new(TurnStatus.Success, Finding, null, null, []);
            };

            await host.StepAsync(Owner, draft.Room.RoomId, default);
            Check(attempted is not null && !await host.ApproveTurnAsync(Owner, attempted, default),
                "finished claims cannot authorize further processes");
            var room = await host.GetAsync(Owner, draft.Room.RoomId, default);
            Check(modelCalls == (change == "none" ? 1 : 0) &&
                (change == "none" ? room.State.Items.Any(i => i.Status == TurnStatus.Success)
                    : room.State.State == PeerRoomState.Paused && room.Events[^1].Reason == PeerReasons.Interrupted &&
                        !room.State.Items.Any(i => i.State == PeerItemState.Settled)),
                "only both successful approvals permit a model turn");
        }
    }

    static async Task SensitiveReplyAsync()
    {
        using var fixture = new Fixture();
        using var host = await fixture.OpenAsync();
        var draft = await Create(host, await fixture.PreviewAsync(host));
        await Command(host, draft, AlphaRoomCommand.Start);
        string credential = "ghp_" + new string('x', 30);
        fixture.Claude.Run = (_, _) => Task.FromResult(new TurnResult(TurnStatus.Success, credential, null, null, []));
        await host.StepAsync(Owner, draft.Room.RoomId, default);
        var room = await host.GetAsync(Owner, draft.Room.RoomId, default);
        Check(room.State.Items.Any(i => i.Status == TurnStatus.Failed) &&
            room.Events.All(e => e.Answer is null) && fixture.Turns.Count == 1,
            "a credential-like provider response stays out of retained history and peer turns");
        Check(room.State is { State: PeerRoomState.Paused, StateReason: PeerReasons.TurnFailed } && room.Events[^2].Reason == PeerReasons.Sensitive &&
            !await host.StepAsync(Owner, draft.Room.RoomId, default) && fixture.Turns.Count == 1,
            "a review whose turn failed is paused and does not go on to the next reviewer");
        await Refused(() => Command(host, room, AlphaRoomCommand.Resume), ErrorCode.Denied, "a review whose turn failed cannot be resumed");
    }

    // A native seat has a timer of its own for the turn's limit, and it reports that time-out without a code.
    static async Task SeatTimerAsync()
    {
        using var fixture = new Fixture();
        using var host = await fixture.OpenAsync();
        var draft = await Create(host, await fixture.PreviewAsync(host));
        await Command(host, draft, AlphaRoomCommand.Start);
        fixture.Claude.Run = (_, _) => Task.FromResult(new TurnResult(TurnStatus.TimedOut, null, null, null, []));
        await host.StepAsync(Owner, draft.Room.RoomId, default);
        var room = await host.GetAsync(Owner, draft.Room.RoomId, default);
        var end = room.Events.Last(e => e.Kind == PeerEventKind.Settled);
        Check(end is { Status: TurnStatus.TimedOut, Reason: "turn.timed_out" } && room.State is { State: PeerRoomState.Paused, StateReason: PeerReasons.TimedOut },
            $"desktop a time-out from the seat's own timer has the same code and pauses the review ({end.Status}, {end.Reason}, {room.State.State}, {room.State.StateReason})");
    }

    // As in the Alpha host: a timer can fire a little before the clock reaches its time.
    static async Task EarlyTimerAsync(bool roomEnds)
    {
        using var fixture = new Fixture();
        var clock = new AlphaHostNativeChecks.NativeTurnClock();
        using var host = await DesktopRoundtable.OpenAsync(fixture.DirectoryPath, Owner, [fixture.Claude.Enrollment, fixture.Codex.Enrollment],
            (_, _) => Task.FromResult(fixture.Snapshot), default, clock);
        var draft = await Create(host, await fixture.PreviewAsync(host));
        var running = await Command(host, draft, AlphaRoomCommand.Start);
        // Less time is left in the room than a turn may take.
        if (roomEnds) clock.Advance(running.Room.Budget.DeadlineUtc - clock.GetUtcNow() - TimeSpan.FromSeconds(30));
        var entered = new TaskCompletionSource<TurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Claude.Run = async (request, ct) =>
        {
            entered.SetResult(request);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); } catch (OperationCanceledException) { }
            return new(TurnStatus.Cancelled, null, null, "runtime.cancelled", []);
        };
        var step = host.StepAsync(Owner, draft.Room.RoomId, default);
        var turn = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await clock.FireEarlyAsync(turn.DeadlineUtc, step);
        await step.WaitAsync(TimeSpan.FromSeconds(10));
        await host.StepAsync(Owner, draft.Room.RoomId, default);
        var room = await host.GetAsync(Owner, draft.Room.RoomId, default);
        var settled = room.Events.Single(e => e.Kind == PeerEventKind.Settled);
        Check((turn.DeadlineUtc == running.Room.Budget.DeadlineUtc) == roomEnds && settled.Status == TurnStatus.TimedOut && fixture.Turns.Count == 1 && (roomEnds
            ? room.State is { State: PeerRoomState.Completed, StateReason: PeerReasons.Deadline }
            : settled.Reason == "turn.timed_out" && room.State is { State: PeerRoomState.Paused, StateReason: PeerReasons.TimedOut }),
            $"a timer just before the {(roomEnds ? "review's deadline ends the review there" : "turn's own limit is a time-out and pauses the review")} ({settled.Status}, {settled.Reason}, {room.State.State}, {room.State.StateReason})");
    }

    static async Task InterruptedAsync(TurnStatus outcome)
    {
        using var fixture = new Fixture();
        using var host = await fixture.OpenAsync();
        var draft = await Create(host, await fixture.PreviewAsync(host));
        var running = await Command(host, draft, AlphaRoomCommand.Start);
        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Claude.Run = async (_, ct) =>
        {
            launched.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return new(outcome, null, null, null, []);
        };
        var step = host.StepAsync(Owner, running.Room.RoomId, default);
        await launched.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Check(!await host.StepAsync(Owner, running.Room.RoomId, default), "a competing scheduler cannot launch a second turn");
        var claimed = await host.GetAsync(Owner, running.Room.RoomId, default);
        await Command(host, claimed, AlphaRoomCommand.Cancel);
        await step.WaitAsync(TimeSpan.FromSeconds(10));
        var stopped = await host.GetAsync(Owner, running.Room.RoomId, default);
        Check(stopped.State.State == PeerRoomState.Cancelled && stopped.State.Items.Any(i => i.Status == outcome) &&
            fixture.Turns.Count == 1, "cancel settles once and retains uncertainty when the seat reports Unknown");
    }

    static async Task PauseInFlightAsync()
    {
        using var fixture = new Fixture();
        using var host = await fixture.OpenAsync();
        var draft = await Create(host, await fixture.PreviewAsync(host));
        var running = await Command(host, draft, AlphaRoomCommand.Start);
        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Claude.Run = async (_, ct) =>
        {
            launched.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return new(TurnStatus.Cancelled, null, null, null, []);
        };
        var step = host.StepAsync(Owner, running.Room.RoomId, default);
        await launched.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var claimed = await host.GetAsync(Owner, running.Room.RoomId, default);
        await Command(host, claimed, AlphaRoomCommand.Pause);
        await step.WaitAsync(TimeSpan.FromSeconds(10));
        var paused = await host.GetAsync(Owner, running.Room.RoomId, default);
        fixture.Claude.Run = null;
        await Command(host, paused, AlphaRoomCommand.Resume);
        while (await host.StepAsync(Owner, running.Room.RoomId, default)) { }
        var finished = await host.GetAsync(Owner, running.Room.RoomId, default);
        Check(fixture.Turns.Count == 6 && fixture.Turns[0].TurnId == fixture.Turns[1].TurnId &&
            finished.State.Items.Any(i => i.Item.Kind == PeerWorkKind.Synthesis && i.Status == TurnStatus.Success),
            "a confirmed pause can resume the known-stopped turn and still reach synthesis within the approved attempts");
    }

    static async Task RecoveredClaimAsync()
    {
        using var fixture = new Fixture();
        Guid roomId;
        using (var host = await fixture.OpenAsync())
        {
            var draft = await Create(host, await fixture.PreviewAsync(host));
            roomId = draft.Room.RoomId;
            await Command(host, draft, AlphaRoomCommand.Start);
            fixture.Claude.Run = (_, _) => throw new OutOfMemoryException("offline simulated process exit before settlement");
            try
            {
                await host.StepAsync(Owner, roomId, default);
                throw new InvalidOperationException("Expected the fixture to leave an open durable claim.");
            }
            catch (OutOfMemoryException) { }
        }
        var reenrolled = new Seat(NativeSeatProvider.Claude, fixture.Turns);
        using var reopened = await fixture.OpenAsync([reenrolled.Enrollment, fixture.Codex.Enrollment]);
        var room = await reopened.GetAsync(Owner, roomId, default);
        Check(room.State.State == PeerRoomState.Paused && room.State.OpenClaim is null &&
            room.State.Items.Any(i => i.Status == TurnStatus.Unknown), "restart settles the orphaned claim as Unknown");
        await Refused(() => Command(reopened, room, AlphaRoomCommand.Resume), ErrorCode.Denied, "uncertain work cannot be replayed");
        var agents = await reopened.AgentsAsync(Owner, default);
        Check(agents.Single(s => s.AgentId == reenrolled.AgentId).Availability == NativeSeatAvailability.Unknown &&
            !await reopened.StepAsync(Owner, roomId, default) && fixture.Turns.Count == 1,
            "the provider and account stay quarantined across ID rotation and restart");
    }

    static Task<AlphaRoomSnapshot> Create(DesktopRoundtable host, DesktopReview reviewed) =>
        host.CreateAsync(Owner, reviewed, reviewed.ConsentDigest, default);

    static Task<AlphaRoomSnapshot> Command(DesktopRoundtable host, AlphaRoomSnapshot room, AlphaRoomCommand command,
        string? note = null, Guid? key = null) =>
        host.CommandAsync(Owner, room.Room.RoomId, room.State.Version, key ?? Guid.NewGuid(), command, note, default);

    static async Task Refused(Func<Task> operation, ErrorCode code, string name)
    {
        try { await operation(); }
        catch (ContractException error) when (error.Code == code) { Check(true, name); return; }
        throw new InvalidOperationException("FAIL " + name);
    }

    static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS desktop " + name);
    }

    sealed class Fixture : IDisposable
    {
        readonly string directory = Integration.PrivateDirectory();
        internal string DirectoryPath => directory;
        internal List<TurnRequest> Turns { get; } = [];
        internal DesktopSnapshot Snapshot { get; set; }
        internal Seat Claude { get; }
        internal Seat Codex { get; }

        internal Fixture()
        {
            Snapshot = new(new(Path.Combine(directory, "checkout"), DesktopSnapshotKind.TrackedWorkingTree), FirstHash, Patch);
            Claude = new(NativeSeatProvider.Claude, Turns);
            Codex = new(NativeSeatProvider.Codex, Turns);
        }

        internal Task<DesktopRoundtable> OpenAsync(IEnumerable<DesktopSeatEnrollment>? enrollments = null) =>
            DesktopRoundtable.OpenAsync(directory, Owner, enrollments ?? [Claude.Enrollment, Codex.Enrollment],
                (source, ct) => Task.FromResult(Snapshot), default);

        internal async Task<DesktopReview> PreviewAsync(DesktopRoundtable host)
        {
            var agents = await host.AgentsAsync(Owner, default);
            return await host.PreviewAsync(Owner, Guid.NewGuid(), "Review limit change", "Check the tracked change.",
                Snapshot.Source, [.. agents.Select(s => (new Participant(s.AgentId, s.Provider.ToString()), s.Revision))], 10, default);
        }

        public void Dispose() => Directory.Delete(directory, true);
    }

    sealed class Seat : INativeSeat
    {
        readonly List<TurnRequest> turns;
        public Guid AgentId { get; } = Guid.NewGuid();
        public NativeSeatProvider Provider { get; }
        public SeatHoldKey HoldKey { get; }
        internal DesktopSeatEnrollment Enrollment { get; }
        internal NativeSeatAvailability Availability { get; set; } = NativeSeatAvailability.Ready;
        internal Func<TurnRequest, CancellationToken, Task<TurnResult>>? Run { get; set; }

        internal Seat(NativeSeatProvider provider, List<TurnRequest> turns)
        {
            this.turns = turns;
            Provider = provider;
            HoldKey = SeatHoldKey.Create(provider, "S-1-5-21-100-200-300-1001");
            var pin = new AgentRegistration(AgentId, Guid.NewGuid(), "fixture-model", [Capability.StructuredResponse],
                "attended." + provider.ToString().ToLowerInvariant(), true, Entitlement.Permitted);
            Enrollment = new(this, pin, FirstHash);
        }

        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => Task.FromResult(Enrollment.Approved);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => throw new InvalidOperationException("Expect the native status seam.");
        public Task<NativeSeatStatus> StatusAsync(CancellationToken ct) => Task.FromResult(new NativeSeatStatus(AgentId, Provider, Availability, null));

        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            Check(request.AgentId == AgentId, "dispatch uses the pinned agent");
            request.Validate();
            turns.Add(request);
            if (Run is { } run) return run(request, ct);
            return Task.FromResult(request.Purpose switch
            {
                TurnPurpose.InitialAssessment when Provider == NativeSeatProvider.Claude =>
                    new(TurnStatus.Success, Finding, null, null, ["The expected behavior at 16 needs confirmation."]),
                TurnPurpose.Synthesis => new TurnResult(TurnStatus.Success, "Synthesis: " + Finding, null, null, []),
                _ => new TurnResult(TurnStatus.Success, "Review the inclusive comparison at the boundary.", null, null, [])
            });
        }
    }
}
