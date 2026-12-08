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
        foreach (var e in this.enablements) { if (e is null) throw new ContractException(ErrorCode.InvalidInput); e.Validate(); }
        this.authorizeResume = authorizeResume ?? throw new ArgumentNullException(nameof(authorizeResume));
        this.clock = clock ?? TimeProvider.System;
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

        if (sessionId is not { } id || !NativeResumeGate.Enabled(declaration, enablements, clock.GetUtcNow()))
            return await Stateless(adapter, request, cancellation);

        var start = registry.BeginTurn(id, binding, request.TurnId);
        switch (start.Kind)
        {
            case TurnStartKind.Refused: return Stop(TurnStatus.Denied, start.Code);
            case TurnStartKind.FreshFallback: return await Stateless(adapter, request, cancellation);
            case TurnStartKind.Fresh: return await Admitted(adapter, new(NativeTurnKind.Open, null), id, request, declaration, cancellation);
        }

        // Resume. The handle was accepted in this declaration's shape when it was recorded; check again before it leaves.
        bool authorized;
        try
        {
            var view = registry.Find(id) ?? throw new ContractException(ErrorCode.Conflict);
            authorized = declaration.Accepts(start.NativeHandle) &&
                authorizeResume(new(binding, request.TurnId, new SessionHandle(id, binding.RoomId, binding.AgentId, 1, view.ExpiresUtc)));
        }
        catch (Exception) { authorized = false; }   // A policy that cannot answer has not authorized anything.
        if (!authorized)
        {
            // Nothing ran: settle as Failed, which keeps the session and its recorded conversation as they were.
            Settle(id, request.TurnId, TurnEnding.Failed, null);
            return Stop(TurnStatus.Denied, "session.resume-denied");
        }
        return await Admitted(adapter, new(NativeTurnKind.Resume, start.NativeHandle), id, request, declaration, cancellation);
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
        // A successful Open or Resume must name the conversation the client actually used, in the declared shape. A
        // success without that confirmation cannot be tied to this session.
        if (result.Status == TurnStatus.Success && !declaration.Accepts(handle))
        {
            Settle(id, request.TurnId, TurnEnding.Unknown, null);
            return Stop(TurnStatus.Unknown, handle is null ? "session.handle-unconfirmed" : "session.handle-invalid");
        }
        var ending = result.Status switch {
            TurnStatus.Success => TurnEnding.Success,
            TurnStatus.Unknown => TurnEnding.Unknown,
            // A stop by the caller or the deadline may leave work in the native conversation: never resumed.
            TurnStatus.Cancelled or TurnStatus.TimedOut => TurnEnding.Cancelled,
            _ => TurnEnding.Failed };
        Settle(id, request.TurnId, ending, ending == TurnEnding.Success && plan.Kind == NativeTurnKind.Open ? handle : null);
        return result;
    }

    static bool Valid(NativeTurnOutcome? outcome)
    {
        if (outcome?.Result is null) return false;
        try { outcome.Result.Validate(); return true; } catch (ContractException) { return false; }
    }

    // A session revoked or closed while its turn ran cannot be settled; the registry already ended it and forgot its
    // handle, so there is nothing left to record.
    void Settle(Guid id, Guid turnId, TurnEnding ending, string? handle)
    {
        try { registry.CompleteTurn(id, turnId, ending, handle); }
        catch (ContractException e) when (e.Code == ErrorCode.Conflict) { }
    }
}
