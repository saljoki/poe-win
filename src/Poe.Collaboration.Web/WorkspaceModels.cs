using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Poe.Contracts;

namespace Poe.Collaboration.Web;

/// <summary>
/// Five unified workspace surfaces owned by C24 (with Memory UI content mounted independently by C29).
/// </summary>
public static class WorkspaceSurfaces
{
    public const string Collaborate = "collaborate";
    public const string Engineering = "engineering";
    public const string Live = "live";
    public const string Memory = "memory";
    public const string Connect = "connect";

    public static readonly ImmutableArray<string> All =
        [Collaborate, Engineering, Live, Memory, Connect];
}

/// <summary>
/// Usage accounting state that strictly preserves the distinction between unknown, partial, and measured totals.
/// </summary>
public static class UsageStates
{
    public const string Unknown = "unknown";
    public const string Partial = "partial";
    public const string Measured = "measured";
}

public sealed record SurfaceDescriptor(
    string Id,
    string Label,
    bool Enabled,
    string Reason,
    string? ConsoleLink = null);

public sealed record UsageStatusSummary(
    string State,
    long? InputTokens,
    long? OutputTokens,
    int ActiveRooms,
    int MaxRooms,
    string Note);

public sealed record WorkspaceAgentSummary(
    Guid AgentId,
    string DisplayName,
    string Provider,
    string Status,
    ImmutableArray<string> Capabilities,
    bool Enabled,
    string PolicyStatus);

public sealed record WorkspaceRoomSummary(
    Guid RoomId,
    string Title,
    string Mode,
    string State,
    int CompletedRounds,
    int MaxRounds,
    int CompletedTurns,
    int MaxTurns,
    int ArtifactCount,
    int UnresolvedDisagreements);

public sealed record WorkspaceArtifactSummary(
    string ArtifactId,
    string Title,
    string Scope,
    string ContentDigest,
    bool ExportApproved);

public sealed record WorkspaceDecisionSummary(
    Guid DecisionId,
    string Surface,
    string Title,
    string Digest,
    string Status,
    bool ActionAllowed);

public sealed record EngineeringSummary(
    bool Enabled,
    string DisabledReason,
    ImmutableArray<WorkspaceArtifactSummary> Artifacts,
    ImmutableArray<WorkspaceDecisionSummary> Decisions);

public sealed record LiveSummary(
    bool Enabled,
    string DisabledReason,
    int ActiveSessions,
    UsageStatusSummary Usage);

public sealed record MemoryMountSummary(
    bool Enabled,
    string DisabledReason,
    string MountId,
    bool ComponentMounted,
    string OwnerTrack);

public sealed record ConnectSummary(
    bool Enabled,
    string DisabledReason,
    bool LoopbackOnly,
    bool PublicListenerAllowed,
    bool RemoteAccessEnabled,
    string BoundOrigin,
    ImmutableArray<string> RequiredGates,
    ImmutableArray<string> ConfiguredConnectors);

public sealed record WorkspaceOverview(
    int SchemaVersion,
    ImmutableArray<SurfaceDescriptor> Surfaces,
    ImmutableArray<string> Capabilities,
    ImmutableArray<string> EnabledModes,
    ImmutableArray<WorkspaceAgentSummary> Agents,
    ImmutableArray<WorkspaceRoomSummary> Rooms,
    UsageStatusSummary Usage,
    EngineeringSummary Engineering,
    LiveSummary Live,
    MemoryMountSummary Memory,
    ConnectSummary Connect);

public sealed record WorkspaceDecisionRequest(
    Guid IdempotencyKey,
    string Action);

public sealed record WorkspaceDecisionResult(
    Guid DecisionId,
    string Status,
    string Reason);

public sealed record WorkspaceError(string Code, string Detail);

public sealed record WorkspaceEnvelope<T>(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("data")] T Data);

/// <summary>
/// Host-supplied provider for C24 unified workspace state.
/// Backed by fakes during Wave 2/3 parallel development and composed by C27 once C13/C14/C25/C29/C30 merge.
/// </summary>
public interface IWorkspaceProvider
{
    Task<WorkspaceOverview> GetOverviewAsync(Caller caller, CancellationToken cancellation);
    Task<WorkspaceDecisionResult> DecideAsync(Caller caller, Guid decisionId, WorkspaceDecisionRequest request, CancellationToken cancellation);
}
