using System.Text.Json.Serialization;
using System.Collections.Immutable;

namespace Poe.Contracts.V2;

public sealed record WorkBudget(int MaxOutputTokens, int MaxToolCalls, int MaxWallSeconds) : IContract
{
    public void Validate() => Check.Require(MaxOutputTokens is >= 1 and <= 32768 && MaxToolCalls is >= 0 and <= 64 && MaxWallSeconds is >= 1 and <= 720);
}

// An opaque, room- and agent-scoped handle. The provider's own session ID never appears in the contract; the
// runtime maps a handle to it privately. Revision moves whenever the runtime rotates or invalidates the mapping.
public sealed record SessionHandle(Guid SessionId, Guid RoomId, Guid AgentId, long Revision, DateTimeOffset ExpiresUtc) : IContract
{
    public void Validate() { Check.Id(SessionId); Check.Id(RoomId); Check.Id(AgentId); Check.Require(Revision is >= 1 and <= Wire.MaxExactInteger); Check.Utc(ExpiresUtc); }
}

// One bounded unit of provider work. Required lists capabilities the turn cannot proceed without; the dispatcher
// has already negotiated them (Negotiation.Negotiate). GrantIds name the grants that authorized them.
public sealed record WorkRequest(Guid RequestId, Guid RoomId, Guid TurnId, Guid AgentId, string AgentIdentityDigest, int Round,
    TurnPurpose Purpose, string Role, ContextSnapshot Context, DateTimeOffset DeadlineUtc, WorkBudget Budget,
    ImmutableArray<string> Required, ImmutableArray<Guid> GrantIds, SessionHandle? Session) : IContractV2
{
    [JsonIgnore] public ImmutableArray<string> Requires => Required;

    public void Validate()
    {
        Check.Id(RequestId); Check.Id(RoomId); Check.Id(TurnId); Check.Id(AgentId); Digest.Hex(AgentIdentityDigest);
        Check.Require(Round is >= 1 and <= 6 && Enum.IsDefined(Purpose) && (Purpose != TurnPurpose.InitialAssessment || Round == 1));
        Check.Text(Role, 128); Check.Required(Context).Validate(); Check.Utc(DeadlineUtc); Check.Required(Budget).Validate();
        Capabilities.Set(Required); Check.Ids(GrantIds, 16);
        // Every non-text capability is authorized by at least one grant.
        Check.Require(Required.All(c => c == Capabilities.TurnText) || GrantIds.Length > 0);
        // A session is only resumed under session.resume, and only for this room and agent.
        if (Session != null) { Session.Validate(); Check.Require(Session.RoomId == RoomId && Session.AgentId == AgentId && Required.Contains(Capabilities.SessionResume)); }
        else Check.Require(!Required.Contains(Capabilities.SessionResume));
        // Tool calls need a tool capability; none may be budgeted without one.
        Check.Require(Budget.MaxToolCalls == 0 || Required.Contains(Capabilities.ToolsRead) || Required.Contains(Capabilities.ToolsWrite));
        foreach (var message in Context.Messages)
            Check.Require(message.RoomId == RoomId && message.Visibility != Visibility.Operator &&
                (message.Visibility == Visibility.Room || (message.SenderKind == SenderKind.Agent && message.SenderId == AgentId) ||
                 message.RecipientIds.Contains(AgentId)));
    }

    public string ComputeDigest()
    {
        Validate();
        return Digest.Of("work-request", this);
    }
}

public enum UsageEvidence { Reported, Estimated, Unavailable }

// Measured usage, with its evidence (aligned with C30). Unavailable carries no counts; reported or estimated carries at
// least one. Input includes cached input, as in v1.
public sealed record UsageRecord(long? InputTokens, long? OutputTokens, UsageEvidence Evidence) : IContract
{
    public void Validate()
    {
        Check.Require(Enum.IsDefined(Evidence) && InputTokens is not (< 0 or > Wire.MaxExactInteger) && OutputTokens is not (< 0 or > Wire.MaxExactInteger));
        Check.Require(Evidence == UsageEvidence.Unavailable ? InputTokens == null && OutputTokens == null : InputTokens != null || OutputTokens != null);
    }
}

public sealed record ArtifactRefV2(Guid ArtifactId, string Sha256, long Bytes, string MediaType) : IContract
{
    public void Validate()
    {
        Check.Id(ArtifactId); Digest.Hex(Sha256); Check.Require(Bytes is >= 0 and <= 64L * 1024 * 1024);
        Check.Require(MediaType is { Length: >= 3 and <= 64 } && MediaType.Count(c => c == '/') == 1 &&
            MediaType.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '/' or '.' or '+' or '-'));
    }
}

public sealed record WorkResult(TurnStatus Status, string? Answer, UsageRecord Usage, string? DiagnosticCode,
    ImmutableArray<string> Disagreements, PeerReply? Reply, ImmutableArray<ArtifactRefV2> Artifacts) : IContractV2
{
    [JsonIgnore] public ImmutableArray<string> Requires => Artifacts.IsDefaultOrEmpty ? [] : [Capabilities.ArtifactsRead];
    public void Validate()
    {
        Check.Require(Enum.IsDefined(Status) && (Status == TurnStatus.Success) == (Answer != null));
        if (Answer != null) Check.MessageText(Answer);
        Check.Required(Usage).Validate(); if (DiagnosticCode != null) Check.Code(DiagnosticCode);
        Check.List(Disagreements, 16); foreach (var item in Disagreements) Check.Text(item, 1024);
        if (Reply != null) { Check.Require(Status == TurnStatus.Success); Reply.Validate(); }
        Check.List(Artifacts, 16); foreach (var a in Artifacts) a.Validate();
        Check.Require(Artifacts.IsEmpty || Status == TurnStatus.Success);
    }
}

public interface IProviderAdapterV2
{
    Task<CapabilityAdvertisement> DescribeAsync(CancellationToken cancellation);
    Task<ProviderHealth> HealthAsync(CancellationToken cancellation);
    // effective is the negotiated set; the adapter must not use any capability outside it.
    Task<WorkResult> InvokeAsync(WorkRequest request, NegotiatedCapabilities effective, CancellationToken cancellation);
}
