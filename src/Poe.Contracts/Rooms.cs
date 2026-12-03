using System.Collections.Immutable;

namespace Poe.Contracts;

public enum RoomMode { Roundtable, Debate, LeadSpecialists }
public enum RoomState { Draft, Running, WaitingApproval, Paused, Completed, Failed, Cancelled }
public enum Visibility { Room, Recipients, Operator }
public enum Classification { NonSensitive, Private, Restricted }
public enum MessageKind { Proposal, Question, Challenge, Evidence, Review, Synthesis, System }
public enum Capability { StructuredResponse, ReadOnlyTools, Streaming, NativeSessionResume }
public enum Entitlement { Unknown, Permitted, Denied }

public sealed record RoomLimits(int MaxRounds,int MaxTurns,int TurnTimeoutSeconds,int RoomTimeoutSeconds,int ContextBytes) : IContract
{
    public static RoomLimits Pilot { get; } = new(3,7,720,3600,65536);
    public void Validate() => Check.Require(MaxRounds is >=1 and <=3 && MaxTurns is >=1 and <=7 &&
        TurnTimeoutSeconds is >=1 and <=720 && RoomTimeoutSeconds is >=1 and <=3600 &&
        TurnTimeoutSeconds<=RoomTimeoutSeconds && ContextBytes is >=1 and <=65536);
}

public sealed record AgentRegistration(Guid AgentId, Guid ProviderId, string ModelId,
    ImmutableArray<Capability> Capabilities, string ExecutionProfile, bool Enabled, Entitlement PolicyStatus) : IContract
{
    public void Validate()
    {
        Check.Id(AgentId); Check.Id(ProviderId); Check.Text(ModelId,128); Check.Code(ExecutionProfile);
        Check.List(Capabilities,4);
        Check.Require(Capabilities.All(Enum.IsDefined) && Capabilities.Distinct().Count()==Capabilities.Length && Enum.IsDefined(PolicyStatus));
    }
}

public sealed record Participant(Guid AgentId,string Role) : IContract
{
    public void Validate() { Check.Id(AgentId); Check.Text(Role,128); }
}

public sealed record Room(Guid RoomId, Guid? ProjectId, string Title, RoomMode Mode, RoomState State,
    long Version, ImmutableArray<Participant> Participants, RoomLimits Limits, Classification Classification,
    string PolicyVersion, Visibility Visibility, ImmutableArray<Guid> AllowedProviderIds) : IContract
{
    public void Validate()
    {
        Check.Id(RoomId); Check.Require(Version is >=1 and <=Wire.MaxExactInteger && Enum.IsDefined(State) && Visibility==Visibility.Room);
        CheckSettings(ProjectId, Title, Mode, Participants, Limits, Classification);
        Check.Code(PolicyVersion); Check.Ids(AllowedProviderIds,2); Check.Require(AllowedProviderIds.Length>0);
    }
    internal static void CheckSettings(Guid? projectId,string title,RoomMode mode,ImmutableArray<Participant> participants,
        RoomLimits limits,Classification classification)
    {
        if (projectId.HasValue) Check.Id(projectId.Value);
        Check.Text(title,256); Check.Require(Enum.IsDefined(mode) && Enum.IsDefined(classification));
        Check.List(participants,2); Check.Require(participants.Length==2 && participants[0].AgentId!=participants[1].AgentId);
        foreach (var participant in participants) participant.Validate();
        limits.Validate();
    }
}

public sealed record ArtifactRef(Guid ArtifactId,string Sha256) : IContract
{
    public void Validate()
    {
        Check.Id(ArtifactId);
        Check.Require(Sha256.Length==64 && Sha256.All(c=>char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'));
    }
}

public sealed record Message(Guid MessageId,Guid RoomId,long Sequence,Guid SenderId,ImmutableArray<Guid> RecipientIds,
    MessageKind Kind,Guid? ReplyTo,Guid? TurnId,DateTimeOffset CreatedUtc,string Content,
    ImmutableArray<ArtifactRef> Artifacts,string Provenance,Visibility Visibility) : ISequenced
{
    public void Validate()
    {
        Check.Id(MessageId); Check.Id(RoomId); Check.Id(SenderId); Check.Require(Sequence is >=1 and <=Wire.MaxExactInteger && Enum.IsDefined(Kind) && Enum.IsDefined(Visibility));
        Check.Ids(RecipientIds,2); Check.Require((Visibility==Visibility.Recipients)==(RecipientIds.Length>0));
        if (ReplyTo.HasValue) Check.Id(ReplyTo.Value);
        if (TurnId.HasValue) Check.Id(TurnId.Value);
        Check.Utc(CreatedUtc); Check.Text(Content,65536); Check.Code(Provenance);
        Check.List(Artifacts,16); foreach (var artifact in Artifacts) artifact.Validate();
    }
}
