using Poe.Contracts;
using Poe.Providers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Poe.Rooms.ProviderFixtures;

internal static class Program
{
    internal const string Prompt = "Room fixture: quote \"two\"\nsecond line 🌙";
    internal const string Answer = "Two independent checks agree.";
    internal const string Canary = "C04-synthetic-secret-not-a-credential";
    internal const int OutputLimit = NativeTranscript.MaxOutputBytes;
    static readonly UTF8Encoding Utf8 = new(false, true);

    // This executable is the only child these tests can start.
    static async Task<int> Main(string[] args)
    {
        if (args is ["--fixture", "claude" or "codex", var childScenario, .. var flags]) return await Stub.Run(args[1],childScenario,flags);
        if (args.Length != 0) return 2;
        foreach (NativeFamily family in Enum.GetValues<NativeFamily>())
        {
            await CheckGates(family);
            bool rejectedUnknown=false;
            try { await Exercise(family,"leak-probe",Request(Registration(family)),default,()=>{},()=>{}); }
            catch (EndOfStreamException) { rejectedUnknown=true; }
            Check(rejectedUnknown,family+" child rejects arbitrary injected environment key");
            foreach (var (scenario, expected) in new (string, TurnStatus)[]{
                ("success",TurnStatus.Success),("unknown-usage",TurnStatus.Success),("partial-usage",TurnStatus.Success),
                ("malformed",TurnStatus.Failed),("oversized",TurnStatus.Failed),("oversized-stderr",TurnStatus.Success),
                ("invalid-utf8",TurnStatus.Failed),("truncated",TurnStatus.Failed),("auth",TurnStatus.AuthRequired),
                ("limit",TurnStatus.UsageLimited),("error-exit",TurnStatus.Failed),("nonzero-success",TurnStatus.Failed),
                ("tool",TurnStatus.Failed),("cancel",TurnStatus.Cancelled),("timeout",TurnStatus.TimedOut)})
            {
                using var caller=new CancellationTokenSource();
                var clock=new FixtureClock();
                var registration=Registration(family);
                var launcher=new FixtureLauncher(scenario,caller,clock);
                var adapter=new NativeAdapter(family,registration,launcher,clock:clock);
                var request=Request(registration) with { DeadlineUtc=clock.GetUtcNow().AddMinutes(1) };
                var result=await adapter.InvokeAsync(request,caller.Token);
                Check(launcher.Calls==1 && result.Status==expected && result.Answer==(expected==TurnStatus.Success ? Answer : null),
                    family+" "+scenario+" => "+expected);
                if (scenario=="tool") Check(result.DiagnosticCode==NativeTranscript.ToolCall,family+" tool call in the client's transcript => "+NativeTranscript.ToolCall);
                if (expected==TurnStatus.Success) Check(scenario switch {
                    "unknown-usage" => result.Usage is null,
                    "partial-usage" => result.Usage==new TokenUsage(null,3),
                    _ => result.Usage==new TokenUsage(family==NativeFamily.Claude ? 11 : 4,3)
                },family+" "+scenario+" measured usage");
                Check(!Encoding.UTF8.GetString(Wire.Encode(result)).Contains(Canary,StringComparison.Ordinal),
                    family+" "+scenario+" redacts native diagnostics");
            }
        }
        var synthetic=NativeAdapter.CreateSynthetic(Guid.NewGuid(),Guid.NewGuid());
        var record=await synthetic.DiscoverAsync(default);
        foreach(var purpose in Enum.GetValues<TurnPurpose>())
        {
            var reply=await synthetic.InvokeAsync(Request(record) with {Purpose=purpose},default);
            Check(record.ExecutionProfile=="fixture.synthetic" && reply.Status==TurnStatus.Success && reply.Usage==null &&
                reply.Answer==(purpose switch { TurnPurpose.PeerReply=>"Synthetic peer reply.",TurnPurpose.InitialAssessment=>"Synthetic initial assessment.",_=>"Synthetic synthesis." }),
                "In-process synthetic "+purpose);
        }
        PromptChecks.Run(Request(Registration(NativeFamily.Codex)), Check);
        ProtocolCases.Run(Check);
        await TranscriptChecks.Run(Check);
        await MountedToolChecks.Run(Check);
        AttendedLoginChecks.Run(Check);
        Console.WriteLine($"{checks} provider checks passed");
        return 0;
    }

    static int checks;
    static void Check(bool passed,string message)
    {
        if (!passed) throw new Exception(message);
        checks++;
        Console.WriteLine("PASS "+message);
    }

    static AgentRegistration Registration(NativeFamily family) => new(Guid.NewGuid(),Guid.NewGuid(),"local-model",
        [Capability.StructuredResponse],"fixture."+family.ToString().ToLowerInvariant(),true,Entitlement.Permitted);

    static TurnRequest Request(AgentRegistration registration)
    {
        var room=Guid.NewGuid();
        var message=new Message(Guid.NewGuid(),room,1,SenderKind.Operator,Guid.NewGuid(),[],MessageKind.Question,
            null,null,DateTimeOffset.UtcNow,Prompt,[],"operator",Visibility.Room);
        return new(room,Guid.NewGuid(),registration.AgentId,1,TurnPurpose.InitialAssessment,RoomMode.Roundtable,
            "reviewer",new([message],false,null),DateTimeOffset.UtcNow.AddMinutes(1),[Capability.StructuredResponse]);
    }

    sealed class RecordingLauncher : ITurnLauncher
    {
        public int Calls { get; private set; }
        public AgentRegistration? Received { get; private set; }
        public Task<TurnResult> LaunchAsync(AgentRegistration registration,TurnRequest request,CancellationToken cancellation)
        {
            Calls++;
            Received=registration;
            return Task.FromResult(new TurnResult(TurnStatus.Success,Answer,null,null,[]));
        }
    }

    static TurnResult Ended(TurnStatus status,string code)=>new(status,null,null,code,[]);

    sealed class Interrupted(Action interrupt,TurnResult result) : ITurnLauncher
    {
        public Task<TurnResult> LaunchAsync(AgentRegistration registration,TurnRequest request,CancellationToken cancellation)
        {
            interrupt();
            if (!cancellation.IsCancellationRequested) throw new InvalidOperationException("Fixture failed to interrupt dispatch");
            return Task.FromResult(result);
        }
    }

    static async Task CheckGates(NativeFamily family)
    {
        var r=Registration(family);
        var turn=Request(r);
        IReadOnlyList<string> expectedArgs=family==NativeFamily.Claude
            ? ["-p","--restricted","--tools","","--setting-sources","","--settings","{\"disableAllHooks\":true,\"disableClaudeAiConnectors\":true,\"syncClaudeAiPlugins\":false,\"syncClaudeAiSkills\":false}","--strict-mcp-config","--mcp-config","{\"mcpServers\":{}}","--disable-slash-commands","--no-session-persistence","--output-format","stream-json","--verbose"]
            : ["exec","--strict-config","--json","--ephemeral","--skip-git-repo-check","--sandbox","read-only","--ignore-user-config","--ignore-rules","--disable","apps","--disable","multi_agent","--disable","unified_exec","--disable","shell_tool","--disable","view_image",
                "--disable","goals","--disable","image_generation","--disable","hooks","--disable","sleep_tool","--disable","plugins","--disable","code_mode_host",
                "-c","web_search=\"disabled\"","-c","tools.experimental_request_user_input.enabled=false","-c","cloud.skills.enabled=false","-c","agents.enabled=false","-c","analytics.enabled=false","-"];
        Check(NativeInvocation.Arguments(family).SequenceEqual(expectedArgs),family+" complete fixed argument vector including empty arguments");
        // What the seat's owner must know of outlives the stop: a client that may still run, and an account at its limit.
        foreach(var (kept,name) in new[]{(Ended(TurnStatus.Unknown,"runtime.cleanup_unverified"),"unverified job cleanup"),
            (Ended(TurnStatus.Unknown,"runtime.io_failed"),"any other unknown outcome"),(Ended(TurnStatus.UsageLimited,"provider.usage_limited"),"a usage limit")})
        foreach(var timer in new[]{false,true})
        {
            using var caller=new CancellationTokenSource();
            var testClock=new FixtureClock();
            var adapter=new NativeAdapter(family,r,new Interrupted(()=>{if(timer)testClock.Expire!();else caller.Cancel();},kept),clock:testClock);
            Check(await adapter.InvokeAsync(turn,caller.Token)==kept,family+" "+name+" survives "+(timer?"deadline":"caller cancellation"));
        }
        foreach (var (name,reg,request,paid,expected,health) in new (string,AgentRegistration,TurnRequest,bool,TurnStatus,ProviderHealth)[]{
            ("permitted fixture",r,turn,false,TurnStatus.Success,ProviderHealth.Ready),
            ("limited launch permissions",r with {Capabilities=[Capability.StructuredResponse,Capability.ReadOnlyTools]},turn,false,TurnStatus.Success,ProviderHealth.Ready),
            ("unsupported mode",r,turn with {Mode=RoomMode.Debate},false,TurnStatus.Denied,ProviderHealth.Ready),
            ("disabled",r with {Enabled=false},turn,false,TurnStatus.Denied,ProviderHealth.Denied),
            ("unverified",r with {PolicyStatus=Entitlement.Unknown},turn,false,TurnStatus.Denied,ProviderHealth.Denied),
            ("denied entitlement",r with {PolicyStatus=Entitlement.Denied},turn,false,TurnStatus.Denied,ProviderHealth.Denied),
            ("live profile stays off",r with {ExecutionProfile="native."+family.ToString().ToLowerInvariant()},turn,false,TurnStatus.Denied,ProviderHealth.Denied),
            ("other fixture profile",r with {ExecutionProfile=family==NativeFamily.Claude?"fixture.codex":"fixture.claude"},turn,false,TurnStatus.Denied,ProviderHealth.Denied),
            ("paid fallback",r,turn,true,TurnStatus.Denied,ProviderHealth.Denied),
            ("tools even when advertised",r with {Capabilities=[Capability.ReadOnlyTools]},turn with {AllowedCapabilities=[Capability.ReadOnlyTools]},false,TurnStatus.Denied,ProviderHealth.Ready),
            ("unadvertised structured response",r with {Capabilities=[]},turn,false,TurnStatus.Denied,ProviderHealth.Ready),
            ("unassigned agent",r,turn with {AgentId=Guid.NewGuid()},false,TurnStatus.Denied,ProviderHealth.Ready),
            ("expired deadline",r,turn with {DeadlineUtc=DateTimeOffset.UnixEpoch},false,TurnStatus.TimedOut,ProviderHealth.Ready)})
        {
            var spy=new RecordingLauncher();
            IProviderAdapter adapter=new NativeAdapter(family,reg,spy,paid);
            var result=await adapter.InvokeAsync(request,default);
            Check(result.Status==expected && spy.Calls==(expected==TurnStatus.Success ? 1:0),family+" "+name+" launcher gate");
            var discovered=await adapter.DiscoverAsync(default);
            if (expected==TurnStatus.Success) Check(spy.Received!=null &&
                spy.Received.Capabilities.SequenceEqual(discovered.Capabilities),family+" "+name+" restricts capability grants to launcher");
            Check(await adapter.HealthAsync(default)==health && discovered.Enabled==(health==ProviderHealth.Ready) &&
                discovered.AgentId==reg.AgentId && discovered.ProviderId==reg.ProviderId && discovered.ModelId==reg.ModelId &&
                discovered.ExecutionProfile==reg.ExecutionProfile && discovered.PolicyStatus==reg.PolicyStatus &&
                discovered.Capabilities.SequenceEqual(reg.Capabilities.Where(c=>c==Capability.StructuredResponse)),family+" "+name+" effective discovery");
        }
        // The Windows composition root marks an enrolled native seat as pending client policy.
        // An eligible registration must still be reported disabled and unavailable.
        var native=r with {ExecutionProfile="native."+family.ToString().ToLowerInvariant()};
        var pending=new RecordingLauncher();
        var seat=NativeAdapter.ForUnverifiedWindowsSeat(family,native,pending,false,null);
        var listed=await seat.DiscoverAsync(default);
        Check(!listed.Enabled && await seat.HealthAsync(default)==ProviderHealth.Denied && listed.ExecutionProfile==native.ExecutionProfile,
            family+" pending client policy keeps an eligible native seat disabled in discovery and health");
        await seat.InvokeAsync(Request(native),default);
        Check(pending.Calls==1 && pending.Received==native,
            family+" pending client policy hands the original registration to the enrolled launcher");
        var ineligible=await NativeAdapter.ForUnverifiedWindowsSeat(family,native with {Enabled=false},pending,false,null).InvokeAsync(Request(native),default);
        Check(pending.Calls==1 && ineligible.Status==TurnStatus.Denied && ineligible.DiagnosticCode=="runtime.containment_unverified",
            family+" pending client policy reports an ineligible native seat as unverified containment");
        var refused=new RecordingLauncher();
        var resume=new NativeAdapter(family,r with {Capabilities=[Capability.NativeSessionResume]},refused);
        bool invalid=false;
        try { await resume.InvokeAsync(turn with {AllowedCapabilities=[Capability.NativeSessionResume]},default); }
        catch (ContractException e) when (e.Code==ErrorCode.InvalidInput) { invalid=true; }
        Check(invalid && refused.Calls==0,family+" native resume rejected before launch");
        var cancelled=await resume.InvokeAsync(turn with {AllowedCapabilities=[]},new CancellationToken(true));
        Check(cancelled.Status==TurnStatus.Cancelled && refused.Calls==0,family+" pre-cancelled turn");
    }

    // Real OS process, fixed test image and a deterministic clock for the adapter's deadline.
    sealed class FixtureClock : TimeProvider
    {
        readonly DateTimeOffset now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>now;
        internal Action? Expire;
        public override ITimer CreateTimer(TimerCallback callback,object? state,TimeSpan dueTime,TimeSpan period)
        {
            Expire=()=>callback(state);
            return TimeProvider.System.CreateTimer(callback,state,dueTime,period);
        }
    }

    sealed class FixtureLauncher(string scenario,CancellationTokenSource caller,FixtureClock clock) : ITurnLauncher
    {
        public int Calls { get; private set; }
        public Task<TurnResult> LaunchAsync(AgentRegistration registration,TurnRequest request,CancellationToken cancellation)
        {
            Calls++;
            var family=registration.ExecutionProfile=="fixture.claude" ? NativeFamily.Claude : NativeFamily.Codex;
            return Exercise(family,scenario,request,cancellation,()=>caller.Cancel(),()=>clock.Expire!());
        }
    }

    static async Task<TurnResult> Exercise(NativeFamily family,string scenario,TurnRequest request,CancellationToken cancellation,
        Action cancelCaller,Action expireDeadline)
    {
        string provider=family.ToString().ToLowerInvariant();
        string home=Directory.CreateTempSubdirectory("Poe-room-provider-").FullName;
        try
        {
            var exe=Environment.ProcessPath ?? throw new Exception("No fixture image");
            string work=Directory.CreateDirectory(Path.Combine(home,"turn")).FullName;
            var info=new ProcessStartInfo(exe) { WorkingDirectory=work,UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardInputEncoding=Utf8 };
            // Deliberate input to the fixture environment filter. It never reaches the child.
            info.Environment["POE_FIXTURE_SECRET"]=Canary;
            info.Environment["OPENAI_API_KEY"]=Canary;
            info.Environment["ANTHROPIC_API_KEY"]=Canary;
            foreach (var key in new[]{"ANTHROPIC_AUTH_TOKEN","ANTHROPIC_BASE_URL","AWS_SECRET_ACCESS_KEY","POE_UNLISTED_"+Guid.NewGuid().ToString("N")}) info.Environment[key]=Canary;
            var runtime = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
            NativeInvocation.SetFixtureEnvironment(info.Environment,home,runtime.Parent!.Parent!.Parent!.FullName);
            if (scenario=="leak-probe") info.Environment["POE_RANDOM_"+Guid.NewGuid().ToString("N")]=Canary;
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add(typeof(Program).Assembly.Location);
            foreach (var arg in new[]{"--fixture",provider,scenario}) info.ArgumentList.Add(arg);
            foreach (var arg in NativeInvocation.Arguments(family)) info.ArgumentList.Add(arg);
            using var process=Process.Start(info) ?? throw new Exception("Fixture did not start");
            using var safety=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(safety.Token,cancellation);
            using var onStop=stop.Token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) {} });
            try
            {
                // Fixture-only readiness byte, outside the simulated vendor protocol.
                byte[] ready=new byte[1];
                try { await process.StandardError.BaseStream.ReadExactlyAsync(ready,stop.Token); }
                catch (EndOfStreamException) when (scenario!="leak-probe") { throw new Exception(provider+" child environment allowlist and launch contract"); }
                if (ready[0] != 0x7e) throw new Exception(provider+" child allowlist and launch contract");
                async Task<int> Exit()
                {
                    await process.WaitForExitAsync(stop.Token);
                    return process.ExitCode;
                }
                var captured=NativeTranscript.CaptureAsync(family,process.StandardOutput.BaseStream,
                    process.StandardError.BaseStream,Exit(),stop.Token);
                await process.StandardInput.WriteAsync(new RoomPrompt(text => text.Contains(Canary,StringComparison.Ordinal)).Render(request));
                process.StandardInput.Close();
                if (scenario=="cancel") cancelCaller();
                if (scenario=="timeout") expireDeadline();
                try { return await captured; }
                catch (IOException) when (stop.IsCancellationRequested) { throw new OperationCanceledException(stop.Token); }
            }
            finally
            {
                if (!process.HasExited) process.Kill(true);
                using var reap=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(reap.Token);
            }
        }
        finally
        {
            // A just-terminated process can briefly retain its Windows working-directory handle.
            // Reaping above is mandatory; persistent locks and other I/O errors fail the fixture.
            var cleanup=Stopwatch.StartNew();
            while (true)
            {
                try { Directory.Delete(home,true); break; }
                catch (IOException error) when (OperatingSystem.IsWindows() &&
                    (error.HResult & 0xffff) is 32 or 33 && cleanup.Elapsed<TimeSpan.FromSeconds(5))
                { await Task.Delay(50); }
            }
        }
    }

}
