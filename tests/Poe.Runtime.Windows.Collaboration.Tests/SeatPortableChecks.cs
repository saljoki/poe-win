using System.Security.Cryptography;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

internal static class SeatPortableChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        var now=DateTimeOffset.UtcNow;
        string digest=new('a',64);
        const string sid="S-1-5-21-1111-2222-3333-1042";
        var seat=new WindowsSeat(NativeFamily.Codex,Guid.NewGuid(),Guid.NewGuid(),"test-model",sid,
            @"C:\Program Files\Seats\codex.exe",digest,now,new());
        seat.Validate(now);
        var script=seat with {Executable=@"C:\Program Files\Seats\node.exe",Script=@"C:\Program Files\Seats\entry.cjs",ScriptSha256=digest};
        script.Validate(now);
        foreach(var (caseName,bad) in new (string,WindowsSeat)[]{
            ("script hash missing",script with {ScriptSha256=null}),("script path missing",script with {Script=null}),
            ("unbound script",seat with {Script=script.Script,ScriptSha256=digest}),("shim script",script with {Script=@"C:\seat\entry.ps1"}),
            ("relative executable",seat with {Executable="codex.exe"}),("network executable",seat with {Executable=@"\\server\share\codex.exe"}),
            ("path traverses parent",seat with {Executable=@"C:\seat\..\codex.exe"}),("named stream",seat with {Executable=@"C:\seat:other\codex.exe"}),
            ("device path",seat with {Executable=@"C:\NUL\codex.exe"}),("trailing dot",seat with {Executable=@"C:\seat.\codex.exe"}),
            ("PowerShell shim",seat with {Executable=@"C:\tools\codex.ps1"}),("batch shim",seat with {Executable=@"C:\tools\codex.bat"}),
            ("cmd shim",seat with {Executable=@"C:\tools\codex.cmd"}),("malformed digest",seat with {ExecutableSha256=new string('z',64)}),
            ("well-known account",seat with {AccountSid="S-1-5-18"}),("built-in administrator",seat with {AccountSid="S-1-5-21-1-2-3-500"}),
            ("overflowing SID",seat with {AccountSid="S-1-5-21-1-2-3-9999999999"}),("missing consent",seat with {OperatorConsentUtc=default}),
            ("future consent",seat with {OperatorConsentUtc=now.AddDays(1)}),("no provider",seat with {ProviderId=Guid.Empty}),
            ("wrong family",seat with {Family=NativeFamily.Claude}),("zero processes",seat with {Limits=seat.Limits with {Processes=0}}),
            ("process maximum",seat with {Limits=seat.Limits with {Processes=33}}),
            ("per-process maximum",seat with {Limits=new(16,(2L<<30)+1,4L<<30)}),
            ("job maximum",seat with {Limits=new(16,1L<<30,(4L<<30)+1)}),("inconsistent limits",seat with {Limits=new(16,128,64)})
        })
        {
            try{bad.Validate(now);throw new InvalidDataException("Accepted "+caseName);}
            catch(ArgumentException){check(true,"refuses "+caseName);}
        }
        (seat with {Limits=new(32,2L<<30,4L<<30)}).Validate(now);
        check(seat.Limits==new SeatLimits(16,1L<<30,2L<<30),"default kernel bounds and exact allowed maximum");
        var evidence=new SeatAttestation(sid,false,false,true,seat.Executable,true,0x2308,16,1UL<<30,2UL<<30);
        check(evidence.Allows(seat),"suspended process reports exact enrolled token, image, job and configured limits");
        foreach(var (field,mismatch) in new (string,SeatAttestation)[] {
            ("missing SID",evidence with {AccountSid=null}),("other account",evidence with {AccountSid="S-1-5-18"}),
            ("elevated token",evidence with {Elevated=true}),("admin principal",evidence with {Administrator=true}),
            ("split administrator token",evidence with {UnsplitToken=false}),("different image",evidence with {ImagePath=script.Executable}),
            ("job assignment",evidence with {InJob=false}),("kill on close",evidence with {JobFlags=0x308}),
            ("breakaway",evidence with {JobFlags=0x2b08}),("silent breakaway",evidence with {JobFlags=0x3308}),
            ("process slots",evidence with {Processes=17}),("per-process limit",evidence with {ProcessBytes=(1UL<<30)+1}),
            ("whole-job limit",evidence with {JobBytes=(2UL<<30)+1})
        }) check(!mismatch.Allows(seat),"refuse before resume on "+field);
        var inputs=new[]{new byte[]{1,2,3},new byte[]{9,2,3}};
        var expected=Convert.ToHexString(SHA256.HashData(inputs[0]));
        check(WindowsSeat.MatchesDigest(new MemoryStream(inputs[0]),expected) &&
            !WindowsSeat.MatchesDigest(new MemoryStream(inputs[1]),expected),"pin checks actual bytes and refuses a one-byte replacement");
        // The frozen environment, per family. Decision 28 adds only documented, fixed values (providers.md).
        foreach(var family in new[]{NativeFamily.Claude,NativeFamily.Codex})
        {
            var env=SeatEnvironment.Build(family,"win","account","roaming","local","turnScratch");
            var frozen=new Dictionary<string,string>{["SystemRoot"]="win",["WINDIR"]="win",["USERPROFILE"]="account",["HOME"]="account",
                ["APPDATA"]="roaming",["LOCALAPPDATA"]="local",["TEMP"]="turnScratch",["TMP"]="turnScratch"};
            if(family==NativeFamily.Claude){frozen["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"]="1";frozen["CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL"]="1";}
            check(env.Count==frozen.Count && frozen.All(pair=>env.TryGetValue(pair.Key,out var value) && value==pair.Value) &&
                new[]{"ANTHROPIC_API_KEY","ANTHROPIC_AUTH_TOKEN","OPENAI_API_KEY","GITHUB_TOKEN","GH_TOKEN","NODE_OPTIONS","CODEX_HOME","PATH"}.All(k=>!env.ContainsKey(k)),
                family+" constructed environment is exactly the seat profile, scratch and the documented fixed values; tokens and inherited overrides are absent");
        }
        foreach(var family in new[]{NativeFamily.Claude,NativeFamily.Codex})
        {
            var current=seat with {Family=family,Executable=@"C:\Seats\"+(family==NativeFamily.Claude?"claude":"codex")+".exe"};
            var agent=new AgentRegistration(current.AgentId,current.ProviderId,current.ModelId,[Capability.StructuredResponse],
                "native."+current.FamilyName,true,Entitlement.Permitted);
            var request=new TurnRequest(Guid.NewGuid(),Guid.NewGuid(),agent.AgentId,1,TurnPurpose.InitialAssessment,
                RoomMode.Roundtable,"reviewer",new([],false,null),now.AddMinutes(2),[Capability.StructuredResponse]);
            var noStop=new TaskCompletionSource();
            int screened=0,started=0;
            var renderer=new RoomPrompt(_=>{screened++;return true;});
            Task<TurnResult> Run(string _,CancellationToken ct)
            {
                started++;
                return Task.FromResult(new TurnResult(TurnStatus.Success,"fixture",null,null,[]));
            }
            var expired=await SeatBroker.ExecuteTurnAsync(request with {DeadlineUtc=DateTimeOffset.UnixEpoch},renderer,Run,noStop.Task,default);
            check(expired.Status==TurnStatus.TimedOut && expired.DiagnosticCode=="runtime.deadline" && started==0 && screened==0,
                "expired broker request is never rendered or launched");
            var screenedResult=await SeatBroker.ExecuteTurnAsync(request,renderer,Run,noStop.Task,default);
            check(screenedResult.Status==TurnStatus.Denied && screenedResult.DiagnosticCode=="runtime.prompt_rejected" && started==0 && screened>0,
                "screened broker request returns a prelaunch refusal with no process");
            var launcher=WindowsTurnLauncher.ForEnrolledSeat(current);
            var enrolled=WindowsTurnLauncher.CreateEnrolledAdapter(current,agent);
            var discovered=await enrolled.DiscoverAsync(default);
            check(!discovered.Enabled && discovered.AgentId==agent.AgentId && discovered.ProviderId==agent.ProviderId &&
                discovered.ExecutionProfile==agent.ExecutionProfile && discovered.ModelId==current.ModelId &&
                discovered.PolicyStatus==Entitlement.Permitted && await enrolled.HealthAsync(default)==ProviderHealth.Denied,
                family+" enrolled native adapter is visible with its real profile and explicitly unavailable");
            var gated=await enrolled.InvokeAsync(request,default);
            check(gated.Status==TurnStatus.Denied && gated.DiagnosticCode=="runtime.client_policy_unverified" && gated.Answer==null,
                family+" valid enabled and permitted enrollment reaches the real client's policy refusal");
            var outsideAgent=Guid.NewGuid();
            foreach(var (name,offered,turn,paidFallback) in new[] {
                ("disabled registration",agent with {Enabled=false},request,false),
                ("unknown entitlement",agent with {PolicyStatus=Entitlement.Unknown},request,false),
                ("denied entitlement",agent with {PolicyStatus=Entitlement.Denied},request,false),
                ("paid fallback",agent,request,true),
                ("wrong native family",agent with {ExecutionProfile=family==NativeFamily.Claude?"native.codex":"native.claude"},request,false),
                ("fixture profile",agent with {ExecutionProfile="fixture."+current.FamilyName},request,false),
                ("wrong agent in enrollment",agent with {AgentId=outsideAgent},request with {AgentId=outsideAgent},false),
                ("wrong agent in turn",agent,request with {AgentId=Guid.NewGuid()},false),
                ("wrong provider",agent with {ProviderId=Guid.NewGuid()},request,false),
                ("wrong model",agent with {ModelId="different"},request,false),
                ("unapproved advertised capability",agent with {Capabilities=[Capability.StructuredResponse,Capability.ReadOnlyTools]},request,false)
            })
            {
                var blockedAdapter=WindowsTurnLauncher.CreateEnrolledAdapter(current,offered,paidFallback);
                var response=await blockedAdapter.InvokeAsync(turn,default);
                check(!(await blockedAdapter.DiscoverAsync(default)).Enabled && await blockedAdapter.HealthAsync(default)==ProviderHealth.Denied &&
                    response.Status==TurnStatus.Denied && response.DiagnosticCode=="runtime.containment_unverified",
                    family+" enrolled adapter refuses "+name+" before client policy");
            }
            check(current.Admits(agent,request,false) && !current.Admits(agent with {Enabled=false},request,false) &&
                !current.Admits(agent with {PolicyStatus=Entitlement.Denied},request,false) &&
                !current.Admits(agent with {ProviderId=Guid.NewGuid()},request,false) && !current.Admits(agent with {ModelId="other"},request,false) &&
                !current.Admits(agent with {ExecutionProfile="fixture."+current.FamilyName},request,false) &&
                !current.Admits(agent,request with {AgentId=Guid.NewGuid()},false) && !current.Admits(agent,request with {Mode=RoomMode.Debate},false) &&
                !current.Admits(agent with {Capabilities=[]},request,false),"seat binds identity, family, entitlement, role capability and room mode for "+family);
            var refused=await launcher.LaunchAsync(agent,request,default);
            check(refused.Status==TurnStatus.Denied && refused.DiagnosticCode=="runtime.client_policy_unverified",
                "pinned official "+family+" policy remains closed before any broker or client");
        }
    }
}
