using System.Text.Json.Serialization;
using System.Collections.Immutable;

namespace Poe.Contracts.V2;

// One enrolled participant. Identity is the AgentId; several agents may share a ProviderId and even a provider account
// (two Codex seats on one subscription, say), each with its own enrollment and revision. Enabled and Entitlement are
// status, not identity, and stay out of the identity digest.
public sealed record AgentDescriptor(Guid AgentId, Guid ProviderId, string? ProviderAccountRef, string ModelId, string ExecutionProfile,
    ImmutableArray<string> Capabilities, long EnrollmentRevision, bool Enabled, Entitlement Entitlement) : IContractV2
{
    [JsonIgnore] public ImmutableArray<string> Requires => [];
    public void Validate()
    {
        Check.Id(AgentId); Check.Id(ProviderId);
        if (ProviderAccountRef != null) Check.Code(ProviderAccountRef);
        Check.Text(ModelId, 128); Check.Code(ExecutionProfile); V2.Capabilities.Set(Capabilities);
        Check.Require(EnrollmentRevision is >= 1 and <= Wire.MaxExactInteger && Enum.IsDefined(Entitlement));
    }
    // Changes with any identity field or with a new enrollment revision.
    public string IdentityDigest()
    {
        Validate();
        return Digest.Of("agent-identity", new { AgentId, ProviderId, ProviderAccountRef, ModelId, ExecutionProfile, Capabilities, EnrollmentRevision });
    }
}

public sealed record AgentList(long RegistryRevision, ImmutableArray<AgentDescriptor> Agents) : IContractV2
{
    public const int MaxAgents = 64;
    [JsonIgnore] public ImmutableArray<string> Requires => [];
    public void Validate()
    {
        Check.Require(RegistryRevision is >= 1 and <= Wire.MaxExactInteger);
        Check.List(Agents, MaxAgents); foreach (var a in Agents) a.Validate();
        Check.Require(Agents.Select(a => a.AgentId).Distinct().Count() == Agents.Length);
    }
}

public interface IAgentRegistry
{
    Task<AgentList> ListAsync(CancellationToken cancellation);
    Task<AgentDescriptor?> GetAsync(Guid agentId, CancellationToken cancellation);
}

// A collaboration strategy by code and version (C18 owns the implementations). roundtable@1, debate@1 and
// lead-specialists@1 correspond to the v1 modes; any other strategy needs rooms.strategies.
public sealed record StrategyRef(string Code, int Version) : IContract
{
    public static readonly StrategyRef Roundtable = new("roundtable", 1), Debate = new("debate", 1), LeadSpecialists = new("lead-specialists", 1);
    public void Validate() { Check.Code(Code); Check.Require(Version is >= 1 and <= 1000); }
    [JsonIgnore] public bool IsV1 => this == Roundtable || this == Debate || this == LeadSpecialists;
}

// ExpectedEnrollmentRevision pins the agent's enrollment when the room was created; 0 marks a room lifted from v1,
// which pinned none. Admission compares it with the registry before every turn (C13).
public sealed record Seat(Guid AgentId, string Role, long ExpectedEnrollmentRevision) : IContract
{
    public void Validate() { Check.Id(AgentId); Check.Text(Role, 128); Check.Require(ExpectedEnrollmentRevision is >= 0 and <= Wire.MaxExactInteger); }
}

public sealed record LimitsV2(int MaxRounds, int MaxTurns, int TurnTimeoutSeconds, int RoomTimeoutSeconds, int ContextBytes) : IContract
{
    public void Validate() => Check.Require(MaxRounds >= 1 && MaxTurns >= 2 && TurnTimeoutSeconds >= 1 && RoomTimeoutSeconds >= 1 &&
        TurnTimeoutSeconds <= RoomTimeoutSeconds && ContextBytes >= 32768);

    // Base ceilings scale turns with participants but keep v1's time and context bounds. Larger values exist only
    // under rooms.limits.extended; nothing is loosened silently.
    internal void Within(int seats, bool extended)
    {
        Validate();
        int rounds = extended ? 6 : 3, roomSeconds = extended ? 7200 : 3600, context = extended ? 262144 : 65536;
        Check.Require(MaxRounds <= rounds && MaxTurns <= seats * MaxRounds + 1 && MaxTurns <= 49 && TurnTimeoutSeconds <= 720 &&
            RoomTimeoutSeconds <= roomSeconds && ContextBytes <= context);
    }
}

// The persisted v1 fields a v2 room spec has no place for. Present only on a room lifted from v1 history, so that
// v1 → v2 → wire → v2 → v1 reproduces the stored v1 room exactly. A fresh v2 room has no origin.
public sealed record V1Origin(RoomState State, long Version, DateTimeOffset CreatedUtc, ImmutableArray<Guid> AllowedProviderIds) : IContract
{
    public void Validate()
    {
        Check.Require(Enum.IsDefined(State) && Version is >= 1 and <= Wire.MaxExactInteger); Check.Utc(CreatedUtc);
        Check.Ids(AllowedProviderIds, 2); Check.Require(AllowedProviderIds.Length > 0);
    }
}

public sealed record RoomSpec(Guid RoomId, Guid? ProjectId, string Title, StrategyRef Strategy, ImmutableArray<Seat> Seats, LimitsV2 Limits,
    Classification Classification, string PolicyVersion, long RegistryRevision, ImmutableArray<string> Capabilities, V1Origin? Origin = null) : IContractV2
{
    public const int MaxSeats = 8;
    // A reader must understand rooms of more than two agents, any non-v1 strategy, and every room-level capability.
    [JsonIgnore] public ImmutableArray<string> Requires => V2.Capabilities.Canonical(Capabilities
        .Concat(Seats.IsDefault || Seats.Length <= 2 ? [] : [V2.Capabilities.ParticipantsN])
        .Concat(Strategy is { IsV1: false } ? [V2.Capabilities.StrategiesV2] : []));

    public void Validate()
    {
        Check.Id(RoomId); if (ProjectId is { } project) Check.Id(project);
        Check.Text(Title, 256); Check.Required(Strategy).Validate(); Check.Require(Enum.IsDefined(Classification));
        Check.List(Seats, MaxSeats); Check.Require(Seats.Length >= 2);
        foreach (var seat in Seats) seat.Validate();
        Check.Require(Seats.Select(s => s.AgentId).Distinct().Count() == Seats.Length);
        V2.Capabilities.Set(Capabilities);
        Check.Code(PolicyVersion); Check.Require(RegistryRevision is >= 0 and <= Wire.MaxExactInteger);
        if (Origin is { } origin)
        {
            // An origin is only ever the shape ToV2 produces: exactly a v1 room, read under the rules it was written
            // under. Anything v2-only alongside an origin is impossible history and is refused, so an origin can never
            // buy a fresh room a larger budget.
            origin.Validate();
            Check.Require(Seats.Length == 2 && Strategy.IsV1 && Capabilities.IsEmpty && RegistryRevision == 0 &&
                Seats.All(s => s.ExpectedEnrollmentRevision == 0) && IsV1Limits(Check.Required(Limits)));
        }
        else Check.Required(Limits).Within(Seats.Length, Capabilities.Contains(V2.Capabilities.LimitsExtended));
    }

    // Admission of a new room: the fresh v2 budget applies and no origin is accepted.
    public void ValidateNew()
    {
        Validate();
        Check.Require(Origin is null);
    }

    internal static bool IsV1Limits(LimitsV2 l)
    {
        try { new RoomLimits(l.MaxRounds, l.MaxTurns, l.TurnTimeoutSeconds, l.RoomTimeoutSeconds, l.ContextBytes).Validate(); return true; }
        catch (ContractException) { return false; }
    }
}

// A settled or planned turn slot, for strategies.
public sealed record Slot(Guid AgentId, int Round, TurnPurpose Purpose, string Role);
public sealed record SettledSlot(Slot Slot, TurnStatus Status);

public interface IModeStrategy
{
    StrategyRef Strategy { get; }
    // Capabilities the strategy needs from every participant's effective set.
    ImmutableArray<string> Requires { get; }
    // The next slot, or null when the room is complete. Pure: same inputs, same answer.
    Slot? Next(RoomSpec room, ImmutableArray<SettledSlot> settled);
}

public enum AdmissionOutcome { Admitted, Queued, Refused }

public sealed record AdmissionRequest(Guid RoomId, ImmutableArray<Guid> AgentIds, int RequestedSlots) : IContractV2
{
    [JsonIgnore] public ImmutableArray<string> Requires => AgentIds.IsDefault || AgentIds.Length <= 2 ? [] : [Capabilities.ParticipantsN];
    public void Validate()
    {
        Check.Id(RoomId); Check.Ids(AgentIds, RoomSpec.MaxSeats); Check.Require(AgentIds.Length >= 2 && RequestedSlots is >= 1 and <= RoomSpec.MaxSeats);
    }
}

public sealed record AdmissionDecision(Guid RoomId, AdmissionOutcome Outcome, string Reason, int GrantedSlots) : IContractV2
{
    [JsonIgnore] public ImmutableArray<string> Requires => [];
    public void Validate()
    {
        Check.Id(RoomId); Check.Require(Enum.IsDefined(Outcome)); Check.Code(Reason);
        Check.Require(Outcome == AdmissionOutcome.Admitted ? GrantedSlots is >= 1 and <= RoomSpec.MaxSeats : GrantedSlots == 0);
    }
}

public interface IAdmissionController
{
    Task<AdmissionDecision> AdmitAsync(AdmissionRequest request, CancellationToken cancellation);
}
