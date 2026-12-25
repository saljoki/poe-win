using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Collaboration.Engine;

public sealed partial class RoomService
{
    sealed class ActiveTurn(Room room,TurnRequest request,long cutoff,DateTimeOffset roomDeadline,bool finalSlot,IReadOnlyList<TurnSummary> broadcastHistory,CancellationTokenSource stop)
    {
        internal Room Room { get; }=room;
        internal TurnRequest Request { get; }=request;
        internal long Cutoff { get; }=cutoff;
        internal DateTimeOffset RoomDeadline { get; }=roomDeadline;
        internal bool FinalSlot { get; }=finalSlot;
        internal IReadOnlyList<TurnSummary> BroadcastHistory { get; }=broadcastHistory;
        internal CancellationTokenSource Stop { get; }=stop;
        internal Task? InterruptCallbacks { get; private set; }
        internal void Interrupt() => InterruptCallbacks??=Stop.CancelAsync();
    }

    sealed record Completion(Guid RoomId, Guid TurnId, TurnResult Result, MessageWrite? Message);
    // Keep the exact result (including the generated message ID) until storage acknowledges.
    // An I/O error may arrive on either side of the commit.
    readonly Dictionary<Guid,Completion> pendingCompletions = [];
    // Rooms whose turn has an outcome while the pause or completion it calls for may still be missing, with the room's version at the outcome.
    readonly Dictionary<Guid,long> unpaused = [];

    async Task RetryPending(Guid roomId)
    {
        if (pendingCompletions.TryGetValue(roomId,out var pending))
            await PersistCompletion(pending);
        else if (!fixtureOnly && pendingCompletions.Count!=0)
            // Preserve the serial host's retry on the next pump call, including a call for another room.
            await PersistCompletion(pendingCompletions.Values.Single());
    }

    async Task<Room> PersistCompletion(Completion completion)
    {
        Task<Room> Write() => store.CompleteAsync(completion.RoomId,completion.TurnId,
            completion.Result,completion.Message,CancellationToken.None);
        Room ack;
        try { ack=await Write(); }
        catch (Exception error) when (error is IOException or ContractException {Code:ErrorCode.Unavailable})
        { ack=await Write(); }
        pendingCompletions.Remove(completion.RoomId);
        unpaused[completion.RoomId]=ack.Version;
        return ack;
    }

    /// <summary>
    /// Amendment 4: on a host stop, write every turn outcome that the store has refused so far, whatever its room's state,
    /// and pause that room if it is Running, or complete it if that was its last turn. A pause or completion that the store
    /// refused after the outcome is written too, unless the operator has started the room again. Call after dispatching has
    /// stopped and before pausing the other rooms. Throws if the store refuses again; what is missing is then kept for the next call.
    /// </summary>
    public async Task SettlePendingAsync(Caller caller,CancellationToken cancellation)
    {
        Authorize(caller);
        await gate.WaitAsync(cancellation);
        try
        {
            foreach (var completion in pendingCompletions.Values.ToArray()) await PersistCompletion(completion);
            foreach (var (roomId,settled) in unpaused.ToArray())
            {
                await PauseRunning(roomId,CancellationToken.None,settled);
                unpaused.Remove(roomId);
            }
        }
        finally { gate.Release(); }
    }

    static TurnResult Stopped(TurnStatus status,TokenUsage? usage=null,string? code=null) => new(status,null,usage,code,[]);

    async Task SystemChange(Room room,string reason,CancellationToken ct)
    {
        var change=RoomTransitions.ApplySystem(room.State,reason);
        var id=Mutation(new(Message.SystemSenderId),Guid.NewGuid(),"transition",change);
        await store.AppendAsync(room.RoomId,room.Version,id,[change],ct);
    }

    const string HostStoppedDiagnostic = "engine.hostStopped";

    static string? StopReason(TurnStatus status,string? diagnostic)
    {
        if (status==TurnStatus.Success) return null;
        if (status==TurnStatus.Cancelled && diagnostic==HostStoppedDiagnostic) return RoomReasons.HostStopped;
        return diagnostic=="engine.policyDenied" ? RoomReasons.PolicyDenied : Roundtable.PauseReason(status);
    }

    // At most one claim is outstanding. Fold retries and pauses into fixed-size
    // scheduling state; earlier replies are read separately for the selected seat.
    sealed class Schedule(Room room)
    {
        internal long FirstStart,LatestStart;
        internal DateTimeOffset? RunningSince;
        internal TimeSpan Remaining=TimeSpan.FromSeconds(room.Limits.RoomTimeoutSeconds);
        internal Guid? OpenTurn;
        Guid openAgent;
        long claimSequence;
        bool broadcast;
        internal int Successes;
        internal string? PendingStop;
        internal int Regular => 2*room.Limits.MaxRounds;
        internal int Slots => Math.Min(Regular+1,room.Limits.MaxTurns);
        internal readonly List<TurnSummary> BroadcastHistory=[];

        internal void Observe(RoomEvent item)
        {
            switch (item.Kind)
            {
                case EventKind.StateChanged:
                    if (RunningSince.HasValue) Remaining-=item.CreatedUtc-RunningSince.Value;
                    RunningSince=item.State==RoomState.Running?item.CreatedUtc:null;
                    if (RunningSince.HasValue)
                    {
                        if (FirstStart==0) FirstStart=item.Sequence;
                        LatestStart=item.Sequence;
                        PendingStop=null;
                    }
                    break;
                case EventKind.TurnClaimed:
                    if (OpenTurn.HasValue) throw new ContractException(ErrorCode.Unavailable);
                    OpenTurn=item.Turn!.TurnId;
                    openAgent=item.Turn.AgentId;
                    claimSequence=item.Sequence;
                    broadcast=false;
                    break;
                case EventKind.MessagePosted:
                    var message=item.Message!;
                    if (OpenTurn.HasValue && message.TurnId==OpenTurn && message.SenderKind==SenderKind.Agent &&
                        message.SenderId==openAgent && message.Visibility==Visibility.Room)
                        broadcast=true;
                    break;
                case EventKind.TurnCompleted:
                    var outcome=item.Turn!;
                    if (outcome.TurnId!=OpenTurn || outcome.AgentId!=openAgent)
                        throw new ContractException(ErrorCode.Unavailable);
                    OpenTurn=null;
                    if (outcome.Status==TurnStatus.Success)
                    {
                        if (++Successes>room.Limits.MaxTurns) throw new ContractException(ErrorCode.Unavailable);
                        if (Successes<=Regular && broadcast && !outcome.Disagreements.IsEmpty)
                            BroadcastHistory.Add(outcome);
                    }
                    // A stopped old claim may settle after a pause/start. Its stop
                    // was acknowledged already and must not pause the room again.
                    // An Unknown still pauses: this event follows the latest start,
                    // because a later start clears PendingStop.
                    PendingStop=outcome.Status==TurnStatus.Unknown || claimSequence>LatestStart
                        ? StopReason(outcome.Status!.Value,outcome.DiagnosticCode):null;
                    break;
            }
        }
    }

    async Task<Schedule> ReadSchedule(Room room,CancellationToken ct)
    {
        var schedule=new Schedule(room);
        await foreach (var item in History(room,ct)) schedule.Observe(item);
        return schedule;
    }

    // Why a Running room with no open turn gets no other turn, or null if it does. The next step and a host stop both ask
    // this, so that a stop never pauses a room that is over.
    string? Due(Room room,Schedule schedule,DateTimeOffset now)
    {
        if (room.Mode!=RoomMode.Roundtable || room.Classification!=Classification.NonSensitive || room.PolicyVersion!=policyVersion)
            return RoomReasons.PolicyDenied;
        if (!schedule.RunningSince.HasValue) return RoomReasons.InternalError;
        if (now>=schedule.RunningSince.Value+schedule.Remaining && schedule.PendingStop is not (RoomReasons.HostStopped or RoomReasons.TurnUnknown))
            return RoomReasons.RoomDeadline;
        // A crash can fall between settling the turn and recording its pause. Never
        // redispatch that failed slot until a later explicit operator start exists.
        if (schedule.PendingStop is {} reason) return reason;
        // The same crash after the last slot leaves a room that is finished.
        if (schedule.Successes<schedule.Slots) return null;
        return schedule.Successes>schedule.Regular?RoomReasons.SynthesisRecorded:RoomReasons.TurnPlanFinished;
    }

    async Task<ActiveTurn?> Prepare(Guid roomId,CancellationToken ct,bool mayAppendGuide=true)
    {
        if (activeTurns.Count>=maxConcurrentRooms || activeTurns.ContainsKey(roomId)) return null;
        await RetryPending(roomId);
        // A completion that still needs an acknowledgement also reserves a slot. This bounds retained
        // results when storage remains unavailable while other rooms stop or new rooms are admitted.
        if (activeTurns.Count + pendingCompletions.Keys.Count(id=>!activeTurns.ContainsKey(id))>=maxConcurrentRooms)
            return null;
        var room=await store.GetAsync(roomId,ct);
        if (room.State!=RoomState.Running) return null;
        var schedule=await ReadSchedule(room,ct);
        if (schedule.OpenTurn.HasValue) return null; // Startup recovery owns abandoned dispatches.
        var now=clock.GetUtcNow();
        if (Due(room,schedule,now) is {} reason)
        { await SystemChange(room,reason,ct); return null; }
        var deadline=schedule.RunningSince!.Value+schedule.Remaining;
        int slot=schedule.Successes;
        var seat=room.Participants[slot%2];
        var purpose=slot==schedule.Regular?TurnPurpose.Synthesis:slot<2?TurnPurpose.InitialAssessment:TurnPurpose.PeerReply;
        // The first start, however often the room was started since. The context and the turn's tool reads must stop at the same place.
        long cutoff=schedule.FirstStart;
        ContextSnapshot context;
        try { context=await Roundtable.Context(History(room,ct),seat.AgentId,cutoff,purpose,room.Limits.ContextBytes); }
        catch (ContractException e) when (e.Code==ErrorCode.TooLarge)
        { await SystemChange(room,RoomReasons.ContextBudget,ct); return null; }
        if (purpose==TurnPurpose.Synthesis && await RecordDissentGuide(room,context,schedule.BroadcastHistory,ct,mayAppendGuide))
            return await Prepare(roomId,ct,false);
        var turnEnd=now.AddSeconds(room.Limits.TurnTimeoutSeconds);
        var request=new TurnRequest(roomId,Guid.NewGuid(),seat.AgentId,Math.Min(slot/2+1,room.Limits.MaxRounds),
            purpose,room.Mode,seat.Role,context,turnEnd<deadline?turnEnd:deadline,Offered(seat.AgentId));
        request.Validate();
        var claim=await store.ClaimAsync(request,room.Version,ct);
        if (claim.Disposition!=ClaimDisposition.Acquired) return null;
        var turn=new ActiveTurn(room,request,cutoff,deadline,slot+1==schedule.Slots,schedule.BroadcastHistory,new CancellationTokenSource());
        activeTurns.Add(roomId,turn);
        return turn;
    }

    // Only an agent that the host enrolled with the room tools is offered them.
    ImmutableArray<Capability> Offered(Guid agent) => agents.TryGetValue(agent,out var entry) &&
        entry.Registration.Capabilities.Contains(Capability.ReadOnlyTools) ? [Capability.ReadOnlyTools] : [];

    // Asked before a turn is launched, and again on every read of its room tools.
    async Task<bool> Permits(Caller caller,Room room,TurnRequest request,CancellationToken cancellation)
    {
        if (!agents.TryGetValue(request.AgentId,out var entry) || !entry.Registration.Enabled ||
            entry.Registration.PolicyStatus!=Entitlement.Permitted) return false;
        var agent=await entry.Adapter.DiscoverAsync(cancellation);
        agent.Validate();
        return agent.Enabled && agent.PolicyStatus==Entitlement.Permitted && agent.AgentId==entry.Registration.AgentId &&
            agent.ProviderId==entry.Registration.ProviderId && agent.ModelId==entry.Registration.ModelId &&
            agent.ExecutionProfile==entry.Registration.ExecutionProfile && (!fixtureOnly || IsConcurrentFixture(agent)) &&
            room.AllowedProviderIds.Contains(agent.ProviderId) &&
            await policy.AuthorizeTurnAsync(caller,room,agent,request,cancellation)==PolicyDecision.Permitted;
    }

    bool SensitiveResult(TurnResult result) =>
        result.Answer is {} answer && Sensitive(answer) || result.Disagreements.Any(Sensitive) ||
        result.DiagnosticCode is {} code && Sensitive(code);

    static bool Valid(Action check)
    {
        try { check(); return true; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    // An adapter's Unknown stays Unknown (Amendment 3) with only its diagnostic and usage. If
    // validation or the reply screen refuses any of it, keep only usage that validates and
    // record provider.diagnostic. A host-reserved code is never taken from an adapter.
    TurnResult Unverified(TurnResult raw)
    {
        bool screened=false;
        bool accepted=Valid(raw.Validate) &&
            Valid(()=>screened=raw.DiagnosticCode=="reply.sensitive" || SensitiveResult(raw)) && !screened;
        var usage=raw.Usage is {} reported && Valid(reported.Validate)?reported:null;
        var code=!accepted || raw.DiagnosticCode==RoomReasons.RecoveredUnknown ||
            raw.DiagnosticCode?.StartsWith("engine.",StringComparison.Ordinal)==true
            ? "provider.diagnostic" : raw.DiagnosticCode;
        return new(TurnStatus.Unknown,null,usage,code,[]);
    }

    async Task<(TurnResult Result,MessageWrite? Message)> Invoke(Caller caller,ActiveTurn turn,
        CancellationToken cancellation,CancellationToken timeout)
    {
        bool invokingFixture = false;
        try
        {
            if (!await Permits(caller,turn.Room,turn.Request,cancellation))
                return (Stopped(TurnStatus.Denied,code:"engine.policyDenied"),null);

            cancellation.ThrowIfCancellationRequested();
            if (clock.GetUtcNow()>=turn.Request.DeadlineUtc) return (Stopped(TurnStatus.TimedOut),null);
            invokingFixture = fixtureOnly;
            var raw=await agents[turn.Request.AgentId].Adapter.InvokeAsync(turn.Request,cancellation);
            // Decided from the status alone, before validation or the screen can refuse the result.
            if (raw is {Status:TurnStatus.Unknown}) return (Unverified(raw),null);
            // Bound all free text before invoking the host screen. Routing is validated separately by Project.
            (raw with {Reply=null}).Validate();
            if (raw.DiagnosticCode=="reply.sensitive" || SensitiveResult(raw))
                return (Stopped(TurnStatus.Failed,raw.Usage,"reply.sensitive"),null);
            var (result,message)=Roundtable.Project(turn.Room,turn.Request,raw);
            if (result.Answer is {} content && raw.Answer!=content && Sensitive(content))
                return (Stopped(TurnStatus.Failed,result.Usage,"reply.sensitive"),null);
            if (turn.Request.Purpose==TurnPurpose.Synthesis && raw.Status==TurnStatus.Success)
            {
                var summary=SynthesisDisagreements(raw.Disagreements,turn.BroadcastHistory);
                if (!summary.SequenceEqual(raw.Disagreements))
                {
                    if (summary.Any(Sensitive))
                        return (Stopped(TurnStatus.Failed,result.Usage,"reply.sensitive"),null);
                    var expanded=Roundtable.Project(turn.Room,turn.Request,raw with {Disagreements=summary});
                    if (expanded.Result.Answer==result.Answer || !Sensitive(expanded.Result.Answer!))
                        (result,message)=expanded;
                    else
                        // The history annotation is optional. Keep the screened provider reply and
                        // its original audience; the safe positions remain in structured history.
                        result=result with {Disagreements=summary};
                }
            }
            if (result.DiagnosticCode?.StartsWith("engine.",StringComparison.Ordinal)==true)
                result=result with {DiagnosticCode="provider.diagnostic"};
            return (result,message);
        }
        catch (OperationCanceledException e) when (cancellation.IsCancellationRequested &&
            (!invokingFixture || e.CancellationToken == cancellation))
        { return (Stopped(timeout.IsCancellationRequested?TurnStatus.TimedOut:TurnStatus.Cancelled),null); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return invokingFixture ? (Stopped(TurnStatus.Unknown,code:"provider.diagnostic"),null)
                : (Stopped(TurnStatus.Failed,code:"provider.failure"),null);
        }
    }

    /// <summary>
    /// Amendment 4: on a clean host stop, pause a Running room that has no turn in flight, so the host's downtime uses
    /// none of its budget. A room that would get no other turn gets the change of state that the next step would record.
    /// Call after dispatching has stopped. Returns whether a state change was recorded.
    /// </summary>
    public async Task<bool> PauseForHostStopAsync(Caller caller,Guid roomId,CancellationToken cancellation)
    {
        Authorize(caller);
        await gate.WaitAsync(cancellation);
        try
        {
            // A turn in flight settles through its own host-stop path (Amendment 2).
            if (activeTurns.ContainsKey(roomId)) return false;
            await RetryPending(roomId);
            return await PauseRunning(roomId,cancellation);
        }
        finally { gate.Release(); }
    }

    // With settled, only a room that nobody has started again since that version.
    async Task<bool> PauseRunning(Guid roomId,CancellationToken cancellation,long settled=long.MaxValue)
    {
        var room=await store.GetAsync(roomId,cancellation);
        if (room.State!=RoomState.Running) return false;
        var schedule=await ReadSchedule(room,cancellation);
        if (schedule.OpenTurn.HasValue) return false; // Startup recovery owns abandoned dispatches.
        if (schedule.LatestStart>settled) return false;
        await SystemChange(room,Due(room,schedule,clock.GetUtcNow())??RoomReasons.HostStopped,cancellation);
        return true;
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
        await RunClaimedTurnAsync(caller,turn,cancellation);
        return true;
    }

    async Task RunClaimedTurnAsync(Caller caller, ActiveTurn turn, CancellationToken cancellation)
    {
        var roomId=turn.Request.RoomId;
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
                // The adapter cannot tell whether its client is still running. Never rewrite that.
                bool unknown=result.Status==TurnStatus.Unknown;
                if (!unknown)
                {
                    if (turn.InterruptCallbacks!=null)
                    { result=Stopped(TurnStatus.Cancelled,result.Usage); message=null; }
                    else if (cancellation.IsCancellationRequested)
                    { result=Stopped(TurnStatus.Cancelled,result.Usage,HostStoppedDiagnostic); message=null; }
                    else if (finished>=turn.Request.DeadlineUtc || timeout.IsCancellationRequested)
                    { result=Stopped(TurnStatus.TimedOut,result.Usage); message=null; }
                }
                var completion=new Completion(roomId,turn.Request.TurnId,result,message);
                pendingCompletions.Add(roomId,completion);
                var room=await PersistCompletion(completion);
                // An Unknown pauses a Running room even after the operator paused and started again.
                if (room.State==RoomState.Running && (turn.InterruptCallbacks==null || unknown))
                {
                    string? reason=StopReason(result.Status,result.DiagnosticCode);
                    if (finished>=turn.RoomDeadline && reason is not (RoomReasons.HostStopped or RoomReasons.TurnUnknown)) reason=RoomReasons.RoomDeadline;
                    else if (reason==null && turn.FinalSlot)
                        reason=turn.Request.Purpose==TurnPurpose.Synthesis?RoomReasons.SynthesisRecorded:RoomReasons.TurnPlanFinished;
                    if (reason!=null) await SystemChange(room,reason,CancellationToken.None);
                }
                unpaused.Remove(roomId);
            }
            finally { gate.Release(); }
        }
        finally
        {
            await gate.WaitAsync();
            Task? callbacks;
            try { callbacks=turn.InterruptCallbacks; activeTurns.Remove(roomId); }
            finally { gate.Release(); }
            try { if (callbacks!=null) await callbacks; }
            finally { turn.Stop.Dispose(); }
        }
    }
}
