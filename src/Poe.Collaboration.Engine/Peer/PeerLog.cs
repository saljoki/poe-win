using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Collaboration.Engine.Peer;

public enum PeerEventKind { Opened, Enqueued, Suppressed, Claimed, Settled, Paused, Resumed, Cancelled, Stopped, Drafted, BriefEdited, Steered }

// One durable fact. Sequence is assigned by the log. A settlement and the work it creates are appended in one batch,
// so a crash leaves either the open claim (recovered as Unknown) or the whole settlement, never half of it.
public sealed record PeerEvent(long Sequence, PeerEventKind Kind, DateTimeOffset AtUtc, PeerRoom? Room = null, WorkItem? Item = null,
    Guid? ItemId = null, Guid? ClaimToken = null, TurnStatus? Status = null, string? Answer = null,
    ImmutableArray<string> Disagreements = default, string? Reason = null, string? Text = null);

public interface IPeerLog
{
    Task<ImmutableArray<PeerEvent>> ReadAsync(Guid roomId, CancellationToken cancellation);
    // Appends atomically when the log is at expectedVersion; otherwise throws ContractException(StaleVersion).
    Task<long> AppendAsync(Guid roomId, long expectedVersion, ImmutableArray<PeerEvent> events, CancellationToken cancellation);
}

public static class PeerReasons
{
    public const string Quiescent = "peer.quiescent", Budget = "peer.budget", Deadline = "peer.deadline", Operator = "peer.operator",
        TurnUnknown = "peer.turnUnknown", RecoveredUnknown = "engine.recoveredUnknown", PolicyDenied = "engine.policyDenied",
        InvalidOutcome = "engine.invalidOutcome", Sensitive = "reply.sensitive", ProviderFailure = "provider.failure", Interrupted = "engine.interrupted",
        RecipientInvalid = "recipient.invalid", Depth = "depth.exceeded", FanOut = "fanout.exceeded", BudgetExhausted = "budget.exhausted",
        DelegationLimit = "delegation.limit", DelegationCycle = "delegation.cycle", DelegationEscalation = "delegation.escalation",
        DelegationDenied = "delegation.denied", Duplicate = "duplicate", ContentSensitive = "content.sensitive",
        InterruptedLate = "peer.interruptedLate", LateSettlement = "peer.lateSettlement", ProviderDiagnostic = "provider.diagnostic",
        HostStopped = "peer.hostStopped", AuthRequired = "peer.authRequired", UsageLimited = "peer.usageLimited",
        DispatchDenied = "peer.dispatchDenied", TurnFailed = "peer.turnFailed", TimedOut = "peer.timedOut";
}

public enum PeerItemState { Queued, Claimed, Settled, Cancelled }

public sealed record PeerItemView(WorkItem Item, PeerItemState State, TurnStatus? Status, string? Answer, ImmutableArray<string> Disagreements,
    long EnqueuedAt, int Claims);

// The room's state, folded deterministically from its log. Two folds of the same events are equal.
public sealed class PeerState
{
    public PeerRoom Room { get; private set; }
    public PeerRoomState State { get; private set; } = PeerRoomState.Running;
    public string? StateReason { get; private set; }
    public long Version { get; private set; }
    public Guid? OpenClaim { get; private set; }
    public Guid? OpenToken { get; private set; }
    // Set when a pause or cancel was recorded while the current claim was open. Durable: it is folded from the log, so
    // the claim stays interrupted across a resume and across a restart.
    public bool OpenClaimInterrupted { get; private set; }
    public int Dispatched { get; private set; }
    readonly Dictionary<Guid, PeerItemView> items = [];
    readonly List<Guid> order = [];
    readonly List<(Guid? Parent, string Reason, PeerIntent? Intent)> suppressed = [];
    readonly List<string> operatorNotes = [];
    readonly HashSet<string> keys = new(StringComparer.Ordinal);

    public ImmutableArray<string> OperatorNotes => [.. operatorNotes];
    public IReadOnlyList<PeerItemView> Items => [.. order.Select(id => items[id])];
    public IReadOnlyList<string> SuppressionReasons => [.. suppressed.Select(s => s.Reason)];
    public int Enqueued => order.Count;
    public int Delegations => order.Count(id => items[id].Item.Kind == PeerWorkKind.Delegation);
    public PeerItemView this[Guid id] => items[id];
    internal bool HasKey(string key) => keys.Contains(key);

    PeerState(PeerRoom room) => Room = room;

    public static PeerState Fold(ImmutableArray<PeerEvent> events)
    {
        if (events.IsDefaultOrEmpty || events[0] is not { Kind: PeerEventKind.Opened or PeerEventKind.Drafted, Room: { } room })
            throw new ContractException(ErrorCode.NotFound);
        var state = new PeerState(room);
        long expected = 0;
        foreach (var e in events)
        {
            if (e.Sequence != ++expected) throw new ContractException(ErrorCode.Unavailable);
            state.Apply(e);
        }
        return state;
    }

    internal static string Key(WorkItem item) =>
        string.Join('|', item.Kind, item.From, item.To, item.Visibility, string.Join(',', item.Capabilities), item.Content);

    void Apply(PeerEvent e)
    {
        Version = e.Sequence;
        switch (e.Kind)
        {
            case PeerEventKind.Drafted:
                if (e.Sequence != 1) throw new ContractException(ErrorCode.Unavailable);
                State = PeerRoomState.Draft;
                break;
            case PeerEventKind.Opened:
                if (e.Sequence != 1 && State != PeerRoomState.Draft) throw new ContractException(ErrorCode.Unavailable);
                Room = e.Room ?? throw new ContractException(ErrorCode.Unavailable);
                State = PeerRoomState.Running;
                break;
            case PeerEventKind.BriefEdited:
                if (State != PeerRoomState.Draft || e.Text is null) throw new ContractException(ErrorCode.Unavailable);
                Room = Room with { Brief = e.Text };
                break;
            case PeerEventKind.Steered:
                operatorNotes.Add(e.Text ?? throw new ContractException(ErrorCode.Unavailable));
                break;
            case PeerEventKind.Enqueued:
                var item = e.Item ?? throw new ContractException(ErrorCode.Unavailable);
                if (!items.TryAdd(item.ItemId, new(item, PeerItemState.Queued, null, null, [], e.Sequence, 0)))
                    throw new ContractException(ErrorCode.Unavailable);
                order.Add(item.ItemId);
                keys.Add(Key(item));
                break;
            case PeerEventKind.Suppressed:
                suppressed.Add((e.ItemId, e.Reason ?? "", null));
                break;
            case PeerEventKind.Claimed:
                var claimed = Get(e.ItemId);
                if (OpenClaim.HasValue || claimed.State != PeerItemState.Queued) throw new ContractException(ErrorCode.Unavailable);
                items[claimed.Item.ItemId] = claimed with { State = PeerItemState.Claimed, Claims = claimed.Claims + 1 };
                OpenClaim = claimed.Item.ItemId; OpenToken = e.ClaimToken; OpenClaimInterrupted = false; Dispatched++;
                break;
            case PeerEventKind.Settled:
                var settled = Get(e.ItemId);
                if (OpenClaim != settled.Item.ItemId || OpenToken != e.ClaimToken) throw new ContractException(ErrorCode.Unavailable);
                OpenClaim = null; OpenToken = null; OpenClaimInterrupted = false;
                // A confirmed-stopped claim goes back to the queue; it never produced an answer.
                items[settled.Item.ItemId] = e.Reason == PeerReasons.Interrupted
                    ? settled with { State = PeerItemState.Queued }
                    : settled with { State = PeerItemState.Settled, Status = e.Status, Answer = e.Answer, Disagreements = e.Disagreements.IsDefault ? [] : e.Disagreements };
                break;
            case PeerEventKind.Paused: State = PeerRoomState.Paused; StateReason = e.Reason; OpenClaimInterrupted |= OpenClaim.HasValue; break;
            case PeerEventKind.Resumed: State = PeerRoomState.Running; StateReason = null; break;
            case PeerEventKind.Cancelled:
            case PeerEventKind.Stopped:
                State = e.Kind == PeerEventKind.Cancelled ? PeerRoomState.Cancelled : PeerRoomState.Completed;
                StateReason = e.Reason;
                OpenClaimInterrupted |= OpenClaim.HasValue;
                foreach (var id in order)
                    if (items[id].State == PeerItemState.Queued) items[id] = items[id] with { State = PeerItemState.Cancelled };
                break;
        }
    }

    PeerItemView Get(Guid? id) => id is { } key && items.TryGetValue(key, out var view) ? view : throw new ContractException(ErrorCode.Unavailable);

    // True while any first assessment is still outstanding. Until then nobody sees anyone else's answer.
    public bool AssessmentPhase => order.Any(id => items[id] is { Item.Kind: PeerWorkKind.Assessment, State: PeerItemState.Queued or PeerItemState.Claimed });

    public static bool Visible(WorkItem item, Guid viewer) =>
        item.Visibility == PeerVisibility.Room || item.Audience.Contains(viewer);

    // Notes the viewer may read: settled successful work in visibility order, newest last, bounded. Only a seat is a viewer.
    public ImmutableArray<PeerNote> Notes(Guid viewer, int max = 64) => Room.Seats.Contains(viewer) ? NotesFor(viewer, max) : throw new ContractException(ErrorCode.Denied);

    ImmutableArray<PeerNote> NotesFor(Guid viewer, int max) =>
        [.. order.Select(id => items[id]).Where(v => v is { State: PeerItemState.Settled, Status: TurnStatus.Success } && Visible(v.Item, viewer))
            .TakeLast(max)
            .Select(v => new PeerNote(v.Item.ItemId, v.Item.Kind, v.Item.From, v.Item.To, v.Item.Visibility, v.Item.Content, v.Answer!, v.Disagreements))];

    // Disagreements still on record when the room stops, as the viewer may see them. Dissent is never summarised away.
    public ImmutableArray<(Guid Agent, string Disagreement)> Unresolved(Guid viewer) =>
        [.. Notes(viewer, int.MaxValue).SelectMany(n => n.Disagreements.Select(d => (n.To, d)))];
}
