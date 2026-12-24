using System.Collections.Immutable;
using Poe.Contracts;

namespace EngineScenarios;

// Single-process, deterministic store for driving the real scheduler.
internal sealed class MemoryStore(TimeProvider clock,int pageSize=RoomApi.MaxPageSize,
    Func<long,Page<RoomEvent>,Page<RoomEvent>>? readPage=null) : IRoomStore
{
    sealed class Stream(Room initial)
    {
        internal Room Current=initial;
        internal readonly List<RoomEvent> Events=[];
        internal readonly Dictionary<Guid,TurnRequest> Open=[];
        internal readonly HashSet<Guid> Interrupted=[];
        internal readonly Dictionary<Guid,(TurnResult Result,MessageWrite? Message,Room Ack)> Closed=[];
    }
    readonly Dictionary<Guid,Stream> rooms=[];
    readonly Dictionary<(Guid Actor,Guid Key,Guid? Room),(string Input,Room Ack)> receipts=[];
    internal int FailCompletions;
    internal bool LoseCompletionAck;
    internal void SetHeader(Guid id,Func<Room,Room> change) => Get(id).Current=change(Get(id).Current);
    internal bool LoseNextTransition;
    internal void SeedPause(Guid id,string reason)=>Append(Get(id),RoomTransitions.ApplySystem(Get(id).Current.State,reason));
    Stream Get(Guid id)=>rooms.TryGetValue(id,out var stream)?stream:throw new ContractException(ErrorCode.NotFound);
    internal void SeedPrivate(Guid id,string text) => Append(Get(id),new MessageWrite(Guid.NewGuid(),SenderKind.System,
        Message.SystemSenderId,[],MessageKind.System,null,null,text,[],"fixture",Visibility.Operator));
    void Add(Stream stream,EventKind kind,StateWrite? state=null,Message? message=null,TurnSummary? turn=null)
    {
        long seq=stream.Events.Count+1;
        var evt=new RoomEvent(stream.Current.RoomId,seq,clock.GetUtcNow(),kind,message,state?.State,turn,state?.Reason);
        evt.Validate(); stream.Events.Add(evt);
        stream.Current=stream.Current with {State=state?.State??stream.Current.State,Version=seq};
    }
    void Append(Stream stream,EventWrite item)
    {
        if (item is StateWrite state)
        {
            state.Validate();
            if (state.State==RoomState.Running && rooms.Values.Any(s=>s!=stream && RoomTransitions.HoldsSlot(s.Current.State)))
                throw new ContractException(ErrorCode.HostBusy);
            if (!RoomTransitions.HoldsSlot(state.State)) stream.Interrupted.UnionWith(stream.Open.Keys);
            Add(stream,EventKind.StateChanged,state);
        }
        else if (item is MessageWrite m)
        {
            m.Validate();
            Add(stream,EventKind.MessagePosted,message:new(m.MessageId,stream.Current.RoomId,stream.Current.Version+1,
                m.SenderKind,m.SenderId,m.RecipientIds,m.Kind,m.ReplyTo,m.TurnId,clock.GetUtcNow(),m.Content,m.Artifacts,m.Provenance,m.Visibility));
        }
    }
    public Task<Room> CreateAsync(Caller caller,CreateRoom input,Room proposed,CancellationToken ct)
    {
        var key=(caller.ActorId,input.IdempotencyKey,(Guid?)null);
        string digest=Convert.ToBase64String(Wire.Encode(input));
        if (receipts.TryGetValue(key,out var prior))
            return prior.Input==digest?Task.FromResult(prior.Ack):throw new ContractException(ErrorCode.Conflict);
        var stream=new Stream(proposed); rooms.Add(proposed.RoomId,stream);
        Add(stream,EventKind.RoomCreated,new(RoomState.Draft,RoomReasons.Created));
        receipts.Add(key,(digest,stream.Current)); return Task.FromResult(stream.Current);
    }
    public Task<Room> GetAsync(Guid roomId,CancellationToken ct)=>Task.FromResult(Get(roomId).Current);
    public Task<Inventory<Room>> ListAsync(Guid? afterId,int limit,CancellationToken ct) =>
        Task.FromResult(new Inventory<Room>([..rooms.Values.Select(s=>s.Current).Where(r=>afterId==null || r.RoomId.CompareTo(afterId.Value)>0)
            .OrderBy(r=>r.RoomId).Take(limit)]));
    public Task<Page<RoomEvent>> ReadAsync(Guid roomId,long after,int limit,CancellationToken ct)
    {
        var events=Get(roomId).Events.Where(e=>e.Sequence>after).Take(Math.Min(limit,pageSize)).ToImmutableArray();
        var page=new Page<RoomEvent>(events,events.LastOrDefault()?.Sequence??after);
        return Task.FromResult(readPage?.Invoke(after,page)??page);
    }
    public Task<Room> AppendAsync(Guid roomId,long expectedVersion,MutationIdentity id,ImmutableArray<EventWrite> events,CancellationToken ct)
    {
        var key=(id.ActorId,id.IdempotencyKey,(Guid?)roomId);
        string input=id.Operation+":"+id.RequestSha256;
        if (receipts.TryGetValue(key,out var prior))
            return prior.Input==input?Task.FromResult(prior.Ack):throw new ContractException(ErrorCode.Conflict);
        var s=Get(roomId);
        if (s.Current.Version!=expectedVersion) throw new ContractException(ErrorCode.StaleVersion);
        // SQLite rejects the whole append if any state change has the wrong writer.
        bool operatorActor=id.ActorId!=Message.SystemSenderId;
        foreach (var state in events.OfType<StateWrite>())
        {
            bool operatorReason=state.Reason is RoomReasons.OperatorStart or RoomReasons.OperatorPause or RoomReasons.OperatorCancel;
            if (state.Reason==RoomReasons.RecoveredUnknown || operatorReason!=operatorActor)
                throw new ContractException(ErrorCode.Denied);
        }
        if (LoseNextTransition && events.Any(e=>e is StateWrite))
        { LoseNextTransition=false; throw new IOException("simulated post-completion owner loss"); }
        foreach (var e in events) Append(s,e);
        receipts.Add(key,(input,s.Current)); return Task.FromResult(s.Current);
    }
    public Task<TurnClaim> ClaimAsync(TurnRequest request,long expectedVersion,CancellationToken ct)
    {
        var s=Get(request.RoomId);
        if (s.Open.Count!=0) return Task.FromResult(new TurnClaim(ClaimDisposition.InProgress,s.Current));
        RoomTransitions.RequireClaim(s.Current.State);
        if (expectedVersion!=s.Current.Version) throw new ContractException(ErrorCode.StaleVersion);
        s.Open.Add(request.TurnId,request);
        Add(s,EventKind.TurnClaimed,turn:new(request.TurnId,request.AgentId,request.Round,null,null,null,[]));
        return Task.FromResult(new TurnClaim(ClaimDisposition.Acquired,s.Current));
    }
    public Task<Room> CompleteAsync(Guid roomId,Guid turnId,TurnResult result,MessageWrite? message,CancellationToken ct)
    {
        if (FailCompletions>0) { FailCompletions--; throw new IOException("simulated owner loss"); }
        var s=Get(roomId);
        if (s.Closed.TryGetValue(turnId,out var prior))
            return prior.Result==result && prior.Message==message ? Task.FromResult(prior.Ack):throw new ContractException(ErrorCode.Conflict);
        // Recovery settled the claim first, as in SQLite.
        if (!s.Open.Remove(turnId,out var request)) throw new ContractException(ErrorCode.Conflict);
        bool interrupted=s.Interrupted.Remove(turnId);
        // Rule 2.6 as amended by Amendment 3: an interrupted or late Unknown stays Unknown.
        var settled=s.Current.State==RoomState.Running && !interrupted ? result:
            result.Status==TurnStatus.Unknown ? new(TurnStatus.Unknown,null,result.Usage,result.DiagnosticCode,[]):
            new(TurnStatus.Cancelled,null,result.Usage,null,[]);
        if (message!=null && settled.Status==TurnStatus.Success)
        {
            if (message.TurnId!=turnId || message.SenderId!=request.AgentId || message.Content!=result.Answer)
                throw new ContractException(ErrorCode.InvalidInput);
            Append(s,message);
        }
        Add(s,EventKind.TurnCompleted,turn:new(turnId,request.AgentId,request.Round,settled.Status,settled.DiagnosticCode,settled.Usage,settled.Disagreements));
        s.Closed.Add(turnId,(result,message,s.Current));
        if (LoseCompletionAck) { LoseCompletionAck=false; throw new IOException("simulated lost commit response"); }
        return Task.FromResult(s.Current);
    }
    public Task<ImmutableArray<Guid>> RecoverIncompleteAsync(CancellationToken ct)
    {
        var affected=ImmutableArray.CreateBuilder<Guid>();
        foreach (var s in rooms.Values.Where(s=>s.Open.Count!=0))
        {
            foreach (var request in s.Open.Values)
                Add(s,EventKind.TurnCompleted,turn:new(request.TurnId,request.AgentId,request.Round,TurnStatus.Unknown,null,null,[]));
            s.Open.Clear(); affected.Add(s.Current.RoomId);
            if (RoomTransitions.HoldsSlot(s.Current.State)) Append(s,RoomTransitions.ApplySystem(s.Current.State,RoomReasons.RecoveredUnknown));
        }
        return Task.FromResult(affected.ToImmutable());
    }
    internal void ReplayLast(Guid room,bool conflict)
    {
        var (id,entry)=Get(room).Closed.Last();
        CompleteAsync(room,id,conflict?entry.Result with {DiagnosticCode="changed"}:entry.Result,entry.Message,default).GetAwaiter().GetResult();
    }
    public Task<Room> RecordDecisionAsync(ActionDecision d,CancellationToken ct)=>throw new NotSupportedException();
    public Task<ActionDecision?> FindDecisionAsync(Guid r,Guid k,CancellationToken ct)=>throw new NotSupportedException();
    public Task<EffectClaim> ClaimApprovedActionAsync(Caller c,ToolRequest r,CancellationToken ct)=>throw new NotSupportedException();
    public Task CompleteActionAsync(Guid r,Guid k,Guid t,ToolResult result,CancellationToken ct)=>throw new NotSupportedException();
}
