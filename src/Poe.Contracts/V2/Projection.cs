using System.Collections.Immutable;

namespace Poe.Contracts.V2;

// Migration between v1 and v2 rooms. Stored v1 rooms, messages and events stay v1 at rest; a v2 reader lifts them in
// memory. A v2 room goes back to v1 only when v1 can express it exactly; otherwise a v1 client never sees it.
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
            room.Classification, room.PolicyVersion, 0, []);
        spec.Validate();
        return spec;
    }

    // True only for two seats, a v1 strategy, no room capability, no pinned enrollment and v1-range limits.
    public static bool TryToV1(RoomSpec spec, out RoomMode mode, out ImmutableArray<Participant> participants, out RoomLimits limits)
    {
        ArgumentNullException.ThrowIfNull(spec);
        spec.Validate();
        mode = default; participants = default; limits = RoomLimits.Pilot;
        if (spec.Seats.Length != 2 || !spec.Capabilities.IsEmpty || !spec.Strategy.IsV1 || spec.Seats.Any(s => s.ExpectedEnrollmentRevision != 0)) return false;
        var l = spec.Limits;
        var candidate = new RoomLimits(l.MaxRounds, l.MaxTurns, l.TurnTimeoutSeconds, l.RoomTimeoutSeconds, l.ContextBytes);
        try { candidate.Validate(); } catch (ContractException) { return false; }
        mode = spec.Strategy == StrategyRef.Roundtable ? RoomMode.Roundtable : spec.Strategy == StrategyRef.Debate ? RoomMode.Debate : RoomMode.LeadSpecialists;
        participants = [.. spec.Seats.Select(s => new Participant(s.AgentId, s.Role))];
        limits = candidate;
        return true;
    }

    // v1 capabilities and their v2 codes. NativeSessionResume maps to session.resume, which v1 never granted.
    public static string Code(Capability capability) => capability switch {
        Capability.StructuredResponse => Capabilities.TurnStructured, Capability.ReadOnlyTools => Capabilities.ToolsRead,
        Capability.Streaming => Capabilities.TurnStream, Capability.NativeSessionResume => Capabilities.SessionResume,
        _ => throw new ContractException(ErrorCode.InvalidInput) };
}
