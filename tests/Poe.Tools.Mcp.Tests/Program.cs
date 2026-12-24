using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Poe.Contracts;
using Poe.Tools.Mcp;
using ToolScenarios;

int checks=0;
void Check(bool value,string name)
{
    if(!value)throw new Exception(name);
    checks++;Console.WriteLine("PASS "+name);
}
var f=new Fixture();
Task<JsonElement?> Frame(string json)=>f.Peer.ExchangeAsync(Encoding.UTF8.GetBytes(json));
Task<JsonElement?> Rpc(string method,object args,int id=17)=>f.Peer.ExchangeAsync(JsonSerializer.SerializeToUtf8Bytes(new {jsonrpc="2.0",id,method,@params=args}));
JsonElement Value(JsonElement? r)=>r??throw new Exception("Unexpected notification");
int Error(JsonElement? r)=>Value(r).GetProperty("error").GetProperty("code").GetInt32();
string Text(JsonElement? r)=>Value(r).GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
Check(Error(await Rpc("tools/list",new {}))==-32002,"discovery waits for initialization");
// These C07 checks pin 2025-06-18 semantics (argument errors are protocol errors); Negotiation.cs covers 2025-11-25.
var init=Value(await Rpc("initialize",new {protocolVersion="2025-06-18",capabilities=new {},_meta=new {progressToken=9},clientInfo=new {name="offline",version="1",title="Fixture"}}));
Check(init.TryGetProperty("result",out var initialization) && initialization.GetProperty("protocolVersion").GetString()=="2025-06-18","initialize accepts standard metadata");
Check(Error(await Rpc("tools/list",new {}))==-32002,"discovery waits for initialized notification");
Check(await Frame("""{"jsonrpc":"2.0","method":"notifications/initialized","params":{"_meta":{}}}""")==null,"initialized notification has no response");
Check(await Frame("""{"jsonrpc":"2.0","method":"notifications/new","params":{"other":2}}""")==null,"unknown notification stays silent");
Check(await Frame("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":999}}""")==null,"unknown cancellation stays silent");
foreach (var ping in new[]{"""{"jsonrpc":"2.0","id":"a","method":"ping"}""","""{"jsonrpc":"2.0","id":"a","method":"ping","params":{}}"""})
    Check(Value(await Frame(ping)).TryGetProperty("result",out var pong) && pong.EnumerateObject().Count()==0,"ping with optional params succeeds");
var invalid=Value(await Frame("""{"jsonrpc":"2.0","id":"shape","method":"ping","extra":1}"""));
Check(invalid.GetProperty("id").GetString()=="shape" && invalid.GetProperty("error").GetProperty("code").GetInt32()==-32600,"invalid request shape preserves correlation id");
var half=Value(await Frame("""{"jsonrpc":"2.0","id":"\ud800","method":"ping"}"""));
Check(half.GetProperty("id").ValueKind==JsonValueKind.Null && half.GetProperty("error").GetProperty("code").GetInt32()==-32600,"an id that is half a surrogate pair is refused, not echoed");
Check(await Frame("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":"\ud800"}}""")==null,"cancellation of such an id stays silent");
Check(Error(await Rpc("tools/list",new {cursor=23}))==-32602,"cursor must be a string");
var listing=Value(await Frame("""{"jsonrpc":"2.0","id":19,"method":"tools/list"}""")).GetProperty("result").GetProperty("tools");
Check(listing.GetArrayLength()==4 && listing.EnumerateArray().All(t=>!t.GetProperty("inputSchema").GetProperty("additionalProperties").GetBoolean()),"discovery lists four strict read schemas");
Check(listing.EnumerateArray().All(t=>t.GetProperty("inputSchema").GetProperty("properties").EnumerateObject().Single().Value
    .GetProperty("description").GetString()!.Contains("256 UTF-8 bytes")),"input schemas describe the byte ceiling");
Check(Value(await Rpc("tools/list",new {cursor="fixture_search",_meta=new {}})).TryGetProperty("result",out var next) && next.GetProperty("tools").GetArrayLength()==2,"list accepts keyset cursor and metadata");
foreach(string method in new[]{"exec","resources/read","prompts/get"}) Check(Error(await Rpc(method,new {}))==-32601,"method excluded: "+method);
foreach(string tool in new[]{"shell","publish","fixture_write"}) Check(Error(await Rpc("tools/call",new {name=tool,arguments=new {}}))==-32602,"tool excluded: "+tool);
foreach(object args0 in new object[]{new {path="file",actor="guess"},new {path="file",project="blue"},new {path="file",_meta=new {}},new {path=9},new {key="wrong"}})
    Check(Error(await Rpc("tools/call",new {name="fixture_read",arguments=args0}))==-32602,"strict arguments reject scope and type changes");
Check(Error(await Frame("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"fixture_read","arguments":{"path":"a","path":"b"}}}"""))==-32700,"duplicate argument names rejected");
Check(Error(await f.Peer.ExchangeAsync(new byte[8193]))==-32600,"oversized MCP frame refused");
var call=new {name="fixture_read",arguments=new {path="notes/readme.txt"},_meta=new {progressToken="progress-1"}};
Check(Text(await Rpc("tools/call",call,28))=="read notes/readme.txt" && Text(await Rpc("tools/call",call,29))=="read notes/readme.txt" && f.Calls==1,
    "lost RPC reply with new correlation id and standard metadata reuses canonical read");
var request=f.Doc();
foreach (var path in new[]{"../x","/x","C:/x","notes\\x","%2e%2e/x","a//x","a/.d","file:stream","AUX.txt","COM1"})
    Check((await f.Call(f.Gateway.Bind("fixture_read","path",path))).DiagnosticCode=="read.invalid","reject synthetic path "+path);
var badname=request with {Arguments=ImmutableDictionary<string,string>.Empty.Add("other","notes/readme.txt")};
Check((await f.Call(badname)).DiagnosticCode=="read.invalid","broker checks argument name independently of wire peer");
var insensitive=request with {Arguments=ImmutableDictionary.Create<string,string>(StringComparer.OrdinalIgnoreCase).Add("PATH","notes/readme.txt")};
Check((await f.Call(insensitive)).DiagnosticCode=="read.invalid","direct host arguments require ordinal names even on a permissive map");
Check((await f.Call(f.Gateway.Bind("fixture_search","query","needle\nmore"))).DiagnosticCode=="read.invalid","broker rejects control character in search");
Check((await f.Call(f.Gateway.Bind("fixture_search","query",new string('中',85)+"a"))).Status==ToolStatus.Success,"search accepts exactly 256 UTF-8 bytes");
Check((await f.Call(f.Gateway.Bind("fixture_search","query",new string('中',85)+"ab"))).DiagnosticCode=="read.invalid","search rejects 257 UTF-8 bytes");
bool invalidKey=false;
try { await f.Call(request with {IdempotencyKey=Guid.Empty}); } catch(ContractException ex) when(ex.Code==ErrorCode.InvalidInput) { invalidKey=true; }
Check(invalidKey,"empty operation key rejected by the contract broker");
Check((await f.Call(request with {RequestedEffect=ToolEffect.Write})).Status==ToolStatus.Denied,"write denied before execution");
foreach(var r in new[]{request with {AgentId=Guid.NewGuid()},request with {RoomId=Guid.NewGuid()},request with {TurnId=Guid.NewGuid()}})
    Check((await f.Call(r)).Status==ToolStatus.Denied,"reject client-supplied authority mismatch");
var fresh=new Fixture();
var otherTurn=fresh.Doc() with {TurnId=Guid.NewGuid()};
var refused=await fresh.Call(otherTurn);
Check(refused.DiagnosticCode=="read.denied" && fresh.Calls==0,"mismatched turn is denied before any execution or receipt");
Check((await f.Gateway.ExecuteAsync(new(Guid.NewGuid()),request,default)).Status==ToolStatus.Denied,"reject different caller");
var saved=f.Grant;
foreach(var grant in new[]{saved with {Classification=Classification.Private},saved with {Capabilities=[]},saved with {Tools=[]},
    saved with {Binding=f.Binding with {ProjectId=Guid.NewGuid()}},saved with {Binding=f.Binding with {ProviderId=Guid.NewGuid()}},saved with {Binding=f.Binding with {PolicyVersion="new"}}})
{
    f.Grant=grant;
    Check(f.Gateway.List().Length==0 && (await f.Call(request)).Status==ToolStatus.Denied,"changed binding or grant blocks discovery and cached delivery");
}
f.Grant=saved;
Check((await f.Call(request with {Arguments=request.Arguments.SetItem("path","different")})).DiagnosticCode=="read.conflict","same key with different digest conflicts");
var pendingRead=new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
f.Reader=(_,_,_)=>pendingRead.Task;
var waitingArgs=new {name="fixture_read",arguments=new {path="cancelled.txt"}};
int priorReads=f.Calls;
var inFlight=Rpc("tools/call",waitingArgs,501);
var survivor=Rpc("tools/call",waitingArgs,502);
Check(await Frame("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":501,"reason":"operator"}}""")==null &&
    await inFlight.WaitAsync(TimeSpan.FromSeconds(2))==null,"cancel notification and matching request both stay silent");
pendingRead.SetResult("finished");
Check(Text(await survivor)=="finished" && f.Calls==priorReads+1,"cancelling a waiter preserves the independent waiter and shared receipt");
await BrokerChecks.Run(Check);
await Negotiation.Run(Check);
Console.WriteLine($"{checks} MCP assertions passed.");
