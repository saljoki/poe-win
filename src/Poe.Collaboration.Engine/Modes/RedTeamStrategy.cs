using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// Red-team / red-blue collaboration strategy (<c>red-team@1</c>, requires <c>rooms.strategies</c>),
/// implementing C26 <see cref="IModeStrategy"/>.
/// Security invariant: <c>red</c> seats receive zero adversarial permissions (strictly capped to
/// <see cref="ModeCapabilities.StructuralOnly"/>; never tools, writes, memory, artifacts, sessions,
/// network egress, export, <c>rooms.delegation</c> or <c>rooms.limits.extended</c>).
/// </summary>
public sealed class RedTeamStrategy : ICollaborationModeStrategy
{
    public static readonly RedTeamStrategy Instance = new();

    public StrategyRef Strategy => ModeStrategies.RedTeam;
    public ImmutableArray<string> Requires => [Capabilities.StrategiesV2];

    static (ImmutableArray<Seat> Blues, ImmutableArray<Seat> Reds, Seat? Arbiter) Partition(RoomSpec room)
    {
        var blues = ImmutableArray.CreateBuilder<Seat>();
        var reds = ImmutableArray.CreateBuilder<Seat>();
        Seat? arbiter = null;
        foreach (var seat in room.Seats)
        {
            switch (ModeLifecycle.NormalizeRole(seat))
            {
                case "blue":
                    blues.Add(seat);
                    break;
                case "red":
                    reds.Add(seat);
                    break;
                case "arbiter":
                    if (arbiter is not null) throw new ContractException(ErrorCode.InvalidInput);
                    arbiter = seat;
                    break;
                default:
                    throw new ContractException(ErrorCode.InvalidInput);
            }
        }
        if (blues.Count < 1 || reds.Count < 1) throw new ContractException(ErrorCode.InvalidInput);
        return (blues.ToImmutable(), reds.ToImmutable(), arbiter);
    }

    public void ValidateRoom(RoomSpec room, bool requireNew = false)
    {
        if (room is null) throw new ContractException(ErrorCode.InvalidInput);
        if (requireNew) room.ValidateNew(); else room.Validate();
        if (room.Strategy != Strategy) throw new ContractException(ErrorCode.InvalidInput);
        Partition(room);
    }

    public Slot? Next(RoomSpec room, ImmutableArray<SettledSlot> settled)
    {
        ValidateRoom(room, requireNew: false);
        var (blues, reds, arbiter) = Partition(room);
        int slot = ModeLifecycle.CountSuccesses(room, settled);
        int perRound = blues.Length + reds.Length;
        int regular = perRound * room.Limits.MaxRounds;
        int totalSlots = Math.Min(regular + 1, room.Limits.MaxTurns);
        if (slot >= totalSlots) return null;

        if (slot == regular)
        {
            var synthesizer = arbiter ?? blues[0];
            return new(synthesizer.AgentId, room.Limits.MaxRounds, TurnPurpose.Synthesis, synthesizer.Role);
        }

        int round = Math.Min(slot / perRound + 1, room.Limits.MaxRounds);
        int offset = slot % perRound;
        if (offset < blues.Length)
        {
            var blue = blues[offset];
            bool initial = round == 1;
            return new(blue.AgentId, round, initial ? TurnPurpose.InitialAssessment : TurnPurpose.PeerReply, blue.Role);
        }

        var red = reds[offset - blues.Length];
        return new(red.AgentId, round, TurnPurpose.PeerReply, red.Role);
    }

    public string DescribePhase(RoomSpec room, Slot slot)
    {
        if (slot.Purpose == TurnPurpose.Synthesis) return "red-blue-synthesis";
        var role = slot.Role.Trim().ToLowerInvariant();
        if (role == "red") return "red-critique";
        return slot.Purpose == TurnPurpose.InitialAssessment ? "blue-proposal" : "blue-defense";
    }

    public ImmutableArray<ModeMessage> FilterContext(
        RoomSpec room,
        Slot slot,
        IReadOnlyList<ModeMessage> history,
        long preStartCutoff)
    {
        string phase = DescribePhase(room, slot);
        var result = ImmutableArray.CreateBuilder<ModeMessage>();
        foreach (var message in history)
        {
            if (!ModeLifecycle.IsBaseVisible(message, slot.AgentId)) continue;

            if (phase == "blue-proposal")
            {
                if (message.Sequence >= preStartCutoff) continue;
            }
            else if (phase == "red-critique" && slot.Round == 1)
            {
                bool inBrief = message.Sequence < preStartCutoff;
                bool isRound1BlueProposal = message.Round == 1 && message.Phase == "blue-proposal";
                if (!inBrief && !isRound1BlueProposal) continue;
            }

            result.Add(message);
        }
        return result.ToImmutable();
    }

    public ImmutableHashSet<string>? SeatCapabilityCeiling(Seat seat) =>
        ModeLifecycle.NormalizeRole(seat) == "red" ? ModeCapabilities.StructuralOnly : null;

    public ModeOutcomeDecision EvaluateOutcome(
        RoomSpec room,
        Slot slot,
        ModeTurnOutcome outcome,
        IReadOnlyList<ModeMessage> visiblePriorHistory,
        ModeEvidenceCatalog evidenceCatalog)
    {
        if (outcome.Status == TurnStatus.Unknown)
        {
            var sanitized = ModeLifecycle.SanitizeUnknownOutcome(outcome);
            return new(true, sanitized, sanitized.DiagnosticCode);
        }
        outcome.Validate();
        if (outcome.Status != TurnStatus.Success)
        {
            var safeCode = ModeLifecycle.SanitizeProviderDiagnostic(outcome.DiagnosticCode, allowNull: true);
            return new(true, outcome with { DiagnosticCode = safeCode }, safeCode);
        }

        string? diag = ModeLifecycle.SanitizeProviderDiagnostic(outcome.DiagnosticCode, allowNull: true);
        outcome = outcome with { DiagnosticCode = diag };

        if (!ModeLifecycle.HasValidAudience(room, outcome))
        {
            var restricted = outcome with { Visibility = Visibility.Operator, RecipientIds = [], DiagnosticCode = "routing.invalid" };
            return new(true, restricted, "routing.invalid");
        }

        if (slot.Purpose == TurnPurpose.Synthesis)
            outcome = ModeLifecycle.PreservePublicDisagreements(outcome, visiblePriorHistory);

        return new(true, outcome, outcome.DiagnosticCode);
    }
}
