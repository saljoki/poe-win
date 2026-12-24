using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Poe.Contracts;
using Poe.Providers.Additional;

namespace AdditionalProviderFixtures;

internal static class EnrolledOllamaChecks
{
    const string Owner = "S-1-5-21-123-456-789-1001", Broker = "S-1-5-21-123-456-789-1002";
    const string Tag = "local-review:licensed", Prompt = "offline private room excerpt for bound peer";
    static readonly string Model = new('a',64), License = new('b',64), Image = new('c',64), Isolation = new('d',64);

    internal sealed class Host(AgentRegistration agent, TurnRequest turn) : IOllamaAuthority
    {
        public OllamaInstallation? Pin = new(Guid.NewGuid(),3,agent,new(Owner,112,1234,Image),Broker,Isolation,Model,License,81920,256);
        public OllamaPermit Grant = null!;
        public Func<OllamaConnection,OllamaConnection> Observe = c => c;
        public Func<string,string?> Reply = GoodReply;
        public int Opens, Inspections, Reservations, Renders, Releases;
        public string RenderedPrompt = Prompt;
        public Action? OnReserve, OnOpen, OnResolve, OnRender;
        public bool Spent;
        public LocalHttpStream? Wire;
        public readonly CancellationTokenSource Revocation = new();
        public TaskCompletionSource<OllamaConnection>? Opening;
        public OllamaInstallation? Resolve(Guid id)
        {
            OnResolve?.Invoke();
            return id == agent.AgentId ? Pin : null;
        }
        public OllamaPermit? Inspect(Guid id,long revision,Guid turnId,string requestSha256)
        {
            Inspections++;
            return turnId == turn.TurnId && requestSha256 == OllamaPermit.Digest(turn) ? Grant : null;
        }
        public IOllamaTurnLease? TryReserve(Guid id,long revision,Guid turnId,string requestSha256)
        {
            Reservations++;
            OnReserve?.Invoke();
            if (Spent || turnId != turn.TurnId || requestSha256 != OllamaPermit.Digest(turn)) return null;
            Spent = true;
            return new Lease(this);
        }
        public EnrolledOllamaProvider Adapter(TimeProvider clock, Func<string,bool>? screen = null)
        {
            Grant = new(Pin!.EnrollmentId,Pin.Revision,turn.RoomId,turn.TurnId,turn.AgentId,agent.ProviderId,
                OllamaPermit.Digest(turn),Classification.NonSensitive,41,turn.DeadlineUtc);
            return new(agent,this,_ => { OnRender?.Invoke(); Renders++; return RenderedPrompt; },screen ?? (s => s.Contains("PRIVATE-KEY")),clock);
        }
        public OllamaConnection Connected()
        {
            Wire = new LocalHttpStream(Reply);
            return Observe(new(Wire,new(Owner,112,1234,Image),Isolation,"1",[Broker],[],[],Model,License));
        }
        sealed class Lease(Host host) : IOllamaTurnLease
        {
            public OllamaPermit Permit => host.Grant;
            public CancellationToken Revoked => host.Revocation.Token;
            public Task<OllamaConnection> OpenAsync(CancellationToken token)
            {
                host.Opens++;
                host.OnOpen?.Invoke();
                return host.Opening?.Task ?? Task.FromResult(host.Connected());
            }
            public void Dispose() => host.Releases++;
        }
    }

    static string Http(string body,string code="200 OK",string headers="") =>
        $"HTTP/1.1 {code}\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n{headers}\r\n{body}";
    static string Tags(string digest) => JsonSerializer.Serialize(new { models=new[]{new { name=Tag,model=Tag,digest }} });
    static readonly JsonSerializerOptions OmitNull = new() { DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull };
    static string GoodReply(string request) => Counted(request,new(null,4));
    internal static string Counted(string request,TokenUsage usage) => request.StartsWith("GET ",StringComparison.Ordinal) ? Http(Tags(Model)) :
        Http(JsonSerializer.Serialize(new { model=Tag,done=true,done_reason="stop",message=new { role="assistant",content="synthetic answer" },
            prompt_eval_count=usage.InputTokens,eval_count=usage.OutputTokens },OmitNull));

    public static async Task Run(AgentRegistration fixtureAgent, TurnRequest turn, FixtureClock clock, Action<bool,string> check)
    {
        var agent = fixtureAgent with { ModelId=Tag,ExecutionProfile="local.ollama" };
        var disabled = new EnrolledOllamaProvider(agent,null,_=>throw new Exception("rendered"),_=>false,clock);
        check(!(await disabled.DiscoverAsync(default)).Enabled && await disabled.HealthAsync(default)==ProviderHealth.Denied &&
            (await disabled.InvokeAsync(turn,default)).Status==TurnStatus.Denied,"no registered local authority opens no route");
        var host = new Host(agent,turn);
        var adapter = host.Adapter(clock);
        var good = await adapter.InvokeAsync(turn,default);
        var requests = host.Wire!.Requests;
        check(good is {Status:TurnStatus.Success,Answer:"synthetic answer"} && requests.Count==2 && host.Opens==1 && host.Releases==1,
            "trusted lease sends one inventory and one chat on the same connection");
        check(requests[0].StartsWith("GET /api/tags HTTP/1.1\r\n") && !requests[0].Contains(Prompt) &&
            requests[1].StartsWith("POST /api/chat HTTP/1.1\r\n") && requests[1].Contains(Prompt) &&
            requests[1].Contains("\"num_predict\":41") && requests[1].Contains("\"num_ctx\":81920") &&
            requests.All(r=>!r.Contains("Authorization:",StringComparison.OrdinalIgnoreCase) && !r.Contains("Cookie:",StringComparison.OrdinalIgnoreCase)),
            "wire permits only tags and bounded chat with no ambient credentials");
        check((await adapter.InvokeAsync(turn,default)).Status==TurnStatus.Denied && host.Opens==1,"spent claimed turn cannot replay");

        async Task NoChat(string name, Action<Host> configure, bool expectOpen=false, TurnRequest? input=null)
        {
            var h=new Host(agent,turn);
            var a=h.Adapter(clock);
            configure(h);
            var result=await a.InvokeAsync(input??turn,default);
            check(result is {Status:TurnStatus.Denied,Answer:null} && (h.Opens!=0)==expectOpen &&
                (h.Wire?.Requests.All(row=>!row.Contains(Prompt) && !row.StartsWith("POST "))??true),name);
        }
        foreach(var (name,observe) in new (string,Func<OllamaConnection,OllamaConnection>)[] {
            ("listener owner changed",c=>c with {Peer=c.Peer with{OwnerSid=Broker}}),
            ("listener image changed",c=>c with {Peer=c.Peer with{ImageSha256=Model}}),
            ("listener PID reused",c=>c with {Peer=c.Peer with{ProcessCreationTicks=3456}}),
            ("cloud enabled",c=>c with {NoCloudSetting="0"}), ("unverified cloud mode",c=>c with {NoCloudSetting=""}),
            ("egress allowed",c=>c with {AllowedOutboundDestinations=["cloud"]}), ("unknown egress",c=>c with {AllowedOutboundDestinations=default}),
            ("unapproved local client",c=>c with {AllowedClientSids=[Broker,Owner]}),
            ("external writer can replace tag",c=>c with {ModelWriterSids=[Owner]}),
            ("changed isolation policy",c=>c with {IsolationPolicySha256=Image}),
            ("model files replaced",c=>c with {ModelSha256=Image}), ("license changed",c=>c with {LicenseSha256=Image}) })
        {
            var h = new Host(agent,turn) { Observe=observe };
            var a = h.Adapter(clock);
            check((await a.InvokeAsync(turn,default)).Status==TurnStatus.Denied && h.Opens==1 &&
                h.Wire is { Closed: true, Requests.Count: 0 } && h.Renders==1, name+" receives no request bytes");
        }
        await NoChat("missing license pin",h=>h.Pin=h.Pin! with{LicenseSha256=""});
        await NoChat("host has no current enrollment",h=>h.Pin=null);
        await NoChat("revoked before opening",h=>h.Revocation.Cancel());
        await NoChat("stale enrollment revision",h=>h.Grant=h.Grant with{Revision=2});
        await NoChat("foreign provider permit",h=>h.Grant=h.Grant with{ProviderId=Guid.NewGuid()});
        await NoChat("restricted project context",h=>h.Grant=h.Grant with{Classification=Classification.Restricted});
        await NoChat("missing turn quota",h=>h.Grant=h.Grant with{OutputTokens=0});
        await NoChat("quota exceeds ceiling",h=>h.Grant=h.Grant with{OutputTokens=8193});
        await NoChat("forged context on a real turn id",_=>{},input:turn with{Role="another-role"});
        await NoChat("mismatched grant digest refused",h=>h.Grant=h.Grant with{RequestSha256=Image});
        var rightful = new Host(agent,turn);
        var rightfulAdapter = rightful.Adapter(clock);
        check((await rightfulAdapter.InvokeAsync(turn with{Role="forged"},default)).Status==TurnStatus.Denied &&
            (await rightfulAdapter.InvokeAsync(turn,default)).Status==TurnStatus.Success && rightful.Opens==1,
            "a forged claim cannot consume the rightful turn's reservation");
        await NoChat("tool request refused before opening",_=>{},input:turn with {AllowedCapabilities=[Capability.ReadOnlyTools]});
        await NoChat("model digest changed in inventory",h=>h.Reply=_=>Http(Tags(Image)),true);
        await NoChat("redirect to admin refused before chat",h=>h.Reply=_=>Http("","307 Temporary Redirect","Location: /api/delete\r\n"),true);
        await NoChat("quota response on inventory withholds room",h=>h.Reply=_=>Http("","429 Too Many Requests"),true);
        await NoChat("grant revoked between inventory and chat",h=>h.Reply=r=>{ h.Pin=null;return GoodReply(r); },true);
        foreach (var tag in new[]{"../api/delete","https://example.invalid/x:y","weights:cloud","weights:8b-cloud","weights:cloud-x","cloud:local"})
        {
            var badAgent=agent with{ ModelId=tag };
            var h=new Host(badAgent,turn);
            check((await h.Adapter(clock).InvokeAsync(turn,default)).Status==TurnStatus.Denied && h.Opens==0,"admin path, URI or cloud tag refused: "+tag);
        }
        var closed = new Host(agent,turn);
        closed.Reply=r=>Http(Tags(Model),headers:"Connection: close\r\n");
        var reconnect=await closed.Adapter(clock).InvokeAsync(turn,default);
        check(reconnect.Answer==null && closed.Opens==1 && closed.Wire!.Requests is [var only] && only.StartsWith("GET ") && !only.Contains(Prompt),
            "a closed inventory connection cannot reconnect or send the chat elsewhere");
        var quota=new Host(agent,turn);
        quota.Reply=r=>r.StartsWith("GET ")?GoodReply(r):Http("","429 Too Many Requests");
        check((await quota.Adapter(clock).InvokeAsync(turn,default)).Status==TurnStatus.UsageLimited && quota.Wire!.Requests.Count==2,
            "chat rate limit settles once without model or paid fallback");

        await EnrolledOllamaGuards.Run(agent,turn,clock,check);

        var waiting=new Host(agent,turn){Opening=new(TaskCreationOptions.RunContinuationsAsynchronously)};
        var run=waiting.Adapter(clock).InvokeAsync(turn,default);
        clock.Expire!();
        check((await run.WaitAsync(TimeSpan.FromSeconds(3))).Status==TurnStatus.TimedOut && waiting.Renders==1 && waiting.Releases==1,
            "a stalled local connection times out without private context");
        waiting.Opening.SetResult(waiting.Connected());
        for (int i=0;i<100 && !waiting.Wire!.Closed;i++) await Task.Delay(10);
        check(waiting.Wire!.Closed && waiting.Wire.Requests.Count==0,"a late private connection is closed unused");
    }
}
