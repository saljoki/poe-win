using System.Collections.Immutable;
using Poe.Collaboration.Engine.Modes;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace PoeWin;

// C15 owns each claim, visible context and settlement. C18 supplies the slot order.
internal sealed class SyntheticTurns(RoomSpec spec, ICollaborationModeStrategy mode,
    SyntheticTurnAuthority authority, TimeProvider clock, Func<SyntheticToolTurn>? openTools = null,
    SyntheticConnector? connector = null, Action<int>? beforeConnectorRead = null) : IPeerPolicy
{
    // All that a synthesis turn may read: its brief through room_message, and one connector page.
    internal const int MaxToolCalls = 2;
    (Guid Attempt, TokenUsage? Usage)? measurement;

    internal Slot? NextSlot(PeerState state)
    {
        var settled = ImmutableArray<SettledSlot>.Empty;
        foreach (var item in state.Items.Where(i => i.State == PeerItemState.Settled))
        {
            var slot = mode.Next(spec, settled);
            if (item.Status != TurnStatus.Success || slot is null || slot.AgentId != item.Item.To ||
                !Matches(slot.Purpose, item.Item)) return null;
            settled = settled.Add(new(slot, TurnStatus.Success));
        }
        return mode.Next(spec, settled);
    }

    bool Matches(TurnPurpose purpose, WorkItem item) => purpose switch
    {
        TurnPurpose.InitialAssessment => item.Kind == PeerWorkKind.Assessment && item.From == Guid.Empty && item.Depth == 0,
        TurnPurpose.Synthesis => item.Kind == PeerWorkKind.ReviewRequest && item.From == spec.Seats[^1].AgentId &&
            item.To == spec.Seats[0].AgentId && item.ParentId.HasValue && item.Depth == 1 &&
            item.Content == SyntheticWorkspace.SynthesisRequest && item.Visibility == PeerVisibility.Room,
        _ => false
    };

    public ImmutableArray<string> Effective(Guid roomId, Guid agentId) =>
        roomId == spec.RoomId && spec.Seats.Any(s => s.AgentId == agentId) ? SyntheticTurnAuthority.Capabilities : [];

    public bool AuthorizeDispatch(Guid roomId, Guid agentId, WorkItem item, ImmutableArray<string> effective) =>
        roomId == spec.RoomId && agentId == item.To && effective.SequenceEqual(SyntheticTurnAuthority.Capabilities) &&
        (Matches(TurnPurpose.InitialAssessment, item) || Matches(TurnPurpose.Synthesis, item));

    public bool AuthorizeDelegation(Guid roomId, Guid delegator, Guid delegatee, ImmutableArray<string> delegated) => false;

    internal async Task<PeerOutcome> InvokeAsync(AgentRegistration pin, IProviderAdapter adapter, SyntheticPeerLog log,
        PeerWork work, Message brief, Action<PeerWork, Slot> beforeDispatch, CancellationToken cancellation)
    {
        var claim = log.State;
        var claimVersion = log.ClaimVersion;
        var slot = NextSlot(claim);
        if (work.RoomId != spec.RoomId || claim.OpenClaim != work.Item.ItemId || claim.OpenToken is not Guid attempt ||
            pin.AgentId != work.Item.To || slot?.AgentId != pin.AgentId || !Matches(slot.Purpose, work.Item))
            return Refusal(TurnStatus.Denied, "host.claim_refused");
        var now = clock.GetUtcNow();
        var deadline = now.AddSeconds(spec.Limits.TurnTimeoutSeconds);
        if (work.DeadlineUtc < deadline) deadline = work.DeadlineUtc;

        ImmutableArray<Message> context = [brief];
        if (slot.Purpose == TurnPurpose.Synthesis)
        {
            // C15 supplied Notes(planner). Synthesis is room-visible, so private notes cannot be promoted into it.
            var publicNotes = work.Context.Where(n => n.Kind == PeerWorkKind.Assessment && n.Visibility == PeerVisibility.Room).ToArray();
            if (!publicNotes.Select(n => n.To).SequenceEqual(spec.Seats.Select(s => s.AgentId)))
                return Refusal(TurnStatus.Denied, "host.assessments_incomplete");
            context = [brief, .. publicNotes.Select((n, i) => new Message(Guid.NewGuid(), spec.RoomId, i + 2,
                SenderKind.Agent, n.To, [], MessageKind.Proposal, null, n.ItemId, now, n.Answer, [], "fixture.synthetic", Visibility.Room))];
        }
        else if (!work.Context.IsEmpty) return Refusal(TurnStatus.Denied, "host.claim_refused");

        beforeDispatch(work, slot);
        cancellation.ThrowIfCancellationRequested();
        if (clock.GetUtcNow() >= deadline) return Refusal(TurnStatus.TimedOut, "turn.timed_out");
        try
        {
            await authority.ReserveAsync(pin.AgentId, work.Item.ItemId, attempt, claimVersion, () => log.State.Version, cancellation);
        }
        catch (ContractException) { return Refusal(TurnStatus.Denied, "host.admission_refused"); }

        var request = new TurnRequest(spec.RoomId, work.Item.ItemId, pin.AgentId, slot.Round, slot.Purpose, RoomMode.Roundtable,
            slot.Role, new(context, false, null), deadline, [Capability.StructuredResponse]);
        int toolCalls = 0;
        bool planner = slot.Purpose == TurnPurpose.Synthesis && pin.AgentId == spec.Seats[0].AgentId;
        if (openTools is not null && planner)
        {
            // Open durable storage and the listener only once the assessments and final seat admission have succeeded.
            string briefFromTool = await openTools().ReadBriefAsync(request, brief, claimVersion, () => log.State.Version, cancellation);
            toolCalls++;
            request = request with { Context = request.Context with { Messages = context.SetItem(0, brief with { Content = briefFromTool }) } };
        }
        if (connector is not null && planner)
        {
            beforeConnectorRead?.Invoke(toolCalls);
            var page = await connector.ReadAsync(request, toolCalls, claimVersion, () => log.State.Version, cancellation);
            request = request with { Context = request.Context with { Messages = request.Context.Messages.Add(page) } };
        }
        var result = await InvokeProviderAsync(adapter, request, clock, cancellation);
        if (result == null) return Refusal(TurnStatus.Unknown, PeerReasons.ProviderDiagnostic);
        try { result.Validate(); }
        catch (Exception error) when (error is not OutOfMemoryException) { return Refusal(TurnStatus.Unknown, PeerReasons.ProviderDiagnostic); }
        measurement = (attempt, result.Usage);
        if (result.Reply != null) return Refusal(TurnStatus.Unknown, PeerReasons.ProviderDiagnostic);
        if (result.Status != TurnStatus.Unknown && clock.GetUtcNow() >= deadline)
            return Refusal(TurnStatus.TimedOut, "turn.timed_out");
        var intents = result.Status == TurnStatus.Success && slot.Purpose == TurnPurpose.InitialAssessment &&
            pin.AgentId == spec.Seats[^1].AgentId
            ? ImmutableArray.Create(new PeerIntent(IntentKind.RequestReview, [spec.Seats[0].AgentId], SyntheticWorkspace.SynthesisRequest))
            : ImmutableArray<PeerIntent>.Empty;
        return new(result.Status, result.Answer, result.Disagreements, intents, result.DiagnosticCode);
    }

    static PeerOutcome Refusal(TurnStatus status, string code) => new(status, null, [], [], code);

    // Only the built-in adapter is mounted. Even an unresponsive fixture must not block host startup indefinitely.
    // A result already returned on stop still goes to C15 for settlement. Work unverified after grace stays Unknown.
    internal static async Task<TurnResult?> InvokeProviderAsync(IProviderAdapter adapter, TurnRequest request, TimeProvider clock,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var remaining = request.DeadlineUtc - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) return new(TurnStatus.TimedOut, null, null, "turn.timed_out", []);
        using var deadline = new CancellationTokenSource(remaining, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token);
        var token = linked.Token;
        const int queued = 0, invoked = 1, withdrawn = 2;
        int dispatch = queued;
        var task = Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (clock.GetUtcNow() >= request.DeadlineUtc)
                return Task.FromResult(new TurnResult(TurnStatus.TimedOut, null, null, "turn.timed_out", []));
            token.ThrowIfCancellationRequested();
            if (Interlocked.CompareExchange(ref dispatch, invoked, queued) != queued)
                throw new OperationCanceledException(token);
            return adapter.InvokeAsync(request, token);
        });
        try
        {
            try { return await task.WaitAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Withdraw an unstarted call atomically. Once invoked, require a known outcome or report Unknown.
                if (Interlocked.CompareExchange(ref dispatch, withdrawn, queued) == queued)
                    throw new OperationCanceledException(token);
                try { return await task.WaitAsync(TimeSpan.FromSeconds(1), clock); }
                catch (TimeoutException) when (!task.IsCompleted)
                {
                    _ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    return null;
                }
            }
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested && error.CancellationToken == token)
        {
            // C15 confirms host stops only from the token it passed the seat. An unrelated provider cancellation is Unknown.
            cancellation.ThrowIfCancellationRequested();
            return new(TurnStatus.TimedOut, null, null, "turn.timed_out", []);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }

    internal void Settle(PeerEvent settlement)
    {
        var attempt = settlement.ClaimToken ?? throw new ContractException(ErrorCode.InvalidState);
        authority.Settle(attempt, measurement?.Attempt == attempt ? measurement.Value.Usage : null);
        measurement = null;
    }
}

internal sealed class SyntheticPeerSeat(AgentRegistration pin, IProviderAdapter adapter, SyntheticTurns turns,
    SyntheticPeerLog log, Message brief, Action<PeerWork, Slot> beforeDispatch) : IPeerAgent
{
    public Guid AgentId => pin.AgentId;
    public Task<PeerOutcome> RunAsync(PeerWork work, CancellationToken cancellation) =>
        turns.InvokeAsync(pin, adapter, log, work, brief, beforeDispatch, cancellation);
}
