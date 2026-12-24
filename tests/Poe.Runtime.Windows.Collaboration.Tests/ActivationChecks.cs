using System.Collections.Immutable;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Poe.Alpha.Onboarding;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

// Revision 2, PR 3b-1: decisions 14, 16 to 19 as far as they run without Windows.
internal static class ActivationChecks
{
    const string SeatSid="S-1-5-21-1111-2222-3333-1042", HostSid="S-1-5-21-1111-2222-3333-1050";
    static readonly string Version=new('a',64);
    static string Image=>@"C:\Program Files\PoeWin\"+Version+@"\PoeWin.exe";

    internal static async Task Run(Action<bool,string> check)
    {
        RiskChecks(check);
        OnboardingChecks(check);
        ActivationRefusals(check);
        PublicSurface(check);
        await ActivatedLaunch(check);
        await SeatSourceChecks(check);
        FolderRuleChecks(check);
        await OccupancyChecks(check);
        await PreflightChecks(check);
        await ConnectBoundChecks(check);
        RecordChecks(check);
    }

    internal static WindowsSeat Seat(NativeFamily family)=>new(family,Guid.NewGuid(),Guid.NewGuid(),"stand-in",SeatSid,
        @"C:\Program Files\Stand-in\"+(family==NativeFamily.Claude?"claude":"codex")+".exe",new string('b',64),
        DateTimeOffset.UtcNow.AddMinutes(-5),new());
    internal static SeatActivationSettings Settings(NativeFamily family)=>new("PoeRooms-Seat-"+(family==NativeFamily.Claude?"Claude":"Codex"),
        @"C:\Program Files\PoeWin\rooms-seat-"+(family==NativeFamily.Claude?"claude":"codex"),Image,HostSid);
    internal static string[] Risks(NativeFamily family)=>family==NativeFamily.Codex?[SeatRisks.CodexApplyPatchReads]:[];

    static void Refuses<T>(Action action,string name,Func<T,bool>? message=null) where T:Exception
    {
        try{action();}
        catch(T e) when(message==null || message(e)){Program.Require(true,name);return;}
        throw new InvalidDataException("Accepted: "+name);
    }

    static void RiskChecks(Action<bool,string> check)
    {
        check(SeatRisks.Required(NativeFamily.Claude).IsEmpty && SeatRisks.Required(NativeFamily.Codex).SequenceEqual(["codex.apply_patch_reads"]),
            "decision 17: Claude has no risk code and Codex has exactly codex.apply_patch_reads");
        SeatRisks.Check(NativeFamily.Claude,null);
        SeatRisks.Check(NativeFamily.Claude,[]);
        SeatRisks.Check(NativeFamily.Codex,["codex.apply_patch_reads"]);
        check(true,"decision 17: the complete family lists are accepted");
        Refuses<InvalidDataException>(()=>SeatRisks.Check(NativeFamily.Codex,null),"decision 17: missing Codex risk names codex.apply_patch_reads",
            e=>e.Message.Contains("codex.apply_patch_reads",StringComparison.Ordinal));
        Refuses<InvalidDataException>(()=>SeatRisks.Check(NativeFamily.Codex,[]),"decision 17: empty Codex risks are refused");
        Refuses<InvalidDataException>(()=>SeatRisks.Check(NativeFamily.Codex,["codex.apply_patch_reads","codex.other"]),
            "decision 17: an unknown code is refused by name",e=>e.Message.Contains("codex.other",StringComparison.Ordinal));
        Refuses<InvalidDataException>(()=>SeatRisks.Check(NativeFamily.Claude,["codex.apply_patch_reads"]),
            "decision 17: a code from another family is refused by name",e=>e.Message.Contains("codex.apply_patch_reads",StringComparison.Ordinal));
        Refuses<InvalidDataException>(()=>SeatRisks.Check(NativeFamily.Codex,["codex.apply_patch_reads","codex.apply_patch_reads"]),
            "decision 17: a repeated code is refused");
        Refuses<InvalidDataException>(()=>SeatRisks.Check(NativeFamily.Codex,["CODEX.APPLY_PATCH_READS"]),
            "decision 17: codes are matched exactly");
    }

    // #178: the onboarding preflight reads Seats without this assembly, and must accept and refuse what the host does.
    static void OnboardingChecks(Action<bool,string> check)
    {
        static bool Host(Action rule){try{rule();return true;}catch(Exception e) when(e is InvalidDataException or ArgumentException){return false;}}
        static bool Preflight(WindowsSeat seat,string?[]? risks,string? without=null)
        {
            var entry=new Dictionary<string,object?>{["Family"]=seat.FamilyName,["AgentId"]=seat.AgentId,["ProviderId"]=seat.ProviderId,["ModelId"]=seat.ModelId,
                ["AccountSid"]=seat.AccountSid,["Executable"]=seat.Executable,["ExecutableSha256"]=seat.ExecutableSha256,["ScriptSha256"]=seat.ScriptSha256,["OperatorConsentUtc"]="2026-12-04T10:00:00Z",["AcceptedRisks"]=risks};
            if(without!=null)entry.Remove(without);
            bool Valid(bool enabled)=>PilotConfigReport.Read(JsonSerializer.SerializeToUtf8Bytes(new {Enabled=enabled,Port=8741,ServerCertificate=new string('1',64),
                OperatorCertificate=new string('2',64),Seats=new[]{entry}}),DateTimeOffset.UtcNow).Valid;
            // A seat that is wrong is reported before Rooms is switched on.
            return Valid(true)==Valid(false)?Valid(true):throw new InvalidDataException("The onboarding preflight judges a seat differently while Rooms is switched off.");
        }
        var families=Enum.GetValues<NativeFamily>();
        string[] known=[..families.SelectMany(f=>SeatRisks.Required(f)).Distinct()];
        foreach(var family in families)
        {
            var seat=Seat(family);
            string[] required=[..SeatRisks.Required(family)];
            string?[]?[] lists=[null,[],[null],["codex.other"],known,[..known,..known],[..known,"codex.other"],[..known,null],[..known.Select(r=>r.ToUpperInvariant())],required];
            check(lists.All(risks=>Preflight(seat,risks)==Host(()=>SeatRisks.Check(family,risks!))) && Preflight(seat,required),
                family+": the onboarding preflight accepts and refuses the same AcceptedRisks as the host");
            (string Name,WindowsSeat Read)[] lost=[("AgentId",seat with {AgentId=default}),("ProviderId",seat with {ProviderId=default}),("ModelId",seat with {ModelId=null!}),
                ("AccountSid",seat with {AccountSid=null!}),("Executable",seat with {Executable=null!}),("ExecutableSha256",seat with {ExecutableSha256=null!}),
                ("OperatorConsentUtc",seat with {OperatorConsentUtc=default})];
            check(lost.All(l=>!Host(()=>SeatActivation.Create(l.Read,required,Settings(family))) && !Preflight(seat,required,l.Name)),
                family+": the onboarding preflight refuses a seat without a member that the host needs");
            string sha=new('b',64), folder=@"C:\Program Files\Stand-in\";
            WindowsSeat node=seat with {Executable=folder+"node.exe",Script=folder+"cli.js",ScriptSha256=sha};
            WindowsSeat[] good=[seat,node,node with {ScriptSha256=sha.ToUpperInvariant()},seat with {Executable=seat.Executable.ToUpperInvariant()},seat with {ExecutableSha256=sha.ToUpperInvariant()},
                seat with {ModelId=new('m',128)},seat with {AccountSid="S-1-5-21-1-2-3-1000"},seat with {AccountSid="S-1-5-21-4294967295-2-3-1001"}];
            WindowsSeat[] damaged=[seat with {AgentId=Guid.Empty},seat with {ProviderId=Guid.Empty},seat with {ModelId=" "},seat with {ModelId=new('m',129)},
                ..new[]{"S-1-5-32-544","S-1-5-21-1-2-3-999","S-1-5-21-1-2-1001","S-1-5-21-4294967296-2-3-1001","S-1-5-21-0-2-3-1001"," "+SeatSid,SeatSid+"\n"}.Select(s=>seat with {AccountSid=s}),
                ..new[]{"",sha[1..],sha+"b",new('g',64)}.SelectMany(h=>new[]{seat with {ExecutableSha256=h},node with {ScriptSha256=h}}),
                ..new[]{seat.FamilyName+".exe",@"\\server\share\"+seat.FamilyName+".exe","C:/clients/"+seat.FamilyName+".exe",folder+"other.exe",folder+"node.exe",folder+"x"+seat.FamilyName+".exe",
                    @"C:\"+new string('p',260)+@"\"+seat.FamilyName+".exe"}.Select(f=>seat with {Executable=f}),
                node with {ScriptSha256=null},node with {Executable=seat.Executable},seat with {ScriptSha256=sha}];
            check(good.All(s=>Preflight(s,required) && Host(()=>SeatActivation.Create(s,required,Settings(family)))) &&
                !damaged.Any(s=>Preflight(s,required) || Host(()=>SeatActivation.Create(s,required,Settings(family)))),
                family+": the onboarding preflight accepts and refuses the same values in a seat as the host");
        }
    }

    static void ActivationRefusals(Action<bool,string> check)
    {
        foreach(var family in Enum.GetValues<NativeFamily>())
        {
            var seat=Seat(family);
            var activation=SeatActivation.Create(seat,Risks(family),Settings(family));
            check(activation.Seat==seat && activation.AcceptedRisks.SequenceEqual(Risks(family)) && activation.Settings==Settings(family),
                family+": activation holds the consented seat, its accepted risks and the host settings");
            foreach(var (name,bad,risks,settings) in new (string,WindowsSeat,string[],SeatActivationSettings)[]{
                ("missing consent",seat with {OperatorConsentUtc=default},Risks(family),Settings(family)),
                ("future consent",seat with {OperatorConsentUtc=DateTimeOffset.UtcNow.AddHours(1)},Risks(family),Settings(family)),
                ("invalid seat record",seat with {Executable=@"C:\tools\shim.cmd"},Risks(family),Settings(family)),
                ("fixture executable",seat with {Executable=@"C:\tools\Poe.Rooms.SeatFixture.exe"},Risks(family),Settings(family)),
                ("other family's task",seat,Risks(family),Settings(family) with {TaskName=Settings(family==NativeFamily.Claude?NativeFamily.Codex:NativeFamily.Claude).TaskName}),
                ("overnight task",seat,Risks(family),Settings(family) with {TaskName="PoeWin-Author"}),
                ("uninstalled broker image",seat,Risks(family),Settings(family) with {BrokerImage=@"C:\Temp\PoeWin.exe"}),
                ("unversioned broker image",seat,Risks(family),Settings(family) with {BrokerImage=@"C:\Program Files\PoeWin\PoeWin.exe"}),
                ("other broker image",seat,Risks(family),Settings(family) with {BrokerImage=@"C:\Program Files\PoeWin\"+Version+@"\other.exe"}),
                ("uninstalled broker image with a matching relative ticket directory",seat,Risks(family),Settings(family) with {BrokerImage=@"C:\Temp\PoeWin.exe",
                    TicketDirectory=@"\rooms-seat-"+seat.FamilyName}),
                ("broker image through a parent step",seat,Risks(family),Settings(family) with {BrokerImage=@"C:\Program Files\PoeWin\..\PoeWin\"+Version+@"\PoeWin.exe",
                    TicketDirectory=@"C:\Program Files\PoeWin\..\PoeWin\rooms-seat-"+seat.FamilyName}),
                ("ticket directory outside the installation",seat,Risks(family),Settings(family) with {TicketDirectory=@"C:\Temp\rooms-seat-"+seat.FamilyName}),
                ("other family's ticket directory",seat,Risks(family),Settings(family) with {TicketDirectory=Settings(family==NativeFamily.Claude?NativeFamily.Codex:NativeFamily.Claude).TicketDirectory}),
                ("host equal to seat",seat,Risks(family),Settings(family) with {HostSid=SeatSid}),
                ("host not a local account",seat,Risks(family),Settings(family) with {HostSid="S-1-5-18"})})
                Refuses<ArgumentException>(()=>SeatActivation.Create(bad,risks,settings),family+": activation refuses "+name);
            if(family==NativeFamily.Codex)
                Refuses<InvalidDataException>(()=>SeatActivation.Create(seat,[],Settings(family)),"Codex: activation refuses a missing accepted risk");
            else
                Refuses<InvalidDataException>(()=>SeatActivation.Create(seat,[SeatRisks.CodexApplyPatchReads],Settings(family)),"Claude: activation refuses a foreign accepted risk");
        }
    }

    // Decision 14: list every public way to obtain a launcher or adapter from this assembly.
    static void PublicSurface(Action<bool,string> check)
    {
        var assembly=typeof(WindowsTurnLauncher).Assembly;
        var routes=assembly.GetExportedTypes()
            .SelectMany(t=>t.GetMethods(BindingFlags.Public|BindingFlags.Static|BindingFlags.Instance|BindingFlags.DeclaredOnly).Cast<MethodBase>()
                .Concat(t.GetConstructors(BindingFlags.Public|BindingFlags.Instance)))
            .Where(m=>(m is ConstructorInfo c ? c.DeclaringType! : ((MethodInfo)m).ReturnType) is var type &&
                (typeof(ITurnLauncher).IsAssignableFrom(type) || typeof(IProviderAdapter).IsAssignableFrom(type)))
            .Select(m=>m.DeclaringType!.Name+"."+m.Name+"("+string.Join(",",m.GetParameters().Select(p=>p.ParameterType.Name))+")")
            .Order(StringComparer.Ordinal).ToArray();
        check(routes.SequenceEqual(new[]{
            // #190: the attended seat, refused unless the owner's authorisation is current and this build's live switch is on.
            "AttendedSeats.Create(AttendedSeatOptions,ISeatUsageHold,AttendedApproval,Func`2,TimeProvider)",
            "NativeSeats.Activated(SeatActivation,ISeatUsageHold,TimeProvider)",
            "NativeSeats.Antigravity(AgentRegistration,AntigravityRoutineEnrollment,Func`2,ISeatUsageHold,TimeProvider)",
            "NativeSeats.Grok(AgentRegistration,GrokEnrollment,Func`2,ISeatUsageHold,TimeProvider)",
            "WindowsTurnLauncher..ctor(TimeProvider)",
            "WindowsTurnLauncher.CreateActivatedAdapter(SeatActivation,AgentRegistration,Boolean,TimeProvider)",
            "WindowsTurnLauncher.CreateEnrolledAdapter(WindowsSeat,AgentRegistration,Boolean,TimeProvider)",
            "WindowsTurnLauncher.ForActivatedSeat(SeatActivation,TimeProvider)",
            "WindowsTurnLauncher.ForEnrolledSeat(WindowsSeat,TimeProvider)"}.Order(StringComparer.Ordinal)),
            "decision 14 / A02 / #190: the public routes to a launcher are the refusing default, the enrolled seat, the activated seat, the native seats built from them and the attended seat only: "+string.Join("; ",routes));
        check(typeof(SeatActivation).GetConstructors(BindingFlags.Public|BindingFlags.Instance).Length==0 &&
            typeof(SeatActivation).GetMethods(BindingFlags.Public|BindingFlags.Static).Where(m=>m.ReturnType==typeof(SeatActivation)).Select(m=>m.Name).SequenceEqual(["Create"]),
            "decision 14: SeatActivation has no public constructor; Create is the only public way to obtain one");
        Refuses<ArgumentNullException>(()=>WindowsTurnLauncher.ForActivatedSeat(null!),"decision 14: an activated launcher needs an activation");
        Refuses<ArgumentNullException>(()=>WindowsTurnLauncher.CreateActivatedAdapter(null!,Registration(Seat(NativeFamily.Claude))),
            "decision 14: an activated adapter needs an activation");
    }

    internal static AgentRegistration Registration(WindowsSeat seat)=>new(seat.AgentId,seat.ProviderId,seat.ModelId,[Capability.StructuredResponse],
        "native."+seat.FamilyName,true,Entitlement.Permitted);
    internal static TurnRequest Turn(WindowsSeat seat)=>new(Guid.NewGuid(),Guid.NewGuid(),seat.AgentId,1,TurnPurpose.InitialAssessment,RoomMode.Roundtable,
        "reviewer",new([],false,null),DateTimeOffset.UtcNow.AddMinutes(2),[Capability.StructuredResponse]);

    static async Task ActivatedLaunch(Action<bool,string> check)
    {
        foreach(var family in Enum.GetValues<NativeFamily>())
        {
            var seat=Seat(family);
            var activation=SeatActivation.Create(seat,Risks(family),Settings(family));
            var registration=Registration(seat);
            var turn=Turn(seat);
            var enrolled=await WindowsTurnLauncher.ForEnrolledSeat(seat).LaunchAsync(registration,turn,default);
            check(enrolled.Status==TurnStatus.Denied && enrolled.DiagnosticCode=="runtime.client_policy_unverified",
                family+": decision 14, the enrolled seat alone still refuses with runtime.client_policy_unverified");
            int calls=0;
            var launcher=WindowsTurnLauncher.ForActivationCheck(activation,(_,_)=>{calls++;return Task.FromResult(new TurnResult(TurnStatus.Success,"stand-in",null,null,[]));});
            var result=await launcher.LaunchAsync(registration,turn,default);
            check(calls==1 && result.Status==TurnStatus.Success && result.Answer=="stand-in",family+": an activated seat dispatches an admitted turn to its broker once");
            foreach(var (name,offered,request) in new (string,AgentRegistration,TurnRequest)[]{
                ("fixture profile",registration with {ExecutionProfile="fixture."+seat.FamilyName},turn),
                ("synthetic profile",registration with {ExecutionProfile="fixture.synthetic"},turn),
                ("disabled registration",registration with {Enabled=false},turn),
                ("other agent",registration,turn with {AgentId=Guid.NewGuid()}),
                ("other provider",registration with {ProviderId=Guid.NewGuid()},turn),
                ("Debate mode",registration,turn with {Mode=RoomMode.Debate}),
                ("extra capability",registration with {Capabilities=[Capability.StructuredResponse,Capability.ReadOnlyTools]},turn)})
            {
                calls=0;
                var refused=await launcher.LaunchAsync(offered,request,default);
                check(calls==0 && refused.Status==TurnStatus.Denied && refused.DiagnosticCode=="runtime.containment_unverified",
                    family+": an activated seat refuses "+name+" before its broker");
            }
            var adapter=WindowsTurnLauncher.CreateActivatedAdapter(activation,registration);
            var discovered=await adapter.DiscoverAsync(default);
            check(discovered.Enabled && discovered.ExecutionProfile=="native."+seat.FamilyName && await adapter.HealthAsync(default)==ProviderHealth.Ready,
                family+": an activated adapter is available with its native profile");
            check(!(await WindowsTurnLauncher.CreateActivatedAdapter(activation,registration,paidFallback:true).DiscoverAsync(default)).Enabled,
                family+": an activated adapter stays unavailable with paid fallback");
            if(!OperatingSystem.IsWindows())
            {
                var portable=await adapter.InvokeAsync(turn,default);
                check(portable.Status==TurnStatus.Denied && portable.DiagnosticCode=="runtime.containment_unverified",
                    family+": an activated adapter refuses on a host that is not Windows");
            }
        }
    }

    sealed class Probe(Func<ManagedPolicySource,ManagedSourceState> answer) : IManagedPolicyProbe
    {
        internal List<ManagedPolicySource> Seen {get;}=[];
        public ManagedSourceState Observe(ManagedPolicySource source){Seen.Add(source);return answer(source);}
    }

    static async Task SeatSourceChecks(Action<bool,string> check)
    {
        var seatSources=ManagedPolicy.SeatSources;
        check(seatSources.First().Reason=="codex.system_config_parent" && seatSources.Last().Reason=="codex.home_env_file" &&
            seatSources.Skip(1).Take(ManagedPolicy.Sources.Length).SequenceEqual(ManagedPolicy.Sources) &&
            seatSources.First() is {Family:NativeFamily.Codex,Root:ManagedSourceRoot.ProgramDataGuard,Path:"OpenAI"} &&
            seatSources.Last() is {Family:NativeFamily.Codex,Root:ManagedSourceRoot.UserProfile,Path:@".codex\.env"} &&
            seatSources.Select(s=>s.Reason).Distinct().Count()==seatSources.Length,
            "decision 18: the seat rule is the 6a list with the OpenAI folder guard first and the Codex home .env last");
        foreach(var source in seatSources.Where(s=>s.Reason is "codex.system_config_parent" or "codex.home_env_file"))
            foreach(var state in new[]{ManagedSourceState.Present,ManagedSourceState.Unreadable})
            {
                ManagedPolicyFinding? seen=null;int started=0;
                var result=await ManagedPolicy.GuardAsync(NativeFamily.Codex,new Probe(s=>s==source?state:ManagedSourceState.Absent),f=>seen=f,
                    ()=>{started++;return Task.FromResult(new TurnResult(TurnStatus.Success,"x",null,null,[]));},seatSources);
                string wire=Encoding.UTF8.GetString(Wire.Encode(result));
                check(result.Status==TurnStatus.Denied && result.DiagnosticCode==ManagedPolicy.Diagnostic && started==0 &&
                    seen==new ManagedPolicyFinding(source,state) && !wire.Contains(source.Reason,StringComparison.Ordinal),
                    $"decision 18: {source.Reason} {state.ToString().ToLowerInvariant()} alone refuses the Codex turn before any process, with the public diagnostic only");
            }
        var claude=new Probe(s=>s.Reason.StartsWith("codex.",StringComparison.Ordinal)?ManagedSourceState.Present:ManagedSourceState.Absent);
        int claudeStarted=0;
        var claudeResult=await ManagedPolicy.GuardAsync(NativeFamily.Claude,claude,null,()=>{claudeStarted++;return Task.FromResult(new TurnResult(TurnStatus.Success,"x",null,null,[]));},seatSources);
        check(claudeResult.Status==TurnStatus.Success && claudeStarted==1 && claude.Seen.All(s=>s.Family==NativeFamily.Claude),
            "decision 18: the Claude seat skips the Codex sources and still starts");
        var clean=new Probe(_=>ManagedSourceState.Absent);
        int cleanStarted=0;
        var cleanResult=await ManagedPolicy.GuardAsync(NativeFamily.Codex,clean,null,()=>{cleanStarted++;return Task.FromResult(new TurnResult(TurnStatus.Success,"x",null,null,[]));},seatSources);
        check(cleanResult.Status==TurnStatus.Success && cleanStarted==1 && clean.Seen.SequenceEqual(seatSources.Where(s=>s.Family==NativeFamily.Codex)),
            "decision 18: a Codex seat with every source absent consults each once, guard first, then starts");

        var attended=ManagedPolicy.AttendedSources;
        string[] operatorFiles=[@".codex\cloud-config-bundle-cache.json",@".codex\AGENTS.md",@".codex\AGENTS.override.md"];
        check(attended.Take(seatSources.Length).SequenceEqual(seatSources) && attended.Skip(seatSources.Length).Select(s=>s.Path).SequenceEqual(operatorFiles) &&
            attended.Skip(seatSources.Length).All(s=>s is {Family:NativeFamily.Codex,Root:ManagedSourceRoot.UserProfile}) &&
            attended.Select(s=>s.Reason).Distinct().Count()==attended.Length,
            "#190: the attended rule is the seat's list and then the operator's Codex cloud policy and instruction files");
        check(attended.Where(s=>s.Family==NativeFamily.Codex).All(source=>new[]{ManagedSourceState.Present,ManagedSourceState.Unreadable}.All(state=>
                ManagedPolicy.InspectAttended(NativeFamily.Codex,new Probe(s=>s==source?state:ManagedSourceState.Absent))==new ManagedPolicyFinding(source,state))) &&
            ManagedPolicy.InspectAttended(NativeFamily.Codex,new Probe(_=>ManagedSourceState.Absent)) is null,
            "#190: each attended Codex source, present or unreadable, is found on its own, and none when all are absent");
        check(ManagedPolicy.InspectAttended(NativeFamily.Claude,new Probe(s=>s.Family==NativeFamily.Codex?ManagedSourceState.Present:ManagedSourceState.Absent)) is null,
            "#190: the operator's Codex files do not refuse an attended Claude turn");
    }

    static void FolderRuleChecks(Action<bool,string> check)
    {
        const string users="S-1-5-32-545", someone="S-1-5-21-1111-2222-3333-1099", creatorOwner="S-1-3-0", everyone="S-1-1-0";
        var good=new FolderEvidence(true,true,ProgramDataAccess.Administrators,true,[
            new(true,ProgramDataAccess.SystemSid,0x1F01FF,false),new(true,ProgramDataAccess.Administrators,0x1F01FF,false),new(true,users,0x1200A9,false)]);
        check(ProgramDataAccess.Safe(good),"decision 18: Administrators-owned plain folder with read-only Users is safe");
        check(ProgramDataAccess.Safe(good with {OwnerSid=ProgramDataAccess.SystemSid}) && ProgramDataAccess.Safe(good with {OwnerSid=ProgramDataAccess.TrustedInstaller}),
            "decision 18: SYSTEM or TrustedInstaller may own the folder");
        check(ProgramDataAccess.Safe(good with {Aces=[..good.Aces,new(false,users,-1,false)]}),"decision 18: a deny entry does not make the folder unsafe");
        foreach(var (name,evidence) in new (string,FolderEvidence)[]{
            ("missing folder",good with {Exists=false}),("file or link",good with {PlainDirectory=false}),
            ("user owner",good with {OwnerSid=someone}),("CREATOR OWNER owner",good with {OwnerSid=creatorOwner}),("unknown owner",good with {OwnerSid=null}),
            ("null DACL",good with {DaclPresent=false,Aces=[]}),
            ("unknown entry type",good with {Aces=[..good.Aces,new(true,"",-1,false)]}),
            ("inherit-only write for CREATOR OWNER",good with {Aces=[..good.Aces,new(true,creatorOwner,0x1F01FF,true)]}),
            ("inherit-only write for Users",good with {Aces=[..good.Aces,new(true,users,0x2,true)]})})
            check(!ProgramDataAccess.Safe(evidence),"decision 18: refuses "+name);
        foreach(var (bit,label) in new[]{(0x2,"create file"),(0x4,"create folder"),(0x10,"write extended attributes"),(0x40,"delete child"),
            (0x100,"write attributes"),(0x10000,"delete"),(0x40000,"change permissions"),(0x80000,"take ownership"),
            (0x02000000,"maximum allowed"),(0x10000000,"generic all"),(0x40000000,"generic write")})
            foreach(var sid in new[]{users,everyone,someone})
                check(!ProgramDataAccess.Safe(good with {Aces=[..good.Aces,new(true,sid,0x1200A9|bit,false)]}),
                    $"decision 18: refuses {label} for {sid}");
    }

    sealed class Processes(params IReadOnlyList<SeatProcess>[] answers) : ISeatProcessProbe
    {
        int call;
        internal int Calls=>call;
        public IReadOnlyList<SeatProcess> List()=>answers[Math.Min(call++,answers.Length-1)];
    }
    sealed class Broken : ISeatProcessProbe { public IReadOnlyList<SeatProcess> List()=>throw new System.ComponentModel.Win32Exception(5); }

    static async Task OccupancyChecks(Action<bool,string> check)
    {
        const uint self=4000;
        string other="S-1-5-21-1111-2222-3333-1043";
        SeatProcess Self=new(self,600,"PoeWin.exe",SeatSid), Console=new(4010,self,"conhost.exe",SeatSid),
            Leftover=new(5000,999,"codex.exe",SeatSid), Stale=new(5001,4321,"conhost.exe",SeatSid),
            Foreign=new(6000,1,"explorer.exe",other), Kernel=new(4,0,"System",null);
        check(SeatOccupancy.Others([Self,Console,Foreign,Kernel],self,SeatSid).Count==0,
            "decision 19: the worker and its own console host alone, with other accounts' processes, leave the seat idle");
        check(SeatOccupancy.Others([Self,Console,Leftover],self,SeatSid).SequenceEqual([Leftover]),"decision 19: a leftover client in the seat is busy");
        check(SeatOccupancy.Others([Self,Stale],self,SeatSid).SequenceEqual([Stale]),"decision 19: a console host of another process is busy");
        check(SeatOccupancy.Others([Self,Console with {Name="cmd.exe"}],self,SeatSid).Count==1,"decision 19: a child of the worker that is not its console host is busy");
        check(SeatOccupancy.Others([Self,Leftover with {Sid=SeatSid.ToLowerInvariant()}],self,SeatSid).Count==1,"decision 19: SIDs compare without case");
        var busy=new List<IReadOnlyList<SeatProcess>>();
        var refused=await SeatOccupancy.CheckAsync(new Processes([Self,Leftover]),self,SeatSid,TimeSpan.FromMilliseconds(300),busy.Add,default);
        check(refused is {Status:TurnStatus.Denied,DiagnosticCode:"runtime.seat_busy",Answer:null} && busy.Single().SequenceEqual([Leftover]),
            "decision 19: a process that stays in the seat refuses with runtime.seat_busy and reports it");
        var settling=new Processes([Self,Stale],[Self,Console]);
        check(await SeatOccupancy.CheckAsync(settling,self,SeatSid,TimeSpan.FromSeconds(3),null,default)==null && settling.Calls==2,
            "decision 19: a process that exits within the settling period does not refuse");
        var unreadable=await SeatOccupancy.CheckAsync(new Broken(),self,SeatSid,TimeSpan.FromSeconds(3),null,default);
        check(unreadable is {Status:TurnStatus.Denied,DiagnosticCode:"runtime.seat_busy"},"decision 19: a process list that cannot be read refuses");
        check(await SeatOccupancy.CheckAsync(new Processes([Self,Console]),self,SeatSid,TimeSpan.Zero,null,default)==null,
            "decision 19: an idle seat passes");
    }

    // B3: the seat-busy check runs first, the policy checks next, and the client is created right after them.
    static async Task PreflightChecks(Action<bool,string> check)
    {
        var order=new List<string>();
        var probe=new Probe(s=>{order.Add("policy");return ManagedSourceState.Absent;});
        Task<TurnResult?> Idle(){order.Add("busy");return Task.FromResult<TurnResult?>(null);}
        Task<TurnResult> Start(){order.Add("start");return Task.FromResult(new TurnResult(TurnStatus.Success,"x",null,null,[]));}
        var result=await SeatPreflight.RunAsync(Idle,NativeFamily.Codex,probe,null,Start);
        int policies=ManagedPolicy.SeatSources.Count(s=>s.Family==NativeFamily.Codex);
        check(result.Status==TurnStatus.Success && order.SequenceEqual(["busy",..Enumerable.Repeat("policy",policies),"start"]),
            "B3: the seat-busy check runs before the policy checks, and the client starts right after them");
        order.Clear();
        var busy=await SeatPreflight.RunAsync(()=>{order.Add("busy");return Task.FromResult<TurnResult?>(WindowsTurnLauncher.Stop(TurnStatus.Denied,SeatOccupancy.Diagnostic));},
            NativeFamily.Codex,probe,null,Start);
        check(busy is {Status:TurnStatus.Denied,DiagnosticCode:"runtime.seat_busy"} && order.SequenceEqual(["busy"]),
            "B3: a busy seat refuses with runtime.seat_busy before any policy source is read");
        order.Clear();
        var env=ManagedPolicy.SeatSources.Single(s=>s.Reason=="codex.home_env_file");
        var refused=await SeatPreflight.RunAsync(Idle,NativeFamily.Codex,new Probe(s=>{order.Add("policy");return s==env?ManagedSourceState.Present:ManagedSourceState.Absent;}),null,Start);
        check(refused is {Status:TurnStatus.Denied,DiagnosticCode:"runtime.client_policy_unverified"} && order.First()=="busy" && !order.Contains("start"),
            "B3: an idle seat with a .env in the Codex home still refuses with runtime.client_policy_unverified");
    }

    // A stream whose reads wait until they are cancelled, like a worker that connected and stays silent.
    sealed class Silent : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> bytes,CancellationToken cancel=default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan,cancel);
            return 0;
        }
    }

    // B2: activation, connection and the ready byte share the connect bound.
    static async Task ConnectBoundChecks(Action<bool,string> check)
    {
        static Task Done(CancellationToken _)=>Task.CompletedTask;
        bool bounded=false;
        try{await SeatBroker.ConnectAsync(Done,Done,new Silent(),TimeSpan.FromMilliseconds(300),default).WaitAsync(TimeSpan.FromSeconds(10));}
        catch(OperationCanceledException){bounded=true;}
        catch(TimeoutException){}
        check(bounded,"B2: a worker that connects and never sends its ready byte is cut off by the connect bound, not the turn's deadline");
        using var caller=new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        bool own=false;
        try{await SeatBroker.ConnectAsync(Done,Done,new Silent(),TimeSpan.FromSeconds(60),caller.Token).WaitAsync(TimeSpan.FromSeconds(10));}
        catch(OperationCanceledException) when(caller.IsCancellationRequested){own=true;}
        check(own,"B2: the caller's own cancellation while waiting for the ready byte stays the caller's");
        check(await SeatBroker.ConnectAsync(Done,Done,new MemoryStream([1]),TimeSpan.FromSeconds(5),default) &&
            !await SeatBroker.ConnectAsync(Done,Done,new MemoryStream([2]),TimeSpan.FromSeconds(5),default),
            "B2: only the ready byte 1 is accepted");
        bool closed=false;
        try{await SeatBroker.ConnectAsync(Done,Done,new MemoryStream(),TimeSpan.FromSeconds(5),default);}
        catch(EndOfStreamException){closed=true;}
        check(closed,"B2: a worker that closes before its ready byte is refused");
    }

    static void RecordChecks(Action<bool,string> check)
    {
        string Record(string extra="")=>$$"""{"Family":"codex","AgentId":"{{Guid.NewGuid()}}","ProviderId":"{{Guid.NewGuid()}}","ModelId":"m","AccountSid":"{{SeatSid}}","HostSid":"{{HostSid}}","Executable":"C:\\Seat\\codex.exe","ExecutableSha256":"{{new string('b',64)}}","Script":null,"ScriptSha256":null,"Image":"{{Image.Replace(@"\",@"\\")}}","EnrolledUtc":"2026-12-01T00:00:00Z"{{extra}}}""";
        var record=SeatEnrollment.Parse(Encoding.UTF8.GetBytes(Record()));
        check(record.NativeFamily==NativeFamily.Codex && record.Seat().OperatorConsentUtc==record.EnrolledUtc && record.Image==Image,
            "enrolment record parses and gives the worker its seat");
        Refuses<InvalidDataException>(()=>SeatEnrollment.Parse(Encoding.UTF8.GetBytes(Record(",\"Extra\":1"))),"enrolment record refuses an unknown member");
        Refuses<InvalidDataException>(()=>SeatEnrollment.Parse(Encoding.UTF8.GetBytes(Record().Replace("\"codex\"","\"gemini\""))),"enrolment record refuses an unknown family");
        byte[] Padded(string json,int length)=>Encoding.UTF8.GetBytes(json+new string(' ',length-Encoding.UTF8.GetByteCount(json)));
        check(SeatEnrollment.Parse(Padded(Record(),SeatEnrollment.MaxBytes)).Family=="codex","enrolment record of exactly 4096 bytes parses");
        Refuses<InvalidDataException>(()=>SeatEnrollment.Parse(Padded(Record(),SeatEnrollment.MaxBytes+1)),"enrolment record refuses a valid record padded past 4096 bytes",
            e=>e.Message.Contains("4096",StringComparison.Ordinal));
        var now=DateTimeOffset.UtcNow;
        string pipe="PoeRooms."+Guid.NewGuid().ToString("N");
        check(SeatTicket.Parse(new SeatTicket(pipe,now.AddMinutes(12)).Encode(),now).Pipe==pipe,"ticket round-trips its pipe name");
        string ticketJson=Encoding.UTF8.GetString(new SeatTicket(pipe,now.AddMinutes(12)).Encode());
        check(SeatTicket.Parse(Padded(ticketJson,SeatTicket.MaxBytes),now).Pipe==pipe,"ticket of exactly 512 bytes parses");
        Refuses<InvalidDataException>(()=>SeatTicket.Parse(Padded(ticketJson,SeatTicket.MaxBytes+1),now),"worker refuses a valid ticket padded past 512 bytes",
            e=>e.Message.Contains("too large",StringComparison.Ordinal));
        foreach(var (name,ticket) in new[]{("expired ticket",new SeatTicket(pipe,now.AddSeconds(-1))),("far-future ticket",new SeatTicket(pipe,now.AddHours(1))),
            ("overnight pipe name",new SeatTicket("PoeWin."+Guid.NewGuid().ToString("N"),now.AddMinutes(5))),("pipe path",new SeatTicket(@"..\PoeRooms.x",now.AddMinutes(5)))})
            Refuses<InvalidDataException>(()=>SeatTicket.Parse(ticket.Encode(),now),"worker refuses "+name);
    }
}
