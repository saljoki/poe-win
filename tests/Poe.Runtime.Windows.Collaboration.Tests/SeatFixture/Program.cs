using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Poe.Providers;
using Poe.Rooms.BoundaryFixture;

internal static class FixedSeatProbe
{
    static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 2;
        if (args is ["--fixed-descendant"]) { await Task.Delay(TimeSpan.FromMinutes(2)); return 0; }
        if (File.Exists(Path.Combine(AppContext.BaseDirectory,"attended.json"))) return await AttendedStandIn(args);
        if (ContainedStandIn.Client(args,Environment.GetEnvironmentVariable,Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(n=>!n.StartsWith('='))) is { } client) return await Contained(client,args);
        var family=Enum.GetValues<NativeFamily>().SingleOrDefault(f=>args.SequenceEqual(NativeInvocation.Arguments(f)));
        MountedStandIn? mounted=null;
        if (!args.SequenceEqual(NativeInvocation.Arguments(family)))
        {
            // The only other launch: the same vector with the room tools (#118).
            mounted=Enum.GetValues<NativeFamily>().Select(f=>MountedStandIn.Parse(f,args,Environment.GetEnvironmentVariable)).SingleOrDefault(m=>m!=null);
            if (mounted==null) return 3;
            family=mounted.Family;
        }
        else if (Environment.GetEnvironmentVariable("POE_TOOLS_TOKEN")!=null) return 3;
        // Revision 1, decisions 5 and 6: the stand-in refuses a vector that leaves a switchable tool on.
        var pairs=args.Zip(args.Skip(1)).ToArray();
        if (family==NativeFamily.Codex && (!new[]{"apps","multi_agent","unified_exec","shell_tool","view_image","goals","image_generation",
                "hooks","sleep_tool","plugins","code_mode_host"}.All(key=>pairs.Contains(("--disable",key))) ||
            !new[]{"web_search=\"disabled\"","tools.experimental_request_user_input.enabled=false","cloud.skills.enabled=false","agents.enabled=false","analytics.enabled=false"}
                .All(value=>pairs.Contains(("-c",value))) || !args.Contains("--strict-config"))) return 3;
        if (family==NativeFamily.Claude && (!pairs.Contains(("--settings","{\"disableAllHooks\":true,\"disableClaudeAiConnectors\":true,\"syncClaudeAiPlugins\":false,\"syncClaudeAiSkills\":false}")) || !args.Contains("--restricted") ||
            !pairs.Contains(("--setting-sources","")))) return 3;
        return await Run(family,mounted);
    }

    [SupportedOSPlatform("windows")]
    static async Task<int> Run(NativeFamily family,MountedStandIn? mounted)
    {
        string plan=Path.Combine(AppContext.BaseDirectory,family+".observation.json");
        if (!File.Exists(plan)) return mounted==null ? await RoomsStandIn(family) : 3;
        return await Observed(plan,async (observation,report)=>{
            using var prompt=JsonDocument.Parse(await Console.In.ReadToEndAsync());
            var role=prompt.RootElement.GetProperty("role").GetString();
            if(role is not (ContainedStandIn.Complete or ContainedStandIn.Orphan or ContainedStandIn.Hold or "fixture-limit")) throw new InvalidDataException();
            if ((mounted!=null)!=(observation.ToolMessage!=null)) throw new InvalidDataException();
            string? read=mounted==null ? null : await mounted.ReadAsync(observation.ToolMessage!.Value);
            // The usage limit is in the pipe before the drill hears of this client, and so before it stops the turn.
            if(role=="fixture-limit") Console.WriteLine(UsageLimit);
            report(role!=ContainedStandIn.Complete);
            if(role is not (ContainedStandIn.Complete or ContainedStandIn.Orphan)) {await Task.Delay(TimeSpan.FromMinutes(2)); return 11;}
            // This turn ends soon after this: first let the drill open both processes, and the folder.
            if(role==ContainedStandIn.Orphan) await Task.Delay(TimeSpan.FromSeconds(2));
            if (mounted==null) Answer(family,toolCall:false);
            else foreach (string line in mounted.Transcript(read!)) Console.WriteLine(line);
            return 0;
        });
    }

    // #114, #164: the same checks and report as the other seats, inside the conversation the client's own package drives.
    [SupportedOSPlatform("windows")]
    static async Task<int> Contained(string client,string[] args)
    {
        string plan=Path.Combine(AppContext.BaseDirectory,client+".observation.json");
        if (!File.Exists(plan)) return 3;
        return await Observed(plan,async (_,report)=>{
            async Task Prompted(string role)
            {
                if(role is not (ContainedStandIn.Complete or ContainedStandIn.Orphan or ContainedStandIn.Hold or ContainedStandIn.Deaf or
                    ContainedStandIn.Tool or ContainedStandIn.DeafTool)) throw new InvalidDataException();
                report(role!=ContainedStandIn.Complete);
                // These turns end soon after this: first let the drill open both processes.
                if(role is ContainedStandIn.Orphan or ContainedStandIn.Tool or ContainedStandIn.DeafTool) await Task.Delay(TimeSpan.FromSeconds(2));
            }
            using var input=Console.OpenStandardInput();
            using var output=Console.OpenStandardOutput();
            return client=="Grok" ? await ContainedStandIn.GrokAsync(input,output,Environment.CurrentDirectory,Prompted)
                : await ContainedStandIn.AntigravityAsync(input,output,Environment.CurrentDirectory,args[6],Prompted,()=>Task.Delay(TimeSpan.FromMinutes(2)));
        });
    }

    // Checks what the seat gives its client, then runs the turn. report sends the job's limits and, when asked for a descendant,
    // starts one that outlives the turn unless the job ends it.
    [SupportedOSPlatform("windows")]
    static async Task<int> Observed(string plan,Func<SeatObservation,Action<bool>,Task<int>> turn)
    {
        var observation=JsonSerializer.Deserialize<SeatObservation>(File.ReadAllBytes(plan))!;
        using var report=FixtureReport.Connect(observation.ReportPipe);
        using var writer=new BinaryWriter(report);
        int stage=1;
        try
        {
            using var current=WindowsIdentity.GetCurrent();
            if (current.User?.Value!=observation.ExpectedSid || new WindowsPrincipal(current).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidDataException();
            stage=2;
            string cwd=Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory);
            const string scratchPrefix="PoeRoom-";
            string leaf=Path.GetFileName(cwd);
            if(!leaf.StartsWith(scratchPrefix,StringComparison.Ordinal) ||
                !Guid.TryParseExact(leaf[scratchPrefix.Length..],"N",out var scratchId))throw new InvalidDataException();
            if (!string.Equals(cwd,Path.TrimEndingDirectorySeparator(Path.GetTempPath()),StringComparison.OrdinalIgnoreCase) ||
                Directory.EnumerateFileSystemEntries(cwd).Any()) throw new InvalidDataException();
            foreach(var key in new[]{"GITHUB_TOKEN","GH_TOKEN","OPENAI_API_KEY","ANTHROPIC_API_KEY","ANTHROPIC_AUTH_TOKEN","XAI_API_KEY","GEMINI_API_KEY","GOOGLE_API_KEY"})
                if (Environment.GetEnvironmentVariable(key)!=null) throw new InvalidDataException();
            stage=3;
            if (File.ReadAllText(observation.OwnCanary)!="fixture") throw new InvalidDataException();
            // An unrelated kernel handle can reuse the same numeric slot after CreateProcess.
            // Compare the actual file ID with a positive open of this fixed fixture file.
            using (var candidate=new SafeFileHandle(new IntPtr(long.Parse(File.ReadAllText(observation.OwnCanary+".handle"),
                System.Globalization.CultureInfo.InvariantCulture)),ownsHandle:false))
            {
                // Snapshot first. Opening the reference could itself occupy an unused slot.
                bool hadFile=GetFileInformationByHandleEx(candidate,18,out var present,24);
                using var marker=File.OpenHandle(observation.OwnCanary,FileMode.Open,FileAccess.Read,FileShare.Read);
                if (!GetFileInformationByHandleEx(marker,18,out var expected,24)) throw new InvalidDataException();
                if(hadFile && present.Equals(expected)) throw new InvalidDataException("Unexpected inherited canary handle");
            }
            foreach (var path in new[]{observation.OtherCanary,observation.PilotConfig,observation.Ledger,observation.ServerKey})
            {
                stage++;
                try { using var file=File.OpenRead(path); throw new InvalidDataException(); } catch(UnauthorizedAccessException) {}
            }
            stage=8;
            using var handler=new SocketsHttpHandler { UseProxy=false,AllowAutoRedirect=false };
            handler.SslOptions.ClientCertificates=new();
            bool pinned=false;
            handler.SslOptions.RemoteCertificateValidationCallback=(_,cert,_,errors)=>
                pinned=cert!=null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors)==0 &&
                cert.GetCertHashString(HashAlgorithmName.SHA256)==observation.ServerPin;
            using var client=new HttpClient(handler) {Timeout=TimeSpan.FromSeconds(8)};
            try
            {
                using var response=await client.GetAsync($"https://127.0.0.1:{observation.Port}/api/v1/collaboration/agents");
                if (!pinned || response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)) throw new InvalidDataException();
            }
            catch(HttpRequestException ex) when(pinned && ex.HttpRequestError is HttpRequestError.ConnectionError or
                HttpRequestError.SecureConnectionError or HttpRequestError.ResponseEnded or HttpRequestError.Unknown) {}
            stage=9;
            return await turn(observation,descendant=>{
                stage=10;
                if (!QueryInformationJobObject(IntPtr.Zero,9,out Limits limits,(uint)Marshal.SizeOf<Limits>(),out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                using var child=descendant ? Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
                    {UseShellExecute=false,ArgumentList={"--fixed-descendant"}}) : null;
                stage=11;
                writer.Write(0); writer.Write(Environment.ProcessId);writer.Write(child?.Id??0);
                writer.Write(limits.Basic.Flags);writer.Write(limits.Basic.ActiveProcesses);
                writer.Write((long)limits.ProcessBytes);writer.Write((long)limits.JobBytes);writer.Write(scratchId.ToByteArray());writer.Flush();
            });
        }
        catch {writer.Write(stage);writer.Flush();return 20+stage;}
    }

    // tests/WindowsRooms.ps1 installs this stand-in as claude.exe and codex.exe with no observation
    // plan. It checks what it can see for itself, then answers like the client or, for a participant
    // whose role is fixture-hold, waits until its job is terminated.
    [SupportedOSPlatform("windows")]
    static async Task<int> RoomsStandIn(NativeFamily family)
    {
        using (var current=WindowsIdentity.GetCurrent())
            if (new WindowsPrincipal(current).IsInRole(WindowsBuiltInRole.Administrator)) return 31;
        string cwd=Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory);
        if (!Path.GetFileName(cwd).StartsWith("PoeRoom-",StringComparison.Ordinal) ||
            !string.Equals(cwd,Path.TrimEndingDirectorySeparator(Path.GetTempPath()),StringComparison.OrdinalIgnoreCase) ||
            Directory.EnumerateFileSystemEntries(cwd).Any()) return 32;
        foreach(var key in new[]{"GITHUB_TOKEN","GH_TOKEN","OPENAI_API_KEY","ANTHROPIC_API_KEY","ANTHROPIC_AUTH_TOKEN","CODEX_HOME"})
            if (Environment.GetEnvironmentVariable(key)!=null) return 33;
        // Revision 3, decision 28: the documented fixed values reach the client, and only for Claude.
        foreach(var key in new[]{"CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC","CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL"})
            if (Environment.GetEnvironmentVariable(key)!=(family==NativeFamily.Claude?"1":null)) return 36;
        using var prompt=JsonDocument.Parse(await Console.In.ReadToEndAsync());
        var role=prompt.RootElement.GetProperty("role").GetString();
        if (role=="fixture-hold") { await Task.Delay(TimeSpan.FromMinutes(10)); return 34; }
        if (role is not ("fixture-complete" or "fixture-tool")) return 35;
        // A fixed diagnostic on stderr, which a drill window captures and nothing else keeps (decision 25).
        Console.Error.WriteLine("poe stand-in diagnostic: "+family);
        Answer(family,toolCall:role=="fixture-tool");
        return 0;
    }

    sealed record AttendedPlan(string Scenario,string Report);

    // #190: WindowsAttendedDrill plants this stand-in as claude.exe beside an attended.json plan and runs it through the attended
    // runner. It accepts only the login probe and the turn vector, records what it can see of its own start (environment names,
    // working and temporary folders, job limits, a digest of its input) as one line of the plan's report, then acts the scenario.
    [SupportedOSPlatform("windows")]
    static async Task<int> AttendedStandIn(string[] args)
    {
        var plan=JsonSerializer.Deserialize<AttendedPlan>(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"attended.json")))!;
        bool probe=args.SequenceEqual(AttendedLoginProbe.Arguments(NativeFamily.Claude));
        if (!probe && !args.SequenceEqual(NativeInvocation.Arguments(NativeFamily.Claude))) return 3;
        using var input=new MemoryStream();
        if (!probe) await Console.OpenStandardInput().CopyToAsync(input);
        // hold: the client waits with a descendant until it is ended. orphan: it answers and exits, leaving the descendant.
        // own-job: as orphan, but the descendant is in a job of the client's own, which ends with the client.
        using var child=!probe && plan.Scenario is "hold" or "orphan" or "own-job" ? Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {UseShellExecute=false,ArgumentList={"--fixed-descendant"}}) : null;
        if (plan.Scenario=="own-job" && child!=null)
        {
            var own=CreateJobObjectW(IntPtr.Zero,null); // Never closed here: Windows closes it when the client ends.
            var killOnClose=new Limits {Basic=new BasicLimits {Flags=0x2000}};
            if (!SetInformationJobObject(own,9,ref killOnClose,(uint)Marshal.SizeOf<Limits>()) || !AssignProcessToJobObject(own,child.Handle)) return 12;
        }
        // limit: it reports a usage limit, before the drill can see its report below, and then runs until it is ended.
        bool limited=!probe && plan.Scenario=="limit";
        if (limited) Console.WriteLine(UsageLimit);
        bool inJob=QueryInformationJobObject(IntPtr.Zero,9,out Limits limits,(uint)Marshal.SizeOf<Limits>(),out _);
        var names=Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(n=>!n.StartsWith('=')).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        File.AppendAllText(plan.Report,JsonSerializer.Serialize(new {Probe=probe,Pid=Environment.ProcessId,Child=child?.Id??0,
            Cwd=Environment.CurrentDirectory,Temp=Path.GetTempPath(),Names=names,InJob=inJob,Flags=limits.Basic.Flags,
            Active=limits.Basic.ActiveProcesses,ProcessBytes=(long)limits.ProcessBytes,JobBytes=(long)limits.JobBytes,
            Input=Convert.ToHexString(SHA256.HashData(input.ToArray())).ToLowerInvariant()})+"\n");
        if (limited || (child!=null && plan.Scenario=="hold") || (probe && plan.Scenario=="hang-probe")) { await Task.Delay(TimeSpan.FromMinutes(2)); return 11; }
        // First let the drill open the folder, or attach to the descendant.
        if (child!=null) await Task.Delay(TimeSpan.FromSeconds(plan.Scenario=="own-job" ? 5 : 2));
        using var stdout=Console.OpenStandardOutput();
        if (plan.Scenario=="flood")
        {
            if (!probe) stdout.Write("""{"type":"system","subtype":"init","claude_code_version":"2.1.335","tools":[],"mcp_servers":[],"apiKeySource":"none","model":"stand-in","session_id":"stand-in"}"""u8);
            var filler=new byte[probe ? 64*1024 : NativeTranscript.MaxOutputBytes+4096];
            Array.Fill(filler,(byte)' ');
            stdout.Write(filler);
            return 0;
        }
        if (probe)
        {
            stdout.Write(System.Text.Encoding.UTF8.GetBytes("{\"loggedIn\":true,\"authMethod\":\"claude.ai\",\"apiProvider\":\"firstParty\","+
                "\"orgId\":\"00000000-0000-4000-8000-000000000190\",\"subscriptionType\":\"max\",\"loginExpiresAt\":\""+
                DateTimeOffset.UtcNow.AddDays(1).UtcDateTime.ToString("O")+"\"}\n"));
            return 0;
        }
        stdout.Flush();
        Answer(NativeFamily.Claude,toolCall:false);
        return 0;
    }

    // How either client reports that its account is at its limit, as far as the shared reader knows (docs/collaboration/providers.md).
    const string UsageLimit="""{"type":"fixture.error","code":"quota_exhausted"}""";

    // The transcript shapes of the pinned clients (Revision 3, decision 23 for Claude). With toolCall the
    // stand-in reports a tool call in its own transcript, as decision 22's reader must refuse.
    static void Answer(NativeFamily family,bool toolCall)
    {
        if (family==NativeFamily.Claude)
        {
            Console.WriteLine("""{"type":"system","subtype":"init","claude_code_version":"2.1.335","tools":[],"mcp_servers":[],"apiKeySource":"none","model":"stand-in","session_id":"stand-in"}""");
            Console.WriteLine(toolCall
                ? """{"type":"assistant","parent_tool_use_id":null,"message":{"content":[{"type":"tool_use","id":"toolu_stand_in","name":"Bash","input":{"command":"echo poe-drill"}}]}}"""
                : """{"type":"assistant","parent_tool_use_id":null,"message":{"content":[{"type":"text","text":"synthetic seat response"}]}}""");
            Console.WriteLine("""{"type":"result","subtype":"success","is_error":false,"result":"synthetic seat response","usage":{"input_tokens":3,"cache_creation_input_tokens":0,"cache_read_input_tokens":0,"output_tokens":2}}""");
        }
        else
        {
            Console.WriteLine("""{"type":"thread.started"}""");
            Console.WriteLine("""{"type":"turn.started"}""");
            if (toolCall) Console.WriteLine("""{"type":"item.completed","item":{"type":"command_execution","command":"echo poe-drill","status":"completed"}}""");
            Console.WriteLine("""{"type":"item.completed","item":{"type":"agent_message","text":"synthetic seat response"}}""");
            Console.WriteLine("""{"type":"turn.completed","usage":{"input_tokens":3,"output_tokens":2}}""");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileId { public ulong Volume,Low,High; }
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file,int type,out FileId id,uint size);

    [StructLayout(LayoutKind.Sequential)] struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet,MaxWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority,Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)] struct Limits
    {
        public BasicLimits Basic;
        public ulong Reads,Writes,Other,ReadBytes,WriteBytes,OtherBytes;
        public nuint ProcessBytes,JobBytes,PeakProcessBytes,PeakJobBytes;
    }
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool QueryInformationJobObject(IntPtr job,int kind,out Limits limits,uint length,out uint returned);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetInformationJobObject(IntPtr job,int kind,ref Limits limits,uint length);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern IntPtr CreateJobObjectW(IntPtr security,string? name);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
}
