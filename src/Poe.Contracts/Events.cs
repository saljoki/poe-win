using System.Collections.Immutable;

namespace Poe.Contracts;

public enum EventKind { RoomCreated, StateChanged, MessagePosted, TurnClaimed, TurnCompleted, ActionDecided }

// Public turn projection contains only bounded diagnostics and measured usage.
public sealed record TurnSummary(Guid TurnId,Guid AgentId,int Round,TurnStatus? Status,string? DiagnosticCode,
    TokenUsage? Usage,ImmutableArray<string> Disagreements) : IContract
{
    public void Validate()
    {
        Check.Id(TurnId); Check.Id(AgentId); Check.Require(Round is >=1 and <=3 && (!Status.HasValue || Enum.IsDefined(Status.Value)));
        if (DiagnosticCode!=null) Check.Code(DiagnosticCode);
        Usage?.Validate(); Check.List(Disagreements,16); foreach (var item in Disagreements) Check.Text(item,1024);
    }
}

public sealed record RoomEvent(Guid RoomId,long Sequence,DateTimeOffset CreatedUtc,EventKind Kind,
    Message? Message,RoomState? State,TurnSummary? Turn,string? Reason) : ISequenced
{
    public void Validate()
    {
        Check.Id(RoomId); Check.Require(Sequence is >=1 and <=Wire.MaxExactInteger && Enum.IsDefined(Kind)); Check.Utc(CreatedUtc);
        Check.Require((Message!=null)==(Kind==EventKind.MessagePosted) && State.HasValue==(Kind is EventKind.RoomCreated or EventKind.StateChanged) &&
            (Turn!=null)==(Kind is EventKind.TurnClaimed or EventKind.TurnCompleted));
        if (State.HasValue)
        {
            Check.Require(RoomReasons.ResultingState(Reason)==State && (Kind==EventKind.RoomCreated)==(Reason==RoomReasons.Created));
        }
        else if (Reason!=null)
        {
            Check.Require(Kind==EventKind.ActionDecided);
            Check.Code(Reason);
        }
        if (Message!=null) { Message.Validate(); Check.Require(Message.RoomId==RoomId && Message.Sequence==Sequence); }
        if (Turn!=null) { Turn.Validate(); Check.Require(Turn.Status.HasValue==(Kind==EventKind.TurnCompleted)); }
    }
}

// Server-side append inputs. Store assigns sequence, time and new version inside
// the transaction. The room service resolves sender/provenance before appending.
public abstract record EventWrite;
public sealed record StateWrite(RoomState State,string Reason) : EventWrite, IContract
{
    public void Validate() => Check.Require(RoomReasons.ResultingState(Reason)==State && Reason!=RoomReasons.Created);
}
public sealed record MessageWrite(Guid MessageId,SenderKind SenderKind,Guid SenderId,ImmutableArray<Guid> RecipientIds,MessageKind Kind,
    Guid? ReplyTo,Guid? TurnId,string Content,ImmutableArray<ArtifactRef> Artifacts,string Provenance,Visibility Visibility) : EventWrite, IContract
{
    public void Validate()
    {
        Check.Id(MessageId); Check.Id(SenderId);
        Check.Require(Enum.IsDefined(SenderKind) && Enum.IsDefined(Kind) && Enum.IsDefined(Visibility));
        Check.Require((Kind==MessageKind.System)==(SenderKind==SenderKind.System));
        Check.Require((SenderKind==SenderKind.System)==(SenderId==Message.SystemSenderId));
        Check.Require(Kind!=MessageKind.Synthesis || SenderKind==SenderKind.Agent);
        Check.Ids(RecipientIds,2); Check.Require((Visibility==Visibility.Recipients)==(RecipientIds.Length>0));
        if (ReplyTo.HasValue) Check.Id(ReplyTo.Value);
        if (TurnId.HasValue) Check.Id(TurnId.Value);
        Check.MessageText(Content); Check.Code(Provenance);
        Check.List(Artifacts,16); foreach (var artifact in Artifacts) artifact.Validate();
    }
}

public enum ClaimDisposition { Acquired, InProgress, Completed, RecoveredUnknown }
public sealed record TurnClaim(ClaimDisposition Disposition,Room Room);

// Trusted service supplies the operation and digest of the original validated
// command. Derived events may contain new server-assigned IDs on a replay.
public sealed record MutationIdentity(Guid ActorId,Guid IdempotencyKey,string Operation,string RequestSha256);

public interface IRoomStore
{
    Task<Room> CreateAsync(Caller caller,CreateRoom input,Room proposedRoom,CancellationToken cancellation);
    Task<Inventory<Room>> ListAsync(Guid? afterId,int limit,CancellationToken cancellation);
    Task<Room> GetAsync(Guid roomId,CancellationToken cancellation);
    Task<Room> AppendAsync(Guid roomId,long expectedVersion,MutationIdentity mutation,ImmutableArray<EventWrite> events,CancellationToken cancellation);
    Task<Page<RoomEvent>> ReadAsync(Guid roomId,long after,int limit,CancellationToken cancellation);
    Task<TurnClaim> ClaimAsync(TurnRequest request,long expectedVersion,CancellationToken cancellation);
    Task<Room> CompleteAsync(Guid roomId,Guid turnId,TurnResult result,MessageWrite? message,CancellationToken cancellation);
    Task<Room> RecordDecisionAsync(ActionDecision decision,CancellationToken cancellation);
    Task<ActionDecision?> FindDecisionAsync(Guid roomId,Guid requestIdempotencyKey,CancellationToken cancellation);
    Task<EffectClaim> ClaimApprovedActionAsync(Caller caller,ToolRequest request,CancellationToken cancellation);
    Task CompleteActionAsync(Guid roomId,Guid requestIdempotencyKey,Guid claimToken,ToolResult result,CancellationToken cancellation);
    Task<ImmutableArray<Guid>> RecoverIncompleteAsync(CancellationToken cancellation);
}
