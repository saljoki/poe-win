using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Sessions;

/// <summary>
/// Runs one provider turn under the session rules: the composition of the registry, an adapter's declared capability, the
/// owner's enablement and the C28 resume authorization. With no session, no declaration or no enablement the turn is the
/// v1 fresh, unpersisted turn. A Resume plan reaches the adapter only for an explicitly named session whose binding is
/// identical, that is resumable, and that C28 authorized. Not routed: C27 composes this behind a feature gate.
/// </summary>
public sealed class NativeSessionTurns
{
    readonly SessionRegistry registry;
    readonly NativeResumeEnablement[] enablements;
    readonly Func<ResumeAuthorization, bool> authorizeResume;
    readonly TimeProvider clock;

    public NativeSessionTurns(SessionRegistry registry, IEnumerable<NativeResumeEnablement> enablements, Func<ResumeAuthorization, bool> authorizeResume,
        TimeProvider? clock = null)
    {
        this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
        ArgumentNullException.ThrowIfNull(enablements);
        this.enablements = [.. enablements];
        this.authorizeResume = authorizeResume ?? throw new ArgumentNullException(nameof(authorizeResume));
        this.clock = clock ?? TimeProvider.System;
        var now = this.clock.GetUtcNow();
        foreach (var e in this.enablements) { if (e is null) throw new ContractException(ErrorCode.InvalidInput); e.Validate(now); }
    }

    static TurnResult Stop(TurnStatus status, string code) => new(status, null, null, code, []);

    /// <summary>
    /// sessionId is the session the operator opened for this seat in this room, or null for a fresh turn. There is no
    /// lookup of a "latest" session: the caller names it or there is none.
    /// </summary>
    public async Task<TurnResult> RunAsync(INativeSessionAdapter adapter, SessionBinding binding, Guid? sessionId, TurnRequest request, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(adapter); ArgumentNullException.ThrowIfNull(binding);
        if (request is null) throw new ContractException(ErrorCode.InvalidInput);
        request.Validate();
        binding.Validate();
        var declaration = adapter.Declaration ?? throw new ContractException(ErrorCode.InvalidInput);
        declaration.Validate();
        // The binding must describe this very turn: its room and agent, and the adapter's provider and profile. A session
        // never carries a turn for another room, agent or client.
        if (binding.RoomId != request.RoomId || binding.AgentId != request.AgentId || binding.ProviderId != declaration.ProviderId ||
            !string.Equals(binding.ExecutionProfile, declaration.ExecutionProfile, StringComparison.Ordinal))
            return Stop(TurnStatus.Denied, "session.binding-request-mismatch");

        // Nothing launches for a turn the caller has already stopped or whose deadline has passed.
        if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled, "session.stopped-before-launch");
        if (request.DeadlineUtc <= clock.GetUtcNow()) return Stop(TurnStatus.TimedOut, "session.deadline-passed");

        if (sessionId is not { } id || !NativeResumeGate.Enabled(declaration, enablements, clock.GetUtcNow()))
            return await Stateless(adapter, request, cancellation);

        var start = registry.BeginTurn(id, binding, request.TurnId);
        switch (start.Kind)
        {
            case TurnStartKind.Refused: return Stop(TurnStatus.Denied, start.Code);
            case TurnStartKind.FreshFallback: return await Stateless(adapter, request, cancellation);
        }
        var plan = new NativeTurnPlan(start.Kind == TurnStartKind.Resume ? NativeTurnKind.Resume : NativeTurnKind.Open, start.NativeHandle);
        if (plan.Kind == NativeTurnKind.Resume && !declaration.Accepts(plan.Handle))
        {
            // A recorded handle outside the declared shape (another build, or written by hand) never leaves, and the session
            // never resumes.
            Settle(id, request.TurnId, TurnEnding.Unknown, null);
            return Stop(TurnStatus.Denied, "session.handle-invalid");
        }

        // C28 decides whether this room may keep a saved conversation at all: before the first, saved turn (Open) and before
        // every resume. A refusal, or a policy that cannot answer, gives the room the v1 fresh, unsaved turn instead; the
        // admitted turn is handed back uncounted, so the session is exactly as it was.
        bool authorized;
        try
        {
            // Whatever happens to the session meanwhile, Recheck below decides before anything launches.
            authorized = registry.Find(id) is { } view &&
                authorizeResume(new(binding, request.TurnId, new SessionHandle(id, binding.RoomId, binding.AgentId, 1, view.ExpiresUtc)));
        }
        catch (Exception) { authorized = false; }
        // Whatever C28 answered, the session may have been revoked, closed, signed out or expired meanwhile, and the
        // caller may have stopped or run out of time: re-read and re-check now, before anything launches, fresh or not.
        if (registry.Recheck(id, binding, request.TurnId, plan.Handle) is { } changed)
        {
            registry.ReleaseTurn(id, request.TurnId);
            return Stop(TurnStatus.Denied, changed);
        }
        if (cancellation.IsCancellationRequested || request.DeadlineUtc <= clock.GetUtcNow())
        {
            registry.ReleaseTurn(id, request.TurnId);
            return cancellation.IsCancellationRequested ? Stop(TurnStatus.Cancelled, "session.stopped-before-launch") : Stop(TurnStatus.TimedOut, "session.deadline-passed");
        }
        if (!authorized)
        {
            // Hand the turn back uncounted; if it is no longer ours to hand back, nothing runs.
            if (!registry.ReleaseTurn(id, request.TurnId)) return Stop(TurnStatus.Denied, "session.turn-changed");
            return await Stateless(adapter, request, cancellation);
        }
        return await Admitted(adapter, plan, id, request, declaration, cancellation);
    }

    // A fresh, unpersisted turn. No session is touched; a client that reports a saved conversation broke the plan.
    static async Task<TurnResult> Stateless(INativeSessionAdapter adapter, TurnRequest request, CancellationToken cancellation)
    {
        NativeTurnOutcome? outcome;
        try { outcome = await adapter.RunAsync(new(NativeTurnKind.Stateless, null), request, cancellation); }
        catch (Exception) { return Stop(TurnStatus.Unknown, "session.adapter-fault"); }
        if (!Valid(outcome)) return Stop(TurnStatus.Unknown, "session.adapter-invalid");
        if (outcome!.Handle is not null) return Stop(TurnStatus.Unknown, "session.stateless-handle");
        return outcome.Result;
    }

    async Task<TurnResult> Admitted(INativeSessionAdapter adapter, NativeTurnPlan plan, Guid id, TurnRequest request, NativeResumeDeclaration declaration,
        CancellationToken cancellation)
    {
        NativeTurnOutcome? outcome;
        try { outcome = await adapter.RunAsync(plan, request, cancellation); }
        catch (Exception)
        {
            // Whatever the client did is unknown: the session is never resumed.
            Settle(id, request.TurnId, TurnEnding.Unknown, null);
            return Stop(TurnStatus.Unknown, "session.adapter-fault");
        }
        if (!Valid(outcome)) { Settle(id, request.TurnId, TurnEnding.Unknown, null); return Stop(TurnStatus.Unknown, "session.adapter-invalid"); }
        var result = outcome!.Result;
        string? handle = outcome.Handle;
        if (plan.Kind == NativeTurnKind.Resume && handle is not null && !string.Equals(handle, plan.Handle, StringComparison.Ordinal))
        {
            // The client continued some other conversation: nothing it said can be attributed to this session.
            Settle(id, request.TurnId, TurnEnding.Unknown, null);
            return Stop(TurnStatus.Unknown, "session.handle-mismatch");
        }
        // Any reported ID, whatever the ending, must be in the declared shape (an empty or malformed one is a broken adapter).
        if (handle is not null && !declaration.Accepts(handle))
        {
            Settle(id, request.TurnId, TurnEnding.Unknown, null);
            return Stop(TurnStatus.Unknown, "session.handle-invalid");
        }
        // A successful Open or Resume must name the conversation the client actually used, in the declared shape. A
        // success without that confirmation cannot be tied to this session.
        if (result.Status == TurnStatus.Success && !declaration.Accepts(handle))
        {
            Settle(id, request.TurnId, TurnEnding.Unknown, null);
            return Stop(TurnStatus.Unknown, handle is null ? "session.handle-unconfirmed" : "session.handle-invalid");
        }
        // A diagnostic never carries a conversation ID out of this layer.
        if (result.DiagnosticCode is { } code && ((plan.Handle is { } ph && code.Contains(ph, StringComparison.OrdinalIgnoreCase)) ||
                                                  (handle is not null && code.Contains(handle, StringComparison.OrdinalIgnoreCase))))
            result = result with { DiagnosticCode = "session.diagnostic-redacted" };
        // Nor does an answer or a dissent: each occurrence is masked with as many '*', so the text stays the same length
        // and still validates.
        string[] ids = [.. new[] { plan.Handle, handle }.Where(h => !string.IsNullOrEmpty(h)).Select(h => h!).Distinct(StringComparer.OrdinalIgnoreCase)];
        string? Mask(string? text) => text is null ? null : ids.Aggregate(text, (t, h) => t.Replace(h, new string('*', h.Length), StringComparison.OrdinalIgnoreCase));
        if (result.Answer is not null || !result.Disagreements.IsDefaultOrEmpty)
            result = result with { Answer = Mask(result.Answer), Disagreements = result.Disagreements.IsDefault ? result.Disagreements : [.. result.Disagreements.Select(d => Mask(d)!)] };
        var ending = result.Status switch {
            TurnStatus.Success => TurnEnding.Success,
            TurnStatus.Unknown => TurnEnding.Unknown,
            // A stop by the caller or the deadline may leave work in the native conversation: never resumed.
            TurnStatus.Cancelled or TurnStatus.TimedOut => TurnEnding.Cancelled,
            _ => TurnEnding.Failed };
        // A new conversation whose ID another session already records means the client reopened an existing one. The
        // registry checks and records in one write transaction, so two first turns reporting the same ID cannot both win.
        if (Settle(id, request.TurnId, ending, ending == TurnEnding.Success && plan.Kind == NativeTurnKind.Open ? handle : null) == SessionRegistry.Settlement.Aliased)
            return Stop(TurnStatus.Unknown, "session.handle-aliased");
        return result;
    }

    static bool Valid(NativeTurnOutcome? outcome)
    {
        if (outcome?.Result is null) return false;
        try { outcome.Result.Validate(); return true; } catch (ContractException) { return false; }
    }

    // A session revoked or closed while its turn ran cannot be settled; the registry already ended it and forgot its
    // handle, so there is nothing left to record.
    SessionRegistry.Settlement Settle(Guid id, Guid turnId, TurnEnding ending, string? handle) => registry.SettleTurn(id, turnId, ending, handle);
}
