using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// Immutable registry of deterministic C18 collaboration strategies.
/// Defaults to <see cref="RoundtableStrategy"/> (<c>roundtable@1</c>) and fails closed on unknown strategy codes/versions.
/// </summary>
public sealed class ModeStrategyRegistry
{
    public static readonly ModeStrategyRegistry Default = new(
    [
        RoundtableStrategy.Instance,
        DebateStrategy.Instance,
        LeadSpecialistsStrategy.Instance,
        ResearchStrategy.Instance,
        RedTeamStrategy.Instance
    ]);

    readonly ImmutableDictionary<StrategyRef, IModeStrategy> strategies;

    public ModeStrategyRegistry(IEnumerable<IModeStrategy> strategies)
    {
        ArgumentNullException.ThrowIfNull(strategies);
        var builder = ImmutableDictionary.CreateBuilder<StrategyRef, IModeStrategy>();
        foreach (var strategy in strategies)
        {
            if (strategy is null) throw new ContractException(ErrorCode.InvalidInput);
            strategy.Strategy.Validate();
            if (!builder.TryAdd(strategy.Strategy, strategy))
                throw new ContractException(ErrorCode.Conflict);
        }
        if (!builder.ContainsKey(StrategyRef.Default))
            throw new ContractException(ErrorCode.InvalidInput);
        this.strategies = builder.ToImmutable();
    }

    public IModeStrategy DefaultStrategy => strategies[StrategyRef.Default];

    public IReadOnlyCollection<StrategyRef> SupportedStrategies => strategies.Keys.ToArray();

    public IModeStrategy Resolve(StrategyRef? strategy)
    {
        var target = strategy ?? StrategyRef.Default;
        target.Validate();
        if (!strategies.TryGetValue(target, out var resolved))
            throw new ContractException(ErrorCode.Denied);
        return resolved;
    }
}

/// <summary>Immutable transcript snapshot produced by <see cref="ModeSessionDriver"/>.</summary>
public sealed record ModeTranscript(
    ModeRoomSpec Room,
    ImmutableArray<ModeMessage> Messages,
    ImmutableArray<SettledModeSlot> SettledSlots,
    ImmutableArray<ImmutableArray<string>> DispatchedCapabilities,
    ModeTermination Termination);

/// <summary>
/// Policy-separated offline session driver for deterministic C18 mode execution and fixture transcripts.
/// Keeps scheduling pure (<see cref="IModeStrategy.Next"/>), consults <see cref="IModePolicy"/> before every turn,
/// enforces mode capability ceilings, preserves <see cref="TurnStatus.Unknown"/> without replay, and bounds all work.
/// Not wired to any live provider or host route until C15/C27 integration.
/// </summary>
public sealed class ModeSessionDriver
{
    readonly ModeStrategyRegistry registry;
    readonly IModePolicy policy;
    readonly ImmutableDictionary<Guid, IModeParticipant> participants;

    public ModeSessionDriver(
        IModePolicy policy,
        IEnumerable<IModeParticipant> participants,
        ModeStrategyRegistry? registry = null)
    {
        this.policy = policy ?? throw new ArgumentNullException(nameof(policy));
        ArgumentNullException.ThrowIfNull(participants);
        this.registry = registry ?? ModeStrategyRegistry.Default;
        this.participants = participants.ToImmutableDictionary(p => p.AgentId);
    }

    public async Task<ModeTranscript> RunAsync(
        ModeRoomSpec room,
        IReadOnlyList<ModeMessage> preStartBrief,
        ModeEvidenceCatalog? evidenceCatalog = null,
        CancellationToken cancellation = default)
    {
        if (room is null) throw new ContractException(ErrorCode.InvalidInput);
        if (preStartBrief is null || preStartBrief.Count == 0)
            throw new ContractException(ErrorCode.InvalidInput);

        var strategy = registry.Resolve(room.Strategy);
        room.Validate();
        strategy.ValidateRoom(room);

        foreach (var seat in room.Seats)
        {
            if (!participants.ContainsKey(seat.AgentId))
                throw new ContractException(ErrorCode.Denied);
        }

        var catalog = evidenceCatalog ?? ModeEvidenceCatalog.Empty;
        var history = new List<ModeMessage>(preStartBrief);
        long nextSequence = history.Max(m => m.Sequence) + 1;
        long preStartCutoff = nextSequence;

        var settled = ImmutableArray.CreateBuilder<SettledModeSlot>();
        var dispatchedCaps = ImmutableArray.CreateBuilder<ImmutableArray<string>>();
        bool operatorCancelled = false;

        // Hard finite loop ceiling: at most MaxTurns dispatches (no auto-retry on non-success turns).
        for (int step = 0; step < room.Limits.MaxTurns; step++)
        {
            if (cancellation.IsCancellationRequested)
            {
                operatorCancelled = true;
                break;
            }

            var currentSettled = settled.ToImmutable();
            var slot = strategy.Next(room, currentSettled);
            if (slot is null) break;

            var seat = room.Seats.First(s => s.AgentId == slot.AgentId);
            var ceiling = strategy.SeatCapabilityCeiling(seat);
            var ceilingArray = ceiling is null ? ImmutableArray<string>.Empty : ModeCapabilities.Canonical(ceiling);

            var decision = policy.AuthorizeTurn(new ModePolicyRequest(
                room.RoomId,
                room.ProjectId,
                room.Strategy,
                seat,
                slot,
                strategy.Requires,
                ceilingArray));

            if (!decision.Permitted)
            {
                settled.Add(new(slot, TurnStatus.Denied, decision.Reason));
                dispatchedCaps.Add([]);
                break;
            }

            var effectiveCaps = ModeLifecycle.NarrowCapabilities(decision.EffectiveCapabilities, ceiling);
            if (strategy.Requires.Any(req => !effectiveCaps.Contains(req, StringComparer.Ordinal)))
            {
                settled.Add(new(slot, TurnStatus.Denied, "policy.missingStrategyCapability"));
                dispatchedCaps.Add(effectiveCaps);
                break;
            }

            var context = strategy.FilterContext(room, slot, history, preStartCutoff);
            dispatchedCaps.Add(effectiveCaps);

            ModeTurnOutcome rawOutcome;
            try
            {
                rawOutcome = await participants[seat.AgentId].ExecuteAsync(room, slot, context, effectiveCaps, cancellation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                settled.Add(new(slot, TurnStatus.Cancelled, "engine.operatorCancel"));
                operatorCancelled = true;
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                settled.Add(new(slot, TurnStatus.Failed, "provider.failure"));
                break;
            }

            if (rawOutcome is null)
            {
                settled.Add(new(slot, TurnStatus.Failed, "provider.invalidOutcome"));
                break;
            }

            // Preserve adapter Unknown unconditionally without rewriting to Cancelled or replaying.
            if (rawOutcome.Status == TurnStatus.Unknown)
            {
                settled.Add(new(slot, TurnStatus.Unknown, rawOutcome.DiagnosticCode ?? "provider.unknown"));
                break;
            }

            if (cancellation.IsCancellationRequested)
            {
                settled.Add(new(slot, TurnStatus.Cancelled, "engine.operatorCancel"));
                operatorCancelled = true;
                break;
            }

            ModeOutcomeDecision evaluated;
            try
            {
                evaluated = strategy.EvaluateOutcome(room, slot, rawOutcome, history, catalog);
            }
            catch (ContractException)
            {
                settled.Add(new(slot, TurnStatus.Failed, "provider.invalidOutcome"));
                break;
            }
            var finalOutcome = evaluated.EffectiveOutcome;

            if (!evaluated.Accepted || finalOutcome.Status != TurnStatus.Success)
            {
                settled.Add(new(slot, finalOutcome.Status, evaluated.DiagnosticCode ?? finalOutcome.DiagnosticCode));
                break;
            }

            var kind = slot.Purpose == TurnPurpose.Synthesis ? MessageKind.Synthesis : MessageKind.Proposal;
            var recipients = finalOutcome.RecipientIds.IsDefault ? ImmutableArray<Guid>.Empty : finalOutcome.RecipientIds;
            var citations = finalOutcome.Citations.IsDefault ? ImmutableArray<EvidenceCitation>.Empty : finalOutcome.Citations;
            history.Add(new ModeMessage(
                nextSequence++,
                Guid.NewGuid(),
                SenderKind.Agent,
                slot.AgentId,
                recipients,
                kind,
                finalOutcome.Visibility,
                slot.Round,
                slot.Phase,
                finalOutcome.Answer!,
                finalOutcome.Disagreements,
                citations));

            settled.Add(new(slot, TurnStatus.Success, evaluated.DiagnosticCode));
        }

        var finalSettled = settled.ToImmutable();
        var termination = ModeLifecycle.ResolveTermination(
            strategy,
            room,
            finalSettled,
            history,
            operatorCancelled: operatorCancelled);

        return new(room, [.. history], finalSettled, dispatchedCaps.ToImmutable(), termination);
    }
}
