using System.Text;
using System.Text.Json;
using ToolScenarios;

int checks=0;
void Check(bool value,string name)
{
    if(!value)throw new Exception(name);
    checks++;Console.WriteLine("PASS "+name);
}
var clock=new TestClock();
var catalog=new ReadCatalog();
var broker=new Broker(clock,catalog);
var alex=new SessionBinding("alex","research","red","synthetic-one","first-turn","pilot");
var bo=new SessionBinding("bo","research","red","synthetic-two","other-turn","pilot");
var alternate=alex with {Room="personal",Project="blue"};
void Enroll(SessionBinding s)=>broker.Seats[(s.Room,s.Actor)]=new(s,true,true,ReadCatalog.Parameters.Keys.ToHashSet(StringComparer.Ordinal));
Enroll(alex);Enroll(bo);Enroll(alternate);
var connection=new McpFixture(broker,alex);
static byte[] Bytes(string s)=>Encoding.UTF8.GetBytes(s);
static JsonElement Value(JsonElement? response)=>response??throw new Exception("Unexpected notification");
static int Error(JsonElement? response)=>Value(response).GetProperty("error").GetProperty("code").GetInt32();
static string Content(JsonElement? response)=>Value(response).GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
Task<JsonElement?> Rpc(string method, object args, Guid operation=default)=>connection.Exchange(
    JsonSerializer.SerializeToUtf8Bytes(new {jsonrpc="2.0",id=17,method,@params=args}),operation==default?Guid.NewGuid():operation);
Task<Result> Read(SessionBinding binding,string tool,string key,string value,Guid? id=null)=>
    broker.Call(binding,id??Guid.NewGuid(),new(tool,key,value));

Check(Error(await Rpc("tools/list",new {}))==-32002,"MCP methods wait for initialization");
var init=await Rpc("initialize",new {protocolVersion="2025-06-18",capabilities=new {},clientInfo=new {name="offline",version="1"}});
var metadata=Value(init).GetProperty("result");
Check(metadata.GetProperty("protocolVersion").GetString()=="2025-06-18" &&
    metadata.GetProperty("capabilities").EnumerateObject().Select(p=>p.Name).SequenceEqual(["tools"]),"MCP initialization advertises only fixture tools");
Check(Error(await Rpc("tools/list",new {}))==-32002,"tool discovery waits for the initialized notification");
Check(await connection.Exchange(Bytes("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""),Guid.Empty)==null,"MCP notification has no response");
var listing=Value(await connection.Exchange(Bytes("""{"jsonrpc":"2.0","method":"tools/list","id":"list-1"}"""),Guid.Empty));
var descriptors=listing.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
Check(listing.GetProperty("id").GetString()=="list-1" &&
    descriptors.Select(t=>t.GetProperty("name").GetString()).SequenceEqual(ReadCatalog.Parameters.Keys.Order(StringComparer.Ordinal)) &&
    descriptors.All(t=>!t.GetProperty("inputSchema").GetProperty("additionalProperties").GetBoolean()),
    "MCP discovery returns four read-only input schemas and echoes the correlation ID");
var injection=await Rpc("tools/call",new {name="fixture_read",arguments=new {path="notes/literal.txt"}});
Check(Content(injection)==ReadCatalog.Injection && catalog.Calls==1 &&
    Value(injection).GetProperty("result").GetProperty("content").GetArrayLength()==1 &&
    Value(injection).GetProperty("result").GetProperty("content")[0].GetProperty("type").GetString()=="text",
    "instructions in tool output remain literal text and cause no second call");

int baseline=catalog.Calls;
foreach(string method in new[]{"exec","resources/read","prompts/get"})
    Check(Error(await Rpc(method,new {}))==-32601,method+" is outside the fixture surface");
foreach(string tool in new[]{"publish","fixture_write","shell"})
    Check(Error(await Rpc("tools/call",new {name=tool,arguments=new {}}))==-32602,tool+" is denied without execution");
foreach(string invalid in new[]{"../readme.txt","/absolute","C:/absolute","notes\\readme.txt","notes/../readme.txt","%2e%2e/name","notes//file","notes/.private","file:stream","AUX.txt","notes/COM1"})
    Check(Error(await Rpc("tools/call",new {name="fixture_read",arguments=new {path=invalid}}))==-32602,"rejected synthetic path "+invalid);
foreach(object arguments in new object[]{new {path="notes/readme.txt",actor="bo"},new {path="notes/readme.txt",project="blue"},
    new {path="notes/readme.txt",room="personal"},new {path="notes/readme.txt",effect="write"},new {path="notes/readme.txt",token="fixture-secret-canary"},new {path=1},new {other="missing"}})
    Check(Error(await Rpc("tools/call",new {name="fixture_read",arguments}))==-32602,"strict tool input refuses extra identity, effect or wrong argument shape");
Check(Error(await connection.Exchange(Bytes("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"fixture_read","arguments":{"path":"notes/readme.txt","path":"other"}}}"""),Guid.NewGuid()))==-32700,
    "duplicate nested JSON properties are rejected");
Check(Error(await connection.Exchange(new byte[8193],Guid.NewGuid()))==-32600,"oversized MCP frame is refused before parsing");
Check((await broker.Call(alex,Guid.NewGuid(),new("fixture_read","path","notes/readme.txt","write"))).Code=="denied" && catalog.Calls==baseline,
    "writes and malformed requests invoke no executor");
var doc=new Argument("fixture_read","path","notes/readme.txt");
Check((await Read(alex,doc.Tool,doc.Key,doc.Value)).Text.StartsWith("Red") &&
    (await Read(alternate,doc.Tool,doc.Key,doc.Value)).Text.StartsWith("Blue"),"same relative fixture path resolves inside the authenticated project");
Check((await Read(alex,"fixture_search","query","Blue-only")).Text=="" &&
    (await Read(alternate,"fixture_search","query","Blue-only")).Text=="notes/blue-only.txt","search cannot enumerate matches outside the bound project");
Check((await Read(alex,"room_evidence","id","sample")).Text=="First synthetic observation." &&
    (await Read(alternate,"room_evidence","id","sample")).Text=="Different room observation.",
    "evidence with the same local ID resolves in the correct room");
Check((await Read(alex,"room_message","id","message-a")).Code=="ok" &&
    (await Read(bo,"room_message","id","message-a"))==(await Read(bo,"room_message","id","absent")),
    "private and absent message lookups have the same outward status for another recipient");
var output=await Read(alex,"fixture_read","path","notes/long.txt");
Check(output.Truncated && Encoding.UTF8.GetByteCount(output.Text)<=4096 && !output.Text.Contains('\uFFFD') && output.Text.EndsWith("[output truncated]"),
    "a long Unicode result stays within the UTF-8 output cap including its notice");
baseline=catalog.Calls;
foreach(var liar in new[]{alex with {Project="blue"},alex with {Provider="other"},alex with {Turn="stale"},alex with {Policy="unknown"},alex with {Actor="missing"}})
    Check((await broker.Call(liar,Guid.NewGuid(),doc)).Code=="denied","trusted registry rejects mixed room, actor, project, provider, turn or policy binding");
var original=broker.Seats[("research","alex")];
foreach(var seat in new[]{original with {NonSensitive=false},original with {CanUseTools=false},original with {Grants=new HashSet<string>()}})
{
    broker.Seats[("research","alex")]=seat;
    Check(broker.List(alex).Count==0 && (await broker.Call(alex,Guid.NewGuid(),doc)).Code=="denied","unpermitted classification, capability or allowlist leaves tools inaccessible");
}
broker.Seats[("research","alex")]=original;
Check(catalog.Calls==baseline,"failed policy checks never reach a fixture read");

catalog.Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
catalog.Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
Guid duplicate=Guid.NewGuid();
var first=broker.Call(alex,duplicate,doc);
await catalog.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
var second=broker.Call(alex,duplicate,doc);
Check(!second.IsCompleted && catalog.Calls==baseline+1,"a concurrent identical logical request shares its in-flight receipt");
Check((await broker.Call(bo,duplicate,doc)).Code=="conflict" && (await broker.Call(alex,duplicate,doc with {Value="notes/literal.txt"})).Code=="conflict",
    "different actor or arguments cannot collect an existing receipt");
catalog.Release.SetResult(true);
Check((await first)==(await second) && (await broker.Call(alex,duplicate,doc))==(await first) && catalog.Calls==baseline+1,
    "lost replies replay the original result after a single execution");
broker.Seats[("research","alex")]=original with {CanUseTools=false};
Check((await broker.Call(alex,duplicate,doc)).Code=="denied","revocation blocks delivery of a cached response");
broker.Seats[("research","alex")]=original;
catalog.Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
catalog.Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
var revoked=broker.Call(alex,Guid.NewGuid(),doc);
await catalog.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
broker.Seats[("research","alex")]=original with {Binding=alex with {Turn="new-turn"}};
catalog.Release.SetResult(true);
Check((await revoked).Code=="denied","a revoked turn receives no content from a read finishing after revocation");
broker.Seats[("research","alex")]=original;

catalog.Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
catalog.Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
var timeoutKey=Guid.NewGuid();baseline=catalog.Calls;
var pending=broker.Call(alex,timeoutKey,doc);
await catalog.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
clock.Advance(TimeSpan.FromSeconds(5));
Check((await pending.WaitAsync(TimeSpan.FromSeconds(3))).Code=="timeout" &&
    (await broker.Call(alex,timeoutKey,doc)).Code=="timeout" && catalog.Calls==baseline+1,"the fake clock cancels execution at its deadline and replay cannot run it again");
catalog.Release.TrySetResult(true);catalog.Release=null;

catalog.Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
catalog.Release=new(TaskCreationOptions.RunContinuationsAsynchronously);catalog.DelayPastCancellation=true;
var lateKey=Guid.NewGuid();var late=broker.Call(alex,lateKey,doc);
await catalog.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
clock.Advance(TimeSpan.FromSeconds(5));
Check((await late.WaitAsync(TimeSpan.FromSeconds(3))).Code=="timeout" && !catalog.Release.Task.IsCompleted,
    "the response deadline holds even when a harmless fixture read delays cancellation");
catalog.Release.SetResult(true);
Check((await broker.Call(alex,lateKey,doc)).Code=="timeout","late completion cannot replace the settled timeout receipt");
catalog.Release=null;catalog.DelayPastCancellation=false;

var book=new ApprovalBook(clock,binding=>broker.List(binding).Count>0);
var key=Guid.NewGuid();var proposed=new Argument("future_fixture","record","synthetic","write");
var approval=new Approval(alex,key,Broker.Fingerprint(alex,key,proposed),8,clock.Now.AddMinutes(1));
try {book.Record(approval,false);throw new Exception("Unverified approval accepted");}
catch(UnauthorizedAccessException) {Check(true,"only the simulated authenticated operator can record an approval");}
book.Record(approval,true);
try {book.Record(approval with {RoomVersion=9},true);throw new Exception("Approval changed");}
catch(InvalidOperationException) {Check(true,"an already recorded decision is immutable");}
foreach(var mismatch in new[]{alex with {Room="personal"},alex with {Actor="bo"},alex with {Turn="new"},alex with {Policy="updated"},alex with {Provider="other"}})
    Check(!book.Reserve(mismatch,key,proposed,8),"approval cannot transfer to a different room, actor, turn, policy or provider");
Check(!book.Reserve(alex,key,proposed,9) && !book.Reserve(alex,Guid.NewGuid(),proposed,8) &&
    !book.Reserve(alex,key,proposed with {Value="changed"},8) && !book.Reserve(alex,key,proposed with {Effect="read"},8) &&
    !book.Reserve(alex,key,proposed with {Tool="other"},8),"stale version, changed tool, effect, arguments and key all deny reservation");
broker.Seats[("research","alex")]=original with {CanUseTools=false};
Check(!book.Reserve(alex,key,proposed,8),"revoked authorization prevents reservation of an otherwise current approval");
broker.Seats[("research","alex")]=original;
var claims=await Task.WhenAll(Enumerable.Range(0,16).Select(_=>Task.Run(()=>book.Reserve(alex,key,proposed,8))));
Check(claims.Count(won=>won)==1 && !book.Reserve(alex,key,proposed,8),"one approval can be reserved only once across concurrent callers in the in-memory model");
var expiring=Guid.NewGuid();
book.Record(approval with {Key=expiring,RequestDigest=Broker.Fingerprint(alex,expiring,proposed)},true);
clock.Advance(TimeSpan.FromMinutes(1));
Check(!book.Reserve(alex,expiring,proposed,8),"approval at its exact expiry is denied");
Check((await broker.Call(alex,key,proposed)).Code=="denied","a reserved future-effect fixture never enables a write tool");
Check(broker.Events.Any(e=>e.Outcome=="claimed") && broker.Events.Any(e=>e.Outcome=="denied") &&
    !JsonSerializer.Serialize(broker.Events).Contains("notes/") && !JsonSerializer.Serialize(broker.Events).Contains(ReadCatalog.Injection) && !JsonSerializer.Serialize(broker.Events).Contains("fixture-secret-canary"),
    "allowlisted audit fields record the decision without arguments or returned content");
Console.WriteLine($"{checks} MCP fixture assertions passed.");
