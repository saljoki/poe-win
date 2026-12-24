using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Poe.Contracts;

namespace Poe.Collaboration.Engine.Peer;

// C15 peer coordination: engine-local value types. Their C26 v2 counterparts (#107) are RoomSpec seats for PeerRoom,
// WorkRequest for PeerWork, WorkResult for PeerOutcome and Capabilities for the capability codes.
// The hosts' routes send their own views, not these types. The Rooms store does keep each PeerEvent, with its PeerRoom
// and WorkItem, as JSON, so changing those members changes stored history.

public enum PeerWorkKind { Assessment, Question, ReviewRequest, Delegation, Synthesis }
public enum PeerVisibility { Room, Recipients }
public enum PeerRoomState { Running, Paused, Cancelled, Completed, Draft }
public enum IntentKind { Ask, RequestReview, Delegate }

public sealed record PeerBudget(int MaxWorkItems, int MaxDepth, int MaxFanOut, int MaxDelegations, DateTimeOffset DeadlineUtc)
{
    public const int WorkItemCeiling = 128, DepthCeiling = 4, FanOutCeiling = 8, DelegationCeiling = 16;
    public void Validate() => PeerCheck.Require(MaxWorkItems is >= 1 and <= WorkItemCeiling && MaxDepth is >= 0 and <= DepthCeiling &&
        MaxFanOut is >= 1 and <= FanOutCeiling && MaxDelegations is >= 0 and <= DelegationCeiling && DeadlineUtc.Offset == TimeSpan.Zero);
}

public sealed record PeerRoom(Guid RoomId, ImmutableArray<Guid> Seats, string Brief, PeerBudget Budget)
{
    public const int MaxSeats = 8;
    public void Validate()
    {
        PeerCheck.Require(RoomId != Guid.Empty && !Seats.IsDefault && Seats.Length is >= 2 and <= MaxSeats &&
            Seats.All(s => s != Guid.Empty) && Seats.Distinct().Count() == Seats.Length);
        PeerCheck.Text(Brief, PeerCheck.MaxContent);
        PeerCheck.Required(Budget).Validate();
        // Every seat's first assessment must fit the work budget.
        PeerCheck.Require(Seats.Length <= Budget.MaxWorkItems);
    }
}

// One unit of dispatchable work. From is Guid.Empty for work the engine itself schedules (first assessments).
// Audience is empty for Room visibility; otherwise it names exactly who may read the request and its answer.
// Chain lists every agent on the causal path to this item, whatever the kinds in between, so a delegation cycle is
// refused even through an intervening question or review. Ceiling is the capability bound inherited from any delegation
// on that path (null when none): every descendant, of any kind, runs and delegates within it.
public sealed record WorkItem(Guid ItemId, PeerWorkKind Kind, Guid From, Guid To, Guid? ParentId, int Depth, PeerVisibility Visibility,
    ImmutableArray<Guid> Audience, string Content, ImmutableArray<string> Capabilities, ImmutableArray<Guid> Chain,
    ImmutableArray<string>? Ceiling = null);

// What an agent may ask for. It names no sender: the sender is always the agent whose claimed work produced it.
public sealed record PeerIntent(IntentKind Kind, ImmutableArray<Guid> To, string Content, bool Private = false, ImmutableArray<string> Capabilities = default);

public sealed record PeerOutcome(TurnStatus Status, string? Answer, ImmutableArray<string> Disagreements, ImmutableArray<PeerIntent> Intents, string? Diagnostic = null)
{
    public const int MaxIntents = 16, MaxDisagreements = 8;
    internal void Validate()
    {
        PeerCheck.Require(Enum.IsDefined(Status) && !Disagreements.IsDefault && !Intents.IsDefault &&
            Disagreements.Length <= MaxDisagreements && Intents.Length <= MaxIntents);
        foreach (var d in Disagreements) PeerCheck.Text(d, 512);
        if (Status == TurnStatus.Success) PeerCheck.Text(Answer, PeerCheck.MaxAnswer);
        else PeerCheck.Require(Answer is null && Intents.IsEmpty && Disagreements.IsEmpty);
        foreach (var candidate in Intents)
        {
            var intent = PeerCheck.Required(candidate);
            PeerCheck.Require( Enum.IsDefined(intent.Kind) && !intent.To.IsDefault && intent.To.Length is >= 1 and <= PeerRoom.MaxSeats);
            PeerCheck.Text(intent.Content, PeerCheck.MaxContent);
            if (!intent.Capabilities.IsDefault) foreach (var c in intent.Capabilities) PeerCheck.Capability(c);
            PeerCheck.Require(intent.Kind == IntentKind.Delegate ? intent.To.Length == 1 : intent.Capabilities.IsDefaultOrEmpty);
        }
    }
}

// A message an agent may see: a settled answer or a request it can read.
public sealed record PeerNote(Guid ItemId, PeerWorkKind Kind, Guid From, Guid To, PeerVisibility Visibility, string Request, string Answer,
    ImmutableArray<string> Disagreements);

// Everything a dispatched agent receives. It holds no handle to the coordinator, the log or another agent, so an agent
// can only answer; any further work goes back through the coordinator as an intent.
public sealed record PeerWork(Guid RoomId, WorkItem Item, string Brief, ImmutableArray<PeerNote> Context, DateTimeOffset DeadlineUtc,
    ImmutableArray<string> EffectiveCapabilities, Guid ClaimToken = default, long ClaimVersion = 0,
    ImmutableArray<string> OperatorNotes = default);

/// <summary>One seat's agent. The coordinator calls it only for work it has claimed, one call at a time per coordinator.</summary>
public interface IPeerAgent
{
    Guid AgentId { get; }

    /// <summary>Answer one claimed work item.</summary>
    /// <remarks>
    /// <para>Report the result as a <see cref="PeerOutcome"/>. Return <see cref="TurnStatus.Unknown"/> when the agent cannot
    /// tell whether its provider is still running or committed anything; that turn is kept as Unknown and pauses the room.</para>
    /// <para>To confirm a stop, let the <see cref="OperationCanceledException"/> that carries <paramref name="cancellation"/>
    /// itself escape once it is cancelled, for example via <c>cancellation.ThrowIfCancellationRequested()</c> or an API given
    /// this token. The coordinator recognises a stop by that token, not by timing. Only that confirmed stop returns the item
    /// to the queue (or records TimedOut when the deadline caused it).</para>
    /// <para>Any other exception, once the call has started, is an outcome of unknown effect, even if a stop or the deadline
    /// is pending when it escapes. That includes a <see cref="Poe.Contracts.ContractException"/> from the agent's own
    /// validation (for example a provider adapter refusing malformed launcher output), and an
    /// <see cref="OperationCanceledException"/> carrying any other token (the agent's own timeout, or a token it linked
    /// itself) or carrying this token before the coordinator cancelled it. The coordinator settles the claim once as
    /// Unknown with the fixed diagnostic <c>provider.diagnostic</c>, closes it, pauses a running room and never dispatches
    /// the item again. The exception is not rethrown, and its type and message are never stored or published. Recording a
    /// throw as Unknown rather than Failed is a C15 decision (see docs/collaboration/peer-coordination.md); Amendment 3 in
    /// docs/specs/rooms-contract-v1-amendments.md supplies only the diagnostic code. Only an
    /// <see cref="OutOfMemoryException"/> propagates; the claim it leaves is recovered as Unknown on the next step.</para>
    /// </remarks>
    Task<PeerOutcome> RunAsync(PeerWork work, CancellationToken cancellation);
}

// The C28 seam. Effective returns the agent's own live grants in this room; the engine never widens them.
public interface IPeerPolicy
{
    ImmutableArray<string> Effective(Guid roomId, Guid agentId);
    bool AuthorizeDispatch(Guid roomId, Guid agentId, WorkItem item, ImmutableArray<string> effective);
    bool AuthorizeDelegation(Guid roomId, Guid delegator, Guid delegatee, ImmutableArray<string> delegated);
}

internal static class PeerCheck
{
    internal const int MaxContent = 4096, MaxAnswer = 16384;
    static readonly Regex CapabilityShape = new(@"\A[a-z][a-z0-9-]*(\.[a-z][a-z0-9-]*)+\z", RegexOptions.CultureInvariant);
    internal static void Require(bool value) { if (!value) throw new ContractException(ErrorCode.InvalidInput); }
    internal static T Required<T>(T? value) where T : class => value ?? throw new ContractException(ErrorCode.InvalidInput);
    internal static void Text(string? value, int max) => Require(!string.IsNullOrWhiteSpace(value) && value.Length <= max);
    internal static void Capability(string? code) => Require(code is { Length: > 2 and <= 64 } && CapabilityShape.IsMatch(code));
    static readonly Regex DiagnosticShape = new(@"\A[a-z][a-zA-Z0-9_-]*(\.[a-zA-Z0-9_-]+)+\z", RegexOptions.CultureInvariant);
    internal static bool Diagnostic(string? code) => code is { Length: > 2 and <= 64 } && DiagnosticShape.IsMatch(code);
}
