using System.Text;
using System.Text.Json.Nodes;
using Poe.Contracts;
using Poe.Contracts.Tests;

if (args is ["--write-v2-fixtures",var target]) { V2Fixtures.Write(target); return; }
var root=Path.Combine(AppContext.BaseDirectory,"Fixtures");
T Golden<T>(string name) where T : IContract
{
    var bytes=File.ReadAllBytes(Path.Combine(root,name+".json"));
    T value=Wire.Decode<T>(bytes);
    if (!JsonNode.DeepEquals(JsonNode.Parse(bytes),JsonNode.Parse(Wire.Encode(value))))
        throw new Exception("Changed wire fields in "+name);
    Console.WriteLine("PASS golden "+name);
    return value;
}

void Reject(Action action,ErrorCode expected,string name)
{
    try { action(); } catch (ContractException e) when (e.Code==expected) { Console.WriteLine("PASS "+name); return; }
    throw new Exception("Accepted or misclassified "+name);
}
void Check(bool passed,string name)
{
    if (!passed) throw new Exception("FAIL "+name);
    Console.WriteLine("PASS "+name);
}
void Invalid<T>(T value,string name) where T : IContract => Reject(()=>Wire.Encode(value),ErrorCode.InvalidInput,name);
void Mutate<T>(string file,string before,string after,ErrorCode code) where T : IContract
{
    string json=File.ReadAllText(Path.Combine(root,file+".json"));
    if (!json.Contains(before,StringComparison.Ordinal)) throw new Exception("Missing fixture pattern");
    byte[] modified=Encoding.UTF8.GetBytes(json.Replace(before,after,StringComparison.Ordinal));
    Reject(()=>Wire.Decode<T>(modified),code,file+" rejects "+after);
}
var room=Golden<Room>("room");
var creation=Golden<CreateRoom>("create-room");
var agents=Golden<Inventory<AgentRegistration>>("agents");
var messages=Golden<Page<Message>>("messages");
var events=Golden<Page<RoomEvent>>("events");
Check(events.Items.Any(e=>e is {State:RoomState.Paused,Reason:"hostStopped"}) &&
    events.Items.Any(e=>e is {State:RoomState.Paused,Reason:"turnUnknown"}),"frozen v1 events include both Amendment 2 pauses");
var request=Golden<TurnRequest>("turn-request");
var result=Golden<TurnResult>("turn-result");
var tool=Golden<ToolRequest>("tool");
var decision=Golden<ActionDecision>("decision");
Golden<ToolRequest>("tool-unicode");
Golden<ActionDecision>("decision-unicode");
if (tool.ComputeDigest()!=decision.RequestSha256 || (tool with {AgentId=room.Participants[0].AgentId}).ComputeDigest()==decision.RequestSha256)
    throw new Exception("Decision digest does not bind the canonical tool request");
Console.WriteLine("PASS golden approval digest binds validated request and identity");
Golden<PostMessage>("post-message");
Golden<RoomCommand>("command"); Golden<ApiError>("error");

Mutate<TurnResult>("turn-result","\"schemaVersion\": 1","\"schemaVersion\": 2",ErrorCode.UnsupportedVersion);
Mutate<TurnResult>("turn-result","\"success\"","\"newStatus\"",ErrorCode.InvalidInput);
Mutate<TurnResult>("turn-result","\"success\"","0",ErrorCode.InvalidInput);
foreach (var alias in new[]{"roundtable, debate"," Roundtable ","Roundtable","1"})
    Mutate<CreateRoom>("create-room","\"roundtable\"",System.Text.Json.JsonSerializer.Serialize(alias),ErrorCode.InvalidInput);
Invalid(request with { Purpose=TurnPurpose.InitialAssessment },"late initial assessment");
Mutate<TurnResult>("turn-result","\"success\"","\"success\", \"status\": \"failed\"",ErrorCode.InvalidInput);
Mutate<TurnResult>("turn-result","\"answer\":","\"hiddenReasoning\": \"private\", \"answer\":",ErrorCode.InvalidInput);
Mutate<RoomCommand>("command","\"expectedVersion\":","\"actorId\": \"forged\", \"expectedVersion\":",ErrorCode.InvalidInput);
Mutate<TurnRequest>("turn-request","00:12:00Z","00:12:00",ErrorCode.InvalidInput);
Mutate<TurnRequest>("turn-request","00:12:00Z","01:12:00+01:00",ErrorCode.InvalidInput);
Mutate<Room>("room","\"policyVersion\": \"pilot-v1\",","",ErrorCode.InvalidInput);
Invalid(room with { Participants=[room.Participants[0],null!] }, "null collection element");
Reject(()=>Wire.Decode<Room>(new byte[Wire.MaxFrameBytes+1]),ErrorCode.TooLarge,"oversized frame");
Invalid(creation with { Participants=[room.Participants[0],room.Participants[0]] }, "duplicate agents");
Invalid(room with { Limits=RoomLimits.Pilot with { MaxTurns=8 } },"eighth turn");
Invalid(request with { AgentId=Guid.NewGuid() },"other agent's directed message");
Invalid(request with { RoomId=Guid.NewGuid() },"cross-room context");
var message=messages.Items[0];
Invalid(request with { Context=new([message with { RecipientIds=[],Visibility=Visibility.Operator }],false,null) },"operator-only context");
var fullText=new string('a',16384);
var fullSnapshot=new ContextSnapshot([..Enumerable.Range(1,4).Select(sequence=>message with { Sequence=sequence, Content=fullText })],false,null);
Reject(()=>Wire.Encode(request with {Context=fullSnapshot}),
    ErrorCode.TooLarge,"context budget includes metadata");
Reject(()=>Wire.Encode(message with {Content=new string('é',32769)}),ErrorCode.TooLarge,"UTF-8 byte bound");
Invalid(events with {NextCursor=events.Items[0].Sequence-1},"cursor before delivered row");
var lastPossible=messages with {Items=[message with {Sequence=Wire.MaxExactInteger}],NextCursor=Wire.MaxExactInteger};
lastPossible.Validate();
Invalid(lastPossible with {NextCursor=Wire.MaxExactInteger+1},"inexact browser cursor");
Invalid(messages with {Items=[message,message with {RoomId=Guid.NewGuid(),Sequence=4}]},"mixed-room message page");
Invalid(messages with {Items=[message,message]},"duplicate sequence");
Invalid(result with {Usage=new(-1,null)},"negative reported usage");
var measured=Wire.Decode<TokenUsage>(Wire.Encode(new TokenUsage(151,null)));
Check(measured.InputTokens==151 && measured.OutputTokens==null,
    "measured total input survives the wire with unknown output");
Check(Wire.Decode<TurnResult>(Wire.Encode(result with { Usage=null })).Usage==null,
    "unknown provider usage survives the wire");
Invalid(result with {Status=TurnStatus.Unknown},"ambiguous answer");
var provider=new FixtureProvider(agents.Items[0] with {AgentId=request.AgentId},_=>result);
if (await provider.InvokeAsync(request,default)!=result || await provider.HealthAsync(default)!=ProviderHealth.Ready)
    throw new Exception("Fixture failed a valid turn");
var denied=new FixtureProvider(agents.Items[0] with {PolicyStatus=Entitlement.Unknown},_=>throw new Exception("Unexpected invocation"));
if ((await denied.InvokeAsync(request,default)).Status!=TurnStatus.Denied) throw new Exception("Unknown entitlement executed");
try { await provider.InvokeAsync(request,new CancellationToken(true)); throw new Exception("Cancellation ignored"); }
catch (OperationCanceledException) { Console.WriteLine("PASS fixture invocation, entitlement, health and cancellation"); }

StateChecks.Run(Check,(code,action,name)=>Reject(action,code,name));
V2Checks.Run(root,Check,(code,action,name)=>Reject(action,code,name));
WireAmendmentChecks.Run(Check,(code,action,name)=>Reject(action,code,name));

Type[] Parameters(string method) => typeof(IRoomStore).GetMethods().Single(m=>m.Name==method)
    .GetParameters().Select(p=>p.ParameterType).ToArray();
Check(Parameters(nameof(IRoomStore.ClaimAsync)).SequenceEqual([typeof(TurnRequest),typeof(long),typeof(CancellationToken)]),
    "claim requires the expected room version");
Check(Parameters(nameof(IRoomStore.CompleteAsync)).SequenceEqual(
    [typeof(Guid),typeof(Guid),typeof(TurnResult),typeof(MessageWrite),typeof(CancellationToken)]),
    "completion addresses the claim without an expected room version");
