using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// Shared deterministic helpers for visibility isolation, context byte budgeting, diagnostic sanitization
/// (Rooms Amendment 3), disagreement retention, capability narrowing and explicit room termination.
/// </summary>
public static class ModeLifecycle
{
    public const string CompletedWithDisagreementReason = "completedWithDisagreement";
    public const string ProviderDiagnosticFallback = "provider.diagnostic";
    public const string CleanupUnverifiedDiagnostic = "runtime.cleanup_unverified";
    public const int BriefReserveBytes = 20_480;

    static readonly Regex DiagnosticShape = new(@"\A[a-z][a-zA-Z0-9_-]*(\.[a-zA-Z0-9_-]+)+\z", RegexOptions.CultureInvariant);

    public static string NormalizeRole(Seat seat) => seat.Role.Trim().ToLowerInvariant();

    public static ImmutableArray<string> AuthoritativeRequiredCapabilities(RoomSpec room, IModeStrategy strategy) =>
        Capabilities.Canonical(room.Requires.Concat(strategy.Requires));

    public static int CountSuccesses(RoomSpec room, ImmutableArray<SettledSlot> settled)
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
        if (ceiling is null) return Capabilities.Canonical(policyGranted);
        return Capabilities.Canonical(policyGranted.Where(ceiling.Contains));
    }

    static readonly JsonSerializerOptions CanonicalJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>
    /// Canonical JSON byte length of a context message list.
    /// </summary>
    public static int MeasureContextBytes(IReadOnlyList<ModeMessage> messages) =>
        JsonSerializer.SerializeToUtf8Bytes(messages, CanonicalJson).Length;

    /// <summary>
    /// Verifies that the pre-start brief fits the room's context budget minus <see cref="BriefReserveBytes"/>,
    /// mirroring v1 <c>Roundtable.AdmitBrief</c>.
    /// </summary>
    public static void AdmitBrief(IReadOnlyList<ModeMessage> preStartBrief, int contextBytes)
    {
        if (preStartBrief is null || preStartBrief.Count == 0)
            throw new ContractException(ErrorCode.InvalidInput);
        int limit = Math.Max(0, contextBytes - BriefReserveBytes);
        if (MeasureContextBytes(preStartBrief) > limit)
            throw new ContractException(ErrorCode.TooLarge);
    }

    /// <summary>
    /// Bounds a slot's visible context to <paramref name="contextBytes"/>, retaining all visible pre-start
    /// brief messages and the longest chronological suffix of post-cutoff messages that fits.
    /// Throws <see cref="ErrorCode.TooLarge"/> if the visible brief itself exceeds <paramref name="contextBytes"/>.
    /// </summary>
    public static ImmutableArray<ModeMessage> BoundContext(
        ImmutableArray<ModeMessage> visible,
        long preStartCutoff,
        int contextBytes)
    {
        if (MeasureContextBytes(visible) <= contextBytes) return visible;

        var brief = new List<ModeMessage>();
        var tail = new Queue<ModeMessage>();
        foreach (var message in visible)
        {
            if (message.Sequence < preStartCutoff) brief.Add(message);
            else tail.Enqueue(message);
        }

        if (MeasureContextBytes(brief) > contextBytes)
            throw new ContractException(ErrorCode.TooLarge);

        while (tail.Count > 0)
        {
            var candidate = new List<ModeMessage>(brief.Count + tail.Count);
            candidate.AddRange(brief);
            candidate.AddRange(tail);
            if (MeasureContextBytes(candidate) <= contextBytes)
                return [.. candidate];
            tail.Dequeue();
        }

        return [.. brief];
    }

    /// <summary>
    /// Rooms Amendment 3: a host-reserved diagnostic (<c>recoveredUnknown</c> or <c>engine.*</c>) or malformed
    /// diagnostic from an untrusted provider is never accepted verbatim.
    /// </summary>
    public static string? SanitizeProviderDiagnostic(string? code, bool allowNull)
    {
        if (code is null) return allowNull ? null : ProviderDiagnosticFallback;
        bool validShape = code is { Length: >= 3 and <= 64 } && DiagnosticShape.IsMatch(code);
        bool reserved = string.Equals(code, RoomReasons.RecoveredUnknown, StringComparison.Ordinal) ||
                        code.StartsWith("engine.", StringComparison.Ordinal);
        return !validShape || reserved ? ProviderDiagnosticFallback : code;
    }

    /// <summary>
    /// Rooms Amendment 3: an adapter's <see cref="TurnStatus.Unknown"/> stays <see cref="TurnStatus.Unknown"/>
    /// with no answer/disagreements/citations; any malformed payload or host-reserved diagnostic becomes
    /// <see cref="ProviderDiagnosticFallback"/>.
    /// </summary>
    public static ModeTurnOutcome SanitizeUnknownOutcome(ModeTurnOutcome raw)
    {
        bool structurallyClean = true;
        try { raw.Validate(); }
        catch (ContractException) { structurallyClean = false; }

        string diagnostic = !structurallyClean
            ? ProviderDiagnosticFallback
            : SanitizeProviderDiagnostic(raw.DiagnosticCode, allowNull: false)!;

        return new ModeTurnOutcome(TurnStatus.Unknown, null, [], Visibility.Room, [], [], diagnostic);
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
        Slot slot,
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
    public static bool HasValidAudience(RoomSpec room, ModeTurnOutcome outcome)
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
    /// Explicitly resolves room status and termination/pause reason from settled records without auto-retrying
    /// failures, replaying Unknown turns, or looping to force consensus.
    /// </summary>
    public static ModeTermination ResolveTermination(
        ICollaborationModeStrategy strategy,
        RoomSpec room,
        ImmutableArray<ModeSettledRecord> settled,
        IReadOnlyList<ModeMessage> history,
        bool operatorCancelled = false,
        bool hostStopped = false,
        bool roomDeadlineReached = false,
        bool contextBudgetExceeded = false,
        int acknowledgedInterruptPrefix = 0)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        strategy.ValidateRoom(room, requireNew: false);
        if (settled.IsDefault || acknowledgedInterruptPrefix < 0 || acknowledgedInterruptPrefix > settled.Length)
            throw new ContractException(ErrorCode.InvalidInput);

        var disagreements = PublicDisagreements(history);
        bool hasDisagreement = !disagreements.IsEmpty;

        // An unacknowledged Unknown pauses with turnUnknown even if deadline or host stop also fired (Amendment 3).
        for (int i = settled.Length - 1; i >= acknowledgedInterruptPrefix; i--)
        {
            if (settled[i].Settled.Status == TurnStatus.Unknown)
                return new(ModeRoomStatus.Paused, RoomReasons.TurnUnknown, disagreements, hasDisagreement);
        }

        if (operatorCancelled)
            return new(ModeRoomStatus.Cancelled, RoomReasons.OperatorCancel, disagreements, hasDisagreement);

        if (roomDeadlineReached)
            return new(ModeRoomStatus.Completed, RoomReasons.RoomDeadline, disagreements, hasDisagreement);

        if (contextBudgetExceeded)
            return new(ModeRoomStatus.Paused, RoomReasons.ContextBudget, disagreements, hasDisagreement);

        for (int i = settled.Length - 1; i >= acknowledgedInterruptPrefix; i--)
        {
            var status = settled[i].Settled.Status;
            if (status == TurnStatus.Success) continue;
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

        var settledSlots = settled.Select(r => r.Settled).ToImmutableArray();
        var next = strategy.Next(room, settledSlots);
        if (next is not null)
            return new(ModeRoomStatus.Running, RoomReasons.OperatorStart, disagreements, hasDisagreement);

        bool synthesisRecorded = settled.Any(r => r.Settled.Status == TurnStatus.Success && r.Settled.Slot.Purpose == TurnPurpose.Synthesis);
        string doneReason = synthesisRecorded
            ? RoomReasons.SynthesisRecorded
            : hasDisagreement ? CompletedWithDisagreementReason : RoomReasons.TurnPlanFinished;
        return new(ModeRoomStatus.Completed, doneReason, disagreements, hasDisagreement);
    }
}
