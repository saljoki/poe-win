using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// Research collaboration strategy (<c>research@1</c>, requires <c>rooms.strategies</c>), implementing C26 <see cref="IModeStrategy"/>.
/// Round 1 runs independent hypotheses. Subsequent rounds run bounded evidence verification and synthesis.
/// Validates every citation's source ID, exact locator, digest, visibility and verified flag AFTER audience narrowing,
/// and requires either registered evidence or an explicit <c>ReportsEvidenceGap</c> on verification/synthesis turns
/// even when the room's evidence catalog is empty.
/// </summary>
public sealed class ResearchStrategy : ICollaborationModeStrategy
{
    public static readonly ResearchStrategy Instance = new();

    public StrategyRef Strategy => ModeStrategies.Research;
    public ImmutableArray<string> Requires => [Capabilities.StrategiesV2];

    static Seat ResolveSynthesizer(RoomSpec room)
    {
        Seat? explicitSynth = null;
        foreach (var seat in room.Seats)
        {
            if (ModeLifecycle.NormalizeRole(seat) is "synthesizer" or "verifier")
            {
                if (explicitSynth is not null) throw new ContractException(ErrorCode.InvalidInput);
                explicitSynth = seat;
            }
        }
        return explicitSynth ?? room.Seats[0];
    }

    public void ValidateRoom(RoomSpec room, bool requireNew = false)
    {
        if (room is null) throw new ContractException(ErrorCode.InvalidInput);
        if (requireNew) room.ValidateNew(); else room.Validate();
        if (room.Strategy != Strategy) throw new ContractException(ErrorCode.InvalidInput);
        ResolveSynthesizer(room);
    }

    public Slot? Next(RoomSpec room, ImmutableArray<SettledSlot> settled)
    {
        ValidateRoom(room, requireNew: false);
        int slot = ModeLifecycle.CountSuccesses(room, settled);
        int seats = room.Seats.Length;
        int regular = seats * room.Limits.MaxRounds;
        int totalSlots = Math.Min(regular + 1, room.Limits.MaxTurns);
        if (slot >= totalSlots) return null;

        if (slot == regular)
        {
            var synthesizer = ResolveSynthesizer(room);
            return new(synthesizer.AgentId, room.Limits.MaxRounds, TurnPurpose.Synthesis, synthesizer.Role);
        }

        var seat = room.Seats[slot % seats];
        int round = Math.Min(slot / seats + 1, room.Limits.MaxRounds);
        bool initial = slot < seats;
        return new(seat.AgentId, round, initial ? TurnPurpose.InitialAssessment : TurnPurpose.PeerReply, seat.Role);
    }

    public string DescribePhase(RoomSpec room, Slot slot) => slot.Purpose switch
    {
        TurnPurpose.InitialAssessment => "independent-hypothesis",
        TurnPurpose.Synthesis => "research-synthesis",
        _ => "evidence-verification"
    };

    public ImmutableArray<ModeMessage> FilterContext(
        RoomSpec room,
        Slot slot,
        IReadOnlyList<ModeMessage> history,
        long preStartCutoff) =>
        ModeLifecycle.FilterStandardContext(slot, history, preStartCutoff);

    public ImmutableHashSet<string>? SeatCapabilityCeiling(Seat seat) => null;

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

        // Narrow an invalid audience first, then STILL enforce all evidence checks so a fabricated
        // citation can never slip through in an operator-visible outcome.
        if (!ModeLifecycle.HasValidAudience(room, outcome))
        {
            outcome = outcome with { Visibility = Visibility.Operator, RecipientIds = [], DiagnosticCode = "routing.invalid" };
        }

        var citations = outcome.Citations.IsDefault ? ImmutableArray<EvidenceCitation>.Empty : outcome.Citations;
        foreach (var citation in citations)
        {
            if (citation is null || !citation.IsStructurallyValid())
                return Reject("evidence.invalid");

            if (!evidenceCatalog.TryGetVisible(citation.SourceId, slot.AgentId, out var source))
                return Reject("evidence.fabricated");

            // The citation's locator must match the authoritative registered source locator exactly.
            if (!string.Equals(citation.Locator, source.Locator, StringComparison.Ordinal))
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

        // Verification and synthesis turns must ALWAYS cite registered evidence or explicitly report
        // an evidence gap, even when the evidence catalog is empty (no ungrounded consensus).
        if (slot.Purpose is TurnPurpose.PeerReply or TurnPurpose.Synthesis &&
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
