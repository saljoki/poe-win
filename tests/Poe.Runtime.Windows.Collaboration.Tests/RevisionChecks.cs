using System.Text;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

// Revision 1 of the live pilot: decision 6a and the three gaps from the review of #67.
internal static class RevisionChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        await ManagedPolicyChecks(check);
        await LauncherMappingChecks(check);
        await BrokerChecks(check);
        await SeatEndingChecks(check);
        await SeatRemovalChecks(check);
        await WorkerReplyChecks(check);
    }

    sealed class Probe(Func<ManagedPolicySource,ManagedSourceState> answer) : IManagedPolicyProbe
    {
        internal List<ManagedPolicySource> Seen {get;}=[];
        public ManagedSourceState Observe(ManagedPolicySource source){Seen.Add(source);return answer(source);}
    }

    static async Task ManagedPolicyChecks(Action<bool,string> check)
    {
        var sources=ManagedPolicy.Sources;
        (string,NativeFamily,ManagedSourceRoot,string)[] expected=[
            ("claude.managed_settings_file",NativeFamily.Claude,ManagedSourceRoot.ProgramFiles,@"ClaudeCode\managed-settings.json"),
            ("claude.managed_settings_directory",NativeFamily.Claude,ManagedSourceRoot.ProgramFiles,@"ClaudeCode\managed-settings.d"),
            ("claude.managed_mcp_file",NativeFamily.Claude,ManagedSourceRoot.ProgramFiles,@"ClaudeCode\managed-mcp.json"),
            ("claude.machine_policy_key_64",NativeFamily.Claude,ManagedSourceRoot.MachineRegistry64,@"SOFTWARE\Policies\ClaudeCode"),
            ("claude.machine_policy_key_32",NativeFamily.Claude,ManagedSourceRoot.MachineRegistry32,@"SOFTWARE\Policies\ClaudeCode"),
            ("claude.user_policy_key",NativeFamily.Claude,ManagedSourceRoot.UserRegistry,@"SOFTWARE\Policies\ClaudeCode"),
            ("codex.system_config_directory",NativeFamily.Codex,ManagedSourceRoot.ProgramData,@"OpenAI\Codex"),
            ("codex.machine_policy_key_64",NativeFamily.Codex,ManagedSourceRoot.MachineRegistry64,@"SOFTWARE\Policies\OpenAI\Codex"),
            ("codex.machine_policy_key_32",NativeFamily.Codex,ManagedSourceRoot.MachineRegistry32,@"SOFTWARE\Policies\OpenAI\Codex")];
        check(sources.Select(s=>(s.Reason,s.Family,s.Root,s.Path)).SequenceEqual(expected) &&
            sources.Select(s=>s.Reason).Distinct(StringComparer.Ordinal).Count()==sources.Length,
            "managed policy sources match the revision 1 list, each with a distinct internal reason");

        foreach(var source in sources)
        {
            foreach(var state in new[]{ManagedSourceState.Present,ManagedSourceState.Unreadable})
            {
                var probe=new Probe(s=>s==source?state:ManagedSourceState.Absent);
                ManagedPolicyFinding? seen=null;
                int started=0;
                var result=await ManagedPolicy.GuardAsync(source.Family,probe,f=>seen=f,()=>{started++;return Task.FromResult(Success());});
                string wire=Encoding.UTF8.GetString(Wire.Encode(result));
                check(result.Status==TurnStatus.Denied && result.DiagnosticCode=="runtime.client_policy_unverified" && result.Answer==null &&
                    started==0 && seen==new ManagedPolicyFinding(source,state) && !wire.Contains(source.Reason,StringComparison.Ordinal),
                    $"{source.Reason} {state.ToString().ToLowerInvariant()} alone refuses before any process with the public diagnostic only");
            }
        }

        foreach(var family in Enum.GetValues<NativeFamily>())
        {
            var probe=new Probe(_=>ManagedSourceState.Absent);
            int started=0;
            var result=await ManagedPolicy.GuardAsync(family,probe,_=>throw new InvalidOperationException("refused"),
                ()=>{started++;return Task.FromResult(Success());});
            check(result.Status==TurnStatus.Success && started==1 &&
                probe.Seen.SequenceEqual(sources.Where(s=>s.Family==family)),
                family+" with every managed source absent consults each of its sources once and starts the client");

            var other=family==NativeFamily.Claude?NativeFamily.Codex:NativeFamily.Claude;
            var foreign=new Probe(s=>s.Family==other?ManagedSourceState.Present:ManagedSourceState.Absent);
            started=0;
            result=await ManagedPolicy.GuardAsync(family,foreign,null,()=>{started++;return Task.FromResult(Success());});
            check(result.Status==TurnStatus.Success && started==1 && foreign.Seen.All(s=>s.Family==family),
                family+" family skips the other family's managed sources");
        }

        foreach(var family in Enum.GetValues<NativeFamily>())
        {
            foreach(var (name,probe) in new (string,IManagedPolicyProbe)[]{
                ("probe failure",new Probe(_=>throw new IOException("synthetic probe failure"))),
                ("undefined probe state",new Probe(_=>(ManagedSourceState)42))})
            {
                ManagedPolicyFinding? seen=null;
                int started=0;
                var result=await ManagedPolicy.GuardAsync(family,probe,f=>seen=f,()=>{started++;return Task.FromResult(Success());});
                check(result.Status==TurnStatus.Denied && result.DiagnosticCode=="runtime.client_policy_unverified" && started==0 &&
                    seen!=null && seen.State!=ManagedSourceState.Absent,
                    $"{family} {name} is an unreadable source and refuses before any process");
            }
        }

        // A seat SID that is not a local account SID is an Unreadable user source, not a constructor
        // failure. Only the user-registry branch is exercised here: for such a SID it returns before any
        // Windows call, so it runs on every OS. The machine sources are probed by the Windows drill.
        var userSource=sources.Single(s=>s.Root==ManagedSourceRoot.UserRegistry);
        foreach(var sid in new string?[]{"S-1-5-18","S-1-5-21-1-2-3","not a sid","",null})
        {
            bool unreadable;
            try
            {
#pragma warning disable CA1416 // user-registry branch for an unsupported SID makes no platform call
                var windows=new WindowsManagedPolicyProbe(sid);
                unreadable=windows.Observe(userSource)==ManagedSourceState.Unreadable;
                var probe=new Probe(s=>s==userSource?windows.Observe(s):ManagedSourceState.Absent);
#pragma warning restore CA1416
                ManagedPolicyFinding? seen=null;
                int started=0;
                var result=await ManagedPolicy.GuardAsync(NativeFamily.Claude,probe,f=>seen=f,()=>{started++;return Task.FromResult(Success());});
                unreadable&=result.Status==TurnStatus.Denied && result.DiagnosticCode=="runtime.client_policy_unverified" && started==0 &&
                    seen==new ManagedPolicyFinding(userSource,ManagedSourceState.Unreadable) &&
                    probe.Seen.SequenceEqual(sources.Where(s=>s.Family==NativeFamily.Claude));
            }
            catch(ArgumentException){unreadable=false;}
            check(unreadable,$"unsupported seat SID {(sid==null?"null":"\""+sid+"\"")} is an unreadable user policy source and refuses as policy-unverified");
        }
    }

    static TurnResult Success()=>new(TurnStatus.Success,"fixture",null,null,[]);
    static TurnResult Cleanup()=>new(TurnStatus.Unknown,null,null,"runtime.cleanup_unverified",[]);
    static TurnResult Limited()=>new(TurnStatus.UsageLimited,null,null,"provider.usage_limited",[]);

    // Time stands still until the test fires the deadline timer, which moves it to the deadline.
    internal sealed class ManualClock : TimeProvider
    {
        DateTimeOffset now=DateTimeOffset.UtcNow;
        internal Action? Expire;
        internal TimeSpan DueTime { get; private set; }
        public override DateTimeOffset GetUtcNow()=>now;
        public override ITimer CreateTimer(TimerCallback callback,object? state,TimeSpan dueTime,TimeSpan period)
        {
            DueTime=dueTime;
            Expire=()=>{now+=dueTime;callback(state);};
            return TimeProvider.System.CreateTimer(_=>{},null,Timeout.InfiniteTimeSpan,Timeout.InfiniteTimeSpan);
        }
    }

    static TurnRequest Turn(DateTimeOffset deadline)=>new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),1,TurnPurpose.InitialAssessment,
        RoomMode.Roundtable,"reviewer",new([],false,null),deadline,[Capability.StructuredResponse]);

    static async Task LauncherMappingChecks(Action<bool,string> check)
    {
        foreach(var (name,stop,reply,throws,status,code) in new (string,string,TurnResult?,bool,TurnStatus,string?)[]{
            ("unverified cleanup survives caller cancellation","caller",Cleanup(),false,TurnStatus.Unknown,"runtime.cleanup_unverified"),
            ("unverified cleanup survives the deadline","deadline",Cleanup(),false,TurnStatus.Unknown,"runtime.cleanup_unverified"),
            ("a usage limit survives caller cancellation","caller",Limited(),false,TurnStatus.UsageLimited,"provider.usage_limited"),
            ("a usage limit survives the deadline","deadline",Limited(),false,TurnStatus.UsageLimited,"provider.usage_limited"),
            ("late success after caller cancellation becomes cancelled","caller",Success(),false,TurnStatus.Cancelled,"runtime.cancelled"),
            ("late success after the deadline becomes timed out","deadline",Success(),false,TurnStatus.TimedOut,"runtime.deadline"),
            ("thrown cancellation after caller cancellation is cancelled","caller",null,true,TurnStatus.Cancelled,"runtime.cancelled"),
            ("thrown cancellation after the deadline is timed out","deadline",null,true,TurnStatus.TimedOut,"runtime.deadline"),
            ("undisturbed success passes through","none",Success(),false,TurnStatus.Success,null)})
        {
            var clock=new ManualClock();
            using var caller=new CancellationTokenSource();
            var request=Turn(clock.GetUtcNow().AddMinutes(1));
            int calls=0;
            Task<TurnResult> Broker(TurnRequest turn,CancellationToken ct)
            {
                calls++;
                if(stop=="caller")caller.Cancel();
                if(stop=="deadline")clock.Expire!();
                if(stop!="none" && !ct.IsCancellationRequested)throw new InvalidOperationException("Broker token was not linked");
                if(throws)ct.ThrowIfCancellationRequested();
                return Task.FromResult(reply!);
            }
            var result=await WindowsTurnLauncher.DispatchAsync(clock,request,TimeSpan.FromMinutes(1),Broker,caller.Token);
            check(calls==1 && result.Status==status && result.DiagnosticCode==code,"launcher mapping: "+name);
        }
    }

    // The parts of a Claude, Codex or attended seat's job that need no Windows.
    static async Task SeatEndingChecks(Action<bool,string> check)
    {
        // A client is looked at every 30 ms. gone and stopped: the look during which it exits, just after it was seen running, and the turn is stopped.
        foreach(var (name,gone,stopped,code,looks) in new (string,int,int,int?,int)[]{
            ("a client that exits by itself gives its exit code",2,0,7,3),
            ("a client that exits between two looks gives its exit code although the turn is stopped before the second",1,1,7,2),
            ("a client that had exited before the first look gives its exit code although the turn is already stopped",0,0,7,1),
            ("a client that still runs when the turn is stopped gives none, and is not waited for",9,1,null,2)})
        {
            using var stop=new CancellationTokenSource();
            if(gone==0)stop.Cancel();
            int looked=0;
            var exit=await SeatEnding.ExitAsync(()=>{
                bool ended=++looked>gone;
                if(looked==stopped)stop.Cancel();
                return ended?7:null;
            },stop.Token).WaitAsync(TimeSpan.FromSeconds(20));
            check(exit==code && looked==looks,"seat job: "+name);
        }
        foreach(var (ending,late) in new (TurnResult?,TurnStatus)[]{(Limited(),TurnStatus.UsageLimited),(new(TurnStatus.Unknown,null,null,"runtime.io_failed",[]),TurnStatus.Unknown),
            (Success(),TurnStatus.Cancelled),(null,TurnStatus.Cancelled)})
        {
            string name=ending?.Status.ToString()??"no result of a turn";
            check(SeatEnding.Replacement(true,false,ending,null) is null,"seat job: "+name+" stands when nothing stopped the turn");
            var stopped=SeatEnding.Replacement(true,true,ending,null);
            check(late==TurnStatus.Cancelled ? stopped is {Status:TurnStatus.Cancelled,DiagnosticCode:"runtime.cancelled",Answer:null} : stopped is null,
                "seat job: "+name+(late==TurnStatus.Cancelled?" becomes cancelled":" stands")+" when the turn was stopped");
            check(new[]{false,true}.All(s=>SeatEnding.Replacement(false,s,ending,Limited()) is {Status:TurnStatus.Unknown,DiagnosticCode:"runtime.cleanup_unverified",Answer:null}),
                "seat job: "+name+" becomes unknown when the end of its process tree is not proven, stopped or not");
        }
        // What the client had said when its tree was ended, against an ending that did not come from it: it was stopped before it exited,
        // or it exited without reading its whole prompt.
        foreach(var ending in new[]{WindowsTurnLauncher.Stop(TurnStatus.Cancelled,"runtime.cancelled"),WindowsTurnLauncher.Stop(TurnStatus.Failed,"runtime.io_failed")})
        {
            check(new[]{false,true}.All(s=>SeatEnding.Replacement(true,s,ending,Limited())==Limited()),"seat job: a usage limit the client reported replaces "+ending.DiagnosticCode);
            check(new[]{null,Success(),Cleanup(),WindowsTurnLauncher.Stop(TurnStatus.AuthRequired,"provider.auth_required")}.All(said=>
                SeatEnding.Replacement(true,false,ending,said) is null && SeatEnding.Replacement(true,true,ending,said) is {Status:TurnStatus.Cancelled}),
                "seat job: nothing else the client said replaces "+ending.DiagnosticCode);
        }
    }

    // Every wait on it is over at once, and that much later.
    sealed class LeapingClock : TimeProvider
    {
        internal TimeSpan Passed;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>Passed.Ticks;
        public override ITimer CreateTimer(TimerCallback callback,object? state,TimeSpan dueTime,TimeSpan period)
        {
            Passed+=dueTime;
            return System.CreateTimer(callback,state,TimeSpan.Zero,Timeout.InfiniteTimeSpan);
        }
    }

    // What removes a turn's folder fails as Windows does: 32 for an entry that something else holds open, 5 for one it may not delete.
    static async Task SeatRemovalChecks(Action<bool,string> check)
    {
        static Exception Win32(int code)=>new System.ComponentModel.Win32Exception(code,"open cleanup entry");
        foreach(var (name,failures,thrown,attempts) in new (string,Exception[],Type?,int)[]{
            ("a folder that nothing holds is removed at once",[],null,1),
            ("a folder that is held for a moment is tried again until it is free",[Win32(32),Win32(32),Win32(32)],null,4),
            ("a folder that may not be deleted is not tried again",[Win32(5)],typeof(System.ComponentModel.Win32Exception),1),
            ("a folder that is found to be another one after a wait is not tried again",[Win32(32),new InvalidDataException("Scratch root identity changed")],typeof(InvalidDataException),2)})
        {
            int tried=0;
            Exception? seen=null;
            try{await SeatEnding.RemoveAsync(()=>{if(tried++<failures.Length)throw failures[tried-1];},new LeapingClock()).WaitAsync(TimeSpan.FromSeconds(20));}
            catch(Exception e) when(e is not TimeoutException){seen=e;}
            check(seen?.GetType()==thrown && tried==attempts,$"seat removal: {name} ({tried} attempts, {seen?.GetType().Name??"removed"})");
        }
        {
            var clock=new LeapingClock();
            int code=0,tried=0;
            try{await SeatEnding.RemoveAsync(()=>{tried++;throw Win32(32);},clock).WaitAsync(TimeSpan.FromSeconds(20));}
            catch(System.ComponentModel.Win32Exception e){code=e.NativeErrorCode;}
            check(code==32 && tried>10 && clock.Passed>=SeatEnding.ReleaseGrace && clock.Passed<SeatEnding.ReleaseGrace+TimeSpan.FromMilliseconds(500),
                $"seat removal: a folder that stays held is given up after {clock.Passed.TotalSeconds:0.00} s, with its own error");
            check(ContainedTurn.CancelGrace+SeatEnding.ReleaseGrace<=SeatBroker.StopVerification-TimeSpan.FromSeconds(2),"seat removal: with the longest wait for a client's own stop it leaves two of the broker's seconds for the rest");
        }
        check(SeatCleanup.Of(Win32(32))==new SeatCleanup("open cleanup entry",32) && SeatCleanup.Of(new IOException("C:\\Users\\someone"))==new SeatCleanup("IOException",0),
            "seat removal: the drill is told the step and the Win32 code, and no path");
    }

    // The host's end of a worker's pipe. The answer is there once the host has asked the worker to stop. A worker that is gone refuses that.
    sealed class WorkerPipe(byte[] answer,bool gone) : MemoryStream(answer)
    {
        readonly TaskCompletionSource answered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<byte> Asked {get;}=[];
        internal void Answer()=>answered.TrySetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> bytes,CancellationToken cancel=default)
        {
            await answered.Task.WaitAsync(cancel);
            return await base.ReadAsync(bytes,cancel);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes,CancellationToken cancel=default)
        {
            Asked.AddRange(bytes.ToArray());
            Answer();
            return gone?ValueTask.FromException(new IOException("synthetic closed pipe")):ValueTask.CompletedTask;
        }
    }

    static async Task WorkerReplyChecks(Action<bool,string> check)
    {
        foreach(var reply in new[]{Limited(),new(TurnStatus.Unknown,null,null,"antigravity.no-result",[]),Success()})
        {
            byte[] payload=Wire.Encode(reply),frame=Program.Frame(payload.Length,payload);
            var undisturbed=new WorkerPipe(frame,false);
            undisturbed.Answer();
            check(Same(await SeatBroker.ReplyAsync(undisturbed,TimeSpan.FromSeconds(20),default),reply) && undisturbed.Asked.Count==0,"worker reply: "+reply.Status+" is read without a stop");
            foreach(bool gone in new[]{false,true})
            {
                var pipe=new WorkerPipe(frame,gone);
                using var stop=new CancellationTokenSource();
                var waiting=SeatBroker.ReplyAsync(pipe,TimeSpan.FromSeconds(20),stop.Token);
                bool pending=!waiting.IsCompleted;
                stop.Cancel();
                TurnResult? read=null;
                try{read=await waiting.WaitAsync(TimeSpan.FromSeconds(30));}
                catch(IOException){}
                check(pending && read is not null && Same(read,reply) && pipe.Asked.SequenceEqual(new byte[]{1}),
                    $"worker reply: {reply.Status} is read after a stop{(gone?" that the worker, having answered and gone, no longer takes":"")}");
            }
        }
        bool lost=false;
        var silent=new WorkerPipe([],true);
        using var stopped=new CancellationTokenSource();
        var nothing=SeatBroker.ReplyAsync(silent,TimeSpan.FromSeconds(20),stopped.Token);
        stopped.Cancel();
        try{await nothing.WaitAsync(TimeSpan.FromSeconds(30));}
        catch(IOException){lost=true;}
        check(lost,"worker reply: a worker that is gone without an answer is a fault, which the host reports as an unverified cleanup");
        static bool Same(TurnResult a,TurnResult b)=>(a.Status,a.Answer,a.DiagnosticCode)==(b.Status,b.Answer,b.DiagnosticCode);
    }

    static async Task BrokerChecks(Action<bool,string> check)
    {
        var renderer=new RoomPrompt(_=>false);
        int started=0;
        Task<TurnResult> Never(string _,CancellationToken ct){started++;return Task.FromResult(Success());}
        var stopped=await SeatBroker.ExecuteTurnAsync(Turn(DateTimeOffset.UtcNow.AddMinutes(2)),renderer,Never,Task.CompletedTask,default);
        check(stopped.Status==TurnStatus.Cancelled && stopped.DiagnosticCode=="runtime.cancelled" && started==0,
            "broker stop received before launch returns cancelled without starting the client");
        var pending=new TaskCompletionSource();
        var shutdown=await SeatBroker.ExecuteTurnAsync(Turn(DateTimeOffset.UtcNow.AddMinutes(2)),renderer,Never,pending.Task,new CancellationToken(true));
        check(shutdown.Status==TurnStatus.Cancelled && shutdown.DiagnosticCode=="runtime.cancelled" && started==0,
            "worker shutdown before launch returns cancelled without starting the client");

        foreach(var (name,reply,status,code) in new (string,TurnResult,TurnStatus,string?)[]{
            ("unverified cleanup survives the broker deadline",Cleanup(),TurnStatus.Unknown,"runtime.cleanup_unverified"),
            ("late success after the broker deadline becomes timed out",Success(),TurnStatus.TimedOut,"runtime.deadline")})
        {
            bool deadlineSeen=false;
            async Task<TurnResult> Hold(string _,CancellationToken ct)
            {
                try{await Task.Delay(TimeSpan.FromSeconds(30),ct);}
                catch(OperationCanceledException) when(ct.IsCancellationRequested){deadlineSeen=true;}
                return reply;
            }
            var result=await SeatBroker.ExecuteTurnAsync(Turn(DateTimeOffset.UtcNow.AddSeconds(2)),renderer,Hold,pending.Task,default)
                .WaitAsync(TimeSpan.FromSeconds(20));
            check(deadlineSeen && result.Status==status && result.DiagnosticCode==code,name);
        }

        // The worker's own conversion, apart from the host's: only it runs here.
        foreach(var (name,reply,status,code) in new (string,TurnResult,TurnStatus,string?)[]{
            ("a usage limit survives the worker's deadline",Limited(),TurnStatus.UsageLimited,"provider.usage_limited"),
            ("an unverified cleanup survives the worker's deadline",Cleanup(),TurnStatus.Unknown,"runtime.cleanup_unverified"),
            ("a late success is discarded at the worker's deadline",Success(),TurnStatus.TimedOut,"runtime.deadline")})
        {
            var clock=new ManualClock();
            var result=await SeatBroker.ExecuteTurnAsync(Turn(clock.GetUtcNow().AddMinutes(2)),renderer,(_,ct)=>{
                clock.Expire!();
                if(!ct.IsCancellationRequested)throw new InvalidOperationException("The deadline did not reach the client");
                return Task.FromResult(reply);
            },pending.Task,default,clock);
            check(result.Status==status && result.DiagnosticCode==code && result.Answer==null,name);
        }
    }
}
