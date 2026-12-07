using System.Text.Json.Serialization;
using System.Collections.Immutable;

namespace Poe.Contracts.V2;

// Three separate layers, never inferred from one another:
//   configured  - HostFeature: what the operator turned on (C27 host configuration);
//   advertised  - CapabilityAdvertisement: what a component can do (an adapter, the store, a broker);
//   granted     - Grant: what policy authorized for a room, turn or agent (C28).
// The effective set for a turn is their intersection. A required capability missing from it refuses the turn.

public sealed record HostFeature(string Code, int Version, bool Enabled) : IContract
{
    public void Validate() { Capabilities.Code(Code); Check.Require(Version is >= 1 and <= 1000); }
}

// An extension the host composes (a module, a store migration, a UI surface). A required extension the host does not
// know, or knows only at a lower version, refuses startup; an optional unknown one is ignored.
public sealed record HostExtension(string Code, int Version, bool Required) : IContract
{
    public void Validate() { Capabilities.Code(Code); Check.Require(Version is >= 1 and <= 1000); }
}

public sealed record HostConfiguration(long Revision, ImmutableArray<HostFeature> Features, ImmutableArray<HostExtension> Extensions) : IContractV2
{
    [JsonIgnore] public ImmutableArray<string> Requires => [];
    public void Validate()
    {
        Check.Require(Revision is >= 1 and <= Wire.MaxExactInteger);
        Check.List(Features, 64); Check.List(Extensions, 64);
        foreach (var f in Features) f.Validate();
        foreach (var e in Extensions) e.Validate();
        Check.Require(Features.Select(f => f.Code).Distinct(StringComparer.Ordinal).Count() == Features.Length &&
            Extensions.Select(e => e.Code).Distinct(StringComparer.Ordinal).Count() == Extensions.Length);
    }

    [JsonIgnore] public ImmutableArray<string> Configured => Capabilities.Canonical(Features.Where(f => f.Enabled).Select(f => f.Code));

    // Refuses startup when a required extension is unknown to this host or newer than it implements. Call before
    // opening any store or listener.
    public void CheckExtensions(IReadOnlyDictionary<string, int> known)
    {
        Validate();
        foreach (var extension in Extensions.Where(e => e.Required))
            if (!known.TryGetValue(extension.Code, out int version) || version < extension.Version)
                throw new ContractException(ErrorCode.UnsupportedCapability);
    }
}

public sealed record CapabilityAdvertisement(string ComponentId, long Revision, ImmutableArray<string> Capabilities) : IContractV2
{
    [JsonIgnore] public ImmutableArray<string> Requires => [];
    public void Validate()
    {
        Check.Code(ComponentId); Check.Require(Revision is >= 1 and <= Wire.MaxExactInteger);
        V2.Capabilities.Set(Capabilities, 32);
    }
}

public enum ResourceKind { MemoryProject, MemoryPersonal, Tool, Artifact }
public enum ResourceEffect { Read, Write }

// A resource a grant opens: project or personal memory, a tool, or an artifact. Always carried inside a Grant.
public sealed record ResourceScope(ResourceKind Kind, string ResourceId, ResourceEffect Effect) : IContract
{
    public void Validate() { Check.Require(Enum.IsDefined(Kind) && Enum.IsDefined(Effect)); Check.Code(ResourceId); }
}

// Null TurnId or AgentId means every turn or agent of the room. A grant never spans rooms.
public sealed record GrantScope(Guid RoomId, Guid? TurnId, Guid? AgentId) : IContract
{
    public void Validate()
    {
        Check.Id(RoomId);
        if (TurnId is { } turn) Check.Id(turn);
        if (AgentId is { } agent) Check.Id(agent);
    }
    public bool Covers(GrantScope target) => RoomId == target.RoomId && (TurnId == null || TurnId == target.TurnId) && (AgentId == null || AgentId == target.AgentId);
}

public sealed record Grant(Guid GrantId, GrantScope Scope, ImmutableArray<string> Capabilities, ImmutableArray<ResourceScope> Resources,
    string PolicyVersion, long Revision, DateTimeOffset ExpiresUtc) : IContractV2
{
    [JsonIgnore] public ImmutableArray<string> Requires => [];
    public void Validate()
    {
        Check.Id(GrantId); Check.Required(Scope).Validate(); V2.Capabilities.Set(Capabilities);
        Check.List(Resources, 32); foreach (var r in Resources) r.Validate();
        Check.Require(Resources.Distinct().Count() == Resources.Length);
        Check.Code(PolicyVersion); Check.Require(Revision is >= 1 and <= Wire.MaxExactInteger); Check.Utc(ExpiresUtc);
        // A resource needs the capability that uses it.
        foreach (var r in Resources)
            Check.Require(r switch {
                { Kind: ResourceKind.Tool, Effect: ResourceEffect.Write } => Capabilities.Contains(V2.Capabilities.ToolsWrite),
                { Kind: ResourceKind.Tool } => Capabilities.Contains(V2.Capabilities.ToolsRead),
                { Kind: ResourceKind.MemoryProject } => Capabilities.Contains(V2.Capabilities.MemoryProjectRead),
                { Kind: ResourceKind.MemoryPersonal } => Capabilities.Contains(V2.Capabilities.MemoryPersonalRead),
                _ => Capabilities.Contains(V2.Capabilities.ArtifactsRead) });
        // v2.0 grants memory read only.
        Check.Require(Resources.All(r => r.Effect == ResourceEffect.Read || r.Kind == ResourceKind.Tool));
    }
    public bool Live(DateTimeOffset now) => ExpiresUtc > now;
}

public sealed record NegotiatedCapabilities(ImmutableArray<string> Effective, ImmutableArray<Guid> GrantIds) : IContract
{
    public void Validate() { Capabilities.Set(Effective, 32); Check.Ids(GrantIds, 16); }
}

public static class Negotiation
{
    // The capabilities in required that the effective set lacks, sorted. Empty when the turn may proceed.
    public static ImmutableArray<string> Missing(ImmutableArray<string> effective, ImmutableArray<string> required) =>
        Capabilities.Canonical(required.Where(code => !effective.Contains(code, StringComparer.Ordinal)));

    public static NegotiatedCapabilities Negotiate(HostConfiguration configured, CapabilityAdvertisement advertised,
        IEnumerable<Grant> grants, GrantScope target, DateTimeOffset now, ImmutableArray<string> required)
    {
        configured.Validate(); advertised.Validate(); target.Validate(); Capabilities.Set(required);
        var applicable = grants.Where(g => { g.Validate(); return g.Scope.Covers(target) && g.Live(now); }).OrderBy(g => g.GrantId).ToList();
        var granted = applicable.SelectMany(g => g.Capabilities).ToHashSet(StringComparer.Ordinal);
        var effective = Capabilities.Canonical(configured.Configured.Where(c => advertised.Capabilities.Contains(c, StringComparer.Ordinal) && granted.Contains(c)));
        if (!Missing(effective, required).IsEmpty) throw new ContractException(ErrorCode.UnsupportedCapability);
        var used = applicable.Where(g => g.Capabilities.Any(effective.Contains)).Select(g => g.GrantId).Distinct().ToImmutableArray();
        var result = new NegotiatedCapabilities(effective, used);
        result.Validate();
        return result;
    }
}
