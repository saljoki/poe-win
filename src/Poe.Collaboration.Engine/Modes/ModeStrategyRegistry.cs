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

            // Recheck operator cancellation and room deadline immediately after authorization before acting on policy output.
            if (cancellation.IsCancellationRequested)
            {
                operatorCancelled = true;
                break;
            }
            if (clock.GetUtcNow() >= roomDeadline)
            {
                roomDeadlineReached = true;
                break;
            }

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

            // Recheck operator cancellation and absolute deadline after context prep, before queueing dispatch.
            if (cancellation.IsCancellationRequested)
            {
                operatorCancelled = true;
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

            const int DispatchQueued = 0;
            const int DispatchStarted = 1;
            const int DispatchWithdrawn = 2;

            var turnCts = new CancellationTokenSource();
            var cancelFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var opCancelledTcs = new TaskCompletionSource(TaskCreationOptions.None);
            int dispatchState = DispatchQueued;
            int turnCancelState = 0; // 0 = idle, 1 = async cancel claimed, 2 = disposed synchronously
            int turnTimedOutFlag = 0;

            void TriggerTurnCancel()
            {
                if (Interlocked.CompareExchange(ref turnCancelState, 1, 0) != 0) return;
                // Cancel asynchronously without disposing turnCts yet, so ongoing participant cleanup can still
                // inspect turnCts.Token (including WaitHandle) without hitting ObjectDisposedException.
                _ = Task.Run(() =>
                {
                    try { turnCts.Cancel(); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { }
                    finally { cancelFinished.TrySetResult(); }
                });
            }

            void OnStopSignal(bool isTimeout)
            {
                if (isTimeout && !cancellation.IsCancellationRequested)
                    Volatile.Write(ref turnTimedOutFlag, 1);

                // Mutually exclusive start vs withdrawal: if the queued turn has not started yet, withdraw it
                // atomically so it can never invoke the participant even after the worker queue drains.
                int prior = Interlocked.CompareExchange(ref dispatchState, DispatchWithdrawn, DispatchQueued);
                if (prior == DispatchStarted)
                    TriggerTurnCancel();

                if (!isTimeout)
                    opCancelledTcs.TrySetResult();
            }

            void ScheduleTurnCtsCleanup(Task execution)
            {
                if (Interlocked.CompareExchange(ref turnCancelState, 2, 0) == 0)
                {
                    turnCts.Dispose();
                    return;
                }
                _ = Task.WhenAll(cancelFinished.Task, execution).ContinueWith(
                    static (t, state) =>
                    {
                        _ = t.Exception;
                        try { ((CancellationTokenSource)state!).Dispose(); }
                        catch (Exception ex) when (ex is not OutOfMemoryException) { }
                    },
                    turnCts,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            // Single Amendment 3 rule 2 settlement path for every non-Unknown outcome after dispatch/queueing.
            void SettleNonUnknown(TurnStatus fallbackStatus, string? fallbackDiagnostic)
            {
                if (cancellation.IsCancellationRequested)
                {
                    settledRecords.Add(new(new(slot, TurnStatus.Cancelled), phase, "engine.operatorCancel"));
                    operatorCancelled = true;
                    return;
                }
                if (Volatile.Read(ref turnTimedOutFlag) != 0 || clock.GetUtcNow() >= effectiveDeadline)
                {
                    settledRecords.Add(new(new(slot, TurnStatus.TimedOut), phase, "provider.timeout"));
                    if (clock.GetUtcNow() >= roomDeadline) roomDeadlineReached = true;
                    return;
                }
                settledRecords.Add(new(new(slot, fallbackStatus), phase, fallbackDiagnostic));
            }

            // Start both cancellation forwarding and the deadline timer BEFORE queueing the participant so
            // synchronous startup work cannot extend the turn deadline or block the driver's stop/grace path.
            var opCancelRegistration = cancellation.Register(static state => ((Action)state!)(), (Action)(() => OnStopSignal(isTimeout: false)));
            using var stopDelayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var stopTrigger = Task.Delay(remaining, clock, stopDelayCts.Token);
            _ = stopTrigger.ContinueWith(
                t =>
                {
                    if (t.Status == TaskStatus.RanToCompletion && !cancellation.IsCancellationRequested)
                        OnStopSignal(isTimeout: true);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            // If stop/deadline already withdrew this turn before queueing, settle immediately without touching the pool.
            if (Volatile.Read(ref dispatchState) == DispatchWithdrawn)
            {
                stopDelayCts.Cancel();
                opCancelRegistration.Unregister();
                ScheduleTurnCtsCleanup(Task.CompletedTask);
                SettleNonUnknown(TurnStatus.TimedOut, "provider.timeout");
                break;
            }

            var participant = participants[seat.AgentId];
            var executionTask = Task.Run(() =>
            {
                // Recheck the original operator token and absolute deadline after any queue wait, then atomically
                // claim Started. If withdrawn before starting, return cleanly without invoking the participant.
                if (cancellation.IsCancellationRequested ||
                    Volatile.Read(ref turnTimedOutFlag) != 0 ||
                    clock.GetUtcNow() >= effectiveDeadline)
                {
                    Interlocked.CompareExchange(ref dispatchState, DispatchWithdrawn, DispatchQueued);
                    return Task.FromResult<ModeTurnOutcome>(null!);
                }
                if (Interlocked.CompareExchange(ref dispatchState, DispatchStarted, DispatchQueued) != DispatchQueued)
                {
                    return Task.FromResult<ModeTurnOutcome>(null!);
                }
                return participant.ExecuteAsync(room, slot, phase, context, effectiveCaps, turnCts.Token);
            }, CancellationToken.None);

            // Wake immediately on either operator cancellation or turn/room deadline without waiting on participant callbacks.
            var completed = await Task.WhenAny(executionTask, stopTrigger, opCancelledTcs.Task);
            if (completed != executionTask)
            {
                OnStopSignal(isTimeout: !cancellation.IsCancellationRequested);

                // If withdrawal beat invocation, the participant never started and can never start: settle Cancelled
                // or TimedOut directly with zero dispatches and no unverified-cleanup Unknown.
                if (Volatile.Read(ref dispatchState) == DispatchWithdrawn)
                {
                    stopDelayCts.Cancel();
                    opCancelRegistration.Unregister();
                    ScheduleTurnCtsCleanup(executionTask);
                    SettleNonUnknown(TurnStatus.TimedOut, "provider.timeout");
                    break;
                }

                // Participant genuinely started: grant bounded cleanupGrace before settling Unknown/cleanup_unverified.
                var graceDelay = Task.Delay(cleanupGrace, clock);
                var afterGrace = await Task.WhenAny(executionTask, graceDelay);
                if (afterGrace != executionTask)
                {
                    opCancelRegistration.Unregister();
                    ScheduleTurnCtsCleanup(executionTask);
                    dispatchedCaps.Add(effectiveCaps);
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
            ScheduleTurnCtsCleanup(executionTask);

            if (Volatile.Read(ref dispatchState) == DispatchWithdrawn)
            {
                SettleNonUnknown(TurnStatus.TimedOut, "provider.timeout");
                break;
            }

            dispatchedCaps.Add(effectiveCaps);

            ModeTurnOutcome rawOutcome;
            try
            {
                rawOutcome = await executionTask;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                SettleNonUnknown(TurnStatus.Failed, "provider.failure");
                break;
            }

            if (rawOutcome is null)
            {
                SettleNonUnknown(TurnStatus.Failed, "provider.invalidOutcome");
                break;
            }

            // Amendment 3 rule 1: explicit Unknown stays Unknown with sanitized diagnostic even if cancel or deadline fired.
            if (rawOutcome.Status == TurnStatus.Unknown)
            {
                var sanitized = ModeLifecycle.SanitizeUnknownOutcome(rawOutcome, containsCredential);
                settledRecords.Add(new(new(slot, TurnStatus.Unknown), phase, sanitized.DiagnosticCode));
                break;
            }

            if (cancellation.IsCancellationRequested ||
                Volatile.Read(ref turnTimedOutFlag) != 0 ||
                clock.GetUtcNow() >= effectiveDeadline)
            {
                SettleNonUnknown(TurnStatus.TimedOut, "provider.timeout");
                break;
            }

            ModeOutcomeDecision evaluated;
            try
            {
                evaluated = strategy.EvaluateOutcome(room, slot, rawOutcome, history, catalog);
            }
            catch (ContractException)
            {
                SettleNonUnknown(TurnStatus.Failed, "provider.invalidOutcome");
                break;
            }

            var finalOutcome = evaluated.EffectiveOutcome;
            if (!evaluated.Accepted || finalOutcome.Status != TurnStatus.Success)
            {
                string? screenedFailureDiag = ModeLifecycle.SanitizeProviderDiagnostic(
                    evaluated.DiagnosticCode ?? finalOutcome.DiagnosticCode,
                    allowNull: true,
                    containsCredential);
                if (finalOutcome.Status == TurnStatus.Unknown)
                    settledRecords.Add(new(new(slot, TurnStatus.Unknown), phase, screenedFailureDiag));
                else
                    SettleNonUnknown(finalOutcome.Status, screenedFailureDiag);
                break;
            }

            // Rooms reply screening: never publish a successful reply whose answer, disagreements, citations,
            // or explicit reply.sensitive marker fail screening.
            bool replySensitive =
                string.Equals(rawOutcome.DiagnosticCode, "reply.sensitive", StringComparison.Ordinal) ||
                string.Equals(finalOutcome.DiagnosticCode, "reply.sensitive", StringComparison.Ordinal) ||
                string.Equals(evaluated.DiagnosticCode, "reply.sensitive", StringComparison.Ordinal) ||
                ModeLifecycle.IsSensitiveReplyContent(rawOutcome, containsCredential) ||
                ModeLifecycle.IsSensitiveReplyContent(finalOutcome, containsCredential);

            string? screenedDiagnostic = replySensitive
                ? "reply.sensitive"
                : ModeLifecycle.SanitizeProviderDiagnostic(
                    evaluated.DiagnosticCode ?? finalOutcome.DiagnosticCode,
                    allowNull: true,
                    containsCredential);

            // Amendment 3 rule 2: apply identical stop/deadline settlement precedence after screening for both
            // accepted and rejected/throwing-screen replies, before committing any failure or publishing a message.
            if (cancellation.IsCancellationRequested ||
                Volatile.Read(ref turnTimedOutFlag) != 0 ||
                clock.GetUtcNow() >= effectiveDeadline)
            {
                SettleNonUnknown(TurnStatus.TimedOut, "provider.timeout");
                break;
            }

            if (replySensitive)
            {
                settledRecords.Add(new(new(slot, TurnStatus.Failed), phase, "reply.sensitive"));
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
