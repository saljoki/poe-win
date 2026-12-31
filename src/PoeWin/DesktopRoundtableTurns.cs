using System.Collections.Concurrent;
using System.Collections.Immutable;
using Poe.Collaboration.Engine.Modes;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Runtime.Windows.Collaboration;

namespace PoeWin;

internal sealed partial class DesktopRoundtable
{
    static readonly ImmutableArray<Capability> TurnCapabilities = [Capability.StructuredResponse];
    readonly ConcurrentDictionary<Guid, ActiveTurn> activeTurns = new();

    sealed record ActiveTurn(TurnRequest Request, PeerWork Work, string ConsentDigest);

    // Called by the attended seat before its sign-in probe and again before launch.
    internal async ValueTask<bool> ApproveTurnAsync(Caller caller, TurnRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (caller != owner || request is null || !activeTurns.TryGetValue(request.TurnId, out var active) ||
            !ReferenceEquals(active.Request, request) || request.DeadlineUtc <= clock.GetUtcNow())
            return false;
        try
        {
            var snapshot = await service.GetAsync(owner, request.RoomId, ct);
            if (!MatchesClaim(snapshot.State, active.Work)) return false;
            var review = Review(snapshot.Room);
            if (review.ConsentDigest != active.ConsentDigest) return false;

            await RequireCurrentSnapshotAsync(review, ct);
            await RequireRosterAsync(review, ct);

            var current = await service.GetAsync(owner, request.RoomId, ct);
            ct.ThrowIfCancellationRequested();
            return MatchesClaim(current.State, active.Work) && current.Room.HostBinding == snapshot.Room.HostBinding &&
                request.DeadlineUtc > clock.GetUtcNow() && activeTurns.TryGetValue(request.TurnId, out var stillActive) &&
                ReferenceEquals(stillActive, active);
        }
        catch (ContractException) { return false; }
    }

    static bool Single(AlphaRoomCreate room) => room.Participants.Length == 1;

    // Only for two reviewers: the v2 room contract starts at two seats.
    static RoomSpec Spec(AlphaRoomCreate room)
    {
        var plan = DesktopReviewPlan.For(room.Participants.Length);
        return new(room.RoomId, room.RoomId, room.Title, StrategyRef.Roundtable,
            [.. room.Participants.Select((p, i) => new Seat(p.AgentId, p.Role, room.Revisions[i]))],
            new(plan.Rounds, plan.Turns, DesktopReview.TurnSeconds, room.DeadlineMinutes * 60, RoomLimits.Pilot.ContextBytes),
            Classification.NonSensitive, DesktopReview.PolicyVersion, 0, []);
    }

    static void ValidateRoster(AlphaRoomCreate room)
    {
        if (!Single(room))
        {
            RoundtableSchedule.Strategy.ValidateRoom(Spec(room), requireNew: true);
            return;
        }
        new Seat(room.Participants[0].AgentId, room.Participants[0].Role, room.Revisions[0]).Validate();
    }

    // A single reviewer assesses the snapshot, then checks its own findings. The second turn is the final review.
    static Slot? NextSlot(AlphaRoomCreate room, PeerState state)
    {
        if (!Single(room)) return RoundtableSchedule.NextSlot(Spec(room), state);
        var reviewer = room.Participants[0];
        var settled = state.Items.Where(i => i.State == PeerItemState.Settled).ToArray();
        if (settled.Any(i => i.Status != TurnStatus.Success || i.Item.To != reviewer.AgentId)) return null;
        return settled switch
        {
            [] => new(reviewer.AgentId, 1, TurnPurpose.InitialAssessment, reviewer.Role),
            [{ Item.Kind: PeerWorkKind.Assessment }] => new(reviewer.AgentId, 2, TurnPurpose.Synthesis, reviewer.Role),
            _ => null
        };
    }

    static PeerSchedule? Schedule(AlphaRoomCreate room, PeerState state)
    {
        if (!Single(room)) return RoundtableSchedule.NextPeerWork(Spec(room), state);
        if (NextSlot(room, state) is not { Purpose: TurnPurpose.Synthesis } slot) return null;
        var assessment = state.Items.Single(i => i.Item.Kind == PeerWorkKind.Assessment).Item;
        return new(slot.AgentId, PeerWorkKind.Synthesis, Guid.Empty, assessment.ItemId,
            "Check every finding in your assessment against the snapshot. Withdraw any the snapshot does not support, " +
            "add anything you missed, answer any follow-up from the operator, then give the final review.");
    }

    static bool HasUnsuccessfulSettlement(PeerState state) =>
        state.Items.Any(i => i.State == PeerItemState.Settled && i.Status != TurnStatus.Success);

    IEnumerable<IPeerAgent> BindAgents(Caller caller, AlphaRoomCreate room)
    {
        RequireOwner(caller);
        return room.Participants.Select(p => new DesktopPeerSeat(this, p.AgentId));
    }

    // Only call before a model launch, and only for this claim. The coordinator owns
    // cancellation and requeue. A concurrent pause, cancel or deadline wins.
    async Task<PeerOutcome> PauseUnlaunchedAsync(PeerWork work, CancellationToken ct)
    {
        try
        {
            await service.CommandAsync(owner, work.RoomId, work.ClaimVersion, Guid.NewGuid(),
                AlphaRoomCommand.Pause, null, ct);
        }
        catch (ContractException e) when (e.Code == ErrorCode.StaleVersion) { }
        ct.ThrowIfCancellationRequested();
        return Stop(TurnStatus.Denied, "desktop.stale_selection");
    }

    async Task<PeerOutcome> RunAsync(Guid agentId, PeerWork work, CancellationToken ct)
    {
        TurnRequest request;
        SeatBinding seat;
        string consentDigest;
        try
        {
            var snapshot = await service.GetAsync(owner, work.RoomId, ct);
            if (!MatchesClaim(snapshot.State, work) || !seats.TryGetValue(agentId, out var binding) || work.Item.To != agentId)
                return Stop(TurnStatus.Denied, "desktop.claim_refused");
            seat = binding;
            var review = Review(snapshot.Room);
            consentDigest = review.ConsentDigest;
            var slot = NextSlot(snapshot.Room, snapshot.State);
            if (slot?.AgentId != agentId || RoundtableSchedule.Kind(slot.Purpose) != work.Item.Kind)
                return Stop(TurnStatus.Denied, "desktop.slot_refused");
            try { await RequireCurrentSnapshotAsync(review, ct); }
            catch (ContractException e) when (e.Code is ErrorCode.StaleVersion or ErrorCode.Unavailable)
            {
                return await PauseUnlaunchedAsync(work, ct);
            }
            await RequireRosterAsync(review, ct);
            var current = await service.GetAsync(owner, work.RoomId, ct);
            if (!MatchesClaim(current.State, work))
                return Stop(TurnStatus.Denied, "desktop.claim_refused");
            var now = clock.GetUtcNow();
            var deadline = now.AddSeconds(review.TurnTimeoutSeconds);
            if (deadline > work.DeadlineUtc) deadline = work.DeadlineUtc;
            if (deadline <= now) return Stop(TurnStatus.TimedOut, "turn.timed_out");
            request = new(review.RoomId, work.Item.ItemId, agentId, slot.Round, slot.Purpose, RoomMode.Roundtable,
                slot.Role, Context(review, snapshot, work, slot, now), deadline, TurnCapabilities);
            request.Validate();
        }
        catch (ContractException error)
        {
            return Stop(TurnStatus.Denied, error.Code == ErrorCode.StaleVersion ? "desktop.stale_selection" : "desktop.admission_refused");
        }
        ct.ThrowIfCancellationRequested();

        // Pass the seat the deadline and wait for its cleanup result. An unconfirmed exception must stay Unknown.
        var remaining = request.DeadlineUtc - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) return Stop(TurnStatus.TimedOut, "turn.timed_out");
        using var timeout = new CancellationTokenSource(remaining, clock);
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        if (!activeTurns.TryAdd(request.TurnId, new(request, work, consentDigest)))
            return Stop(TurnStatus.Denied, "desktop.claim_refused");
        TurnResult result;
        try { result = await seat.InvokeAsync(request, turn.Token); }
        finally { activeTurns.TryRemove(request.TurnId, out _); }
        if (result is null) return Stop(TurnStatus.Unknown, PeerReasons.ProviderDiagnostic);
        try { result.Validate(); }
        catch (ContractException) { return Stop(TurnStatus.Unknown, PeerReasons.ProviderDiagnostic); }
        if (result.Reply is not null) return Stop(TurnStatus.Denied, "desktop.provider_routing_refused");
        // The attended seat returns this exact denial only when a host approval failed
        // before launching the model. Never requeue billing, account or uncertain outcomes.
        if (result is { Status: TurnStatus.Denied, DiagnosticCode: AttendedSeats.ApprovalStaleCode })
            return await PauseUnlaunchedAsync(work, ct);
        if (result.Status == TurnStatus.Cancelled) ct.ThrowIfCancellationRequested();
        // The seat reports a stop as Cancelled. If only the timer asked for it, the turn ran out of time, even if the clock is not
        // quite there. The seat has a timer of its own for the same time, and which of the two fires first must not show.
        if (result is { Status: TurnStatus.TimedOut, DiagnosticCode: null } || result.Status == TurnStatus.Cancelled && timeout.IsCancellationRequested ||
            result.Status is TurnStatus.Success or TurnStatus.Cancelled && clock.GetUtcNow() >= request.DeadlineUtc)
            return Stop(TurnStatus.TimedOut, "turn.timed_out");
        return result.Status == TurnStatus.Success
            ? new(result.Status, result.Answer, result.Disagreements, [], result.DiagnosticCode)
            : Stop(result.Status, result.DiagnosticCode);
    }

    static bool MatchesClaim(PeerState state, PeerWork work) =>
        state.State == PeerRoomState.Running && state.Version == work.ClaimVersion &&
        state.OpenClaim == work.Item.ItemId && state.OpenToken == work.ClaimToken;

    static ContextSnapshot OutgoingBase(DesktopReview review, DateTimeOffset at) =>
        new([
            new(review.RoomId, review.RoomId, 1, SenderKind.Operator, review.OwnerId, [], MessageKind.Question,
                null, null, at, review.Brief, [], DesktopReview.PolicyVersion, Visibility.Room),
            new(Guid.NewGuid(), review.RoomId, 2, SenderKind.Operator, review.OwnerId, [], MessageKind.Evidence,
                null, null, at, review.Snapshot.Context, [], DesktopReview.PolicyVersion, Visibility.Room)
        ], false, null);

    static ContextSnapshot Context(DesktopReview review, AlphaRoomSnapshot snapshot, PeerWork work, Slot slot, DateTimeOffset now)
    {
        var required = OutgoingBase(review, snapshot.Events[0].AtUtc).Messages.ToList();
        var optional = new List<Message>();
        var visible = work.Context.Where(n => n.Visibility == PeerVisibility.Room).ToDictionary(n => n.ItemId);
        foreach (var e in snapshot.Events)
        {
            if (e.Sequence >= work.ClaimVersion) break;
            // Offset the event sequence to leave room for the two immutable operator inputs.
            if (e.Kind == PeerEventKind.Steered && e.Text is { } steer)
                optional.Add(new(Guid.NewGuid(), work.RoomId, e.Sequence + 2, SenderKind.Operator, review.OwnerId, [],
                    MessageKind.Question, null, null, e.AtUtc, steer, [], DesktopReview.PolicyVersion, Visibility.Room));
            else if (slot.Purpose != TurnPurpose.InitialAssessment &&
                e is { Kind: PeerEventKind.Settled, Status: TurnStatus.Success, ItemId: { } id } &&
                visible.TryGetValue(id, out var note))
            {
                var target = note.ItemId == work.Item.ParentId ||
                    (slot.Purpose == TurnPurpose.Synthesis && note.Kind == PeerWorkKind.Assessment) ? required : optional;
                var provider = review.Seats.Single(s => s.Participant.AgentId == note.To);
                target.Add(new(id, work.RoomId, e.Sequence + 2, SenderKind.Agent, note.To, [],
                    note.Kind == PeerWorkKind.Assessment ? MessageKind.Proposal : MessageKind.Review,
                    null, id, e.AtUtc, note.Answer, [], provider.ExecutionProfile, Visibility.Room));
            }
        }
        if (slot.Purpose != TurnPurpose.InitialAssessment)
            required.Add(new(work.Item.ItemId, work.RoomId, work.ClaimVersion + 2, SenderKind.System, Message.SystemSenderId,
                [], MessageKind.System, work.Item.ParentId, null, now, work.Item.Content, [],
                DesktopReview.PolicyVersion, Visibility.Room));

        for (bool truncated = false; ; truncated = true)
        {
            var context = new ContextSnapshot([.. required.Concat(optional).OrderBy(m => m.Sequence)], truncated,
                truncated ? "Older room context was omitted to meet the turn limit." : null);
            try { context.Validate(); return context; }
            catch (ContractException error) when (error.Code == ErrorCode.TooLarge && optional.Count > 0)
            { optional.RemoveAt(0); }
        }
    }

    static PeerOutcome Stop(TurnStatus status, string? diagnostic) => new(status, null, [], [], diagnostic);

    sealed class DesktopPeerSeat(DesktopRoundtable host, Guid agentId) : IPeerAgent
    {
        public Guid AgentId => agentId;
        public Task<PeerOutcome> RunAsync(PeerWork work, CancellationToken ct) => host.RunAsync(agentId, work, ct);
    }

    sealed class DesktopPolicy : IPeerPolicy
    {
        public ImmutableArray<string> Effective(Guid roomId, Guid agentId) => [];
        public bool AuthorizeDispatch(Guid roomId, Guid agentId, WorkItem item, ImmutableArray<string> effective) =>
            item.To == agentId && item.From == Guid.Empty && item.Kind is PeerWorkKind.Assessment or PeerWorkKind.Question or PeerWorkKind.Synthesis &&
            item.Visibility == PeerVisibility.Room && item.Audience.IsEmpty && item.Capabilities.IsEmpty && effective.IsEmpty;
        public bool AuthorizeDelegation(Guid roomId, Guid delegator, Guid delegatee, ImmutableArray<string> delegated) => false;
    }
}
