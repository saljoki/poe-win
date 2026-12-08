using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Collaboration.Engine.Modes;

/// <summary>
/// Immutable registry of deterministic C18 collaboration strategies implementing C26 <see cref="IModeStrategy"/>.
/// Defaults to <see cref="RoundtableStrategy"/> (<c>roundtable@1</c>) and fails closed with
/// <see cref="ErrorCode.UnsupportedCapability"/> on unknown strategy codes or versions.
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

    readonly ImmutableDictionary<StrategyRef, ICollaborationModeStrategy> strategies;

    public ModeStrategyRegistry(IEnumerable<ICollaborationModeStrategy> strategies)
    {
        ArgumentNullException.ThrowIfNull(strategies);
        var builder = ImmutableDictionary.CreateBuilder<StrategyRef, ICollaborationModeStrategy>();
        foreach (var strategy in strategies)
        {
            if (strategy is null) throw new ContractException(ErrorCode.InvalidInput);
            strategy.Strategy.Validate();
            if (!builder.TryAdd(strategy.Strategy, strategy))
                throw new ContractException(ErrorCode.Conflict);
        }
        if (!builder.ContainsKey(ModeStrategies.Default))
            throw new ContractException(ErrorCode.InvalidInput);
        this.strategies = builder.ToImmutable();
    }

    public ICollaborationModeStrategy DefaultStrategy => strategies[ModeStrategies.Default];

    public IReadOnlyCollection<StrategyRef> SupportedStrategies => strategies.Keys.ToArray();

    public ICollaborationModeStrategy Resolve(StrategyRef? strategy)
    {
        var target = strategy ?? ModeStrategies.Default;
        target.Validate();
        if (!strategies.TryGetValue(target, out var resolved))
            throw new ContractException(ErrorCode.UnsupportedCapability);
        return resolved;
    }
}

/// <summary>Immutable transcript snapshot produced by <see cref="ModeSessionDriver"/>.</summary>
public sealed record ModeTranscript(
    RoomSpec Room,
    ImmutableArray<ModeMessage> Messages,
    ImmutableArray<ModeSettledRecord> SettledRecords,
    ImmutableArray<ImmutableArray<string>> DispatchedCapabilities,
    ModeTermination Termination);

/// <summary>
/// Policy-separated offline session driver for deterministic C18 mode execution and fixture transcripts.
/// Enforces C26 room validation (new vs historical), authoritative room + strategy capability requirements,
/// red-seat capability ceilings, canonical context byte budgets, turn/room deadlines with indeterminate
/// cleanup handling (<c>runtime.cleanup_unverified</c>), and Rooms Amendment 3 diagnostic sanitization.
/// Not wired to any live provider or host route until C15/C27 integration.
/// </summary>
public sealed class ModeSessionDriver
{
    readonly ModeStrategyRegistry registry;
    readonly IModePolicy policy;
    readonly ImmutableDictionary<Guid, IModeParticipant> participants;
    readonly TimeProvider clock;
    readonly TimeSpan cleanupGrace;
    readonly Func<string, bool>? containsCredential;

    public ModeSessionDriver(
        IModePolicy policy,
        IEnumerable<IModeParticipant> participants,
        ModeStrategyRegistry? registry = null,
        TimeProvider? clock = null,
        TimeSpan? cleanupGrace = null,
        Func<string, bool>? containsCredential = null)
    {
        this.policy = policy ?? throw new ArgumentNullException(nameof(policy));
        ArgumentNullException.ThrowIfNull(participants);
        this.registry = registry ?? ModeStrategyRegistry.Default;
        this.participants = participants.ToImmutableDictionary(p => p.AgentId);
        this.clock = clock ?? TimeProvider.System;
        this.cleanupGrace = cleanupGrace ?? TimeSpan.FromMilliseconds(200);
        this.containsCredential = containsCredential;
        if (this.cleanupGrace <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(cleanupGrace));
    }

    public async Task<ModeTranscript> RunAsync(
        RoomSpec room,
        IReadOnlyList<ModeMessage> preStartBrief,
        ModeEvidenceCatalog? evidenceCatalog = null,
        bool admitNewRoom = true,
        CancellationToken cancellation = default)
    {
        if (room is null) throw new ContractException(ErrorCode.InvalidInput);
        var strategy = registry.Resolve(room.Strategy);
        strategy.ValidateRoom(room, requireNew: admitNewRoom);
        ModeLifecycle.AdmitBrief(preStartBrief, room.Limits.ContextBytes);

        foreach (var seat in room.Seats)
        {
            if (!participants.ContainsKey(seat.AgentId))
                throw new ContractException(ErrorCode.Denied);
        }

        var catalog = evidenceCatalog ?? ModeEvidenceCatalog.Empty;
        var history = new List<ModeMessage>(preStartBrief.Count);
        foreach (var briefMessage in preStartBrief)
            history.Add(ModeLifecycle.NormalizeMessage(briefMessage));
        long nextSequence = history.Max(m => m.Sequence) + 1;
        long preStartCutoff = nextSequence;

        var settledRecords = ImmutableArray.CreateBuilder<ModeSettledRecord>();
        var dispatchedCaps = ImmutableArray.CreateBuilder<ImmutableArray<string>>();
        bool operatorCancelled = false;
        bool roomDeadlineReached = false;
        bool contextBudgetExceeded = false;

        var roomDeadline = clock.GetUtcNow().AddSeconds(room.Limits.RoomTimeoutSeconds);
        var requiredCaps = ModeLifecycle.AuthoritativeRequiredCapabilities(room, strategy);

        for (int step = 0; step < room.Limits.MaxTurns; step++)
        {
            if (cancellation.IsCancellationRequested)
            {
                operatorCancelled = true;
                break;
            }

            var now = clock.GetUtcNow();
            if (now >= roomDeadline)
            {
                roomDeadlineReached = true;
                break;
            }

            var currentSlots = settledRecords.Select(r => r.Settled).ToImmutableArray();
            var slot = strategy.Next(room, currentSlots);
            if (slot is null) break;

            string phase = strategy.DescribePhase(room, slot);
            var seat = room.Seats.First(s => s.AgentId == slot.AgentId);
            var ceiling = strategy.SeatCapabilityCeiling(seat);
            var ceilingArray = ceiling is null ? ImmutableArray<string>.Empty : Capabilities.Canonical(ceiling);

            // Pass the authoritative room + strategy requirements into every per-turn policy decision.
            var decision = policy.AuthorizeTurn(new ModePolicyRequest(
                room.RoomId,
                room.ProjectId,
                room.Strategy,
                seat,
                slot,
                phase,
                requiredCaps,
                ceilingArray));

            if (!decision.Permitted)
            {
                settledRecords.Add(new(new(slot, TurnStatus.Denied), phase, decision.Reason));
                dispatchedCaps.Add([]);
                break;
            }

            ImmutableArray<string> grantedCaps;
            try
            {
                ModeCapabilities.ValidateSet(decision.EffectiveCapabilities);
                grantedCaps = Capabilities.Canonical(decision.EffectiveCapabilities);
            }
            catch (ContractException)
            {
                settledRecords.Add(new(new(slot, TurnStatus.Denied), phase, "policy.invalidCapabilities"));
                dispatchedCaps.Add([]);
                break;
            }

            // Enforce all authoritative room & strategy live grants before narrowing or dispatching.
            if (requiredCaps.Any(req => !grantedCaps.Contains(req, StringComparer.Ordinal)))
            {
                settledRecords.Add(new(new(slot, TurnStatus.Denied), phase, "policy.missingRequiredCapability"));
                dispatchedCaps.Add([]);
                break;
            }

            // Apply seat capability ceiling (e.g., red-team zero adversarial permissions).
            var effectiveCaps = ModeLifecycle.NarrowCapabilities(grantedCaps, ceiling);

            ImmutableArray<ModeMessage> context;
            try
            {
                var visible = strategy.FilterContext(room, slot, history, preStartCutoff);
                context = ModeLifecycle.BoundContext(visible, preStartCutoff, room.Limits.ContextBytes);
            }
            catch (ContractException ex) when (ex.Code == ErrorCode.TooLarge)
            {
                contextBudgetExceeded = true;
                break;
            }

            var turnEnd = now.AddSeconds(room.Limits.TurnTimeoutSeconds);
            var effectiveDeadline = turnEnd < roomDeadline ? turnEnd : roomDeadline;
            var remaining = effectiveDeadline - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                if (clock.GetUtcNow() >= roomDeadline) roomDeadlineReached = true;
                else settledRecords.Add(new(new(slot, TurnStatus.TimedOut), phase, "provider.timeout"));
                break;
            }

            dispatchedCaps.Add(effectiveCaps);

            var turnCts = new CancellationTokenSource();
            int turnCancelState = 0; // 0 = idle, 1 = async cancel+dispose claimed, 2 = disposed synchronously
            void TriggerTurnCancel()
            {
                if (Interlocked.CompareExchange(ref turnCancelState, 1, 0) != 0) return;
                _ = Task.Run(() =>
                {
                    try { turnCts.Cancel(); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { }
                    finally
                    {
                        try { turnCts.Dispose(); }
                        catch (Exception ex) when (ex is not OutOfMemoryException) { }
                    }
                });
            }

            void DisposeTurnCtsNonBlocking()
            {
                if (Interlocked.CompareExchange(ref turnCancelState, 2, 0) == 0)
                    turnCts.Dispose();
            }

            // Forward operator cancellation asynchronously so a participant's synchronously blocked token callback
            // can never stall the caller's CancellationTokenSource or prevent cleanupGrace from expiring on time.
            var opCancelRegistration = cancellation.Register(static state => ((Action)state!)(), (Action)TriggerTurnCancel);
            using var stopDelayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            bool turnTimedOut = false;

            Task<ModeTurnOutcome> executionTask;
            try
            {
                executionTask = participants[seat.AgentId].ExecuteAsync(room, slot, phase, context, effectiveCaps, turnCts.Token);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                opCancelRegistration.Unregister();
                DisposeTurnCtsNonBlocking();
                settledRecords.Add(new(new(slot, TurnStatus.Cancelled), phase, "engine.operatorCancel"));
                operatorCancelled = true;
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                opCancelRegistration.Unregister();
                DisposeTurnCtsNonBlocking();
                settledRecords.Add(new(new(slot, TurnStatus.Failed), phase, "provider.failure"));
                break;
            }

            // Wake immediately on either operator cancellation or turn/room deadline without waiting on participant callbacks.
            var stopTrigger = Task.Delay(remaining, clock, stopDelayCts.Token);
            var completed = await Task.WhenAny(executionTask, stopTrigger);
            if (completed != executionTask)
            {
                if (!cancellation.IsCancellationRequested)
                    turnTimedOut = true;
                TriggerTurnCancel();

                var graceDelay = Task.Delay(cleanupGrace, clock);
                var afterGrace = await Task.WhenAny(executionTask, graceDelay);
                if (afterGrace != executionTask)
                {
                    opCancelRegistration.Unregister();
                    // Observe any late fault on the abandoned task so it cannot trigger UnobservedTaskException.
                    _ = executionTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    // Unresponsive participant whose cleanup could not be verified: settle Unknown immediately without blocking on callbacks.
                    settledRecords.Add(new(new(slot, TurnStatus.Unknown), phase, ModeLifecycle.CleanupUnverifiedDiagnostic));
                    break;
                }
            }
            else
            {
                // Stop the internal delay timer cleanly without touching participant callbacks.
                stopDelayCts.Cancel();
            }

            opCancelRegistration.Unregister();
            DisposeTurnCtsNonBlocking();

            ModeTurnOutcome rawOutcome;
            try
            {
                rawOutcome = await executionTask;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                settledRecords.Add(new(new(slot, TurnStatus.Cancelled), phase, "engine.operatorCancel"));
                operatorCancelled = true;
                break;
            }
            catch (OperationCanceledException) when (turnTimedOut || clock.GetUtcNow() >= effectiveDeadline)
            {
                settledRecords.Add(new(new(slot, TurnStatus.TimedOut), phase, "provider.timeout"));
                if (clock.GetUtcNow() >= roomDeadline) roomDeadlineReached = true;
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                settledRecords.Add(new(new(slot, TurnStatus.Failed), phase, "provider.failure"));
                break;
            }

            if (rawOutcome is null)
            {
                settledRecords.Add(new(new(slot, TurnStatus.Failed), phase, "provider.invalidOutcome"));
                break;
            }

            // Amendment 3 / TurnPump.Unverified: Unknown stays Unknown with sanitized diagnostic even if cancellation or deadline fired.
            if (rawOutcome.Status == TurnStatus.Unknown)
            {
                var sanitized = ModeLifecycle.SanitizeUnknownOutcome(rawOutcome, containsCredential);
                settledRecords.Add(new(new(slot, TurnStatus.Unknown), phase, sanitized.DiagnosticCode));
                break;
            }

            if (cancellation.IsCancellationRequested)
            {
                settledRecords.Add(new(new(slot, TurnStatus.Cancelled), phase, "engine.operatorCancel"));
                operatorCancelled = true;
                break;
            }

            if (turnTimedOut || clock.GetUtcNow() >= effectiveDeadline)
            {
                settledRecords.Add(new(new(slot, TurnStatus.TimedOut), phase, "provider.timeout"));
                if (clock.GetUtcNow() >= roomDeadline) roomDeadlineReached = true;
                break;
            }

            ModeOutcomeDecision evaluated;
            try
            {
                evaluated = strategy.EvaluateOutcome(room, slot, rawOutcome, history, catalog);
            }
            catch (ContractException)
            {
                settledRecords.Add(new(new(slot, TurnStatus.Failed), phase, "provider.invalidOutcome"));
                break;
            }

            var finalOutcome = evaluated.EffectiveOutcome;
            string? screenedDiagnostic = ModeLifecycle.SanitizeProviderDiagnostic(
                evaluated.DiagnosticCode ?? finalOutcome.DiagnosticCode,
                allowNull: true,
                containsCredential);

            if (!evaluated.Accepted || finalOutcome.Status != TurnStatus.Success)
            {
                settledRecords.Add(new(new(slot, finalOutcome.Status), phase, screenedDiagnostic));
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
                phase,
                finalOutcome.Answer!,
                finalOutcome.Disagreements,
                citations));

            settledRecords.Add(new(new(slot, TurnStatus.Success), phase, screenedDiagnostic));
        }

        var finalRecords = settledRecords.ToImmutable();
        var termination = ModeLifecycle.ResolveTermination(
            strategy,
            room,
            finalRecords,
            history,
            operatorCancelled: operatorCancelled,
            roomDeadlineReached: roomDeadlineReached,
            contextBudgetExceeded: contextBudgetExceeded);

        return new(room, [.. history], finalRecords, dispatchedCaps.ToImmutable(), termination);
    }
}
