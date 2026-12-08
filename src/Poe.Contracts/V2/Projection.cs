using System.Collections.Immutable;

namespace Poe.Contracts.V2;

// Migration between v1 and v2 rooms. Stored v1 rooms, messages and events stay v1 at rest; a v2 reader lifts them in
// memory. The lift carries every persisted v1 field (the spec itself, plus V1Origin for the fields a spec has no place
// for), so it survives the v2 wire and projects back to the identical v1 room. A v2 room goes back to v1 only when
// that loses nothing; any v2-only binding makes the reverse projection fail rather than drop it.
public static class RoomProjection
{
    public static RoomSpec ToV2(Room room)
    {
        ArgumentNullException.ThrowIfNull(room);
        room.Validate();
        var strategy = room.Mode switch {
            RoomMode.Roundtable => StrategyRef.Roundtable, RoomMode.Debate => StrategyRef.Debate, _ => StrategyRef.LeadSpecialists };
        var spec = new RoomSpec(room.RoomId, room.ProjectId, room.Title, strategy,
            [.. room.Participants.Select(p => new Seat(p.AgentId, p.Role, 0))],
            new(room.Limits.MaxRounds, room.Limits.MaxTurns, room.Limits.TurnTimeoutSeconds, room.Limits.RoomTimeoutSeconds, room.Limits.ContextBytes),
            room.Classification, room.PolicyVersion, 0, [],
            new V1Origin(room.State, room.Version, room.CreatedUtc, room.AllowedProviderIds));
        spec.Validate();
        return spec;
    }

    // Succeeds only for a room lifted from v1 (it has an origin) that has gained no v2 binding: two seats, a v1 strategy,
    // no room capability, no registry revision, no pinned enrollment and v1-range limits.
    public static bool TryToV1(RoomSpec spec, out Room room)
    {
        ArgumentNullException.ThrowIfNull(spec);
        spec.Validate();
        room = null!;
        if (spec.Origin is not { } origin || spec.Seats.Length != 2 || !spec.Capabilities.IsEmpty || !spec.Strategy.IsV1 ||
            spec.RegistryRevision != 0 || spec.Seats.Any(s => s.ExpectedEnrollmentRevision != 0) || !RoomSpec.IsV1Limits(spec.Limits)) return false;
        var l = spec.Limits;
        var mode = spec.Strategy == StrategyRef.Roundtable ? RoomMode.Roundtable : spec.Strategy == StrategyRef.Debate ? RoomMode.Debate : RoomMode.LeadSpecialists;
        var candidate = new Room(spec.RoomId, spec.ProjectId, spec.Title, mode, origin.State, origin.Version, origin.CreatedUtc,
            [.. spec.Seats.Select(s => new Participant(s.AgentId, s.Role))], new(l.MaxRounds, l.MaxTurns, l.TurnTimeoutSeconds, l.RoomTimeoutSeconds, l.ContextBytes),
            spec.Classification, spec.PolicyVersion, Visibility.Room, origin.AllowedProviderIds);
        try { candidate.Validate(); } catch (ContractException) { return false; }
        room = candidate;
        return true;
    }

    // v1 capabilities and their v2 codes. NativeSessionResume maps to session.resume, which v1 never granted.
    public static string Code(Capability capability) => capability switch {
        Capability.StructuredResponse => Capabilities.TurnStructured, Capability.ReadOnlyTools => Capabilities.ToolsRead,
        Capability.Streaming => Capabilities.TurnStream, Capability.NativeSessionResume => Capabilities.SessionResume,
        _ => throw new ContractException(ErrorCode.InvalidInput) };
}
