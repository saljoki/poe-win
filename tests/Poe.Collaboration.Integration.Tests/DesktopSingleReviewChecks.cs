using System.Collections.Immutable;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using Poe.Runtime.Windows.Collaboration;
using PoeWin;

internal static partial class DesktopRoundtableChecks
{
    static async Task SingleReviewerAsync()
    {
        await SingleJourneyAsync();
        await SingleConsentAsync();
        await SingleRosterAsync();
        await SingleBoundaryAsync();
        await SingleApprovalAsync();
        await SingleCancelAsync();
        await SingleUsageHoldAsync();
        await SingleCrashAsync();
        PairDigestUnchanged();
    }

    // Only one client is enrolled, as when Codex stays blocked on the owner's account.
    static async Task SingleJourneyAsync()
    {
        using var fixture = new Fixture();
        Guid roomId;
        using (var host = await fixture.OpenAsync([fixture.Claude.Enrollment]))
        {
            var reviewed = await fixture.PreviewAsync(host);
            roomId = reviewed.RoomId;
            Check(fixture.Turns.Count == 0 && reviewed is { Seats.Length: 1, RoundCount: 2, TurnCount: 2, MaxAttempts: 5,
                PeerSharing: "single-reviewer" } && reviewed.Snapshot.Context == Patch, "single preview states its own limits without a launch");
            await Command(host, await Create(host, reviewed), AlphaRoomCommand.Start);
            Check(await host.StepAsync(Owner, roomId, default), "the single assessment runs");
            var running = await host.GetAsync(Owner, roomId, default);
            var paused = await Command(host, running, AlphaRoomCommand.Pause);
            await Command(host, paused, AlphaRoomCommand.Steer, "Check the boundary value.");
        }

        using (var reopened = await fixture.OpenAsync([fixture.Claude.Enrollment]))
        {
            var paused = await reopened.GetAsync(Owner, roomId, default);
            await Command(reopened, paused, AlphaRoomCommand.Resume);
            while (await reopened.StepAsync(Owner, roomId, default)) { }
            var result = await reopened.GetAsync(Owner, roomId, default);
            Check(result.State.State == PeerRoomState.Completed && fixture.Turns.Select(t => t.Purpose)
                .SequenceEqual([TurnPurpose.InitialAssessment, TurnPurpose.Synthesis]) && fixture.Turns.All(t => t.AgentId == fixture.Claude.AgentId),
                "a single review takes two turns across a restart and replays nothing");
            var assessment = result.State.Items.Single(i => i.Item.Kind == PeerWorkKind.Assessment);
            var last = fixture.Turns[1].Context.Messages;
            Check(fixture.Turns.All(t => t.Context.Messages.Count(m => m.Content == Patch) == 1) &&
                fixture.Turns[0].Context.Messages.All(m => m.SenderKind == SenderKind.Operator) &&
                last.Single(m => m.SenderKind == SenderKind.Agent) is { Content: Finding } own && own.SenderId == fixture.Claude.AgentId &&
                own.MessageId == assessment.Item.ItemId && last.Any(m => m.Content == "Check the boundary value.") &&
                last[^1].SenderKind == SenderKind.System && last[^1].ReplyTo == assessment.Item.ItemId &&
                last[^1].Content.StartsWith("Check every finding in your assessment", StringComparison.Ordinal),
                "the final turn gets the snapshot, its own assessment, the follow-up and the instruction to check it");
        }

        using var history = await fixture.OpenAsync(enrollments: []);
        var saved = await history.GetAsync(Owner, roomId, default);
        Check(saved.State.Items.Single(i => i.Item.Kind == PeerWorkKind.Synthesis).Answer == "Synthesis: " + Finding &&
            !await history.StepAsync(Owner, roomId, default) && fixture.Turns.Count == 2, "a single review reopens without a client");
    }

    // The consent digest is not a signature, so the host also refuses a review whose shape does not fit its reviewers.
    static async Task SingleConsentAsync()
    {
        using var fixture = new Fixture();
        using var host = await fixture.OpenAsync();
        var pair = await fixture.PreviewAsync(host);
        var agents = await host.AgentsAsync(Owner, default);
        var single = await SingleAsync(host, fixture, agents[0]);
        foreach (var (name, changed) in new (string, DesktopReview)[]
        {
            ("a pair reduced to one reviewer", pair with { Seats = [pair.Seats[0]] }),
            ("a single review widened to two", single with { Seats = pair.Seats }),
            ("a single review with more turns", single with { TurnCount = 5 }),
            ("a single review with more rounds", single with { RoundCount = 3 }),
            ("a single review with more attempts", single with { MaxAttempts = 8 }),
            ("a single review with the pair's sharing", single with { PeerSharing = pair.PeerSharing })
        })
            await Refused(() => Create(host, changed), ErrorCode.Denied, name + " is refused even with a matching digest");
        await Refused(() => Create(host, single with { Seats = [] }), ErrorCode.InvalidInput, "a review needs a reviewer");
        await Refused(() => host.CreateAsync(Owner, single, pair.ConsentDigest, default), ErrorCode.Denied,
            "approval of two reviewers does not cover one");
        await Refused(() => host.PreviewAsync(Owner, Guid.NewGuid(), "Review", "Check it.", fixture.Snapshot.Source, [], 10, default),
            ErrorCode.InvalidInput, "an empty selection has no preview");
        var twice = (new Participant(agents[0].AgentId, "Claude"), agents[0].Revision);
        await Refused(() => host.PreviewAsync(Owner, Guid.NewGuid(), "Review", "Check it.", fixture.Snapshot.Source, [twice, twice], 10, default),
            ErrorCode.InvalidInput, "one reviewer cannot fill both places");
        Check(fixture.Turns.Count == 0 && (await host.ListAsync(Owner, default)).IsEmpty, "refused shapes leave no room and no launch");
    }

    static async Task SingleRosterAsync()
    {
        using var fixture = new Fixture();
        using var host = await fixture.OpenAsync();
        fixture.Codex.Availability = NativeSeatAvailability.UsageHeld;
        var agents = await host.AgentsAsync(Owner, default);
        await Refused(() => SingleAsync(host, fixture, agents[1]), ErrorCode.Denied, "a held reviewer cannot take a single review");
        var draft = await Create(host, await SingleAsync(host, fixture, agents[0]));
        await Command(host, draft, AlphaRoomCommand.Start);
        while (await host.StepAsync(Owner, draft.Room.RoomId, default)) { }
        Check((await host.GetAsync(Owner, draft.Room.RoomId, default)).State.State == PeerRoomState.Completed &&
            fixture.Turns.Count == 2 && fixture.Turns.All(t => t.AgentId == fixture.Claude.AgentId),
            "an unselected held reviewer neither blocks a single review nor receives it");
    }

    static async Task SingleBoundaryAsync()
    {
        using var fixture = new Fixture();
        using var host = await fixture.OpenAsync([fixture.Claude.Enrollment]);
        var draft = await Create(host, await fixture.PreviewAsync(host));
        var roomId = draft.Room.RoomId;
        await Command(host, draft, AlphaRoomCommand.Start);
        await host.StepAsync(Owner, roomId, default);
        fixture.Snapshot = fixture.Snapshot with { Context = Patch + "\nchanged after the assessment" };
        await host.StepAsync(Owner, roomId, default);
        var stopped = await host.GetAsync(Owner, roomId, default);
        Check(fixture.Turns.Count == 1 && stopped.State.State == PeerRoomState.Paused && stopped.State.OpenClaim is null,
            "a changed snapshot pauses a single review before its final turn");
        fixture.Snapshot = fixture.Snapshot with { Context = Patch };
        fixture.Claude.Run = (_, _) => Task.FromResult(new TurnResult(TurnStatus.Unknown, null, null, "runtime.cleanup_unverified", []));
        await Command(host, stopped, AlphaRoomCommand.Resume);
        await host.StepAsync(Owner, roomId, default);
        var unknown = await host.GetAsync(Owner, roomId, default);
        await Refused(() => Command(host, unknown, AlphaRoomCommand.Resume), ErrorCode.Denied, "an uncertain final turn cannot be replayed");
        Check(!await host.StepAsync(Owner, roomId, default) && fixture.Turns.Count == 2 &&
            unknown.State.Items.Any(i => i.Item.Kind == PeerWorkKind.Assessment && i.Answer == Finding), "the earlier assessment is kept");

        using var failed = new Fixture();
        using var second = await failed.OpenAsync([failed.Claude.Enrollment]);
        failed.Claude.Run = (_, _) => Task.FromResult(new TurnResult(TurnStatus.Failed, null, null, "provider.failed", []));
        draft = await Create(second, await failed.PreviewAsync(second));
        await Command(second, draft, AlphaRoomCommand.Start);
        while (await second.StepAsync(Owner, draft.Room.RoomId, default)) { }
        Check(failed.Turns.Count == 1 && (await second.GetAsync(Owner, draft.Room.RoomId, default)).State is
            { State: PeerRoomState.Paused, StateReason: PeerReasons.TurnFailed }, "a failed assessment pauses the review and is never followed by a final review");
    }

    // Both clients are enrolled in these cases, so any fallback or peer dispatch would reach Codex.
    static async Task SingleApprovalAsync()
    {
        using var fixture = new Fixture();
        bool claudeCurrent = true, codexCurrent = true;
        using var host = await fixture.OpenAsync([fixture.Claude.Enrollment with { VerifyEnrollment = () => claudeCurrent },
            fixture.Codex.Enrollment with { VerifyEnrollment = () => codexCurrent }]);
        var draft = await Create(host, await SingleAsync(host, fixture, (await host.AgentsAsync(Owner, default))[0]));
        await Command(host, draft, AlphaRoomCommand.Start);
        fixture.Claude.Run = async (request, ct) =>
        {
            (codexCurrent, fixture.Codex.Availability) = (false, NativeSeatAvailability.UsageHeld);
            Check(await host.ApproveTurnAsync(Owner, request, ct), "a single approval does not depend on the unselected reviewer");
            Check(!await host.ApproveTurnAsync(Owner, request with { AgentId = fixture.Codex.AgentId }, ct),
                "a single approval cannot be moved to the unselected reviewer");
            claudeCurrent = false;
            Check(!await host.ApproveTurnAsync(Owner, request, ct), "a single approval ends when the reviewer's enrollment changes");
            return new(TurnStatus.Denied, null, null, AttendedSeats.ApprovalStaleCode, []);
        };
        await host.StepAsync(Owner, draft.Room.RoomId, default);
        var room = await host.GetAsync(Owner, draft.Room.RoomId, default);
        Check(room.State.State == PeerRoomState.Paused && !room.State.Items.Any(i => i.State == PeerItemState.Settled) &&
            fixture.Turns.Count == 1, "a refused single approval pauses without a fallback");
    }

    static async Task SingleCancelAsync()
    {
        foreach (var outcome in new[] { TurnStatus.Cancelled, TurnStatus.Unknown })
        {
            using var fixture = new Fixture();
            using var host = await fixture.OpenAsync();
            var draft = await Create(host, await SingleAsync(host, fixture, (await host.AgentsAsync(Owner, default))[0]));
            var roomId = draft.Room.RoomId;
            await Command(host, draft, AlphaRoomCommand.Start);
            await host.StepAsync(Owner, roomId, default);
            var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Claude.Run = async (_, ct) =>
            {
                launched.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return new(outcome, null, null, null, []);
            };
            var step = host.StepAsync(Owner, roomId, default);
            await launched.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Command(host, await host.GetAsync(Owner, roomId, default), AlphaRoomCommand.Cancel);
            await step.WaitAsync(TimeSpan.FromSeconds(10));
            var stopped = await host.GetAsync(Owner, roomId, default);
            Check(stopped.State.State == PeerRoomState.Cancelled && !await host.StepAsync(Owner, roomId, default) &&
                stopped.State.Items.Single(i => i.Item.Kind == PeerWorkKind.Synthesis).Status == outcome &&
                fixture.Turns.Count == 2 && fixture.Turns.All(t => t.AgentId == fixture.Claude.AgentId),
                $"cancelling the final turn settles it once as {outcome} and sends nothing else");
        }
    }

    static async Task SingleUsageHoldAsync()
    {
        using var fixture = new Fixture();
        Guid roomId;
        using (var host = await fixture.OpenAsync())
        {
            var draft = await Create(host, await SingleAsync(host, fixture, (await host.AgentsAsync(Owner, default))[0]));
            roomId = draft.Room.RoomId;
            await Command(host, draft, AlphaRoomCommand.Start);
            fixture.Claude.Run = (_, _) => Task.FromResult(new TurnResult(TurnStatus.UsageLimited, null, null, null, []));
            await host.StepAsync(Owner, roomId, default);
            var held = await host.GetAsync(Owner, roomId, default);
            await Refused(() => Command(host, held, AlphaRoomCommand.Resume), ErrorCode.Denied, "a usage limit cannot be resumed");
            Check(!await host.StepAsync(Owner, roomId, default) && fixture.Turns.Count == 1,
                "a usage limit stops a single review without trying the other reviewer");
        }
        fixture.Claude.Run = null;
        using var reopened = await fixture.OpenAsync();
        await Command(reopened, await reopened.GetAsync(Owner, roomId, default), AlphaRoomCommand.Cancel);
        var agents = await reopened.AgentsAsync(Owner, default);
        await Refused(() => SingleAsync(reopened, fixture, agents[0]), ErrorCode.Denied, "the usage hold outlives cancel and restart");
        Check(agents[0].Held && !agents[1].Held && (await SingleAsync(reopened, fixture, agents[1])).Seats.Length == 1 &&
            fixture.Turns.Count == 1, "the other reviewer needs its own approval");
    }

    static async Task SingleCrashAsync()
    {
        using var fixture = new Fixture();
        Guid roomId;
        using (var host = await fixture.OpenAsync())
        {
            var draft = await Create(host, await SingleAsync(host, fixture, (await host.AgentsAsync(Owner, default))[0]));
            roomId = draft.Room.RoomId;
            await Command(host, draft, AlphaRoomCommand.Start);
            await host.StepAsync(Owner, roomId, default);
            fixture.Claude.Run = (_, _) => throw new OutOfMemoryException("offline simulated process exit before settlement");
            try
            {
                await host.StepAsync(Owner, roomId, default);
                throw new InvalidOperationException("Expected the fixture to leave an open durable claim.");
            }
            catch (OutOfMemoryException) { }
        }
        fixture.Claude.Run = null;
        using var reopened = await fixture.OpenAsync();
        var room = await reopened.GetAsync(Owner, roomId, default);
        await Refused(() => Command(reopened, room, AlphaRoomCommand.Resume), ErrorCode.Denied, "an orphaned final turn cannot be replayed");
        Check(room.State.State == PeerRoomState.Paused && room.State.OpenClaim is null &&
            room.State.Items.Single(i => i.Item.Kind == PeerWorkKind.Synthesis).Status == TurnStatus.Unknown &&
            room.State.Items.Single(i => i.Item.Kind == PeerWorkKind.Assessment).Answer == Finding &&
            (await reopened.AgentsAsync(Owner, default))[0].Held && !await reopened.StepAsync(Owner, roomId, default) && fixture.Turns.Count == 2,
            "a crash in the final turn is Unknown after restart, keeps the assessment and holds the reviewer");
    }

    // Saved two-reviewer reviews store this digest. Any change to the record or its limits would lock them.
    static void PairDigestUnchanged()
    {
        var review = new DesktopReview(new("5d2f9c1e-0b77-4c53-9a6e-3f1f0b6a7d10"), OwnerId, "Review limit change", "Check the tracked change.",
            new(new("/fixture/checkout", DesktopSnapshotKind.TrackedWorkingTree, "Focus"), FirstHash, Patch),
            [new(new(new("c95930c5-fd83-4440-bc11-11225816d433"), "Claude"), 2, new("717384df-e80f-4883-83a4-9649a16fc15c"), "fixture-model",
                "attended.claude", NativeSeatProvider.Claude, new("0a7c2f7e-1d53-4a0e-8b6b-52a6f0c6e001"), FirstHash),
             new(new(new("c95930c5-fd83-4440-bc11-11225816d435"), "Codex"), 2, new("717384df-e80f-4883-83a4-9649a16fc15e"), "fixture-model",
                "attended.codex", NativeSeatProvider.Codex, new("0a7c2f7e-1d53-4a0e-8b6b-52a6f0c6e002"), SecondHash)],
            10, 2, 5, DesktopReview.TurnSeconds, 65536, 8, "room-only-after-independent-assessments");
        var plan = DesktopReviewPlan.For(2);
        Check(review.ConsentDigest == "cc3e52d6af678e3f35e6d235503637cc5844f27325e49137a0554a6f9e80816a" && (plan.Rounds, plan.Turns, plan.Attempts, plan.Sharing, plan.Mode) ==
            (review.RoundCount, review.TurnCount, review.MaxAttempts, review.PeerSharing, "roundtable"),
            "two-reviewer consent keeps its earlier digest and limits");
    }

    static Task<DesktopReview> SingleAsync(DesktopRoundtable host, Fixture fixture, DesktopSeatView seat) =>
        host.PreviewAsync(Owner, Guid.NewGuid(), "Review limit change", "Check the tracked change.", fixture.Snapshot.Source,
            [(new Participant(seat.AgentId, seat.Provider.ToString()), seat.Revision)], 10, default);
}
