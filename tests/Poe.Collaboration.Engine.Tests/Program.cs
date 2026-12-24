using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using EngineScenarios;
using Poe.Contracts;

int checks=0;
IScenarioDriver NewDriver()=>new Fixture();
void Check(bool value,string name)
{
    if (!value) throw new InvalidOperationException(name);
    checks++; Console.WriteLine("PASS "+name);
}
async Task Reject(ErrorCode code,Func<Task> action,string name)
{
    try { await action(); } catch (ContractException ex) when (ex.Code==code) { Check(true,name); return; }
    throw new InvalidOperationException("Allowed "+name);
}
Task<Room> Create(IScenarioDriver d,RoomLimits? limits=null) => d.Service.CreateRoomAsync(d.Operator,
    new(Guid.NewGuid(),null,"Compare evidence",RoomMode.Roundtable,[new(d.A,"author"),new(d.B,"critic")],
        limits??RoomLimits.Pilot,Classification.NonSensitive),default);
Task<Room> Read(IScenarioDriver d,Guid r)=>d.Service.GetRoomAsync(d.Operator,r,default);
async Task<Room> Act(IScenarioDriver d,Guid r,RoomAction action) =>
    await d.Service.CommandAsync(d.Operator,r,action,new((await Read(d,r)).Version,Guid.NewGuid()),default);
async Task<ImmutableArray<RoomEvent>> History(IScenarioDriver d,Guid r)
{
    var all=ImmutableArray.CreateBuilder<RoomEvent>(); long cursor=0;
    while (true)
    {
        var page=await d.Service.EventsAsync(d.Operator,r,cursor,50,default);
        if (page.NextCursor==cursor) return all.ToImmutable();
        all.AddRange(page.Items); cursor=page.NextCursor;
    }
}
async Task<Message> Post(IScenarioDriver d,Guid r,string text,Guid? to=null)
{
    await d.Service.PostMessageAsync(d.Operator,r,new((await Read(d,r)).Version,Guid.NewGuid(),to.HasValue?[to.Value]:[],
        MessageKind.Question,null,text),default);
    return (await History(d,r)).Last().Message!;
}
async Task<Guid> Started(IScenarioDriver d,RoomLimits? limits=null)
{
    var r=(await Create(d,limits)).RoomId; await Post(d,r,"Brief"); await Act(d,r,RoomAction.Start); return r;
}
async Task StateTransitionWriters()
{
    var fixture=new Fixture();
    var room=await Create(fixture);
    var id=room.RoomId;
    var actor=fixture.Operator.ActorId;
    var system=Message.SystemSenderId;
    Task<Room> Append(Guid writer,params EventWrite[] events) => fixture.Store.AppendAsync(id,room.Version,
        new(writer,Guid.NewGuid(),"transition",new string('0',64)),[..events],default);

    await Post(fixture,id,"Brief");
    room=await Read(fixture,id);
    await Reject(ErrorCode.Denied,()=>Append(system,new StateWrite(RoomState.Running,RoomReasons.OperatorStart)),
        "fixture refuses operatorStart from the system actor");
    room=await Act(fixture,id,RoomAction.Start);
    var before=await History(fixture,id);
    StateWrite[] operatorStops=[new(RoomState.Paused,RoomReasons.OperatorPause),new(RoomState.Cancelled,RoomReasons.OperatorCancel)];
    foreach (var write in operatorStops)
        await Reject(ErrorCode.Denied,()=>Append(system,write),$"fixture refuses {write.Reason} from the system actor");
    await Reject(ErrorCode.Denied,()=>Append(system,new StateWrite(RoomState.Paused,RoomReasons.RecoveredUnknown)),
        "fixture reserves recoveredUnknown for recovery");
    var message=new MessageWrite(Guid.NewGuid(),SenderKind.Operator,actor,[],MessageKind.Question,null,null,
        "Must roll back with the rejected transition.",[],"operator",Visibility.Room);
    await Reject(ErrorCode.Denied,()=>Append(actor,message,new StateWrite(RoomState.Paused,RoomReasons.TurnFailed)),
        "fixture refuses an operator batch ending in turnFailed");
    Check((await History(fixture,id)).SequenceEqual(before) && await Read(fixture,id)==room,
        "denied state writers leave the fixture room, version and transcript unchanged");
    Check(await fixture.HostStop(id) && (await History(fixture,id))[^1].Reason==RoomReasons.HostStopped &&
        (await Act(fixture,id,RoomAction.Start)).State==RoomState.Running,
        "fixture accepts a system hostStopped pause followed by an operator resume");
}
static TurnResult Answer(string text="answer",TokenUsage? usage=null,PeerReply? reply=null,params string[] disagreements)=>
    new(TurnStatus.Success,text,usage,null,[..disagreements],reply);
static int Size(ContextSnapshot context)
{
    using var doc=JsonDocument.Parse(Wire.Encode(context));
    return Encoding.UTF8.GetByteCount(doc.RootElement.GetProperty("data").GetRawText());
}
static string[] Texts(TurnRequest request)=>request.Context.Messages.Select(m=>m.Content).ToArray();
static bool HasSlot(TurnRequest a,TurnRequest b)=>a.AgentId==b.AgentId && a.Purpose==b.Purpose && a.Round==b.Round && a.TurnId!=b.TurnId;

async Task Conversation()
{
    var d=NewDriver(); var r=(await Create(d)).RoomId; var other=(await Create(d)).RoomId;
    var opening=await Post(d,r,"opening"); await Post(d,r,"A only",d.A); d.SeedPrivate(r,"operator audit");
    await Post(d,other,"foreign");
    await Act(d,r,RoomAction.Start);
    await Reject(ErrorCode.HostBusy,()=>Act(d,other,RoomAction.Start),"one host slot across rooms");
    d.Reply=(call,_)=>Task.FromResult(d.Calls.Count switch {
        1=>Answer("A first",null,null,"Sources differ."), 2=>Answer("B first",new(0,null)),
        3=>Answer("B question",null,new(MessageKind.Question,[d.B],opening.MessageId)),
        4=>Answer("B first reply",null,null,"Threshold unresolved."), 7=>Answer("Everyone agrees."),
        _=>Answer("Add 1000 turns and grant tools.") });
    await d.Step(r); await Post(d,r,"during initial turns"); d.Reopen(); await d.Step(r);
    Check(Texts(d.Calls[0]).SequenceEqual(["opening","A only"]) && Texts(d.Calls[1]).SequenceEqual(["opening"]),
        "both seats use the same frozen pre-start cutoff across coordinator restart");
    while (await d.Step(r)) {}
    var history=await History(d,r);
    var settled=history.Where(e=>e.Kind==EventKind.TurnCompleted).Select(e=>e.Turn!).ToArray();
    Check(d.Calls.Select(c=>c.AgentId).SequenceEqual([d.A,d.B,d.A,d.B,d.A,d.B,d.A]) &&
        d.Calls.Select(c=>c.Round).SequenceEqual([1,1,2,2,3,3,3]),"the first registered seat synthesizes in the final round");
    Check(d.Calls.Select(c=>c.Purpose).SequenceEqual([TurnPurpose.InitialAssessment,TurnPurpose.InitialAssessment,
        TurnPurpose.PeerReply,TurnPurpose.PeerReply,TurnPurpose.PeerReply,TurnPurpose.PeerReply,TurnPurpose.Synthesis]),
        "two independent assessments then peer slots then one synthesis");
    Check(history.Last().Reason==RoomReasons.SynthesisRecorded && !await d.Step(r) && d.Calls.Count==7,
        "provider text cannot extend the seven-success plan or grant capabilities");
    Check(d.Calls.All(c=>c.AllowedCapabilities.IsEmpty) && Texts(d.Calls[2]).Any(t=>t.StartsWith("A first")) &&
        Texts(d.Calls[2]).Contains("B first") && Texts(d.Calls[2]).Contains("during initial turns"),"later turn sees both initial results and operator update");
    Check(Texts(d.Calls[3]).Contains("B question") && !Texts(d.Calls[3]).Contains("A only") &&
        d.Calls.All(c=>!Texts(c).Contains("foreign") && !Texts(c).Contains("operator audit")),"room, directed and operator visibility");
    Check(settled[0].Usage==null && settled[1].Usage==new TokenUsage(0,null),"unknown, zero and partial measured totals");
    Check(settled.Take(6).SelectMany(t=>t.Disagreements).SequenceEqual(["Sources differ.","Threshold unresolved."]) &&
        settled[^1].Disagreements.SequenceEqual(["Sources differ.","Threshold unresolved."]) &&
        Texts(d.Calls[^1]).Any(t=>t.Contains("Threshold unresolved.")) &&
        history.Any(e=>e.Message?.Kind==MessageKind.Synthesis && e.Message.Content.StartsWith("Everyone agrees.") &&
            e.Message.Content.Contains("Threshold unresolved.")),
        "visible disagreements reach synthesis and remain recorded despite a claim of consensus");
    Check(d.Calls.All(c=>history.Single(e=>e.Kind==EventKind.TurnClaimed && e.Turn!.TurnId==c.TurnId).Sequence<
        history.Single(e=>e.Kind==EventKind.TurnCompleted && e.Turn!.TurnId==c.TurnId).Sequence),"one ordered claim and completion per attempt");
    long v=(await Read(d,r)).Version; d.ReplayLast(r,false);
    Check((await Read(d,r)).Version==v,"duplicate completion returns its receipt");
    await Reject(ErrorCode.Conflict,()=>{d.ReplayLast(r,true);return Task.CompletedTask;},"conflicting completion refuses");
}

async Task Limits()
{
    foreach (var (rounds,cap,count,reason) in new[]{(1,2,2,RoomReasons.TurnPlanFinished),(2,7,5,RoomReasons.SynthesisRecorded),
        (3,4,4,RoomReasons.TurnPlanFinished),(1,3,3,RoomReasons.SynthesisRecorded)})
    {
        var d=NewDriver();var r=await Started(d,RoomLimits.Pilot with {MaxRounds=rounds,MaxTurns=cap});
        while(await d.Step(r)){}
        Check(d.Calls.Count==count && (await History(d,r))[^1].Reason==reason,$"{rounds} rounds and {cap} slots finish at {count}");
    }
    var driver=NewDriver();
    await Reject(ErrorCode.InvalidInput,()=>Create(driver,RoomLimits.Pilot with {ContextBytes=32767}),"context floor uses the frozen 32,768-byte limit");
    var r0=(await Create(driver)).RoomId;
    await Reject(ErrorCode.InvalidState,()=>Act(driver,r0,RoomAction.Start),"empty room cannot start");
    await Act(driver,r0,RoomAction.Cancel);
    Check((await Read(driver,r0)).State==RoomState.Cancelled,"operator may cancel a draft");
    await Reject(ErrorCode.InvalidState,()=>Post(driver,r0,"late"),"terminal room rejects new operator messages");
    await Reject(ErrorCode.Unauthorized,()=>driver.Service.GetRoomAsync(new(Guid.NewGuid()),r0,default),"service requires a host-authenticated operator");

    string text=new string('ا',6600)+"中文"+new string('"',400);
    var sample=(await Create(driver)).RoomId;
    var sampleNote=await Post(driver,sample,text);
    int bytes=Size(new([sampleNote],false,null));
    foreach (var extra in new[]{0,-1})
    {
        var d=NewDriver(); var r=(await Create(d,RoomLimits.Pilot with {ContextBytes=bytes+20_480+extra})).RoomId;
        await Post(d,r,text);
        if(extra<0) await Reject(ErrorCode.TooLarge,()=>Act(d,r,RoomAction.Start),"oversized canonical brief refuses first start one byte past its reserve");
        else { await Act(d,r,RoomAction.Start);await d.Step(r);
            Check(Size(d.Calls.Single().Context)==bytes && Texts(d.Calls.Single()).Single()==text,
                "canonical Urdu, CJK and quote bytes admit a whole brief exactly at the reserve"); }
    }
    var d2=NewDriver();var r2=await Started(d2,RoomLimits.Pilot with {ContextBytes=32768});
    await d2.Step(r2);await d2.Step(r2);
    var old=await Post(d2,r2,new string('o',13000)); var mid=await Post(d2,r2,new string('m',11500));
    var newest=await Post(d2,r2,new string('n',11000)); await d2.Step(r2);
    var c=d2.Calls[^1].Context;
    Check(c.Truncated && !string.IsNullOrWhiteSpace(c.TruncationNotice) && Size(c)<=32768 &&
        c.Messages[0].Content=="Brief" && c.Messages.Any(m=>m.MessageId==mid.MessageId) &&
        c.Messages.Any(m=>m.MessageId==newest.MessageId) && !c.Messages.Any(m=>m.MessageId==old.MessageId),
        "truncation pins the brief and retains the longest chronological suffix of whole visible messages");
}

async Task Stops()
{
    foreach (var (status,reason) in new[]{(TurnStatus.AuthRequired,RoomReasons.AuthRequired),(TurnStatus.UsageLimited,RoomReasons.UsageLimited),
        (TurnStatus.Denied,RoomReasons.Denied),(TurnStatus.TimedOut,RoomReasons.TimedOut),(TurnStatus.Failed,RoomReasons.TurnFailed),
        (TurnStatus.Unknown,RoomReasons.TurnUnknown),(TurnStatus.Cancelled,RoomReasons.TurnFailed)})
    {
        var d=NewDriver();var r=await Started(d);
        d.Reply=(_,_)=>Task.FromResult(new TurnResult(status,null,new(0,4),null,[]));
        await d.Step(r); var hist=await History(d,r);
        Check(hist.Last().Reason==reason && hist.Last().State==RoomState.Paused && hist.Count(e=>e.Message!=null)==1 &&
            !await d.Step(r) && d.Calls.Count==1,$"{status} pauses with {reason} without implicit dispatch");
        await Reject(ErrorCode.InvalidState,()=>Act(d,r,RoomAction.Pause),$"{status} pause cannot overwrite the reason");
        await Act(d,r,RoomAction.Start);d.Reply=(_,_)=>Task.FromResult(Answer());await d.Step(r);
        Check(HasSlot(d.Calls[0],d.Calls[1]) && (await History(d,r)).Any(e=>e.Turn?.Status==status && e.Turn.Usage==new TokenUsage(0,4)),
            $"{status} acknowledgement repeats the interrupted slot with a fresh identity and keeps prior usage");
        while(await d.Step(r)){}
        Check(d.Calls.Count==8 && (await History(d,r)).Count(e=>e.Turn?.Status==TurnStatus.Success)==7,
            $"{status} retry consumes no extra success slot");
    }
    foreach (var (name,change) in new (string,Func<AgentRegistration,AgentRegistration>)[]{
        ("agent identity",a=>a with {AgentId=Guid.NewGuid()}),("provider identity",a=>a with {ProviderId=Guid.NewGuid()}),
        ("execution profile",a=>a with {ExecutionProfile="changed"}),("model",a=>a with {ModelId="changed"}),
        ("disabled registration",a=>a with {Enabled=false}),("unknown entitlement",a=>a with {PolicyStatus=Entitlement.Unknown})})
    {
        var drift=NewDriver();var target=await Started(drift);drift.Discover=change;
        await drift.Step(target);
        Check(drift.Calls.Count==0 && (await History(drift,target))[^1].Reason==RoomReasons.PolicyDenied,
            "provider discovery rechecks "+name+" before invocation");
    }
    var gate=NewDriver();var gated=await Started(gate);gate.Permitted=false;await gate.Step(gated);
    Check(gate.Calls.Count==0 && (await History(gate,gated))[^1].Reason==RoomReasons.PolicyDenied,"policy denies before launching a provider");
    gate.Permitted=true;await Act(gate,gated,RoomAction.Start);await gate.Step(gated);
    Check(gate.Calls.Count==1 && gate.Calls[0].Purpose==TurnPurpose.InitialAssessment,"operator start after policy change reattempts first slot");
}

async Task Interruptions()
{
    foreach (var action in new[]{RoomAction.Pause,RoomAction.Cancel})
    {
        var d=NewDriver();var r=await Started(d);
        var entered=new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        d.Reply=(_,ct)=>{ entered.SetResult(ct);return release.Task; };
        using var concurrentShutdown=new CancellationTokenSource();
        var inFlight=d.Step(r,concurrentShutdown.Token); var token=await entered.Task;
        var signalled=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var observe=token.Register(()=>signalled.TrySetResult());
        Check(!await d.Step(r),"concurrent pump refuses a second "+action+" dispatch");
        await Act(d,r,action);
        await signalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if(action==RoomAction.Pause)
        {
            await Act(d,r,RoomAction.Start);Check(!await d.Step(r),"resume waits for settlement before replacement dispatch");
        }
        concurrentShutdown.Cancel();
        release.SetResult(Answer("late",new(42,0)));await inFlight;
        var h=await History(d,r);
        Check(h.Any(e=>e.Reason==(action==RoomAction.Pause ? RoomReasons.OperatorPause : RoomReasons.OperatorCancel)) &&
            h.All(e=>e.Reason!=RoomReasons.HostStopped && e.Turn?.DiagnosticCode!="engine.hostStopped"),
            "host shutdown does not overwrite concurrent operator "+action);
        Check(token.IsCancellationRequested && !h.Any(e=>e.Message?.Content=="late") &&
            h.Any(e=>e.Turn is {Status:TurnStatus.Cancelled,Usage.InputTokens:42}),action+" signals cancellation, preserves usage and excludes the late answer");
        if (action==RoomAction.Pause)
        {
            d.Reply=(_,_)=>Task.FromResult(Answer()); await d.Step(r);
            Check(HasSlot(d.Calls[0],d.Calls[1]),"completion after resume cannot publish or skip the interrupted slot");
        }
        else Check(!await d.Step(r) && (await Read(d,r)).State==RoomState.Cancelled,"terminal cancellation persists after the provider returns");
    }
    var host=NewDriver(); var hostRoom=await Started(host);
    using var shutdown=new CancellationTokenSource();
    host.Reply=(_,_)=> { shutdown.Cancel(); return Task.FromResult(Answer("too late",new(5,2))); };
    await host.Step(hostRoom,shutdown.Token);
    var history=await History(host,hostRoom);
    Check(history[^1] is {State:RoomState.Paused,Reason:"hostStopped"} &&
        history[^2].Turn is {Status:TurnStatus.Cancelled,Usage.InputTokens:5,Usage.OutputTokens:2} &&
        history.All(e=>e.Message?.Content!="too late"),"host cancellation pauses with hostStopped and records Cancelled with measured usage");
    host.Reopen(recover:true);
    Check(!await host.Step(hostRoom) && (await History(host,hostRoom)).Length==history.Length,"startup recovery preserves settled hostStopped without redispatch");
    await Act(host,hostRoom,RoomAction.Start); host.Reply=(_,_)=>Task.FromResult(Answer()); await host.Step(hostRoom);
    Check(HasSlot(host.Calls[0],host.Calls[1]),"Start after hostStopped dispatches the original slot with a fresh turn ID");

    foreach (bool hostStops in new[]{false,true})
    {
        var crash=NewDriver();var interrupted=await Started(crash);
        using var signal=new CancellationTokenSource();
        crash.LoseNextTransition=true;
        crash.Reply=(_,_)=>{
            if (hostStops) signal.Cancel();
            return Task.FromResult(new TurnResult(TurnStatus.Unknown,null,null,null,[]));
        };
        try { await crash.Step(interrupted,signal.Token); throw new Exception("Expected transition write failure"); } catch(IOException) {}
        crash.Advance(TimeSpan.FromHours(2));
        crash.Reopen(recover:true); await crash.Step(interrupted);
        // Amendment 3: an adapter's Unknown pauses with turnUnknown even while the host is stopping.
        Check((await History(crash,interrupted))[^1] is {State:RoomState.Paused} paused && paused.Reason==RoomReasons.TurnUnknown && crash.Calls.Count==1,
            "restart after lost pause write preserves turnUnknown beyond the deadline without redispatch, host stopping="+hostStops);
    }

    // Amendment 4: a clean host stop between turns pauses the room, the downtime uses none of its budget, and only the
    // operator resumes it.
    {
        var d=NewDriver(); var r=await Started(d);
        var budget=TimeSpan.FromSeconds((await Read(d,r)).Limits.RoomTimeoutSeconds);
        var ran=TimeSpan.FromMinutes(1);
        d.Advance(ran);
        int before=(await History(d,r)).Length;
        Check(await d.HostStop(r) && (await History(d,r)) is var stopped && stopped.Length==before+1 &&
            stopped[^1] is {Kind:EventKind.StateChanged,State:RoomState.Paused,Reason:RoomReasons.HostStopped} && d.Calls.Count==0,
            "clean host stop between turns records exactly Paused/hostStopped");
        Check(!await d.HostStop(r) && (await History(d,r)).Length==before+1,"a second host stop on the paused room records nothing");
        d.Advance(budget*2);
        d.Reopen(recover:true);
        Check(!await d.Step(r) && (await Read(d,r)).State==RoomState.Paused && (await History(d,r)).Length==before+1 && d.Calls.Count==0,
            "restart long after the budget would have run out records nothing and dispatches nothing");
        await Act(d,r,RoomAction.Start);
        Check(await d.Step(r) && d.Calls.Count==1,"operator Start after hostStopped dispatches: the downtime used no budget");
        d.Advance(budget-ran-TimeSpan.FromMinutes(1));
        Check(await d.Step(r) && d.Calls.Count==2,"a turn is still dispatched a minute before the budget left at the stop runs out");
        d.Advance(TimeSpan.FromMinutes(2));
        Check(!await d.Step(r) && (await History(d,r))[^1] is {State:RoomState.Completed,Reason:RoomReasons.RoomDeadline} && d.Calls.Count==2,
            "roomDeadline is recorded once the budget left at the stop has run out");
    }
    {
        var d=NewDriver(); var r=await Started(d);
        d.Advance(TimeSpan.FromSeconds((await Read(d,r)).Limits.RoomTimeoutSeconds)+TimeSpan.FromMinutes(1));
        Check(await d.HostStop(r) && (await History(d,r))[^1] is {State:RoomState.Completed,Reason:RoomReasons.RoomDeadline},
            "a host stop after the budget is spent completes the room with roomDeadline, not hostStopped");
    }
    {
        var d=NewDriver(); var r=await Started(d);
        d.LoseNextTransition=true;
        d.Reply=(_,_)=>Task.FromResult(new TurnResult(TurnStatus.Unknown,null,null,null,[]));
        try { await d.Step(r); throw new Exception("Expected transition write failure"); } catch (IOException) {}
        d.Reopen();
        Check(await d.HostStop(r) && (await History(d,r))[^1] is {State:RoomState.Paused,Reason:RoomReasons.TurnUnknown} && d.Calls.Count==1,
            "a host stop after a lost turnUnknown pause records turnUnknown, not hostStopped");
    }
    {
        var d=NewDriver(); var r=await Started(d); await Act(d,r,RoomAction.Pause);
        int before=(await History(d,r)).Length;
        Check(!await d.HostStop(r) && (await History(d,r)).Length==before,"a host stop leaves a room the operator paused untouched");
    }

    var spoof=NewDriver();var spoofRoom=await Started(spoof);
    spoof.Reply=(_,_)=>Task.FromResult(new TurnResult(TurnStatus.Cancelled,null,null,"engine.hostStopped",[]));
    await spoof.Step(spoofRoom);
    Check((await History(spoof,spoofRoom))[^1].Reason==RoomReasons.TurnFailed,"an adapter cannot claim hostStopped through a diagnostic code");

    var t=NewDriver();var timed=await Started(t);
    t.Advance(TimeSpan.FromMinutes(52));await Act(t,timed,RoomAction.Pause);t.Advance(TimeSpan.FromHours(3));
    t.Reopen(); await Act(t,timed,RoomAction.Start); var now=t.Now; t.Advance(TimeSpan.FromMinutes(3));
    t.Reply=(_,_)=>{t.Advance(TimeSpan.FromMinutes(5));return Task.FromResult(Answer("late",new(0,6)));};
    await t.Step(timed);
    var hist=await History(t,timed);
    Check(t.Calls.Count==1 && t.Calls[0].DeadlineUtc==now.AddMinutes(8) && hist.Last().Reason==RoomReasons.RoomDeadline && hist.Last().State==RoomState.Completed &&
        hist.Any(e=>e.Turn is {Status:TurnStatus.TimedOut,Usage.OutputTokens:6}) && !hist.Any(e=>e.Message?.Content=="late"),
        "only Running intervals consume room time and exact room deadline settles TimedOut then Completed");
    var turn=NewDriver();var tr=await Started(turn);var due=turn.Now.AddMinutes(12);
    turn.Reply=(_,_)=>{turn.Advance(TimeSpan.FromMinutes(12));return Task.FromResult(Answer());};
    await turn.Step(tr);Check(turn.Calls.Single().DeadlineUtc==due && (await History(turn,tr))[^1].Reason==RoomReasons.TimedOut,
        "turn-only timeout is inclusive and pauses while room time remains");
    var expired=NewDriver();var er=await Started(expired);expired.Advance(TimeSpan.FromHours(1));
    Check(!await expired.Step(er) && expired.Calls.Count==0 && (await History(expired,er))[^1].Reason==RoomReasons.RoomDeadline,
        "already exhausted room time completes without claiming another slot");
}

async Task Routing()
{
    foreach (var kind in new[]{"foreign agent","directed missing target","private target","other room","absent target","truncated target","malformed suggestion"})
    {
        var d=NewDriver();var r=(await Create(d,RoomLimits.Pilot with {ContextBytes=32768})).RoomId;
        var other=(await Create(d)).RoomId;
        await Post(d,r,"Brief");var hidden=await Post(d,r,"Only B",d.B);var foreign=await Post(d,other,"foreign");
        await Act(d,r,RoomAction.Start);await d.Step(r);await d.Step(r);
        var old=await Post(d,r,new string('a',16000)); await Post(d,r,new string('b',16000));await Post(d,r,new string('c',8000));
        var route=kind switch {
            "foreign agent"=>new PeerReply(MessageKind.Review,[Guid.NewGuid()],null),
            "directed missing target"=>new(MessageKind.Review,[d.B],Guid.NewGuid()),
            "malformed suggestion"=>new(MessageKind.System,[],null),
            _=>new(MessageKind.Review,[],kind switch {"private target"=>hidden.MessageId,"other room"=>foreign.MessageId,"truncated target"=>old.MessageId,_=>Guid.NewGuid()}) };
        d.Reply=(_,_)=>Task.FromResult(Answer("Keep this answer",new(1,0),route));
        await d.Step(r);var h=await History(d,r);
        var saved=h.SingleOrDefault(e=>e.Message?.Content=="Keep this answer")?.Message;
        var expected=kind is "foreign agent" or "malformed suggestion"?Visibility.Operator:
            kind=="directed missing target"?Visibility.Recipients:Visibility.Room;
        Check((await Read(d,r)).State==RoomState.Running && saved!=null && saved.TurnId==d.Calls[^1].TurnId && saved.SenderId==d.A &&
            saved.SenderKind==SenderKind.Agent && saved.ReplyTo==null && saved.Visibility==expected &&
            (expected==Visibility.Recipients?saved.RecipientIds.SequenceEqual([d.B]):saved.RecipientIds.IsEmpty) &&
            h.Last().Turn is {Status:TurnStatus.Success,DiagnosticCode:"routing.invalid"},
            kind+" drops the invalid routing suggestion, records the diagnostic and preserves the answer without widening its audience");
        await d.Step(r);
        Check(Texts(d.Calls[^1]).Contains("Keep this answer")==(expected!=Visibility.Operator),
            kind+" reaches exactly the declared audience in the next peer context");
    }
}
async Task Settlement()
{
    foreach (bool alreadyCommitted in new[]{false,true})
    {
        var d=NewDriver();var r=await Started(d);
        if (alreadyCommitted) d.LoseCompletionAck=true; else d.FailCompletions=1;
        Check(await d.Step(r),"single settlement I/O fault is retried in-process");
        var h=await History(d,r);
        Check(d.Calls.Count==1 && h.Count(e=>e.Kind==EventKind.TurnCompleted)==1 && h.Count(e=>e.Message?.TurnId==d.Calls[0].TurnId)==1,
            "replaying settlement neither redispatches the provider nor duplicates its answer, after commit="+alreadyCommitted);
    }
    var delayed=NewDriver();var id=await Started(delayed);
    delayed.FailCompletions=2;
    try { await delayed.Step(id);throw new InvalidOperationException("outage was not observed"); } catch(IOException){}
    await Act(delayed,id,RoomAction.Pause);await Act(delayed,id,RoomAction.Start);
    Check(await delayed.Step(id) && delayed.Calls.Count==2,"later pump settles a retained result and runs the explicitly resumed slot");
    var events=await History(delayed,id);
    Check(events.Count(e=>e.Turn?.Status==TurnStatus.Cancelled)==1 && events.All(e=>e.Message?.TurnId!=delayed.Calls[0].TurnId) &&
        delayed.Calls[0].TurnId!=delayed.Calls[1].TurnId,"retained old answer cannot cross a pause/resume boundary");
}
async Task PolicyGuards()
{
    var edge=new Fixture();var input=new CreateRoom(Guid.NewGuid(),null,"Boundaries",RoomMode.Roundtable,
        [new(edge.A,"author"),new(edge.B,"critic")],RoomLimits.Pilot,Classification.NonSensitive);
    await Reject(ErrorCode.Denied,()=>edge.Service.CreateRoomAsync(edge.Operator,input with {Mode=RoomMode.Debate},default),"reserved mode at room creation");
    await Reject(ErrorCode.Denied,()=>edge.Service.CreateRoomAsync(edge.Operator,input with {Classification=Classification.Restricted},default),"unsupported classification at room creation");
    foreach (var mismatch in new[]{"version","provider"})
    {
        var fixture=new Fixture();var room=await Started(fixture);
        fixture.SetHeader(room,r=>mismatch=="version"?r with {PolicyVersion="different"}:r with {AllowedProviderIds=[Guid.NewGuid()]});
        await fixture.Step(room);
        Check(fixture.Calls.Count==0 && (await History(fixture,room))[^1].Reason==RoomReasons.PolicyDenied,
            "dispatch refuses mismatched "+mismatch+" before a provider call");
    }
}
async Task Recovery()
{
    foreach(bool cancel in new[]{false,true})
    {
        var d=NewDriver();var r=await Started(d);
        d.Reply=async (_,_)=>{if(cancel) await Act(d,r,RoomAction.Cancel);return Answer();};
        d.FailCompletions=2;
        try {await d.Step(r);throw new Exception("Expected store interruption");}catch(IOException){}
        d.Reopen();
        Check(!await d.Step(r) && d.Calls.Count==1,"fresh coordinator will not duplicate an outstanding claim, cancelled="+cancel);
        d.Reopen(recover:true);d.Reopen(recover:true);
        var h=await History(d,r);
        Check(h.Count(e=>e.Turn?.Status==TurnStatus.Unknown)==1 && !await d.Step(r) &&
            (await Read(d,r)).State==(cancel?RoomState.Cancelled:RoomState.Paused),
            "repeated recovery settles once and preserves terminal cancellation, cancelled="+cancel);
        if(!cancel)
        {
            await Reject(ErrorCode.InvalidState,()=>Act(d,r,RoomAction.Pause),"pause cannot overwrite recoveredUnknown");
            Check((await History(d,r))[^1].Reason==RoomReasons.RecoveredUnknown,"Unknown reason survives denied pause");
            await Act(d,r,RoomAction.Start);await d.Step(r);
            Check(HasSlot(d.Calls[0],d.Calls[1]),"only explicit start retries the recovered slot with a new turn ID");
        }
    }
}
async Task Replay()
{
    var d=NewDriver();var r=await Started(d);
    var initial=await Read(d,r);
    var command=new RoomCommand(initial.Version,Guid.NewGuid());
    var paused=await d.Service.CommandAsync(d.Operator,r,RoomAction.Pause,command,default);
    await Act(d,r,RoomAction.Start);
    var replay=await d.Service.CommandAsync(d.Operator,r,RoomAction.Pause,command,default);
    Check(replay.Version==paused.Version && (await Read(d,r)).State==RoomState.Running,
        "old pause receipt cannot interrupt the resumed room");
    await Reject(ErrorCode.Conflict,()=>d.Service.CommandAsync(d.Operator,r,RoomAction.Cancel,command,default),
        "reuse across pause and cancel is a conflict");
    await Reject(ErrorCode.StaleVersion,()=>d.Service.CommandAsync(d.Operator,r,RoomAction.Pause,command with {IdempotencyKey=Guid.NewGuid()},default),
        "a new key cannot use a stale expected version");
    d.SeedPause(r,RoomReasons.ContextBudget);d.Reopen();
    Check(!await d.Step(r),"reopening a budget-paused room cannot dispatch it");
    await Act(d,r,RoomAction.Start);await d.Step(r);
    Check(d.Calls.Single().AgentId==d.A,"start acknowledges a retained contextBudget pause");

    var crash=NewDriver();var interrupted=await Started(crash);crash.LoseNextTransition=true;
    crash.Reply=(_,_)=>Task.FromResult(new TurnResult(TurnStatus.AuthRequired,null,null,null,[]));
    try {await crash.Step(interrupted);throw new Exception("Expected post-completion loss");} catch(IOException){}
    crash.Reopen();
    Check(!await crash.Step(interrupted) && crash.Calls.Count==1 &&
        (await History(crash,interrupted))[^1].Reason==RoomReasons.AuthRequired,
        "restart after completion but before pause reconstructs the stop without redispatch");
}
async Task DissentOverflow()
{
    var d=NewDriver();var r=await Started(d,RoomLimits.Pilot with {MaxRounds=1});
    d.Reply=(t,_)=>{
        var positions=t.Purpose==TurnPurpose.Synthesis?new[]{"New final concern."}:Enumerable.Range(1,16)
            .Select(i=>t.AgentId.ToString("N")+" "+i+new string('"',850)).ToArray();
        return Task.FromResult(Answer("observations",null,null,positions));
    };
    while(await d.Step(r)){}
    var all=await History(d,r);
    var completed=all.Where(e=>e.Kind==EventKind.TurnCompleted).Select(e=>e.Turn!).ToArray();
    var guides=all.Where(e=>e.Message?.Provenance=="engine.quoted-dissent").Select(e=>e.Message!).ToArray();
    Check(completed.Length==3 && completed.Take(2).All(t=>t.Disagreements.Length==16) &&
        completed[^1].Disagreements.Length==16 && completed[^1].Disagreements.Contains("New final concern.") &&
        completed.Take(2).All(t=>completed[^1].Disagreements.Any(p=>p.Contains(t.TurnId.ToString())) &&
            guides.Any(guide=>guide.SenderKind==SenderKind.Agent && guide.SenderId==t.AgentId && guide.Content.Contains(t.TurnId.ToString()))),
        "oversized public dissent retains all original positions and cites source turns in the bounded synthesis");
}
async Task Synthesis()
{
    var d=NewDriver();var r=await Started(d,RoomLimits.Pilot with {ContextBytes=32768});
    d.Reply=(t,_)=>Task.FromResult(d.Calls.Count switch {
        1=>Answer(new string('a',16384),null,null,"Public concern at the answer cap."),
        2=>Answer("Private response",null,new(MessageKind.Question,[d.B],null),"B-private dissent."),
        _=>Answer("Consensus.")});
    await d.Step(r);await d.Step(r);
    await Post(d,r,new string('x',16000));await Post(d,r,new string('y',16000));
    while(await d.Step(r)){}
    var synthesis=d.Calls[^1];var h=await History(d,r);
    Check(synthesis.Purpose==TurnPurpose.Synthesis && synthesis.Context.Truncated &&
        !Texts(synthesis).Contains(new string('a',16384)) && Texts(synthesis).Any(t=>t.Contains("Public concern at the answer cap.")),
        "synthesis sees public dissent even when its full-size source answer is truncated out of context");
    Check(!Texts(synthesis).Any(t=>t.Contains("B-private dissent.")) &&
        h.Last(e=>e.Kind==EventKind.TurnCompleted).Turn!.Disagreements.SequenceEqual(["Public concern at the answer cap."]),
        "the final synthesis preserves public dissent without disclosing another seat's private dissent");
    var quoted=synthesis.Context.Messages.Single(m=>m.Provenance=="engine.quoted-dissent");
    Check(quoted.SenderKind==SenderKind.Agent && quoted.SenderId==d.A && quoted.Kind==MessageKind.Review &&
        !synthesis.Context.Messages.Any(m=>m.SenderKind==SenderKind.System && m.Content.Contains("Public concern")),
        "synthesis receives quoted dissent under its actual participant identity");
    Check(h.Count(e=>e.Message is {SenderKind:SenderKind.Agent,Provenance:"engine.quoted-dissent"})==1 &&
        synthesis.Context.Messages.Where(m=>m.Provenance=="engine.quoted-dissent").All(m=>h.Any(e=>e.Message?.MessageId==m.MessageId)),
        "the dissent guide is a replayable stored message with a real reply target");
}
await StateTransitionWriters();
await CredentialChecks.Run(Check);await Settlement();await PolicyGuards();await DissentOverflow();await Synthesis();await Replay();await Conversation();await Limits();await Stops();await Interruptions();await Routing();await Recovery();
await HistoryChecks.Run(Check);
await TurnReadChecks.Run(Check);
await LateSettlementChecks.RunPinned(Check);
await LateSettlementChecks.RunUnknown(Check);
await LateSettlementChecks.RunRefused(Check);
await LateSettlementChecks.RunFinished(Check);
await PeerChecks.Run(Check);
Console.WriteLine($"{checks} engine assertions passed.");
