using System.Text;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

// A seat with the room tools (#118), without Windows: the frame, the launch, who may have them, and one whole turn from
// the broker to the transcript reader. The process, account and pipe parts are the drill's "tools" turns.
internal static class ToolSeatChecks
{
    const string Url="http://127.0.0.1:50123/mcp";
    static readonly string Token=new('t',43);
    static SeatTools Tools(string? url=null,string? token=null,params string[] tools)=>new(url??Url,token??Token,tools.Length==0?["room_message"]:[..tools]);
    static Dictionary<string,string> Env(NativeFamily family)=>SeatEnvironment.Build(family,"win","account","roaming","local","scratch");

    internal static async Task Run(Action<bool,string> check)
    {
        void Refuses<T>(Action action,string name) where T:Exception
        {
            try {action();}
            catch(T) {check(true,name);return;}
            check(false,name);
        }

        check(!SeatTools.LiveApproved && SeatTools.Allowed(true) && !SeatTools.Allowed(false),"room tools stay with the drill's stand-in until the owner approves the pilot");

        // The frame the host sends after the request.
        var frame=Wire.Encode(Tools());
        var read=await RoomPipeFrame.ReadAsync<SeatTools>(new MemoryStream(Program.Frame(frame.Length,frame)),default);
        check(read.Url==Url && read.Token==Token && read.Tools.SequenceEqual(["room_message"]),"the room tools travel in one frame of their own");
        check(!Tools().ToString().Contains(Token) && Tools().ToString().Contains(Url),"printing the room tools does not show the token");
        foreach(var (name,tools) in new (string,SeatTools)[]{
            ("another address",Tools("http://10.0.0.1:50123/mcp")),("a name for the address",Tools("http://localhost:50123/mcp")),("TLS",Tools("https://127.0.0.1:50123/mcp")),
            ("another path",Tools("http://127.0.0.1:50123/mcp/")),("a system port",Tools("http://127.0.0.1:80/mcp")),("no URL",Tools() with {Url=null!}),
            ("a short token",Tools(token:"short")),("a token with a space",Tools(token:Token[..^1]+" ")),("a token with a new line",Tools(token:Token+"\n")),("no token",Tools() with {Token=null!}),
            ("no tool",Tools() with {Tools=[]}),("no tool list",Tools() with {Tools=default}),("a tool outside the pilot",Tools(tools:["room_message","fixture_read"])),("an empty tool name",Tools(tools:[""]))})
            Refuses<ContractException>(tools.Validate,"room tools with "+name+" are refused");

        foreach(var family in Enum.GetValues<NativeFamily>())
        {
            Launch(check,Refuses<InvalidDataException>,family);
            await Admission(check,family);
            await WholeTurn(check,family);
        }
        await Closing(check);
    }

    static void Launch(Action<bool,string> check,Action<Action,string> refuses,NativeFamily family)
    {
        var environment=Env(family);
        var launch=Tools().Launch(family,environment);
        var added=launch.Environment.Where(e=>!environment.ContainsKey(e.Key)).ToDictionary(e=>e.Key,e=>e.Value);
        check(MountedStandIn.Parse(family,launch.Arguments,n=>launch.Environment.GetValueOrDefault(n)) is {Tools:["room_message"]} seen && seen.Url.ToString()==Url && seen.Token==Token,
            family+": the launch is the seat's own vector with the one server at its documented place");
        check(added.Count==(family==NativeFamily.Claude?2:1) && added["POE_TOOLS_TOKEN"]==Token && environment.All(e=>launch.Environment[e.Key]==e.Value) &&
            !launch.Arguments.Any(a=>a.Contains(Token)) && launch.Environment.Count(e=>e.Value.Contains(Token))==1,family+": the token is only in its own variable, and no other variable changes");
        check(NativeInvocation.Arguments(family).All(a=>a=="{\"mcpServers\":{}}" || launch.Arguments.Contains(a)),family+": every restriction of the plain launch stays");
        foreach(var (name,value) in new[]{("HTTPS_PROXY","http://127.0.0.1:1"),("CODEX_HOME","x"),("CLAUDE_CONFIG_DIR","x"),("NODE_OPTIONS","x")})
            refuses(()=>Tools().Launch(family,new Dictionary<string,string>(environment){[name]=value}),family+": an environment with "+name+" gets no room tools");
        refuses(()=>Tools().Launch(family,environment.Where(e=>e.Key!="TEMP").ToDictionary(e=>e.Key,e=>e.Value)),family+": an environment without TEMP gets no room tools");
        refuses(()=>Tools().Launch(family,new Dictionary<string,string>(environment){["APPDATA"]=Token}),family+": an environment that repeats the token gets no room tools");
    }

    static async Task Admission(Action<bool,string> check,NativeFamily family)
    {
        var seat=ActivationChecks.Seat(family);
        var plain=ActivationChecks.Turn(seat);
        var tools=plain with {AllowedCapabilities=[Capability.StructuredResponse,Capability.ReadOnlyTools]};
        var registration=ActivationChecks.Registration(seat);
        var offering=registration with {Capabilities=[Capability.StructuredResponse,Capability.ReadOnlyTools]};
        check(seat.Accepts(plain,fixture:false) && seat.Accepts(plain,fixture:true) && seat.Accepts(tools,fixture:true) && !seat.Accepts(tools,fixture:false),
            family+": the live worker refuses a request that allows room tools");
        check(!seat.Accepts(tools with {AgentId=Guid.NewGuid()},true) && !seat.Accepts(tools with {Mode=RoomMode.Debate},true) &&
            !seat.Accepts(tools with {AllowedCapabilities=[Capability.StructuredResponse,Capability.Streaming]},true),family+": the worker still binds the agent, the mode and every other capability");
        var fixture=offering with {ExecutionProfile="fixture."+seat.FamilyName};
        check(seat.Admits(fixture,tools,true,tools:true) && !seat.Admits(fixture,tools,true) && !seat.Admits(fixture with {Capabilities=[Capability.StructuredResponse]},tools,true,tools:true) &&
            !seat.Admits(fixture with {Capabilities=[..fixture.Capabilities,Capability.Streaming]},tools,true,tools:true),family+": a seat admits room tools only when its launcher can open them and its agent offers them");

        // An activated seat, which would start the real client.
        int calls=0,opened=0;
        var activation=SeatActivation.Create(seat,ActivationChecks.Risks(family),ActivationChecks.Settings(family));
        SeatToolTurn open=async (_,run,_)=>{opened++;await run(Tools());};
        var launcher=WindowsTurnLauncher.ForActivationCheck(activation,(_,_)=>{calls++;return Task.FromResult(new TurnResult(TurnStatus.Success,"stand-in",null,null,[]));}).WithRoomTools(open);
        var refused=await launcher.LaunchAsync(offering,tools,default);
        check(refused is {Status:TurnStatus.Denied,DiagnosticCode:"runtime.containment_unverified"} && calls==0 && opened==0,family+": an activated seat refuses a turn with room tools before anything is opened");
        var answered=await launcher.LaunchAsync(registration,plain,default);
        check(answered.Status==TurnStatus.Success && calls==1 && opened==0,family+": a turn without room tools runs as before and opens none");
        var adapter=WindowsTurnLauncher.CreateActivatedAdapter(activation,offering,open);
        check((await adapter.DiscoverAsync(default)).Capabilities.SequenceEqual([Capability.StructuredResponse]) && (await adapter.InvokeAsync(tools,default)).Status==TurnStatus.Denied && opened==0,
            family+": an activated adapter neither offers nor accepts room tools");
        var stand=new StandIn();
        var given=NativeAdapter.ForActivatedWindowsSeat(family,offering,stand,false,null,roomTools:true);
        check((await given.DiscoverAsync(default)).Capabilities.SequenceEqual(offering.Capabilities) && (await given.InvokeAsync(tools,default)).Status==TurnStatus.Success &&
            stand.Offered!.Capabilities.SequenceEqual(offering.Capabilities),family+": an adapter that is given room tools passes them on");
        check((await NativeAdapter.ForActivatedWindowsSeat(family,registration,stand,false,null,roomTools:true).InvokeAsync(tools,default)).Status==TurnStatus.Denied &&
            (await given.InvokeAsync(tools with {AllowedCapabilities=[Capability.StructuredResponse,Capability.Streaming]},default)).Status==TurnStatus.Denied,
            family+": it still refuses what its agent does not offer");
    }

    sealed class StandIn : ITurnLauncher
    {
        internal AgentRegistration? Offered {get;private set;}
        public Task<TurnResult> LaunchAsync(AgentRegistration registration,TurnRequest request,CancellationToken cancellation)
        {
            Offered=registration;
            return Task.FromResult(new TurnResult(TurnStatus.Success,"stand-in",null,null,[]));
        }
    }

    // The broker, the launch, a client's reads and the transcript reader together, as one turn has them.
    static async Task WholeTurn(Action<bool,string> check,NativeFamily family)
    {
        await using var broker=await DrillTools.StartAsync();
        var turn=ActivationChecks.Turn(ActivationChecks.Seat(family)) with {AllowedCapabilities=[Capability.StructuredResponse,Capability.ReadOnlyTools]};
        int live=0;
        var result=await WindowsTurnLauncher.WithToolsAsync(broker.Open,turn,async mounted=>{
            var frame=Wire.Encode(mounted);
            var received=await RoomPipeFrame.ReadAsync<SeatTools>(new MemoryStream(Program.Frame(frame.Length,frame)),default);
            var launch=received.Launch(family,Env(family));
            var client=MountedStandIn.Parse(family,launch.Arguments,n=>launch.Environment.GetValueOrDefault(n))!;
            string text=string.Join('\n',client.Transcript(await client.ReadAsync(broker.Message)));
            live=await broker.LastTokenStatus();
            Task<TurnResult> Capture(MountedTools? tools)=>NativeTranscript.CaptureAsync(family,new MemoryStream(Encoding.UTF8.GetBytes(text)),Stream.Null,Task.FromResult(0),default,null,tools);
            check((await Capture(null)).DiagnosticCode=="provider.tool_call",family+": the same transcript without the room tools is a refused tool call");
            return await Capture(received.Mounted);
        },default);
        check(result.Status==TurnStatus.Success && result.Answer!.Contains(DrillTools.Text) && broker.Reads==1,family+": a client reads one room message through its own launch and its turn is accepted ("+(result.DiagnosticCode??"ok")+")");
        check(live!=401 && await broker.LastTokenStatus()==401,family+": the token works during the turn and is dead before the result is returned");
    }

    static async Task Closing(Action<bool,string> check)
    {
        var turn=ActivationChecks.Turn(ActivationChecks.Seat(NativeFamily.Claude));
        var answer=new TurnResult(TurnStatus.Success,"answer",null,null,[]);
        var unknown=new TurnResult(TurnStatus.Unknown,null,null,"runtime.cleanup_unverified",[]);
        var limited=new TurnResult(TurnStatus.UsageLimited,null,null,"provider.usage_limited",[]);
        async Task<TurnResult> With(SeatToolTurn open,Func<SeatTools,Task<TurnResult>>? run=null,CancellationToken stop=default)=>
            await WindowsTurnLauncher.WithToolsAsync(open,turn,run??(_=>Task.FromResult(answer)),stop);
        static bool Is(TurnResult r,TurnStatus status,string code)=>r.Status==status && r.DiagnosticCode==code && r.Answer==null;

        check(await With(async (_,run,_)=>await run(Tools()))==answer,"the turn's own result is returned once its tools are closed");
        check(Is(await With((_,_,_)=>throw new ContractException(ErrorCode.Unavailable)),TurnStatus.Denied,"runtime.tools_unavailable") &&
            Is(await With((_,_,_)=>Task.CompletedTask),TurnStatus.Denied,"runtime.tools_unavailable"),"a turn whose tools do not open is refused before the seat is asked");
        int runs=0;
        check(Is(await With(async (_,run,_)=>await run(Tools("http://localhost:50123/mcp")),_=>{runs++;return Task.FromResult(answer);}),TurnStatus.Denied,"runtime.tools_unavailable") && runs==0,
            "tools that no launch could carry are refused before the seat is asked");
        check(Is(await With(async (_,run,_)=>{await run(Tools());throw new IOException("not closed");}),TurnStatus.Failed,"runtime.tools_not_closed"),
            "an answer is withheld when the turn's tools did not close");
        check(await With(async (_,run,_)=>{await run(Tools());throw new IOException("not closed");},_=>Task.FromResult(unknown))==unknown,"an unverified cleanup stays unverified even then");
        check(await With(async (_,run,_)=>{await run(Tools());throw new IOException("not closed");},_=>Task.FromResult(limited))==limited,"a usage limit is still reported even then");
        runs=0;
        check(Is(await With(async (_,run,_)=>{await run(Tools());await run(Tools());},_=>{runs++;return Task.FromResult(answer);}),TurnStatus.Failed,"runtime.tools_not_closed") && runs==1,
            "a turn runs once");
        using var stopped=new CancellationTokenSource();stopped.Cancel();
        check(Is(await With((_,_,stop)=>{stop.ThrowIfCancellationRequested();return Task.CompletedTask;},stop:stopped.Token),TurnStatus.Cancelled,"runtime.cancelled"),"a turn cancelled while its tools open is cancelled");
        bool own=false;
        try {await With(async (_,run,_)=>await run(Tools()),_=>throw new InvalidOperationException("the run's own"));}
        catch(InvalidOperationException e){own=e.Message=="the run's own";}
        check(own,"an error of the run itself is not renamed");
    }
}
