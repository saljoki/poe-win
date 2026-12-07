using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// Shared deterministic helpers for visibility isolation, disagreement retention, capability narrowing
/// and explicit room termination across all C18 collaboration modes.
/// </summary>
public static class ModeLifecycle
{
    public const string CompletedWithDisagreementReason = "completedWithDisagreement";

    public static int CountSuccesses(ModeRoomSpec room, ImmutableArray<SettledModeSlot> settled)
    {
        if (settled.IsDefault) throw new ContractException(ErrorCode.InvalidInput);
        int successes = 0;
        foreach (var entry in settled)
        {
            if (entry is null || entry.Slot is null || !Enum.IsDefined(entry.Status))
                throw new ContractException(ErrorCode.InvalidInput);
            if (!room.Seats.Any(s => s.AgentId == entry.Slot.AgentId))
                throw new ContractException(ErrorCode.InvalidInput);
            if (entry.Status == TurnStatus.Success)
            {
                successes++;
                if (successes > room.Limits.MaxTurns)
                    throw new ContractException(ErrorCode.InvalidInput);
            }
        }
        return successes;
    }

    /// <summary>
    /// Intersects host-policy grants with a mode's seat capability ceiling so a mode can never widen
    /// C28 grants and always enforces stricter role ceilings (e.g. zero adversarial permissions for red seats).
    /// </summary>
    public static ImmutableArray<string> NarrowCapabilities(
        ImmutableArray<string> policyGranted,
        ImmutableHashSet<string>? ceiling)
    {
        ModeCapabilities.ValidateSet(policyGranted);
        if (ceiling is null) return ModeCapabilities.Canonical(policyGranted);
        return ModeCapabilities.Canonical(policyGranted.Where(ceiling.Contains));
    }

    /// <summary>
    /// Base message visibility check: operator-only messages are never visible to any agent;
    /// recipient-scoped messages are visible only to their sender and explicit recipients.
    /// </summary>
    public static bool IsBaseVisible(ModeMessage message, Guid agentId)
    {
        if (message.Visibility == Visibility.Operator) return false;
        if (message.Visibility == Visibility.Room) return true;
        if (message.Visibility == Visibility.Recipients)
        {
            bool isRecipient = !message.RecipientIds.IsDefault && message.RecipientIds.Contains(agentId);
            bool isSender = message.SenderKind == SenderKind.Agent && message.SenderId == agentId;
            return isRecipient || isSender;
        }
        return false;
    }

    /// <summary>
    /// Standard visibility filter enforcing frozen pre-start brief isolation for <see cref="TurnPurpose.InitialAssessment"/>
    /// and room/recipient visibility for subsequent turns.
    /// </summary>
    public static ImmutableArray<ModeMessage> FilterStandardContext(
        ModeSlot slot,
        IReadOnlyList<ModeMessage> history,
        long preStartCutoff)
    {
        var result = ImmutableArray.CreateBuilder<ModeMessage>();
        foreach (var message in history)
        {
            if (slot.Purpose == TurnPurpose.InitialAssessment && message.Sequence >= preStartCutoff)
                continue;
            if (!IsBaseVisible(message, slot.AgentId))
                continue;
            result.Add(message);
        }
        return result.ToImmutable();
    }

    /// <summary>
    /// Collects distinct public unresolved disagreements from room-visible agent turns.
    /// Private (recipient-scoped) and operator-only disagreements never leak into public synthesis.
    /// </summary>
    public static ImmutableArray<string> PublicDisagreements(IReadOnlyList<ModeMessage> history)
    {
        var distinct = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var msg in history)
        {
            if (msg.SenderKind != SenderKind.Agent || msg.Visibility != Visibility.Room || msg.Disagreements.IsDefaultOrEmpty)
                continue;
            foreach (var item in msg.Disagreements)
            {
                if (!string.IsNullOrWhiteSpace(item) && seen.Add(item))
                    distinct.Add(item);
            }
        }
        return [.. distinct];
    }

    /// <summary>
    /// Preserves all prior public unresolved disagreements on a synthesis outcome even if the
    /// synthesizer attempted to claim consensus, capped at <see cref="ModeTurnOutcome.MaxDisagreements"/>.
    /// </summary>
    public static ModeTurnOutcome PreservePublicDisagreements(
        ModeTurnOutcome outcome,
        IReadOnlyList<ModeMessage> priorHistory)
    {
        if (outcome.Status != TurnStatus.Success) return outcome;
        var priorPublic = PublicDisagreements(priorHistory);
        if (priorPublic.IsEmpty) return outcome;

        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var own in outcome.Disagreements)
        {
            if (seen.Add(own)) merged.Add(own);
        }
        foreach (var item in priorPublic)
        {
            if (merged.Count >= ModeTurnOutcome.MaxDisagreements) break;
            if (seen.Add(item)) merged.Add(item);
        }

        // A synthesis cannot claim consensus while public unresolved disagreements remain.
        return outcome with
        {
            Disagreements = [.. merged],
            ClaimsConsensus = false
        };
    }

    /// <summary>
    /// Validates audience routing for an agent message: recipients must all be seated in the room.
    /// An invalid audience never silently broadens to room visibility.
    /// </summary>
    public static bool HasValidAudience(ModeRoomSpec room, ModeTurnOutcome outcome)
    {
        if (outcome.Visibility == Visibility.Room) return outcome.RecipientIds.IsDefaultOrEmpty;
        if (outcome.Visibility == Visibility.Operator) return outcome.RecipientIds.IsDefaultOrEmpty;
        if (outcome.Visibility == Visibility.Recipients)
        {
            if (outcome.RecipientIds.IsDefaultOrEmpty) return false;
            return outcome.RecipientIds.All(id => room.Seats.Any(s => s.AgentId == id));
        }
        return false;
    }

    /// <summary>
    /// Explicitly resolves room status and termination/pause reason from settled slots without auto-retrying
    /// failures, replaying Unknown turns, or looping to force consensus.
    /// </summary>
    public static ModeTermination ResolveTermination(
        IModeStrategy strategy,
        ModeRoomSpec room,
        ImmutableArray<SettledModeSlot> settled,
        IReadOnlyList<ModeMessage> history,
        bool operatorCancelled = false,
        bool hostStopped = false,
        int acknowledgedInterruptPrefix = 0)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        room.Validate();
        strategy.ValidateRoom(room);
        if (settled.IsDefault || acknowledgedInterruptPrefix < 0 || acknowledgedInterruptPrefix > settled.Length)
            throw new ContractException(ErrorCode.InvalidInput);

        var disagreements = PublicDisagreements(history);
        bool hasDisagreement = !disagreements.IsEmpty;

        if (operatorCancelled)
            return new(ModeRoomStatus.Cancelled, RoomReasons.OperatorCancel, disagreements, hasDisagreement);

        // Inspect unacknowledged non-success outcomes after the last operator start/resume.
        for (int i = settled.Length - 1; i >= acknowledgedInterruptPrefix; i--)
        {
            var status = settled[i].Status;
            if (status == TurnStatus.Success) continue;
            if (status == TurnStatus.Unknown)
                return new(ModeRoomStatus.Paused, RoomReasons.TurnUnknown, disagreements, hasDisagreement);
            if (status == TurnStatus.Cancelled)
            {
                string reason = settled[i].DiagnosticCode == "engine.hostStopped" || hostStopped
                    ? RoomReasons.HostStopped
                    : RoomReasons.OperatorCancel;
                var roomStatus = reason == RoomReasons.OperatorCancel ? ModeRoomStatus.Cancelled : ModeRoomStatus.Paused;
                return new(roomStatus, reason, disagreements, hasDisagreement);
            }
            string pauseReason = status switch
            {
                TurnStatus.UsageLimited => RoomReasons.UsageLimited,
                TurnStatus.AuthRequired => RoomReasons.AuthRequired,
                TurnStatus.TimedOut => RoomReasons.TimedOut,
                TurnStatus.Denied => RoomReasons.PolicyDenied,
                _ => RoomReasons.TurnFailed
            };
            return new(ModeRoomStatus.Paused, pauseReason, disagreements, hasDisagreement);
        }

        if (hostStopped)
            return new(ModeRoomStatus.Paused, RoomReasons.HostStopped, disagreements, hasDisagreement);

        var next = strategy.Next(room, settled);
        if (next is not null)
            return new(ModeRoomStatus.Running, RoomReasons.OperatorStart, disagreements, hasDisagreement);

        bool synthesisRecorded = settled.Any(s => s.Status == TurnStatus.Success && s.Slot.Purpose == TurnPurpose.Synthesis);
        string doneReason = synthesisRecorded
            ? RoomReasons.SynthesisRecorded
            : hasDisagreement ? CompletedWithDisagreementReason : RoomReasons.TurnPlanFinished;
        return new(ModeRoomStatus.Completed, doneReason, disagreements, hasDisagreement);
    }
}
