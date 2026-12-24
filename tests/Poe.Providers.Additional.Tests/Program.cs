using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AdditionalProviderFixtures;
using Poe.Contracts;
using Poe.Providers.Additional;

int passes=0;
void Check(bool good,string name) { if(!good)throw new InvalidOperationException(name);passes++;Console.WriteLine("PASS "+name); }
var clock=new FixtureClock();
var agent=new AgentRegistration(Guid.NewGuid(),Guid.NewGuid(),LocalProvider.Model,[],"fixture.ollama",true,Entitlement.Permitted);
Guid room=Guid.NewGuid();var digest=new string('a',64);
var approved=new LocalEnrollment(true,true,true,digest,digest,LocalProvider.Endpoint,LocalProvider.MinimumContextTokens);
var generation=new RoomGeneration(room,agent.ProviderId,377,true);
var message=new Message(Guid.NewGuid(),room,1,SenderKind.Operator,Guid.NewGuid(),[],MessageKind.Question,null,null,clock.GetUtcNow(),"Approved room excerpt — test only",[],"operator",Visibility.Room);
var turn=new TurnRequest(room,Guid.NewGuid(),agent.AgentId,1,TurnPurpose.InitialAssessment,RoomMode.Roundtable,"critic",
    new([message],false,null),clock.GetUtcNow().AddMinutes(2),[]);
const string terminal="""{"model":"fixture-local:checked","done":true,"done_reason":"stop","message":{"role":"assistant","content":"answer","thinking":"FIXTURE-PRIVATE-DO-NOT-EXPORT"}}""";
HttpResponseMessage Response(HttpStatusCode status,string text)=>new(status){Content=new StringContent(text,Encoding.UTF8,"application/json")};
// C04 owns rendering and the shared screen. Keep C09 standalone with fixed contract doubles.
string[] credentials=["xai-"+new string('q',24),"AIza"+new string('z',35),"sk-"+new string('r',24),"ghp_"+new string('h',24)];
bool Sensitive(string value)=>credentials.Any(value.Contains);
string Render(TurnRequest input){
    if(input.Context.Messages.Any(m=>Sensitive(m.Content)))throw new ContractException(ErrorCode.Denied);
    return "synthetic rendered evidence for "+input.TurnId.ToString("D");
}
LocalProvider Adapter(FakeTransport transport,Route route=Route.LocalFixture,AgentRegistration? registration=null,LocalEnrollment? enrollment=null,
    RoomGeneration? roomPolicy=null,Action<Guid,TimeSpan>? hint=null,Func<TurnRequest,string>? render=null)=>
    new(route,registration??agent,enrollment??approved,_=>roomPolicy??generation,transport,clock,hint,render??Render,Sensitive);
using var happy=new FakeTransport(async (req,ct)=>{
    Check(req.Method==HttpMethod.Post && req.RequestUri!.OriginalString==LocalProvider.Endpoint && !req.Headers.Any(),"scoped fixed URI and no credentials or cookies");
    using var doc=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
    var root=doc.RootElement;
    Check(root.EnumerateObject().Select(x=>x.Name).Order().SequenceEqual(["messages","model","options","shift","stream","truncate"]) &&
        root.GetProperty("model").GetString()==LocalProvider.Model && !root.GetProperty("stream").GetBoolean(),"request forbids tools, resume, cloud and streaming");
    Check(root.GetProperty("truncate").ValueKind==JsonValueKind.False && root.GetProperty("shift").ValueKind==JsonValueKind.False,
        "chat explicitly disables both template truncation and context shifting");
    var options=root.GetProperty("options");
    Check(options.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(["num_ctx","num_predict"]) &&
        options.GetProperty("num_ctx").GetInt32()==approved.ContextTokens,"request uses enrolled context window");
    Check(options.GetProperty("num_predict").GetInt32()==generation.OutputTokens,"request uses room generation budget");
    var row=root.GetProperty("messages").EnumerateArray().Single();
    Check(row.GetProperty("role").GetString()=="user" && row.GetProperty("content").GetString()==Render(turn),
        "passes the shared renderer output unchanged to one user message");
    return Response(HttpStatusCode.OK,terminal);
});
var local=Adapter(happy);
var reply=await local.InvokeAsync(turn,default);
Check(reply is {Status:TurnStatus.Success,Answer:"answer",Usage:null} && !Encoding.UTF8.GetString(Wire.Encode(reply)).Contains("PRIVATE") && happy.Sends==2,"terminal result discards private reasoning");
using var never=new FakeTransport((_,_)=>throw new Exception("unapproved transport used"));
foreach(var (route,code) in new[]{(Route.GrokAcp,"grok.verify-entitlement-and-permissions"),(Route.Antigravity,"antigravity.await-review-and-policy"),
    (Route.XaiApi,"paid.enroll-separately-and-set-cap"),(Route.GeminiApi,"paid.enroll-separately-and-set-cap"),(Route.Unsupported,"provider.unsupported")})
{
    var adapter=Adapter(never,route);
    Check(!(await adapter.DiscoverAsync(default)).Enabled && await adapter.HealthAsync(default)==ProviderHealth.Denied &&
        (await adapter.InvokeAsync(turn,default)).DiagnosticCode==code,route+" disabled with actionable reason");
}
foreach(var enrollment in new[]{approved with{OwnerVerified=false},approved with{CloudDisabled=false},approved with{Endpoint="https://private.invalid/"},
    approved with{LicenseApproved=false},approved with{InstalledDigest=new string('b',64)},approved with{ApprovedDigest="invalid",InstalledDigest="invalid"},
    approved with{ContextTokens=511},approved with{ContextTokens=131073}})
    Check((await Adapter(never,enrollment:enrollment).InvokeAsync(turn,default)).Status==TurnStatus.Denied,"unverified listener, weights, license or window refuse");
foreach(var registration in new[]{agent with{Enabled=false},agent with{PolicyStatus=Entitlement.Unknown},agent with{ExecutionProfile="live.ollama"},agent with{ModelId="cloud"}})
    Check((await Adapter(never,registration:registration).InvokeAsync(turn,default)).Status==TurnStatus.Denied,"unapproved real profile or model refuses");
foreach(var policy in new[]{generation with{RoomId=Guid.NewGuid()},generation with{ProviderId=Guid.NewGuid()},generation with{ExportApproved=false},
    generation with{OutputTokens=0},generation with{OutputTokens=8193}})
    Check((await Adapter(never,roomPolicy:policy).InvokeAsync(turn,default)).Status==TurnStatus.Denied,"room/provider/output enrollment guard");
foreach(var bad in new[]{turn with{AgentId=Guid.NewGuid()},turn with{AllowedCapabilities=[Capability.ReadOnlyTools]},turn with{Mode=RoomMode.Debate}})
    Check((await Adapter(never).InvokeAsync(bad,default)).Status==TurnStatus.Denied,"turn authority and capability guard");
Check(LocalProvider.MinimumContextTokens==RoomLimits.Pilot.ContextBytes+2048+128+8192,"enrollment covers the largest v1 room, framing, template and generation");
foreach (var window in new[]{8192, LocalProvider.MinimumContextTokens-1}) {
    var undersized=Adapter(never,enrollment:approved with {ContextTokens=window});
    Check(!(await undersized.DiscoverAsync(default)).Enabled && await undersized.HealthAsync(default)==ProviderHealth.Denied,
        "undersized enrollment unavailable before a room starts");
}
foreach (bool missingRenderer in new[]{true,false}) {
    var incomplete=new LocalProvider(Route.LocalFixture,agent,approved,_=>generation,never,clock,
        renderPrompt:missingRenderer ? null : Render, containsCredential:missingRenderer ? Sensitive : null);
    Check(!(await incomplete.DiscoverAsync(default)).Enabled &&
        (await incomplete.InvokeAsync(turn,default)).DiagnosticCode=="local.configure-prompt-boundary",
        "incomplete renderer or screen refuses before transport");
}
using(var handler=new FakeTransport((_,_)=>Task.FromResult(Response(HttpStatusCode.OK,terminal)))) {
    var full=generation with {OutputTokens=LocalProvider.MaxOutputTokens};
    var size=approved.ContextTokens-128-full.OutputTokens;
    Check((await Adapter(handler,roomPolicy:full,render:_=>new string('a',size)).InvokeAsync(turn,default)).Status==TurnStatus.Success &&
        (await Adapter(handler,roomPolicy:full,render:_=>new string('a',size+1)).InvokeAsync(turn,default)).DiagnosticCode=="turn.context-budget" &&
        handler.Sends==2,"rendered bytes plus template and room output reserve fit exactly; one over is refused");
}
Check((await Adapter(never).InvokeAsync(turn with{DeadlineUtc=clock.GetUtcNow()},default)).Status==TurnStatus.TimedOut &&
    (await Adapter(never).InvokeAsync(turn,new CancellationToken(true))).Status==TurnStatus.Cancelled && never.Sends==0,"pre-cancelled and expired never send");
async Task<TurnResult> Decode(string body)
{
    using var handler=new FakeTransport((_,_)=>Task.FromResult(Response(HttpStatusCode.OK,body)));
    return await Adapter(handler).InvokeAsync(turn,default);
}
foreach(var (body,status,code,name) in new[]{
    (terminal.Replace("true","false"),TurnStatus.Failed,"reply.invalid-terminal","unfinished response"),
    (terminal.Replace("\"stop\"","\"length\""),TurnStatus.Failed,"reply.output-truncated","explicit output exhaustion"),
    (terminal.Replace("\"stop\"","\"other\""),TurnStatus.Failed,"reply.invalid-terminal","unrecognized terminal reason"),
    (terminal.Replace("\"content\"","\"tool_calls\":[],\"content\""),TurnStatus.Denied,"reply.tools-refused","tool field"),
    (terminal.Replace("\"assistant\"","\"system\""),TurnStatus.Failed,"reply.invalid-terminal","role mismatch"),
    (terminal.Replace("\"content\":","\"content\":\"first\",\"content\":"),TurnStatus.Failed,"reply.invalid-terminal","duplicate message member"),
    (terminal.Replace("\"done\":","\"done\":false,\"done\":"),TurnStatus.Failed,"reply.invalid-terminal","duplicate root member"),
    (terminal.Replace(LocalProvider.Model,"other"),TurnStatus.Failed,"reply.invalid-terminal","model mismatch"),
    (terminal.Replace("\"done\":","\"error\":\"private\",\"done\":"),TurnStatus.Failed,"reply.invalid-terminal","error in final frame"),
    ("{",TurnStatus.Failed,"reply.invalid-terminal","malformed JSON"),
    (new string('x',LocalProvider.MaxReplyBytes+1),TurnStatus.Failed,"reply.too-large","oversized response"),
    (terminal.Insert(1,$"\"prompt_eval_count\":{approved.ContextTokens},"),TurnStatus.Failed,"reply.context-truncated","measured input at window"),
    (terminal.Insert(1,$"\"prompt_eval_count\":{approved.ContextTokens+1},"),TurnStatus.Failed,"reply.context-truncated","measured input over window"),
    (terminal.Insert(1,"\"eval_count\":378,"),TurnStatus.Failed,"reply.invalid-terminal","output exceeds room grant")})
{
    var rejected=await Decode(body);
    Check(rejected.Status==status && rejected.DiagnosticCode==code && rejected.Answer==null,name);
}
// A finished reply that is refused still used the tokens it reports.
const string input="\"prompt_eval_count\":7,", output="\"eval_count\":5,";
foreach(var (body,code,name) in new[]{
    (terminal.Replace("\"content\"","\"tool_calls\":[],\"content\""),"reply.tools-refused","tool field"),
    (terminal.Replace("\"assistant\"","\"system\""),"reply.invalid-terminal","role mismatch"),
    (terminal.Replace("\"stop\"","\"other\""),"reply.invalid-terminal","unrecognized terminal reason"),
    (terminal.Replace("\"done_reason\"","\"reason\""),"reply.invalid-terminal","missing terminal reason"),
    (terminal.Replace("\"message\"","\"other\""),"reply.invalid-terminal","missing message"),
    (terminal.Replace("\"answer\"","\"\""),"reply.invalid-terminal","empty answer"),
    (terminal.Replace("\"answer\"","\""+new string('a',8193)+"\""),"reply.invalid-terminal","answer over the visible limit")})
{
    Check(await Decode(body.Insert(1,input+output)) is {Answer:null} complete && complete.DiagnosticCode==code && complete.Usage==new TokenUsage(7,5),
        name+" keeps a complete token report");
    foreach(var (counts,known) in new (string,TokenUsage?)[]{(input,new(7,null)),(output,new(null,5)),(input+"\"eval_count\":-1,",new(7,null)),
        (input+"\"eval_count\":null,",new(7,null)),(output+"\"prompt_eval_count\":\"7\",",new(null,5)),
        ("\"prompt_eval_count\":9007199254740992,\"eval_count\":200000,",new(null,200000)),("\"prompt_eval_count\":-1,\"eval_count\":1.5,",null)})
        Check(await Decode(body.Insert(1,counts)) is {Answer:null} refused && refused.DiagnosticCode==code && refused.Usage==known,
            name+" keeps every usable count of "+counts);
}
Check(await Decode(terminal.Insert(1,input+"\"eval_count\":-1,")) is {DiagnosticCode:"reply.invalid-terminal"} half && half.Usage==new TokenUsage(7,null),
    "an unusable count refuses the reply and the other count is still reported");
Check(await Decode(terminal.Insert(1,input+"\"eval_count\":378,")) is {DiagnosticCode:"reply.invalid-terminal"} over && over.Usage==new TokenUsage(7,378),
    "output over the room grant is refused and still reported");
// The host reserves the context window. A lower complete report would release the rest, so counts that are not final must fill it.
string Counts(TokenUsage usage)=>(usage.InputTokens is {} i?$"\"prompt_eval_count\":{i},":"")+(usage.OutputTokens is {} o?$"\"eval_count\":{o},":"");
int reserved=approved.ContextTokens;
TokenUsage[] within=[new(7,5),new(reserved-5,4),new(reserved-1,null)];
TokenUsage[] beyond=[new(reserved-5,5),new(null,200000),new(Wire.MaxExactInteger,Wire.MaxExactInteger)];
foreach(var (body,name) in new[]{
    (terminal.Replace("true","false"),"unfinished response"),
    (terminal.Replace("\"done\":true,",""),"response without a final mark"),
    (terminal.Replace(LocalProvider.Model,"other"),"model mismatch"),
    (terminal.Replace("\""+LocalProvider.Model+"\"","7"),"unreadable model"),
    (terminal.Replace("\"done\":","\"error\":\"private\",\"done\":"),"error in final frame")})
{
    foreach(var counts in within)
        Check(await Decode(body.Insert(1,Counts(counts))) is {DiagnosticCode:"reply.invalid-terminal",Usage:null},name+" is no complete token report "+counts);
    foreach(var counts in beyond)
        Check(await Decode(body.Insert(1,Counts(counts))) is {Status:TurnStatus.Failed,DiagnosticCode:"reply.invalid-terminal"} kept && kept.Usage==counts,
            name+" cannot hide a use of the whole window "+counts);
}
Check((await Decode(terminal.Insert(1,$"\"prompt_eval_count\":{approved.ContextTokens-1},"))).Usage==new TokenUsage(approved.ContextTokens-1,null),"measured input below enrollment boundary accepted");
Check((await Decode(terminal.Insert(1,"\"eval_count\":0,"))).Usage==new TokenUsage(null,0) &&
    (await Decode(terminal.Insert(1,"\"prompt_eval_count\":-1,"))).Status==TurnStatus.Failed &&
    (await Decode(terminal.Insert(1,"\"eval_count\":9007199254740992,"))).Status==TurnStatus.Failed,"measured zero, absent and invalid counts independent");
foreach(int size in new[]{8192,8193})
{
    string answer=new string('é',4096)+(size==8192?"":"a");
    var bounded=await Decode(terminal.Replace("\"answer\"",JsonSerializer.Serialize(answer)));
    Check(size==8192 ? bounded.Status==TurnStatus.Success && bounded.Answer==answer : bounded.Status==TurnStatus.Failed && bounded.Answer==null,
        "visible answer "+size+" UTF-8 bytes");
}
foreach(string marker in credentials)
{
    var sensitive=turn with{Context=new([message with{Content="synthetic "+marker}],false,null)};
    using var canaryHandler=new FakeTransport((_,_)=>Task.FromResult(Response(HttpStatusCode.OK,terminal)));
    Check((await Adapter(canaryHandler).InvokeAsync(sensitive,default)).DiagnosticCode=="turn.sensitive" && canaryHandler.Sends==0,
        marker[..4]+" input marker refused before send");
    var redacted=await Decode(terminal.Replace("answer",marker).Insert(1,"\"prompt_eval_count\":7,\"eval_count\":0,"));
    Check(redacted.DiagnosticCode=="reply.sensitive" && !Encoding.UTF8.GetString(Wire.Encode(redacted)).Contains(marker),marker[..4]+" output marker withheld");
    Check(redacted.Usage==new TokenUsage(7,0),marker[..4]+" measured usage retained when output is withheld");
}
foreach (var (size,code) in new[]{(LocalProvider.MaxReplyBytes,(string?)null),(LocalProvider.MaxReplyBytes+1,"reply.too-large")})
{
    using var handler=new FakeTransport((_,_)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){
        Content=new StreamContent(new UncountedStream(Encoding.UTF8.GetBytes(terminal.PadRight(size))))}));
    Check((await Adapter(handler).InvokeAsync(turn,default)).DiagnosticCode==code,"unannounced response length "+size);
}
foreach(var (status,expected) in new[]{(401,TurnStatus.AuthRequired),(403,TurnStatus.AuthRequired),(302,TurnStatus.Denied),(500,TurnStatus.Unknown),(404,TurnStatus.Unknown)})
{
    using var handler=new FakeTransport((_,_)=>Task.FromResult(Response((HttpStatusCode)status,"fixture-private")));
    Check((await Adapter(handler).InvokeAsync(turn,default)).Status==expected && handler.Sends==2,"HTTP "+status+" private body redacted and one chat");
}
foreach(var (header,expected) in new[]{
    (new RetryConditionHeaderValue(TimeSpan.FromSeconds(17)),17),
    (new RetryConditionHeaderValue(clock.GetUtcNow().AddSeconds(31)),31),
    (new RetryConditionHeaderValue(clock.GetUtcNow().AddMinutes(-1)),0),
    (new RetryConditionHeaderValue(TimeSpan.FromDays(7)),LocalProvider.MaxRetrySeconds)})
{
    using var handler=new FakeTransport((_,_)=>{var r=Response(HttpStatusCode.TooManyRequests,"sensitive");r.Headers.RetryAfter=header;return Task.FromResult(r);});
    int seconds=0;
    var stopped=await Adapter(handler,hint:(id,delay)=>{if(id==turn.TurnId) seconds=(int)delay.TotalSeconds;}).InvokeAsync(turn,default);
    Check(stopped.Status==TurnStatus.UsageLimited && seconds==expected && handler.Sends==2,"bounded retry hint "+expected+" seconds on injected clock");
}
foreach(bool timeout in new[]{false,true})
{
    using var cancel=new CancellationTokenSource();
    var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var handler=new FakeTransport(async(_,ct)=>{entered.SetResult();await Task.Delay(Timeout.Infinite,ct);throw new Exception();});
    var waiting=Adapter(handler).InvokeAsync(turn,cancel.Token);await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
    if(timeout)clock.Expire!();else cancel.Cancel();
    Check((await waiting.WaitAsync(TimeSpan.FromSeconds(3))).Status==(timeout?TurnStatus.TimedOut:TurnStatus.Cancelled) && handler.Sends==2,"in-flight stop timeout="+timeout);
}
var delayed=new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
using(var handler=new FakeTransport((_,_)=>delayed.Task))
{
    var waiting=Adapter(handler).InvokeAsync(turn,default);
    clock.Expire!();
    TurnResult? bounded=null;
    try { bounded=await waiting.WaitAsync(TimeSpan.FromSeconds(3)); } catch(TimeoutException) {}
    Check(bounded?.Status==TurnStatus.TimedOut && !delayed.Task.IsCompleted,"deadline bounds an uncooperative in-memory transport");
    delayed.SetResult(Response(HttpStatusCode.OK,terminal));
}
// Advance the wall clock without firing the timer: completion must still check the absolute deadline.
using(var handler=new FakeTransport((_,_)=>{
    clock.Now=turn.DeadlineUtc;
    return Task.FromResult(Response(HttpStatusCode.OK,terminal));
})) {
    var before=clock.GetUtcNow();
    var late=await Adapter(handler).InvokeAsync(turn,default);
    Check(late is {Status:TurnStatus.TimedOut,Answer:null} && handler.Sends==2,"body returned at deadline is withheld even before timer fires");
    clock.Now=before;
}
using(var handler=new FakeTransport((_,_)=>{
    byte[] bad=Encoding.UTF8.GetBytes(terminal);
    bad[Array.IndexOf(bad,(byte)'a',terminal.IndexOf("answer",StringComparison.Ordinal))]=0xff;
    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(bad)});
}))
    Check((await Adapter(handler).InvokeAsync(turn,default)).DiagnosticCode=="reply.invalid-terminal","invalid UTF-8 answer withheld");
using(var handler=new FakeTransport((_,_)=>throw new HttpRequestException("fixture-private")))
    Check((await Adapter(handler).InvokeAsync(turn,default)).Status==TurnStatus.Unknown && handler.Sends==2,"lost transport reply never switches or retries");
// Each stop follows the last byte of the reply, so its answer is withheld and its token counts are known.
foreach(var (source,status,code) in new[]{("caller",TurnStatus.Cancelled,"turn.cancelled"),("deadline timer",TurnStatus.TimedOut,"turn.timed-out"),
    ("deadline clock",TurnStatus.TimedOut,"turn.timed-out"),("closing fault",TurnStatus.Unknown,"turn.unknown-no-retry")})
foreach(var counts in within.Concat(beyond))
{
    using var caller=new CancellationTokenSource();
    var before=clock.GetUtcNow();
    int closes=0;
    using var handler=new FakeTransport((_,_)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){
        Content=new StreamContent(new EndingStream(Encoding.UTF8.GetBytes(terminal.Insert(1,Counts(counts))),()=>{
            if(source=="caller") caller.Cancel();
            else if(source=="deadline timer") clock.Expire!();
            else if(source=="deadline clock") clock.Now=turn.DeadlineUtc;
            else if(++closes>1) throw new IOException("fixture"); // the body closes first, then the response
        }))}));
    var late=await Adapter(handler).InvokeAsync(turn,caller.Token);
    clock.Now=before;
    late.Validate();
    Check(late.Status==status && late.DiagnosticCode==code && late.Answer==null && late.Usage==(beyond.Contains(counts)?counts:null),
        source+" after the reply withholds the answer and keeps only a use of the whole window "+counts);
}
await InventoryChecks.Run(handler=>Adapter(handler),turn,clock,Check);
await EnrolledOllamaChecks.Run(agent,turn,clock,Check);
await BudgetChecks.Run(Check);
Console.WriteLine($"{passes} additional-provider assertions passed.");

internal sealed class UncountedStream(byte[] bytes):MemoryStream(bytes) {public override bool CanSeek=>false;}
internal sealed class EndingStream(byte[] bytes,Action closed):MemoryStream(bytes)
{protected override void Dispose(bool disposing) {base.Dispose(disposing);closed();}}
internal sealed class FixtureClock:TimeProvider
{
    public Action? Expire;
    public TimeSpan LastDue;
    public DateTimeOffset Now {get;set;}=new(2030,6,1,0,0,0,TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow()=>Now;
    public override ITimer CreateTimer(TimerCallback callback,object? state,TimeSpan due,TimeSpan period)
    {LastDue=due;Expire=()=>callback(state);return System.CreateTimer(callback,state,Timeout.InfiniteTimeSpan,Timeout.InfiniteTimeSpan);}
}
