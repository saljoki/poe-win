using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// Research collaboration strategy (<c>research@1</c>, requires <c>rooms.strategies</c>).
/// Round 1 runs independent hypotheses (frozen pre-start brief only). Subsequent rounds run bounded
/// evidence verification and source critique, followed by evidence-backed synthesis.
/// Refuses fabricated, invisible, digest-mismatched or falsely verified citations so unverified or
/// invented sources can never enter the transcript or synthesis.
/// </summary>
public sealed class ResearchStrategy : IModeStrategy
{
    public static readonly ResearchStrategy Instance = new();

    public StrategyRef Strategy => StrategyRef.Research;
    public ImmutableArray<string> Requires => [ModeCapabilities.StrategiesV2];

    static ModeSeat ResolveSynthesizer(ModeRoomSpec room)
    {
        ModeSeat? explicitSynth = null;
        foreach (var seat in room.Seats)
        {
            if (seat.NormalizedRole is "synthesizer" or "verifier")
            {
                if (explicitSynth is not null) throw new ContractException(ErrorCode.InvalidInput);
                explicitSynth = seat;
            }
        }
        return explicitSynth ?? room.Seats[0];
    }

    public void ValidateRoom(ModeRoomSpec room)
    {
        if (room is null) throw new ContractException(ErrorCode.InvalidInput);
        room.Validate();
        if (room.Strategy != Strategy) throw new ContractException(ErrorCode.InvalidInput);
        ResolveSynthesizer(room);
    }

    public ModeSlot? Next(ModeRoomSpec room, ImmutableArray<SettledModeSlot> settled)
    {
        ValidateRoom(room);
        int slot = ModeLifecycle.CountSuccesses(room, settled);
        int seats = room.Seats.Length;
        int regular = seats * room.Limits.MaxRounds;
        int totalSlots = Math.Min(regular + 1, room.Limits.MaxTurns);
        if (slot >= totalSlots) return null;

        if (slot == regular)
        {
            var synthesizer = ResolveSynthesizer(room);
            return new(synthesizer.AgentId, room.Limits.MaxRounds, TurnPurpose.Synthesis, synthesizer.Role, "research-synthesis");
        }

        var seat = room.Seats[slot % seats];
        int round = Math.Min(slot / seats + 1, room.Limits.MaxRounds);
        bool initial = slot < seats;
        return new(
            seat.AgentId,
            round,
            initial ? TurnPurpose.InitialAssessment : TurnPurpose.PeerReply,
            seat.Role,
            initial ? "independent-hypothesis" : "evidence-verification");
    }

    public ImmutableArray<ModeMessage> FilterContext(
        ModeRoomSpec room,
        ModeSlot slot,
        IReadOnlyList<ModeMessage> history,
        long preStartCutoff) =>
        ModeLifecycle.FilterStandardContext(slot, history, preStartCutoff);

    public ImmutableHashSet<string>? SeatCapabilityCeiling(ModeSeat seat) => null;

    public ModeOutcomeDecision EvaluateOutcome(
        ModeRoomSpec room,
        ModeSlot slot,
        ModeTurnOutcome outcome,
        IReadOnlyList<ModeMessage> visiblePriorHistory,
        ModeEvidenceCatalog evidenceCatalog)
    {
        outcome.Validate();
        if (outcome.Status != TurnStatus.Success)
            return new(true, outcome, outcome.DiagnosticCode);

        if (!ModeLifecycle.HasValidAudience(room, outcome))
        {
            var restricted = outcome with { Visibility = Visibility.Operator, RecipientIds = [], DiagnosticCode = "routing.invalid" };
            return new(true, restricted, "routing.invalid");
        }

        var citations = outcome.Citations.IsDefault ? ImmutableArray<EvidenceCitation>.Empty : outcome.Citations;
        foreach (var citation in citations)
        {
            if (citation is null || !citation.IsStructurallyValid())
                return Reject("evidence.invalid");

            if (!evidenceCatalog.TryGetVisible(citation.SourceId, slot.AgentId, out var source))
                return Reject("evidence.fabricated");

            // A recipient-scoped source must never leak into a broader room-visible answer or to
            // recipients who are not authorized to view that source.
            if (outcome.Visibility == Visibility.Room && source.Visibility != Visibility.Room)
                return Reject("evidence.visibility");
            if (outcome.Visibility == Visibility.Recipients &&
                !outcome.RecipientIds.IsDefault &&
                outcome.RecipientIds.Any(id => !source.IsVisibleTo(id)))
                return Reject("evidence.visibility");

            if (citation.ExcerptDigest is not null &&
                !string.Equals(citation.ExcerptDigest, source.ContentDigest, StringComparison.Ordinal))
                return Reject("evidence.fabricated");

            if (citation.ClaimedVerified && !source.Verified)
                return Reject("evidence.unverified");
        }

        // Verification and synthesis turns must cite registered evidence when sources exist,
        // unless the turn explicitly reports an evidence gap / unresolved uncertainty.
        if (slot.Purpose is TurnPurpose.PeerReply or TurnPurpose.Synthesis &&
            !evidenceCatalog.IsEmpty &&
            citations.IsEmpty &&
            !outcome.ReportsEvidenceGap)
        {
            return Reject("evidence.missing");
        }

        if (slot.Purpose == TurnPurpose.Synthesis)
        {
            outcome = ModeLifecycle.PreservePublicDisagreements(outcome, visiblePriorHistory);
            if (outcome.ReportsEvidenceGap)
                outcome = outcome with { ClaimsConsensus = false };
        }

        return new(true, outcome, outcome.DiagnosticCode);

        static ModeOutcomeDecision Reject(string diagnostic) =>
            new(false, new(TurnStatus.Failed, null, [], Visibility.Room, [], [], diagnostic), diagnostic);
    }
}
