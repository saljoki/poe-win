using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

// A contained Grok or Antigravity seat (#114, #164) without Windows: who is admitted, the launch, the environment, and whole turns
// over real pipes with the stand-in's own conversation. The account, job and process parts are the drill's turns.
internal static class ContainedChecks
{
    const string Sid="S-1-5-21-1-2-3-1001";
    static readonly NativeSeatProvider[] Providers=[NativeSeatProvider.Grok,NativeSeatProvider.Antigravity];
    internal static ContainedSeat Seat(NativeSeatProvider provider)=>ContainedDrill.Seat(provider,Sid,@"C:\Program Files\Poe\client.exe",DateTimeOffset.UtcNow.AddMinutes(-1));
    internal static TurnRequest Request(ContainedSeat seat,string role=ContainedStandIn.Complete,int seconds=60)=>new(Guid.NewGuid(),Guid.NewGuid(),seat.AgentId,1,
        TurnPurpose.InitialAssessment,RoomMode.Roundtable,role,new([],false,null),DateTimeOffset.UtcNow.AddSeconds(seconds),[Capability.StructuredResponse]);
    static AgentRegistration Registration(ContainedSeat seat)=>new(seat.AgentId,seat.ProviderId,seat.ModelId,[Capability.StructuredResponse],"fixture."+seat.Name,true,Entitlement.Permitted);
    internal static TurnResult Answered(string text="done")=>new(TurnStatus.Success,text,null,null,[]);

    internal static async Task Run(Action<bool,string> check)
    {
        foreach(var provider in Providers)
        {
            Shape(check,provider);
            await Admission(check,provider);
        }
        Nobody(check);
        Environments(check);
        string root=Directory.CreateTempSubdirectory("poe-contained-").FullName;
        try
        {
            Launch(check,root);
            foreach(var provider in Providers)await Stopped(check,root,provider);
            await Task.WhenAll(Providers.Select(provider=>Turns(check,root,provider)).Append(Decisions(check)));
            await ContainedOrders.Run(check,root);
        }
        finally {Directory.Delete(root,true);}
    }

    static void Shape(Action<bool,string> check,NativeSeatProvider provider)
    {
        var seat=Seat(provider);
        seat.Validate(DateTimeOffset.UtcNow);
        foreach(var (name,bad) in new (string,ContainedSeat)[]{
            ("a Claude provider",seat with {Provider=NativeSeatProvider.Claude}),("a Codex provider",seat with {Provider=NativeSeatProvider.Codex}),
            ("no agent",seat with {AgentId=Guid.Empty}),("no provider id",seat with {ProviderId=Guid.Empty}),("no model",seat with {ModelId=" "}),
            ("a long model",seat with {ModelId=new('m',129)}),("a built-in account",seat with {AccountSid="S-1-5-18"}),("a built-in local account",seat with {AccountSid="S-1-5-21-1-2-3-500"}),
            ("a relative executable",seat with {Executable="client.exe"}),("a network executable",seat with {Executable=@"\\server\share\client.exe"}),
            ("an alternate stream",seat with {Executable=@"C:\client.exe:stream"}),("no consent",seat with {OperatorConsentUtc=default}),
            ("a future consent",seat with {OperatorConsentUtc=DateTimeOffset.UtcNow.AddMinutes(5)}),("a consent in local time",seat with {OperatorConsentUtc=DateTimeOffset.UtcNow.AddDays(-1).ToOffset(TimeSpan.FromHours(1))}),
            ("no limits",seat with {Limits=null!}),("no process limit",seat with {Limits=new(0)})})
        {
            bool refused=false;
            try {bad.Validate(DateTimeOffset.UtcNow);} catch(ArgumentException){refused=true;}
            check(refused,provider+": a seat with "+name+" is refused");
        }
    }

    // A contained client that production code could start needs a reviewed pin and an approved pilot first.
    static void Nobody(Action<bool,string> check)=>check(!typeof(IContainedClient).Assembly.GetTypes().Any(t=>t.IsClass && t.IsAssignableTo(typeof(IContainedClient))),
        "the runtime itself holds no client for a contained seat");

    static async Task Admission(Action<bool,string> check,NativeSeatProvider provider)
    {
        var seat=Seat(provider);
        int sent=0;
        var launcher=ContainedTurnLauncher.ForBoundaryDrill(seat,(_,_)=>{sent++;return Task.FromResult(Answered());});
        var (agent,turn)=(Registration(seat),Request(seat));
        check((await launcher.LaunchAsync(agent,turn,default)).Status==TurnStatus.Success && sent==1,provider+": the seat's own fixture registration is sent once");
        foreach(var (name,who,what) in new (string,AgentRegistration,TurnRequest)[]{
            ("the native profile",agent with {ExecutionProfile="native."+seat.Name},turn),("another client's profile",agent with {ExecutionProfile="fixture.claude"},turn),
            ("a disabled registration",agent with {Enabled=false},turn),("a policy that does not permit it",agent with {PolicyStatus=Entitlement.Unknown},turn),
            ("another agent",agent with {AgentId=Guid.NewGuid()},turn),("a turn for another agent",agent,turn with {AgentId=Guid.NewGuid()}),
            ("another provider id",agent with {ProviderId=Guid.NewGuid()},turn),("another model",agent with {ModelId="other"},turn),
            ("a registration with tools",agent with {Capabilities=[Capability.StructuredResponse,Capability.ReadOnlyTools]},turn),
            ("a turn with tools",agent,turn with {AllowedCapabilities=[Capability.ReadOnlyTools]})})
        {
            var result=await launcher.LaunchAsync(who,what,default);
            check(result is {Status:TurnStatus.Denied,DiagnosticCode:"runtime.containment_unverified"} && sent==1,provider+": "+name+" is refused before the seat is contacted");
        }
        check((await launcher.LaunchAsync(agent,turn,new CancellationToken(true))).Status==TurnStatus.Cancelled &&
            (await launcher.LaunchAsync(agent,turn with {DeadlineUtc=DateTimeOffset.UtcNow.AddMinutes(-1)},default)).Status==TurnStatus.TimedOut && sent==1,
            provider+": a cancelled or expired turn is not sent");
        check(!seat.Accepts(turn with {AgentId=Guid.NewGuid()}) && !seat.Accepts(turn with {AllowedCapabilities=[Capability.ReadOnlyTools]}) && seat.Accepts(turn),
            provider+": the worker refuses the same requests for itself");
    }

    // Whatever stopped the turn, the seat's record keeps what the client reported: a limit holds the account in every room, also after a restart.
    static async Task Stopped(Action<bool,string> check,string root,NativeSeatProvider provider)
    {
        var seat=Seat(provider);
        var key=SeatHoldKey.Create(provider,Sid);
        foreach(string stop in new[]{"nothing","the caller","the deadline"})
        foreach(var ending in new[]{TurnStatus.UsageLimited,TurnStatus.Unknown,TurnStatus.Success})
        {
            string label=provider+"/"+ending+" after "+stop+" stopped the turn";
            string dir=Directory.CreateDirectory(Path.Combine(root,Guid.NewGuid().ToString("N"))).FullName;
            SeatUsageHoldFile.Initialize(dir,key);
            var clock=new RevisionChecks.ManualClock();
            using var caller=new CancellationTokenSource();
            int sent=0;
            var launcher=ContainedTurnLauncher.ForBoundaryDrill(seat,(_,ct)=>{
                if(++sent>1)return Task.FromResult(Answered());
                if(stop=="the caller")caller.Cancel();
                if(stop=="the deadline")clock.Expire!();
                if(ct.IsCancellationRequested!=(stop!="nothing"))throw new InvalidOperationException("The stop did not reach the broker");
                return Task.FromResult(ending==TurnStatus.Success?Answered():WindowsTurnLauncher.Stop(ending,"scripted.ending"));
            });
            SeatUsageHoldFile Record()=>SeatUsageHoldFile.Open(dir,key);
            var adapter=ContainedDrill.Adapter(seat,launcher,clock,Record());
            var first=Request(seat);
            var result=await adapter.InvokeAsync(first,caller.Token);
            var seen=stop=="nothing" || ending==TurnStatus.Unknown ? ending : stop=="the caller" ? TurnStatus.Cancelled : TurnStatus.TimedOut;
            check(result.Status==seen && (result.Answer!=null)==(seen==TurnStatus.Success) && sent==1,label+": the caller sees "+seen);
            var state=Record().Read();
            check(state.Held==(ending==TurnStatus.UsageLimited) && state.Pending.Count==(ending==TurnStatus.Unknown?1:0),
                label+": the seat's record has "+(state.Held?"the limit":state.Pending.Count>0?"an unended launch":"nothing against the seat"));
            bool free=ending==TurnStatus.Success;
            foreach(var (host,next) in new[]{("the same adapter",adapter),("a new adapter",ContainedDrill.Adapter(seat,launcher,clock,Record()))})
            {
                check(await next.HealthAsync(default)==(free?ProviderHealth.Ready:ProviderHealth.UsageLimited),label+": "+host+" reports the seat "+(free?"ready":"held"));
                foreach(var (where,room) in new[]{("the same room",first.RoomId),("another room",Guid.NewGuid())})
                {
                    int before=sent;
                    var later=await next.InvokeAsync(Request(seat,seconds:600) with {RoomId=room},default);
                    check(free ? later.Status==TurnStatus.Success && sent==before+1 : later.Status==TurnStatus.UsageLimited && later.DiagnosticCode==seat.Name+".usage-hold" && sent==1,
                        label+": "+host+" starts "+(free?"the next turn":"nothing more")+" in "+where);
                }
            }
        }
    }

    static void Environments(Action<bool,string> check)
    {
        var based=SeatEnvironment.Base("win","account","roaming","local","scratch");
        check(based.Count==8 && based["TEMP"]=="scratch" && based["TMP"]=="scratch" && Enum.GetValues<NativeFamily>().All(f=>
            SeatEnvironment.Build(f,"win","account","roaming","local","scratch").Count==8+SeatEnvironment.Fixed(f).Count),"every isolated client starts from the same eight variables");
        check(SeatEnvironment.Block(new Dictionary<string,string?>{["b"]="2",["A"]="1"})=="A=1\0b=2\0\0","the environment block is sorted and ends twice");
        foreach(var (name,key,value) in new (string,string,string?)[]{("no name","","x"),("a name with =","A=B","x"),("a name with a terminator","A\0B","x"),
            ("no value","A",null),("a value with a terminator","A","x\0B=1")})
        {
            bool refused=false;
            try {SeatEnvironment.Block(new Dictionary<string,string?>{[key]=value});} catch(InvalidDataException){refused=true;}
            check(refused,"an environment variable with "+name+" is refused");
        }
    }

    // A home, an empty turn folder below it and a client file, with the pin that matches the file.
    internal static (string Home,string Turn,string File,PinnedClient Client) Place(string root,NativeSeatProvider provider)
    {
        string home=Path.Combine(root,Guid.NewGuid().ToString("N")),turn=Path.Combine(home,"local","turn"),file=Path.Combine(root,Guid.NewGuid().ToString("N")+".exe");
        Directory.CreateDirectory(turn);File.WriteAllText(file,"stand-in "+provider);
        var bytes=File.ReadAllBytes(file);
        return (home,turn,file,new(provider,Convert.ToHexStringLower(SHA256.HashData(bytes)),Convert.ToHexStringLower(SHA512.HashData(bytes))));
    }

    static Dictionary<string,string?> Child(IContainedPlan plan,string home,string turn)
    {
        var values=new Dictionary<string,string?>(StringComparer.OrdinalIgnoreCase);
        foreach(var (key,value) in SeatEnvironment.Base("win",home,Path.Combine(home,"AppData","Roaming"),Path.Combine(home,"AppData","Local"),turn))values.Add(key,value);
        plan.ApplyEnvironment(values);
        return values;
    }

    static void Launch(Action<bool,string> check,string root)
    {
        foreach(var provider in Providers)
        {
            string name=Seat(provider).Name;
            var (home,turn,file,client)=Place(root,provider);
            using(var plan=client.Prepare(file,home,turn,"{}",out var refusal)!)
            {
                var values=Child(plan,home,turn);
                check(refusal==null && plan.Confirm()==null && ContainedStandIn.Client([..plan.Arguments],k=>values.GetValueOrDefault(k),values.Keys)==provider.ToString(),
                    provider+": the launch is the client's documented one, with only the seat's own variables");
                values["XAI_API_KEY"]="x";
                check(ContainedStandIn.Client([..plan.Arguments],k=>values.GetValueOrDefault(k),values.Keys)==null,provider+": the stand-in notices a variable too many");
                File.WriteAllText(Path.Combine(turn,"planted.txt"),"x");
                check(plan.Confirm()!=null,provider+": a turn folder that is no longer empty stops the launch at the last check");
                File.Delete(Path.Combine(turn,"planted.txt"));
            }
            File.AppendAllText(file," changed");
            check(client.Prepare(file,home,turn,"{}",out var changed)==null && changed==name+".client-unrecognised",provider+": a changed client is refused");
        }
    }

    // Every wait below ends within this, so a client or a turn that is stuck fails its own check by name.
    internal static async Task<T> Soon<T>(Task<T> task,string name)
    {
        try{return await task.WaitAsync(TimeSpan.FromSeconds(30));}
        catch(TimeoutException e){throw new TimeoutException(name+" did not come within 30 s",e);}
    }

    // The stand-in at the far end of three real pipes. Stopping it closes them, as the end of a process does. Its own exit
    // closes them too, unless it leaves a child behind. The turns run together, so the pipes are asynchronous named ones: on Windows
    // each pending read or write of an anonymous pipe holds a pool thread, and the turns would wait for each other's threads.
    sealed class Running : IAsyncDisposable
    {
        readonly NamedPipeServerStream input,output,error;
        readonly NamedPipeClientStream childInput,childOutput,childError;
        readonly TaskCompletionSource<int> exit=new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource<string?> prompted=new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly Stopwatch since=Stopwatch.StartNew();
        internal int Stops;
        internal bool ExitedFirst;
        // From the moment the client has its prompt, so that a slow start does not count.
        internal TimeSpan StoppedAfter;
        internal Exception? Fault;

        static (NamedPipeServerStream,NamedPipeClientStream) Pipe(PipeDirection host)
        {
            string name="poe-contained-"+Guid.NewGuid().ToString("N");
            var near=new NamedPipeServerStream(name,host,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous,4096,4096);
            var far=new NamedPipeClientStream(".",name,host==PipeDirection.In?PipeDirection.Out:PipeDirection.In,PipeOptions.Asynchronous);
            far.Connect(TimeSpan.FromSeconds(30));
            near.WaitForConnection();
            return (near,far);
        }

        internal Running(NativeSeatProvider provider,string cwd,string model)
        {
            (input,childInput)=Pipe(PipeDirection.Out);(output,childOutput)=Pipe(PipeDirection.In);(error,childError)=Pipe(PipeDirection.In);
            _=Task.Run(async ()=>{
                int code=1;
                try
                {
                    // More than a pipe holds: a client whose diagnostics nobody reads would stop here.
                    await childError.WriteAsync(new byte[256*1024]);
                    string? role=null;
                    Task Note(string given){role=given;since.Restart();prompted.TrySetResult(given);return Task.CompletedTask;}
                    int ended=provider==NativeSeatProvider.Grok ? await ContainedStandIn.GrokAsync(childInput,childOutput,cwd,Note)
                        : await ContainedStandIn.AntigravityAsync(childInput,childOutput,cwd,model,Note,()=>exit.Task);
                    if(role!=ContainedStandIn.Orphan)Close();
                    code=ended;
                }
                // Usually its closed pipes. Whatever it was, a client that has ended gets no prompt any more.
                catch(Exception e){Fault=e;}
                finally{prompted.TrySetResult(null);exit.TrySetResult(code);}
            });
        }

        void Close(){childInput.Dispose();childOutput.Dispose();childError.Dispose();}
        internal Task<int> Exit=>exit.Task;
        // The prompt's role, or null when the client ended without a prompt.
        internal Task<string?> Prompted=>prompted.Task;
        internal Task<TurnResult> Turn(IContainedPlan plan,CancellationToken cancel,bool proven=true)=>ContainedTurn.RunAsync(plan,input,output,error,()=>exit.Task.IsCompleted?exit.Task.Result:null,()=>{
            Stops++;ExitedFirst=exit.Task.IsCompleted;StoppedAfter=since.Elapsed;Close();exit.TrySetResult(1);return Task.FromResult(proven);},cancel);
        public ValueTask DisposeAsync(){Close();input.Dispose();output.Dispose();error.Dispose();return ValueTask.CompletedTask;}
    }

    static async Task Turns(Action<bool,string> check,string root,NativeSeatProvider provider)
    {
        bool grok=provider==NativeSeatProvider.Grok;
        var seat=Seat(provider);
        async Task One(string mode,bool proven=true)
        {
            var (home,folder,file,client)=Place(root,provider);
            var request=Request(seat,ContainedDrill.Role(mode));
            using var stop=new CancellationTokenSource();
            var clock=new RevisionChecks.ManualClock();
            var started=new TaskCompletionSource<Running>(TaskCreationOptions.RunContinuationsAsynchronously);
            // The worker's part: render the prompt, prepare and confirm the launch, run the turn.
            var launcher=ContainedTurnLauncher.ForBoundaryDrill(seat,async (turn,ct)=>{
                using var plan=client.Prepare(file,home,folder,new RoomPrompt(_=>false).Render(turn),out var refusal)??throw new InvalidDataException(refusal);
                if(plan.Confirm() is {} changed)throw new InvalidDataException(changed);
                var opened=new Running(provider,folder,Poe.Providers.Google.AntigravityInvocation.Model);
                started.SetResult(opened);
                plan.Dispose();
                return await opened.Turn(plan,ct,proven);
            });
            var execution=ContainedDrill.Adapter(seat,launcher,clock).InvokeAsync(request,stop.Token);
            string label=provider+"/"+mode+(proven?"":"/unproven");
            if(mode is "cancel" or "ignored-cancel" or "deadline")
            {
                // The turn is stopped once the client works on it. The deadline is the adapter's, on a clock that moves only here.
                async Task<string?> Working()=>await (await started.Task).Prompted;
                await Soon(Task.WhenAny(execution,Working()),label+": the client's prompt");
                if(mode=="deadline")clock.Expire!();else stop.Cancel();
            }
            var result=await Soon(execution,label+": the end of the turn");
            var (status,code)=proven?ContainedDrill.Expected(seat,mode):(TurnStatus.Unknown,"runtime.cleanup_unverified");
            bool right=result.Status==status && (code==null || result.DiagnosticCode==code) && result.Answer==(status==TurnStatus.Success?ContainedStandIn.Answer:null);
            // What went wrong in the client itself, unless its pipes were just closed under it.
            var fault=!right && started.Task.IsCompletedSuccessfully?started.Task.Result.Fault:null;
            check(right,label+": the turn ends as "+result.Status+" ("+(result.DiagnosticCode??"ok")+")"+(fault is null or IOException or ObjectDisposedException?"":", but its client failed with "+fault));
            await using var running=await Soon(started.Task,label+": the start of the client");
            check(running.Stops==1 && running.Exit.IsCompleted,label+": the process tree is ended exactly once");
            string? role=await Soon(running.Prompted,label+": the client's end");
            check(role==request.Role,label+": the client had its prompt"+(role==null?", but it ended with "+(running.Fault?.ToString()??"exit code "+await running.Exit):""));
            if(mode=="complete" && proven)check(running.ExitedFirst && await running.Exit==0,label+": the client finished by itself once its input ended");
            if(mode=="orphan")check(running.ExitedFirst && running.StoppedAfter<TimeSpan.FromSeconds(10),label+": a child that outlives the client neither delays nor loses its answer");
            if(mode=="tool-call")check(!running.ExitedFirst && running.StoppedAfter<TimeSpan.FromSeconds(5),label+": a refused tool call ends the client within seconds");
            if(!grok && mode is "cancel" or "deadline")check(running.StoppedAfter<TimeSpan.FromSeconds(5),label+": a client that cannot be asked to stop is ended at once");
            if(mode=="ignored-tool-call")check(running.StoppedAfter<TimeSpan.FromSeconds(10),label+": a client that carries on after a refused tool call is ended within seconds");
        }
        await Task.WhenAll(new[]{"complete","orphan","tool-call","cancel","deadline"}.Concat(grok?["ignored-tool-call","ignored-cancel"]:Array.Empty<string>()).Select(mode=>One(mode)).Append(One("complete",proven:false)));
    }

    // Conversations that no client should have, to show what the turn makes of them.
    sealed class Scripted(Func<Stream,Task<int?>,CancellationToken,Task<TurnResult>> talk,TimeSpan grace) : IContainedPlan
    {
        public IReadOnlyList<string> Arguments=>[];
        public void ApplyEnvironment(IDictionary<string,string?> environment){}
        public string? Confirm()=>null;
        public TimeSpan StopGrace=>grace;
        public Task<TurnResult> ConverseAsync(Stream input,Stream output,Stream error,Task<int?> exit,CancellationToken cancel)=>talk(input,exit,cancel);
        public void Dispose(){}
    }

    static async Task Decisions(Action<bool,string> check)
    {
        async Task<(TurnResult? Result,Exception? Error,TimeSpan Stopped,int Stops,bool InputClosed,int Looks)> Go(Func<Stream,Task<int?>,CancellationToken,Task<TurnResult>> talk,
            CancellationToken cancel=default,bool proven=true,bool exited=false,TimeSpan? grace=null)
        {
            using var input=new MemoryStream();
            var since=Stopwatch.StartNew();
            TimeSpan stopped=default;int stops=0,looks=0;bool closed=false;
            try
            {
                var result=await ContainedTurn.RunAsync(new Scripted(talk,grace??ContainedTurn.CancelGrace),input,Stream.Null,Stream.Null,()=>{looks++;return exited?0:null;},async ()=>{
                    stops++;stopped=since.Elapsed;closed=!input.CanWrite;
                    int before=looks;
                    await Task.Delay(100);
                    check(looks==before,"nobody looks at the job while its tree is being ended");
                    return proven;},cancel).WaitAsync(TimeSpan.FromSeconds(30));
                return (result,null,stopped,stops,closed,looks);
            }
            catch(Exception e){return (null,e,stopped,stops,closed,looks);}
        }
        static TurnResult Failed()=>WindowsTurnLauncher.Stop(TurnStatus.Failed,"scripted.failed");
        using var early=new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        using var late=new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var never=new TaskCompletionSource<TurnResult>();
        var slow=Go((_,_,_)=>Task.FromResult(Answered()));
        var failed=Go((_,_,_)=>Task.FromResult(Failed()));
        var broken=Go((_,_,_)=>Task.FromException<TurnResult>(new IOException()));
        var bug=Go((_,_,_)=>Task.FromException<TurnResult>(new NullReferenceException()));
        var thrown=Go((_,_,_)=>throw new NullReferenceException());
        var stopped=Go(async (_,_,ct)=>{await Task.Delay(Timeout.Infinite,ct);return Failed();},early.Token);
        var silent=Go((_,_,_)=>never.Task,late.Token);
        var gone=Go((_,_,_)=>never.Task,exited:true);
        var reading=Go(async (_,_,_)=>{await Task.Delay(500);return Failed();},exited:true);
        var waits=Go(async (_,exit,_)=>{await exit;return Failed();},late.Token);
        int? code=1;
        var atOnce=Go(async (_,exit,_)=>{code=await exit;return Failed();},late.Token,grace:TimeSpan.Zero);
        var unproven=Go((_,_,_)=>Task.FromResult(Failed()),proven:false);

        var a=await slow;
        check(a.Result?.Status==TurnStatus.Success && a.InputClosed && a.Stops==1 && a.Stopped>=ContainedTurn.ExitGrace-TimeSpan.FromMilliseconds(100) && a.Stopped<ContainedTurn.ExitGrace+TimeSpan.FromSeconds(5),
            "a client that stays after its answer is ended once its input is closed and its time is up");
        a=await failed;
        check(a.Result?.DiagnosticCode=="scripted.failed" && a.Stopped<ContainedTurn.ExitGrace,"a failed conversation ends the client at once");
        a=await broken;
        check(a.Result is {Status:TurnStatus.Unknown,DiagnosticCode:"runtime.io_failed"} && a.Stops==1,"a broken pipe leaves the turn unknown, not refused");
        foreach(var fault in new[]{await bug,await thrown})check(fault.Error is NullReferenceException && fault.Stops==1,"an error nobody expected is reported, after the client is ended");
        a=await stopped;
        check(a.Result is {Status:TurnStatus.Cancelled,DiagnosticCode:"runtime.cancelled"} && a.Stops==1,"a cancelled conversation is a cancelled turn");
        a=await waits;
        check(a.Result?.DiagnosticCode=="scripted.failed" && a.Stopped>=ContainedTurn.CancelGrace-TimeSpan.FromMilliseconds(100),"a conversation may take its time to confirm a stop, up to a limit");
        a=await atOnce;
        check(a.Result?.DiagnosticCode=="scripted.failed" && code==null && a.Stopped<ContainedTurn.ExitGrace,"a client that cannot be asked to stop is ended at once, and has no exit code of its own");
        a=await silent;
        check(a.Result is {Status:TurnStatus.Unknown,DiagnosticCode:"runtime.io_failed"} && a.Stopped<ContainedTurn.CancelGrace+TimeSpan.FromSeconds(5),"a conversation that never returns leaves the turn unknown");
        a=await gone;
        check(a.Result is {Status:TurnStatus.Unknown} && a.Stopped<TimeSpan.FromSeconds(8),"a client that has exited is not waited for until the deadline");
        check(a.Looks>=10,$"the looks at the job go on after the client has exited, until its tree is ended ({a.Looks})");
        a=await reading;
        check(a.Result?.DiagnosticCode=="scripted.failed" && a.Stopped>=TimeSpan.FromMilliseconds(400) && a.Stopped<TimeSpan.FromSeconds(3),"what a client wrote before it exited is read before its tree is ended");
        a=await unproven;
        check(a.Result is {Status:TurnStatus.Unknown,DiagnosticCode:"runtime.cleanup_unverified"},"a tree whose end is not proven leaves the turn unknown");
    }
}
