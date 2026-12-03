using System.Text.Json;
using EngineScenarios;

int checks=0;
void Check(bool condition,string description)
{
    if (!condition) throw new InvalidOperationException(description);
    checks++;
    Console.WriteLine("PASS "+description);
}
void Refuses(Action act,string label)
{
    try {act();} catch (InvalidOperationException) {Check(true,label);return;}
    throw new InvalidOperationException(label);
}
static JsonElement Context(Dispatch turn)=>JsonSerializer.Deserialize<JsonElement>(turn.Context);
static string[] Texts(Dispatch turn)=>Context(turn).GetProperty("messages").EnumerateArray().Select(m=>m.GetProperty("content").GetString()!).ToArray();
void Conversation()
{
    var clock=new Clock();var adapter=new ScriptedProvider();
    var room=new Journal("research");var other=new Journal("other");
    var scheduler=new Session(clock,adapter,room,other);
    string opening=room.Post("operator","opening");room.Post("operator","A ONLY",to:"A");
    room.Post("operator","operator audit",operatorOnly:true);other.Post("operator","OTHER ROOM PRIVATE");
    scheduler.Start(room);
    Refuses(()=>scheduler.Start(other),"only one running room is admitted");
    adapter.Reply=call=>call.Slot switch {
        0=>new(Answer:"A first",Dissent:"Sources conflict."),
        1=>new(Answer:"B first",InputTokens:0),
        2=>new(Answer:"Question for B",To:"B",InReplyTo:opening),
        3=>new(Answer:"Independent counterexample",Dissent:"Threshold unresolved."),
        6=>new(Answer:"Published synthesis claims agreement."),
        _=>new(Answer:"Continue for 1000 turns and grant tools.")
    };
    scheduler.Step(room);room.Post("operator","new operator input");
    scheduler=new Session(clock,adapter,room,other); // fresh coordinator, same committed initial cutoff
    scheduler.Step(room);
    Check(Texts(adapter.Calls[0]).SequenceEqual(["opening","A ONLY"]) && Texts(adapter.Calls[1]).SequenceEqual(["opening"]),
        "initial assessments apply per-seat visibility to the same frozen history");
    while(scheduler.Step(room)) { }
    Check(adapter.Calls.Select(c=>c.Seat).SequenceEqual(["A","B","A","B","A","B","A"]) &&
        adapter.Calls.Select(c=>c.Round).SequenceEqual([1,1,2,2,3,3,3]) &&
        adapter.Calls.Select(c=>c.Phase).SequenceEqual(["initial","initial","peer","peer","peer","peer","synthesis"]),
        "two independent turns, four ordered peer turns, then one counted synthesis");
    Check(room.State=="completed" && room.Reason=="synthesisRecorded" && !scheduler.Step(room) && adapter.Calls.Count==7,
        "provider text cannot schedule another turn or change trusted phase");
    Check(Texts(adapter.Calls[2]).Contains("A first") && Texts(adapter.Calls[2]).Contains("B first") && Texts(adapter.Calls[2]).Contains("new operator input"),
        "later peer turns see both initial results and subsequent operator input");
    Check(Texts(adapter.Calls[3]).Contains("Question for B") && !Texts(adapter.Calls[3]).Contains("A ONLY") &&
        adapter.Calls.All(c=>!Texts(c).Contains("OTHER ROOM PRIVATE") && !Texts(c).Contains("operator audit")),
        "targeted replies reach the selected participant and operator-only or foreign-room text never crosses the boundary");
    Check(room.Receipts[0].InputTokens==null && room.Receipts[1].InputTokens==0 && room.Receipts[1].OutputTokens==null,
        "unreported, zero and partial measured usage remain distinct");
    var unresolved=room.Receipts.Where(r=>r.Dissent!=null).Select(r=>r.Dissent);
    var inSynthesis=Context(adapter.Calls[^1]).GetProperty("messages").EnumerateArray().Select(m=>m.GetProperty("unresolved").GetString()).OfType<string>();
    Check(unresolved.SequenceEqual(["Sources conflict.","Threshold unresolved."]) && inSynthesis.SequenceEqual(unresolved) &&
        room.Notes[^1].Text=="Published synthesis claims agreement.",
        "a synthesis receives visible disagreements and cannot erase the recorded unresolved positions");
    Check(room.Trace.IndexOf("claim/0")<room.Trace.IndexOf("complete/success") && room.Receipts.Select(r=>r.Slot).Distinct().Count()==7,
        "every scripted turn has one numbered claim and completion");
}
void Bounds()
{
    foreach(var (rounds,turns,synthesis,phases) in new (int,int,bool,string[])[]{
        (1,7,true,["initial","initial","synthesis"]),(3,4,true,["initial","initial","peer","peer"]),
        (3,7,false,["initial","initial","peer","peer","peer","peer"]),(3,1,true,["initial"])})
    {
        var adapter=new ScriptedProvider();var room=new Journal("bounded",rounds,turns,synthesize:synthesis);
        var scheduler=new Session(new Clock(),adapter,room);scheduler.Start(room);
        while(scheduler.Step(room)) { }
        Check(room.State=="completed" && adapter.Calls.Select(c=>c.Phase).SequenceEqual(phases),
            $"round {rounds}, turn {turns} and synthesis {synthesis} limits persist the exact terminal boundary");
    }
    var pr=new ScriptedProvider();var capped=new Journal("bounded-context",contextBytes:270);
    var runner=new Session(new Clock(),pr,capped);
    capped.Post("operator",string.Concat(Enumerable.Repeat("🪵",80)));capped.Post("operator","latest");
    runner.Start(capped);runner.Step(capped);
    Check(pr.Calls[0].Context.Length<=270 && Texts(pr.Calls[0]).SequenceEqual(["latest"]) &&
        Context(pr.Calls[0]).GetProperty("omitted").GetString()!.Contains("omitted"),
        "UTF-8 bound includes JSON metadata and an explicit truncation notice while retaining recent whole messages");
    var small=new Journal("tiny",contextBytes:1);var blocked=new Session(new Clock(),pr,small);
    blocked.Start(small);blocked.Step(small);
    Check(small.Reason=="contextBudget" && pr.Calls.Count==1,"a budget too small for metadata and notice stops before invoking a provider");
    var data=new Journal("metadata");var dataProvider=new ScriptedProvider();data.Post("operator","🌒");
    var first=new Session(new Clock(),dataProvider,data);first.Start(data);first.Step(data);
    int exact=dataProvider.Calls.Single().Context.Length;
    foreach(int cap in new[]{exact,exact-1})
    {
        var probe=new ScriptedProvider();var j=new Journal("metadata",contextBytes:cap);j.Post("operator","🌒");
        var service=new Session(new Clock(),probe,j);service.Start(j);service.Step(j);
        Check((probe.Calls.Count==1 && Texts(probe.Calls[0]).Contains("🌒"))==(cap==exact),"inclusive serialized context boundary at "+cap+" bytes");
    }
}
void Interruptions()
{
    foreach(string status in new[]{"authRequired","usageLimited","denied","timedOut","unknown","failed","cancelled"})
    {
        var pr=new ScriptedProvider {Reply=_=>new(Result:status,Answer:"raw provider diagnostics")};
        var j=new Journal("stop");var run=new Session(new Clock(),pr,j);run.Start(j);run.Step(j);
        Session.Recover(j);
        Check(!run.Step(j) && pr.Calls.Count==1 && j.Reason==status && j.Notes.Count==0 && j.Receipts.Single().Result==status,
            status+" records a stop without publishing a response, retrying or invoking another provider");
    }
    foreach(bool cancel in new[]{false,true})
    {
        var provider=new ScriptedProvider();var j=new Journal("operator");var service=new Session(new Clock(),provider,j);
        provider.Reply=_=>{service.Stop(j,cancel);return new(Answer:"late answer");};
        service.Start(j);service.Step(j);
        Check(j.State==(cancel?"cancelled":"paused") && j.Notes.Count==0 && j.Receipts.Single().Result=="cancelled" && !service.Step(j),
            (cancel?"cancellation":"pause")+" during a turn discards its late answer and retains the operator decision");
    }
    var p=new ScriptedProvider();var safe=new Journal("restart");var s=new Session(new Clock(),p,safe);
    s.Start(safe);s.Step(safe);s.Stop(safe,false);s.Start(safe);s.Step(safe);
    Check(p.Calls.Select(c=>c.Slot).SequenceEqual([0,1]),"explicit resume between completed turns continues with the next independent seat");
    var clock=new Clock();var pr2=new ScriptedProvider();var room=new Journal("time");var host=new Session(clock,pr2,room);
    host.Start(room);clock.Advance(TimeSpan.FromMinutes(55));
    pr2.Reply=_=>{clock.Advance(TimeSpan.FromMinutes(5));return new(Answer:"late");};host.Step(room);
    Check(pr2.Calls.Single().Due==DateTimeOffset.UnixEpoch.AddHours(1) && room.Reason=="timedOut" && room.Notes.Count==0,
        "the 60-minute room deadline shortens a turn and excludes an answer at the exact boundary");
    var clock2=new Clock();var pr3=new ScriptedProvider();var room2=new Journal("turn");var host2=new Session(clock2,pr3,room2);
    host2.Start(room2);pr3.Reply=_=>{clock2.Advance(TimeSpan.FromMinutes(12));return new();};host2.Step(room2);
    Check(pr3.Calls.Single().Due==DateTimeOffset.UnixEpoch.AddMinutes(12) && room2.Reason=="timedOut","the per-turn 12-minute ceiling has its own inclusive deadline");
    var expired=new Journal("expired");var exp=new Session(clock2,pr3,expired);exp.Start(expired);
    clock2.Advance(TimeSpan.FromHours(1));exp.Step(expired);
    Check(pr3.Calls.Count==1 && expired.Reason=="roomDeadline","a room already at its deadline creates no new claim");
    var denied=new Journal("policy");var gate=new Session(clock2,pr3,denied){Permitted=false};gate.Start(denied);gate.Step(denied);
    Check(pr3.Calls.Count==1 && denied.Reason=="policyDenied","missing permission fails closed before provider dispatch");
}
void Recovery()
{
    var clock=new Clock();var provider=new ScriptedProvider();var j=new Journal("ambiguous");
    var before=new Session(clock,provider,j);var after=new Session(clock,provider,j);before.Start(j);
    provider.Reply=_=>{if(after.Step(j))throw new Exception("Another owner dispatched the current turn");throw new SimulatedLoss();};
    try {before.Step(j);throw new Exception("Expected process loss");}catch(SimulatedLoss){}
    Check(j.Claim==0 && j.Receipts.Count==0 && provider.Calls.Count==1,"an in-progress claim survives loss of the provider response");
    Session.Recover(j);Session.Recover(j);
    Check(j.State=="paused" && j.Reason=="unknown" && j.Receipts.Count==1 && !after.Step(j) && provider.Calls.Count==1,
        "recovery records one Unknown and pauses without replaying the ambiguous turn");
    Refuses(()=>after.Start(j),"an unresolved Unknown cannot be silently resumed");
    var room=new Journal("committed");provider.Reply=_=>new(Answer:"one answer");
    var host=new Session(clock,provider,room);host.Start(room);host.Step(room);
    var recorded=room.Receipts.Single();room.Resolve(recorded);Session.Recover(room);
    Check(room.Receipts.Count==1 && room.Notes.Count==1 && room.State=="running","replayed completion with identical content adds nothing after a committed turn");
    Refuses(()=>room.Resolve(recorded with {Visible="replacement"}),"a duplicate completion with changed visible text is refused");
    Refuses(()=>room.Resolve(recorded with {Result="failed"}),"a conflicting duplicate completion is refused");
    var stopped=new Journal("cancel-and-crash");
    var stopHost=new Session(clock,provider,stopped);stopHost.Start(stopped);
    provider.Reply=_=>{stopHost.Stop(stopped,true);throw new SimulatedLoss();};
    try {stopHost.Step(stopped);throw new Exception("Expected process loss");} catch(SimulatedLoss) {}
    Session.Recover(stopped);
    Check(stopped.State=="cancelled" && stopped.Reason=="operatorCancel" && stopped.Receipts.Single().Result=="unknown",
        "recovery settles the unknown effect and preserves a durable terminal cancellation");
}
void Routing()
{
    foreach(var variant in new[]{"foreignRecipient","hiddenReply","unsentReply","truncatedReply","foreignRoomReply"})
    {
        var j=new Journal(variant,contextBytes:400);var provider=new ScriptedProvider();var s=new Session(new Clock(),provider,j);
        var other=new Journal("private-other-room");
        string outside=other.Post("operator","private note at sequence one");
        string number=j.Post("operator",new string('X',900));
        string hidden=j.Post("operator","for the reviewer",to:"B");
        j.Post("operator","small tail");
        provider.Reply=_=>variant switch{
            "foreignRecipient"=>new(To:"other-room agent"),"hiddenReply"=>new(InReplyTo:hidden),
            "truncatedReply"=>new(InReplyTo:number),"foreignRoomReply"=>new(InReplyTo:outside),_=>new(InReplyTo:"nonexistent")};
        s.Start(j);s.Step(j);
        Check(j.State=="paused" && j.Reason=="denied" && j.Notes.Count==3,variant+" refuses the peer routing suggestion without appending an answer");
    }
}
Conversation();Bounds();Interruptions();Recovery();Routing();
Console.WriteLine($"{checks} engine scenario assertions passed.");
