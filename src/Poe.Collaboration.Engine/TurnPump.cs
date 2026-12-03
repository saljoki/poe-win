using Poe.Contracts;

namespace Poe.Collaboration.Engine;

public sealed partial class RoomService
{
    sealed class ActiveTurn(Room room,TurnRequest request,DateTimeOffset roomDeadline,bool finalSlot,CancellationTokenSource stop)
    {
        internal Room Room { get; }=room;
        internal TurnRequest Request { get; }=request;
        internal DateTimeOffset RoomDeadline { get; }=roomDeadline;
        internal bool FinalSlot { get; }=finalSlot;
        internal CancellationTokenSource Stop { get; }=stop;
        internal Task? InterruptCallbacks { get; private set; }
        internal void Interrupt() => InterruptCallbacks??=Stop.CancelAsync();
    }

    static TurnResult Stopped(TurnStatus status,TokenUsage? usage=null,string? code=null) => new(status,null,usage,code,[]);

    async Task SystemChange(Room room,string reason,CancellationToken ct)
    {
        var change=RoomTransitions.ApplySystem(room.State,reason);
        var id=Mutation(new(Message.SystemSenderId),Guid.NewGuid(),"transition",change);
        await store.AppendAsync(room.RoomId,room.Version,id,[change],ct);
    }

    static string? StopReason(TurnStatus status,string? diagnostic)
    {
        if (status==TurnStatus.Success) return null;
        return diagnostic=="engine.policyDenied" ? RoomReasons.PolicyDenied : Roundtable.PauseReason(status);
    }

    async Task<ActiveTurn?> Prepare(Guid roomId,CancellationToken ct)
    {
        if (active!=null) return null;
        var room=await store.GetAsync(roomId,ct);
        if (room.State!=RoomState.Running) return null;
        if (room.Mode!=RoomMode.Roundtable || room.Classification!=Classification.NonSensitive || room.PolicyVersion!=policyVersion)
        { await SystemChange(room,RoomReasons.PolicyDenied,ct); return null; }
        var history=await History(room,ct);
        var starts=history.Where(e=>e.Kind==EventKind.StateChanged && e.State==RoomState.Running).ToArray();
        if (starts.Length==0) { await SystemChange(room,RoomReasons.InternalError,ct); return null; }
        var claims=history.Where(e=>e.Kind==EventKind.TurnClaimed).ToDictionary(e=>e.Turn!.TurnId);
        var settled=history.Where(e=>e.Kind==EventKind.TurnCompleted).ToArray();
        if (claims.Count!=settled.Length) return null; // Startup recovery owns abandoned dispatches.
        var deadline=Roundtable.RunningDeadline(room,history);
        var now=clock.GetUtcNow();
        if (now>=deadline) { await SystemChange(room,RoomReasons.RoomDeadline,ct); return null; }
        // A crash can fall between settling the turn and recording its pause. Never
        // redispatch that failed slot until a later explicit operator start exists.
        if (settled.LastOrDefault() is {} last && claims[last.Turn!.TurnId].Sequence>starts[^1].Sequence &&
            StopReason(last.Turn.Status!.Value,last.Turn.DiagnosticCode) is {} reason)
        { await SystemChange(room,reason,ct); return null; }
        int slot=settled.Count(e=>e.Turn!.Status==TurnStatus.Success);
        int regular=2*room.Limits.MaxRounds;
        int slots=Math.Min(regular+1,room.Limits.MaxTurns);
        if (slot>=slots)
        {
            await SystemChange(room,slot>regular?RoomReasons.SynthesisRecorded:RoomReasons.TurnPlanFinished,ct);
            return null;
        }
        var seat=room.Participants[slot%2];
        var purpose=slot==regular?TurnPurpose.Synthesis:slot<2?TurnPurpose.InitialAssessment:TurnPurpose.PeerReply;
        ContextSnapshot context;
        try { context=Roundtable.Context(Messages(history),roomId,seat.AgentId,starts[0].Sequence,purpose,room.Limits.ContextBytes); }
        catch (ContractException e) when (e.Code==ErrorCode.TooLarge)
        { await SystemChange(room,RoomReasons.ContextBudget,ct); return null; }
        var turnEnd=now.AddSeconds(room.Limits.TurnTimeoutSeconds);
        var request=new TurnRequest(roomId,Guid.NewGuid(),seat.AgentId,Math.Min(slot/2+1,room.Limits.MaxRounds),
            purpose,room.Mode,seat.Role,context,turnEnd<deadline?turnEnd:deadline,[]);
        request.Validate();
        var claim=await store.ClaimAsync(request,room.Version,ct);
        if (claim.Disposition!=ClaimDisposition.Acquired) return null;
        return active=new(room,request,deadline,slot+1==slots,new CancellationTokenSource());
    }

    async Task<(TurnResult Result,MessageWrite? Message)> Invoke(Caller caller,ActiveTurn turn,
        CancellationToken cancellation,CancellationToken timeout)
    {
        try
        {
            if (!agents.TryGetValue(turn.Request.AgentId,out var entry) || !entry.Registration.Enabled ||
                entry.Registration.PolicyStatus!=Entitlement.Permitted)
                return (Stopped(TurnStatus.Denied,code:"engine.policyDenied"),null);
            var agent=await entry.Adapter.DiscoverAsync(cancellation);
            agent.Validate();
            if (!agent.Enabled || agent.PolicyStatus!=Entitlement.Permitted || agent.AgentId!=entry.Registration.AgentId ||
                agent.ProviderId!=entry.Registration.ProviderId || agent.ModelId!=entry.Registration.ModelId ||
                agent.ExecutionProfile!=entry.Registration.ExecutionProfile || !turn.Room.AllowedProviderIds.Contains(agent.ProviderId) ||
                await policy.AuthorizeTurnAsync(caller,turn.Room,agent,turn.Request,cancellation)!=PolicyDecision.Permitted)
                return (Stopped(TurnStatus.Denied,code:"engine.policyDenied"),null);

            cancellation.ThrowIfCancellationRequested();
            if (clock.GetUtcNow()>=turn.Request.DeadlineUtc) return (Stopped(TurnStatus.TimedOut),null);
            var raw=await entry.Adapter.InvokeAsync(turn.Request,cancellation);
            var (result,message)=Roundtable.Project(turn.Room,turn.Request,raw);
            if (result.DiagnosticCode?.StartsWith("engine.",StringComparison.Ordinal)==true)
                result=result with {DiagnosticCode="provider.diagnostic"};
            return (result,message);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { return (Stopped(timeout.IsCancellationRequested?TurnStatus.TimedOut:TurnStatus.Cancelled),null); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { return (Stopped(TurnStatus.Failed,code:"provider.failure"),null); }
    }

    /// <summary>Attempt one dispatch. The host calls again after work or an explicit start.</summary>
    public async Task<bool> StepAsync(Caller caller,Guid roomId,CancellationToken cancellation)
    {
        Authorize(caller);
        ActiveTurn? turn;
        await gate.WaitAsync(cancellation);
        try { turn=await Prepare(roomId,cancellation); }
        finally { gate.Release(); }
        if (turn==null) return false;

        try
        {
            var remaining=turn.Request.DeadlineUtc-clock.GetUtcNow();
            using var timeout=new CancellationTokenSource(remaining>TimeSpan.Zero?remaining:TimeSpan.Zero,clock);
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(cancellation,turn.Stop.Token,timeout.Token);
            var (result,message)=await Invoke(caller,turn,linked.Token,timeout.Token);

            // Durable settlement must still run after the caller's token is cancelled.
            await gate.WaitAsync();
            try
            {
                var finished=clock.GetUtcNow();
                if (turn.InterruptCallbacks!=null || cancellation.IsCancellationRequested)
                { result=Stopped(TurnStatus.Cancelled,result.Usage); message=null; }
                else if (finished>=turn.Request.DeadlineUtc || timeout.IsCancellationRequested)
                { result=Stopped(TurnStatus.TimedOut,result.Usage); message=null; }
                var room=await store.CompleteAsync(roomId,turn.Request.TurnId,result,message,CancellationToken.None);
                if (room.State==RoomState.Running && turn.InterruptCallbacks==null)
                {
                    string? reason=StopReason(result.Status,result.DiagnosticCode);
                    if (finished>=turn.RoomDeadline) reason=RoomReasons.RoomDeadline;
                    else if (reason==null && turn.FinalSlot)
                        reason=turn.Request.Purpose==TurnPurpose.Synthesis?RoomReasons.SynthesisRecorded:RoomReasons.TurnPlanFinished;
                    if (reason!=null) await SystemChange(room,reason,CancellationToken.None);
                }
            }
            finally { gate.Release(); }
            return true;
        }
        finally
        {
            await gate.WaitAsync();
            Task? callbacks;
            try { callbacks=turn.InterruptCallbacks; active=null; }
            finally { gate.Release(); }
            try { if (callbacks!=null) await callbacks; }
            finally { turn.Stop.Dispose(); }
        }
    }
}
