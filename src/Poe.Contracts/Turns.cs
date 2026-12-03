using System.Collections.Immutable;
using System.Text.Json;

namespace Poe.Contracts;

public enum TurnStatus { Success, AuthRequired, UsageLimited, TimedOut, Cancelled, Denied, Failed, Unknown }
public enum TurnPurpose { InitialAssessment, PeerReply, Synthesis }
public enum ProviderHealth { Ready, AuthRequired, UsageLimited, Denied, Unavailable, Unknown }

public sealed record ContextSnapshot(ImmutableArray<Message> Messages,bool Truncated,string? TruncationNotice) : IContract
{
    public void Validate()
    {
        Check.List(Messages,256);
        long previous=0;
        foreach (var message in Messages)
        {
            message.Validate();
            Check.Require(message.Sequence>previous); previous=message.Sequence;
        }
        Check.Require(Truncated==(TruncationNotice!=null));
        if (TruncationNotice!=null) Check.Text(TruncationNotice,256);
        if (JsonSerializer.SerializeToUtf8Bytes(this,Wire.Options).Length>RoomLimits.Pilot.ContextBytes)
            throw new ContractException(ErrorCode.TooLarge);
    }
}

public sealed record TurnRequest(Guid RoomId,Guid TurnId,Guid AgentId,int Round,TurnPurpose Purpose,RoomMode Mode,string Role,ContextSnapshot Context,
    DateTimeOffset DeadlineUtc,ImmutableArray<Capability> AllowedCapabilities) : IContract
{
    public void Validate()
    {
        Check.Id(RoomId); Check.Id(TurnId); Check.Id(AgentId); Check.Require(Round is >=1 and <=3);
        Check.Require(Enum.IsDefined(Purpose) && Enum.IsDefined(Mode)); Check.Text(Role,128);
        Check.Require(Purpose!=TurnPurpose.InitialAssessment || Round==1);
        Check.Required(Context).Validate(); Check.Utc(DeadlineUtc); Check.List(AllowedCapabilities,4);
        Check.Require(AllowedCapabilities.All(Enum.IsDefined) && !AllowedCapabilities.Contains(Capability.NativeSessionResume) &&
            AllowedCapabilities.Distinct().Count()==AllowedCapabilities.Length);
        foreach (var message in Context.Messages)
            Check.Require(message.RoomId==RoomId && message.Visibility!=Visibility.Operator &&
                (message.Visibility==Visibility.Room || (message.SenderKind==SenderKind.Agent && message.SenderId==AgentId) ||
                 message.RecipientIds.Contains(AgentId)));
    }
}

// Total measured input includes cached input. Adapters normalize their own counters before reporting it.
public sealed record TokenUsage(long? InputTokens,long? OutputTokens) : IContract
{
    public void Validate() => Check.Require((InputTokens!=null || OutputTokens!=null) && InputTokens is not (<0 or >Wire.MaxExactInteger) && OutputTokens is not (<0 or >Wire.MaxExactInteger));
}

// Untrusted proposed routing. The engine verifies recipients and the referenced
// message against this turn's room and visibility before assigning its own sender.
public sealed record PeerReply(MessageKind Kind,ImmutableArray<Guid> RecipientIds,Guid? ReplyTo) : IContract
{
    public void Validate()
    {
        Check.Require(Kind is MessageKind.Question or MessageKind.Challenge or MessageKind.Review or MessageKind.Evidence or MessageKind.Proposal);
        Check.Ids(RecipientIds,2);
        if (ReplyTo.HasValue) Check.Id(ReplyTo.Value);
    }
}

public sealed record TurnResult(TurnStatus Status,string? Answer,TokenUsage? Usage,
    string? DiagnosticCode,ImmutableArray<string> Disagreements,PeerReply? Reply=null) : IContract
{
    public void Validate()
    {
        Check.Require(Enum.IsDefined(Status) && (Status==TurnStatus.Success)==(Answer!=null));
        if (Reply!=null) { Check.Require(Status==TurnStatus.Success); Reply.Validate(); }
        if (Answer!=null) Check.Text(Answer,Wire.MaxTextBytes);
        Usage?.Validate(); if (DiagnosticCode!=null) Check.Code(DiagnosticCode);
        Check.List(Disagreements,16); foreach (var item in Disagreements) Check.Text(item,1024);
    }
}

public interface IProviderAdapter
{
    Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation);
    Task<ProviderHealth> HealthAsync(CancellationToken cancellation);
    Task<TurnResult> InvokeAsync(TurnRequest request,CancellationToken cancellation);
}

// The trusted runtime resolves the installed profile/executable independently. A
// request may narrow capabilities, never grant an account, path or command.
public interface ITurnLauncher
{
    Task<TurnResult> LaunchAsync(AgentRegistration registration,TurnRequest request,CancellationToken cancellation);
}
