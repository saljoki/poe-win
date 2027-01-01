using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

[SupportedOSPlatform("windows")]
internal static class WindowsSeatDrill
{
    const string FixtureImage="Poe.Rooms.SeatFixture.exe";
    const string BrokerImage="Poe.Runtime.Windows.Collaboration.Tests.exe";
    static string PipeName()=>"Poe.Rooms.Fixture."+Guid.NewGuid().ToString("N");
    static string SeatFile(string directory,string name)=>Path.Combine(directory,name+".seat.json");
    sealed record Enrollment(string HostSid,WindowsSeat Seat);

    [DllImport("userenv.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
    static extern int CreateProfile(string userSid,string name,StringBuilder profile,uint size);
    [DllImport("userenv.dll",ExactSpelling=true,SetLastError=true,CharSet=CharSet.Unicode)]
    static extern bool DeleteProfileW(string sid,string? path,string? computer);

    sealed class Profile : IDisposable
    {
        readonly string sid,root;
        internal string Root=>root;
        internal string Sid=>sid;
        internal string Canary=>Path.Combine(root,"PoeSeatDrill.canary");
        internal Profile(FixtureAccount user)
        {
            sid=user.Sid.Value;
            var profile=new StringBuilder(260);
            Marshal.ThrowExceptionForHR(CreateProfile(sid,user.Name,profile,(uint)profile.Capacity));
            root=profile.ToString();
            try {File.WriteAllText(Canary,"fixture");}
            catch {Dispose();throw;}
        }
        public void Dispose()
        {
            if(!DeleteProfileW(sid,root,null))throw new Win32Exception(Marshal.GetLastWin32Error(),"Could not retire owned disposable seat profile");
        }
    }

    static void RequireDisposable(WindowsIdentity identity)
    {
        if(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted" ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true" ||
            !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))throw new InvalidOperationException("Disposable hosted administrator runner required.");
        FixtureAccount.RequireStandaloneMachine();
    }

    internal static async Task RunScratch()
    {
        using var identity=WindowsIdentity.GetCurrent();
        RequireDisposable(identity);
        await ScratchReplacement(identity.User!);
        await ScratchReadOnly(identity.User!);
        await ScratchInUse(identity.User!);
    }

    internal static async Task Run()
    {
        using var identity=WindowsIdentity.GetCurrent();
        RequireDisposable(identity);
        // Decision 6a: a machine that already carries a managed source cannot host this drill.
        WindowsPolicyPlant.RequireNone(identity.User!.Value,"before the drill");
        // Decision 18 applies to the Codex stand-in as it does to a real Codex client.
        using var openAi=ProgramDataGuardFixture.Ensure();
        string input=AppContext.BaseDirectory;
        foreach(string file in new[]{FixtureImage,BrokerImage,"PoeWin.exe"})
            if(!File.Exists(Path.Combine(input,file)))throw new FileNotFoundException("Expected adjacent published executable: "+file);
        using var first=FixtureAccount.Create();using var second=FixtureAccount.Create();
        using var firstProfile=new Profile(first);using var secondProfile=new Profile(second);
        using var host=await SeatDrillHost.Start(Path.Combine(input,"PoeWin.exe"));
        string path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"PoeRoomsSeatDrill-"+Guid.NewGuid().ToString("N"));
        var directory=new DirectoryInfo(path);
        var admin=new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);
        var system=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);
        var acl=new DirectorySecurity();
        acl.SetAccessRuleProtection(true,false);
        foreach(var sid in new[]{identity.User!,admin,system,first.Sid,second.Sid}.Distinct())
            acl.AddAccessRule(new FileSystemAccessRule(sid,sid==first.Sid || sid==second.Sid?FileSystemRights.ReadAndExecute:FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        directory.Create(acl);
        try
        {
            string broker=Path.Combine(path,BrokerImage), fixture=Path.Combine(path,FixtureImage);
            StageImage(Path.Combine(input,BrokerImage),broker);
            StageImage(Path.Combine(input,FixtureImage),fixture);
            using var image=File.OpenRead(fixture);string hash=Convert.ToHexStringLower(SHA256.HashData(image));
            var seats=new List<(WindowsSeat Seat,FixtureAccount Account,Profile Own,Profile Peer)>();
            foreach (var (family,account,own,peer) in new[]{(NativeFamily.Claude,first,firstProfile,secondProfile),(NativeFamily.Codex,second,secondProfile,firstProfile)})
            {
                var seat=new WindowsSeat(family,Guid.NewGuid(),Guid.NewGuid(),"fixture-model",account.Sid.Value,fixture,hash,DateTimeOffset.UtcNow,new());
                seats.Add((seat,account,own,peer));
                foreach (var mode in new[]{"stale-image","wrong-sid","complete","orphan","tools","cancel","worker-ended","stuck","limit","held-folder","held-cancel","deadline"})
                {
                    var enrolled=mode=="stale-image" ? seat with {ExecutableSha256=new string(hash[0]=='0'?'1':'0',64)} : seat;
                    File.WriteAllText(SeatFile(path,family.ToString()),JsonSerializer.Serialize(new Enrollment(identity.User!.Value,enrolled)));
                    await Turn(new(enrolled,null),account,own,peer,host,broker,mode);
                    await host.Healthy();
                }
            }
            await ManagedPolicyTurns(identity.User!.Value,seats,host,broker,path);
            // #114, #164: the same boundary for the clients whose own package prepares the launch.
            image.Position=0;string sha512=Convert.ToHexStringLower(SHA512.HashData(image));
            foreach(var (provider,account,own,peer) in new[]{(NativeSeatProvider.Grok,first,firstProfile,secondProfile),(NativeSeatProvider.Antigravity,second,secondProfile,firstProfile)})
            {
                var seat=ContainedDrill.Seat(provider,account.Sid.Value,fixture,DateTimeOffset.UtcNow);
                foreach(var mode in new[]{"stale-image","wrong-sid","complete","orphan","tool-call","ignored-tool-call","cancel","ignored-cancel","held-folder","held-cancel","deadline"})
                {
                    // Antigravity has no request to stop: it is ended.
                    if(mode.StartsWith("ignored-") && provider!=NativeSeatProvider.Grok)continue;
                    var enrolled=new ContainedEnrollment(identity.User!.Value,seat,mode=="stale-image"?new string(hash[0]=='0'?'1':'0',64):hash,sha512);
                    File.WriteAllText(SeatFile(path,provider.ToString()),JsonSerializer.Serialize(enrolled));
                    await Turn(new(null,seat),account,own,peer,host,broker,mode);
                    await host.Healthy();
                }
            }
        }
        finally
        {
            foreach(string name in new[]{"Claude","Codex","Grok","Antigravity"}) {
                File.Delete(SeatFile(path,name)); File.Delete(Path.Combine(path,name+".observation.json"));
            }
            await RemoveImage(Path.Combine(path,FixtureImage));
            await RemoveImage(Path.Combine(path,BrokerImage));
            directory.Delete();
            Program.Require(!Directory.Exists(path),"retired both fixed native images and the owned staging directory");
        }
    }

    // Plants one Claude managed source at a time: a key in the Claude seat's own hive, then a
    // managed-settings.d directory under Program Files. The Claude stand-in must be refused
    // before a child starts and the Codex stand-in must complete. Every plant is removed.
    static async Task ManagedPolicyTurns(string hostSid,List<(WindowsSeat Seat,FixtureAccount Account,Profile Own,Profile Peer)> seats,
        SeatDrillHost host,string broker,string path)
    {
        var claude=seats.Single(s=>s.Seat.Family==NativeFamily.Claude);
        using var hive=LoadedSeatHive.Load(claude.Account);
        string seatSid=claude.Account.Sid.Value;
        WindowsPolicyPlant.RequireNone(seatSid,"in the disposable seat hive before planting");
        foreach(var (mode,plantSource) in new (string,Func<WindowsPolicyPlant>)[]{
            ("policy-user-key",()=>WindowsPolicyPlant.UserKey(seatSid)),("policy-directory",WindowsPolicyPlant.SettingsDirectory)})
        {
            var plant=plantSource();
            try
            {
                var found=ManagedPolicy.Inspect(NativeFamily.Claude,new WindowsManagedPolicyProbe(seatSid));
                Program.Require(found?.Source.Reason==plant.Reason && found.State==ManagedSourceState.Present,
                    $"{mode}: planted {plant.Reason} is visible to the managed policy probe");
                Program.Require(ManagedPolicy.Inspect(NativeFamily.Codex,new WindowsManagedPolicyProbe(seatSid))==null,
                    $"{mode}: Codex managed sources remain absent");
                foreach(var (seat,account,own,peer) in seats)
                {
                    File.WriteAllText(SeatFile(path,seat.Family.ToString()),JsonSerializer.Serialize(new Enrollment(hostSid,seat)));
                    await Turn(new(seat,null),account,own,peer,host,broker,seat.Family==NativeFamily.Claude?mode:"complete");
                    await host.Healthy();
                }
            }
            finally {plant.Dispose();}
            WindowsPolicyPlant.RequireNone(seatSid,$"after {mode} cleanup");
            Program.Require(true,$"{mode}: removed every planted managed source");
        }
    }

    static void StageImage(string source,string destination)
    {
        // A fresh file inherits the fixture's private directory DACL, owner and normal attributes.
        // Copy the payload only. File.Copy can also carry source security or a read-only attribute.
        using var input=File.OpenRead(source);
        using var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        input.CopyTo(output);
    }

    static async Task RemoveImage(string path)
    {
        var elapsed=Stopwatch.StartNew();
        while(true)
        {
            try {File.Delete(path);return;}
            catch(Exception e) when(e is IOException or UnauthorizedAccessException && (e.HResult & 0xffff) is 5 or 32 or 33)
            {
                // A Windows image mapping may outlive the signalled process. Retry only this
                // freshly created, coordinator-owned file; preserve every ACL and fail on expiry.
                if(elapsed.Elapsed>=TimeSpan.FromSeconds(20))
                    throw new IOException($"Could not retire fixture image {Path.GetFileName(path)} (Win32 {e.HResult & 0xffff}, attributes {File.GetAttributes(path)}).",e);
                await Task.Delay(150);
            }
        }
    }

    // A client may leave read-only entries, as Git does for its objects. They must not leave the seat's cleanup unverified.
    static async Task ScratchReadOnly(SecurityIdentifier sid)
    {
        string parent=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PoeSeatScratchFixture-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        string outside=Path.Combine(parent,"outside.txt");
        try
        {
            using var lease=SeatJob.ScratchLease.Create(parent,sid);
            string folder=Path.Combine(lease.Path,"folder"),file=Path.Combine(lease.Path,"file.txt"),inner=Path.Combine(folder,"inner.txt"),
                link=Path.Combine(lease.Path,"link.txt"),denied=Path.Combine(lease.Path,"denied.txt");
            Directory.CreateDirectory(folder);
            foreach(string path in new[]{file,inner,outside,denied})File.WriteAllText(path,"fixture");
            Program.Require(CreateHardLinkW(link,outside,0),"placed a hard link to a file outside the scratch");
            foreach(string path in new[]{file,inner,outside,folder})File.SetAttributes(path,File.GetAttributes(path)|FileAttributes.ReadOnly);
            // An ordinary file whose own rules refuse this account the right to write attributes.
            var rules=new FileInfo(denied).GetAccessControl();
            rules.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.WriteAttributes,AccessControlType.Deny));
            new FileInfo(denied).SetAccessControl(rules);
            await lease.RemoveAsync();
            Program.Require(!Directory.Exists(lease.Path),"cleanup removes read-only files, a read-only folder and a file that refuses attribute writes");
            Program.Require(File.ReadAllText(outside)=="fixture" && (File.GetAttributes(outside)&FileAttributes.ReadOnly)!=0,
                "a read-only file outside the scratch keeps its content and its attribute when its link inside is removed");
        }
        finally
        {
            if(File.Exists(outside))File.SetAttributes(outside,FileAttributes.Normal);
            // Only a failed cleanup leaves a folder here, and it stays on the disposable runner.
            if(!Directory.EnumerateDirectories(parent).Any())Directory.Delete(parent,true);
        }
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)] static extern bool CreateHardLinkW(string link,string existing,nint security);

    // What Windows or a scanner still holds for a moment is removed once it lets go, and what stays held leaves the cleanup unproven. The first
    // attempt runs before RemoveAsync returns, so a removal that is still going has met the holder.
    static async Task ScratchInUse(SecurityIdentifier sid)
    {
        string parent=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PoeSeatScratchFixture-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        try
        {
            using(var lease=SeatJob.ScratchLease.Create(parent,sid))
            {
                string file=Path.Combine(lease.Path,"file.txt");
                File.WriteAllText(file,"fixture");
                Task removal;
                bool waited;
                using(File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read))
                {
                    removal=lease.RemoveAsync();
                    waited=!removal.IsCompleted;
                }
                await removal;
                Program.Require(waited && !Directory.Exists(lease.Path),"cleanup waits for a file that is held without delete sharing, and removes the scratch once it is released");
            }
            using(var lease=SeatJob.ScratchLease.Create(parent,sid))
            {
                string file=Path.Combine(lease.Path,"file.txt");
                File.WriteAllText(file,"fixture");
                int code=0;
                var since=Stopwatch.StartNew();
                using(File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read))
                    try {await lease.RemoveAsync();}
                    catch(Win32Exception e){code=e.NativeErrorCode;}
                var took=since.Elapsed;
                Program.Require(code==32 && took>=SeatEnding.ReleaseGrace && File.ReadAllText(file)=="fixture",
                    $"cleanup gives up on a file that stays held, after {took.TotalSeconds:0.0} s, with Win32 {code} and the file untouched");
                await lease.RemoveAsync();
            }
            using(var lease=SeatJob.ScratchLease.Create(parent,sid))
            {
                // A process that is ended lets go of its current directory only when Windows has torn it down.
                using var process=Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"cmd.exe")) {UseShellExecute=false,
                    RedirectStandardInput=true,RedirectStandardOutput=true,WorkingDirectory=lease.Path,ArgumentList={"/d","/q","/k","echo","ready"}})??throw new IOException("No fixture process");
                Task removal;
                bool waited;
                try
                {
                    if(await process.StandardOutput.ReadLineAsync()!="ready")throw new InvalidDataException("The fixture process did not start");
                    removal=lease.RemoveAsync();
                    waited=!removal.IsCompleted;
                }
                finally {process.Kill();}
                await removal;
                Program.Require(waited && !Directory.Exists(lease.Path),"cleanup waits for a scratch that is a process's current directory, and removes it once that process has ended");
            }
            using(var lease=SeatJob.ScratchLease.Create(parent,sid))
            {
                // The holder lets go of a scratch that is not the original any more. The next attempt finds that out before it deletes anything.
                string moved=Path.Combine(parent,"original");
                File.WriteAllText(Path.Combine(lease.Path,"original.txt"),"original");
                Directory.Move(lease.Path,moved);
                Directory.CreateDirectory(lease.Path);
                File.WriteAllText(Path.Combine(lease.Path,"replacement.txt"),"replacement");
                Task removal;
                bool waited,refused=false;
                using(HoldFolder(lease.Path))
                {
                    removal=lease.RemoveAsync();
                    waited=!removal.IsCompleted;
                }
                try {await removal;}
                catch(InvalidDataException){refused=true;}
                Program.Require(waited && refused && File.ReadAllText(Path.Combine(moved,"original.txt"))=="original" &&
                    File.ReadAllText(Path.Combine(lease.Path,"replacement.txt"))=="replacement","cleanup checks the kernel identity again on every attempt, and leaves both the original and its replacement");
                Directory.Delete(moved,true);Directory.Delete(lease.Path,true);
            }
        }
        finally
        {
            // Only a failed cleanup leaves a folder here, and it stays on the disposable runner.
            if(!Directory.EnumerateDirectories(parent).Any())Directory.Delete(parent,true);
        }
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint share,nint security,uint disposition,uint flags,nint template);

    // Keeps a folder from being removed, as something that lists it without delete sharing does.
    internal static SafeFileHandle HoldFolder(string path)
    {
        var held=CreateFileW(path,0x81,(uint)FileShare.ReadWrite,0,3,0x02000000,0);
        return held.IsInvalid?throw new Win32Exception(Marshal.GetLastWin32Error(),"Could not hold the scratch"):held;
    }

    static async Task ScratchReplacement(SecurityIdentifier sid)
    {
        string parent=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PoeSeatScratchFixture-"+Guid.NewGuid().ToString("N"));
        var acl=new DirectorySecurity();acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        new DirectoryInfo(parent).Create(acl);
        try
        {
            using var lease=SeatJob.ScratchLease.Create(parent,sid);
            string moved=Path.Combine(parent,"original");
            try
            {
                File.WriteAllText(Path.Combine(lease.Path,"original.txt"),"original");
                using(lease.PinForExecution())
                {
                    bool blocked=false;
                    try {Directory.Move(lease.Path,moved);}
                    catch(IOException){blocked=true;}
                    Program.Require(blocked,"active execution pin keeps the original fixture scratch in place");
                }
                Directory.Move(lease.Path,moved);
                Directory.CreateDirectory(lease.Path);
                File.WriteAllText(Path.Combine(lease.Path,"replacement.txt"),"replacement");
                bool refused=false;
                try {await lease.RemoveAsync();}
                catch(InvalidDataException){refused=true;}
                Program.Require(refused && File.ReadAllText(Path.Combine(moved,"original.txt"))=="original" &&
                    File.ReadAllText(Path.Combine(lease.Path,"replacement.txt"))=="replacement",
                    "cleanup distinguishes replacement scratch by kernel identity before deleting either fixture");
            }
            finally
            {
                foreach(string directory in new[]{moved,lease.Path})
                {
                    if(!Directory.Exists(directory))continue;
                    File.Delete(Path.Combine(directory,"original.txt"));File.Delete(Path.Combine(directory,"replacement.txt"));
                    Directory.Delete(directory);
                }
            }
        }
        finally {Directory.Delete(parent);}
    }

    // Process count, peak job bytes, managed-policy source index (0 for none) and its state, then the step that left the cleanup unproven
    // (padded) and its Win32 code.
    const int MetricsFrame=20+StepChars+4,StepChars=48;
    static string Cleanup(byte[] frame)=>Encoding.ASCII.GetString(frame,20,StepChars).Trim() is {Length:>0} step?$"{step}, Win32 {BitConverter.ToInt32(frame,20+StepChars)}":"every step proven";
    static (string? Reason,ManagedSourceState State) PolicyReason(byte[] frame)
    {
        int index=BitConverter.ToInt32(frame,12);
        if(index<0 || index>ManagedPolicy.Sources.Length)throw new InvalidDataException("Unexpected policy source index");
        return (index==0?null:ManagedPolicy.Sources[index-1].Reason,(ManagedSourceState)BitConverter.ToInt32(frame,16));
    }

    static NamedPipeServerStream ReportPipe(string name,SecurityIdentifier seat)
    {
        var acl=new PipeSecurity();acl.SetAccessRuleProtection(true,false);
        using var host=WindowsIdentity.GetCurrent();acl.SetOwner(host.User!);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),PipeAccessRights.FullControl,AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(host.User!,PipeAccessRights.FullControl,AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(seat,PipeAccessRights.Write|PipeAccessRights.ReadAttributes|PipeAccessRights.Synchronize,AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name,PipeDirection.In,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.FirstPipeInstance,0,0,acl);
    }

    static Process StartBroker(string image,FixtureAccount account,Profile profile,string family,string ticket,string metrics)
    {
        var start=new ProcessStartInfo(image){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(image)!,UserName=account.Name,Domain=".",
            PasswordInClearText=account.Password,LoadUserProfile=true,CreateNoWindow=true};
        start.Environment.Clear();
        foreach(var key in new[]{"SystemRoot","WINDIR","SystemDrive","ProgramData","ProgramFiles","ALLUSERSPROFILE"})
            start.Environment[key]=Environment.GetEnvironmentVariable(key);
        start.Environment["USERPROFILE"]=profile.Root;
        start.Environment["APPDATA"]=Path.Combine(profile.Root,"AppData","Roaming");
        string local=Path.Combine(profile.Root,"AppData","Local");
        start.Environment["LOCALAPPDATA"]=local;
        start.Environment["TEMP"]=start.Environment["TMP"]=Path.Combine(local,"Temp");
        foreach(string item in new[]{"--fixture-seat-worker",family,ticket,metrics})start.ArgumentList.Add(item);
        return Process.Start(start)??throw new IOException("No fixture seat relay handle");
    }

    internal static async Task<int> Worker(string familyArg,string ticket,string metrics)
    {
        try {return await WorkerCore(familyArg,ticket,metrics);}
        catch(Exception e) {return e switch {FileNotFoundException=>41,DirectoryNotFoundException=>42,
            UnauthorizedAccessException=>43,TimeoutException=>44,OperationCanceledException=>45,Win32Exception=>46,
            IOException=>47,InvalidDataException=>48,_=>49};}
    }

    static async Task<int> WorkerCore(string family,string ticket,string metrics)
    {
        if(family is not ("Claude" or "Codex" or "Grok" or "Antigravity"))return 2;
        bool contained=family is "Grok" or "Antigravity";
        NamedPipeClientStream openPipe;
        try {openPipe=FixtureReport.Connect(metrics);}
        catch(UnauthorizedAccessException){return 52;}
        catch(IOException){return 53;}
        using var pipe=openPipe;
        Enrollment? native=null;
        ContainedEnrollment? other=null;
        try
        {
            var bytes=File.ReadAllBytes(SeatFile(AppContext.BaseDirectory,family));
            if(contained)other=JsonSerializer.Deserialize<ContainedEnrollment>(bytes)!;
            else native=JsonSerializer.Deserialize<Enrollment>(bytes)!;
        }
        catch(UnauthorizedAccessException){return 51;}
        var observation=JsonSerializer.Deserialize<SeatObservation>(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,family+".observation.json")))!;
        if(observation.ExpectedSid!=(native?.Seat.AccountSid??other!.Seat.AccountSid))throw new InvalidDataException("Mismatched fixture identity");
        using var inheritable=File.OpenHandle(observation.OwnCanary,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(!SetHandleInformation(inheritable,1,1) || !GetHandleInformation(inheritable,out var flags) || (flags&1)==0)
            throw new Win32Exception(Marshal.GetLastWin32Error(),"Could not make synthetic fixture canary handle inheritable");
        string handleNote=observation.OwnCanary+".handle";
        File.WriteAllText(handleNote,inheritable.DangerousGetHandle().ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture));
        SeatMetrics? sample=null;
        ManagedPolicyFinding? policy=null;
        SeatCleanup? unproven=null;
        try
        {
            if(other!=null)
            {
                var claimed=observation.TestWrongSid?other.Seat with {AccountSid=observation.OtherSid}:other.Seat;
                await SeatBroker.ServeContainedAsync(ticket,other.HostSid,other.Seat,new RoomPrompt(_=>false),
                    (text,ct)=>SeatJob.RunContainedAsync(claimed,other.Client(),text,ct,value=>sample=value,step=>unproven??=step),CancellationToken.None);
                return 0;
            }
            var enrollment=native!;
            var jobSeat=observation.TestWrongSid?enrollment.Seat with {AccountSid=observation.OtherSid}:enrollment.Seat;
            await SeatBroker.ServeFixtureAsync(ticket,enrollment.HostSid,enrollment.Seat,new RoomPrompt(_=>false),
                (text,tools,joined,ct)=>SeatJob.RunAsync(jobSeat,text,ct,value=>sample=value,finding=>policy=finding,tools:tools,unproven:step=>unproven??=step,joined:joined),CancellationToken.None);
            return 0;
        }
        finally
        {
            File.Delete(handleNote);
            using var writer=new BinaryWriter(pipe);
            writer.Write(sample?.ProcessCount??0);writer.Write(sample?.PeakJobBytes??0);
            // The internal managed-policy reason stays on this drill pipe; the room sees only the public code.
            writer.Write(policy==null?0:ManagedPolicy.Sources.IndexOf(policy.Source)+1);
            writer.Write((int)(policy?.State??ManagedSourceState.Absent));
            // So does the step that left the cleanup unproven.
            writer.Write(Encoding.ASCII.GetBytes((unproven?.Step??"").PadRight(StepChars)[..StepChars]));writer.Write(unproven?.Code??0);writer.Flush();
        }
    }

    static async Task Turn(DrillSeat seat,FixtureAccount account,Profile own,Profile peer,SeatDrillHost host,string broker,string mode)
    {
        Console.WriteLine($"Testing {seat.Name}/{mode}");
        string observation=PipeName(),metrics=PipeName();
        // #118: "tools" is "complete" with the room tools, read over loopback from the real broker by the seat's own account.
        bool mounted=mode=="tools",complete=mounted || mode=="complete";
        await using var tools=mounted?await DrillTools.StartAsync():null;
        var layout=new SeatObservation(account.Sid.Value,peer.Sid,mode=="wrong-sid",own.Canary,peer.Canary,host.Config,host.Database,host.KeyFile,host.Pin,host.Port,observation,tools?.Message);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(broker)!,seat.Name+".observation.json"),JsonSerializer.Serialize(layout));
        WindowsIdentity.RunImpersonated(account.Token,()=>{
            using var enrollmentFile=File.OpenRead(SeatFile(Path.GetDirectoryName(broker)!,seat.Name));
            using var observationFile=File.OpenRead(Path.Combine(Path.GetDirectoryName(broker)!,seat.Name+".observation.json"));
            Program.Require(enrollmentFile.Length>0 && observationFile.Length>0,$"{seat.Name}/{mode}: seat reads its protected fixture enrollment");
        });
        await using var report=ReportPipe(observation,account.Sid);
        await using var measure=ReportPipe(metrics,account.Sid);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(70));
        var ready=report.WaitForConnectionAsync(timeout.Token);
        var measured=measure.WaitForConnectionAsync(timeout.Token);
        Process? worker=null;
        Task Activate(string ticket,CancellationToken _)
        {
            worker=StartBroker(broker,account,own,seat.Name,ticket,metrics);
            return Task.CompletedTask;
        }
        System.Collections.Immutable.ImmutableArray<Capability> capabilities=mounted?[Capability.StructuredResponse,Capability.ReadOnlyTools]:[Capability.StructuredResponse];
        var request=new TurnRequest(Guid.NewGuid(),Guid.NewGuid(),seat.AgentId,1,TurnPurpose.InitialAssessment,RoomMode.Roundtable,
            seat.Contained==null && mode=="limit"?"fixture-limit":ContainedDrill.Role(mounted?"complete":mode),new([],false,null),
            DateTimeOffset.UtcNow.AddSeconds(mode=="deadline"?20:55),capabilities);
        using var stop=new CancellationTokenSource();
        // #176: the host's record of this launch. Only the Claude and Codex launch path keeps its processes there.
        using var record=seat.Native is {} kept?new WindowsLaunchRecord(NativeSeats.Provider(kept.Family),kept.AccountSid):null;
        bool recordedFirst=false;
        IReadOnlyCollection<uint> joined=[];
        Task<TurnResult> execution;
        if(seat.Contained is {} contained)
            execution=ContainedDrill.Adapter(contained,ContainedTurnLauncher.ForBoundaryDrill(contained,
                (turn,ct)=>SeatBroker.RequestAsync(contained.AccountSid,turn,null,broker,Activate,null,ct))).InvokeAsync(request,stop.Token);
        else
        {
            var native=seat.Native!;
            var hold=record!.Open();
            var recorder=hold.Recorder(SeatLaunches.Probe);
            WindowsLaunchRecord.Begin(hold);
            void Started(uint pid)
            {
                recorder.Started(pid);
                recordedFirst=worker?.Id==(int)pid && record.Processes?.Length==1 && record.Names(pid,BrokerImage) && !record.Ended &&
                    !SeatLaunches.Probe.List().Any(p=>p.ParentPid==pid && p.Name.Equals(FixtureImage,StringComparison.OrdinalIgnoreCase));
            }
            var launcher=WindowsTurnLauncher.ForBoundaryDrill(native,(turn,given,ct)=>SeatBroker.RequestAsync(native,turn,given,broker,Activate,recorder with {Started=Started,Joined=pids=>{recorder.Joined(pids);joined=[..pids];}},ct));
            if(tools!=null)launcher=launcher.WithRoomTools(tools.Open);
            execution=launcher.LaunchAsync(new AgentRegistration(native.AgentId,native.ProviderId,native.ModelId,capabilities,
                "fixture."+native.FamilyName,true,Entitlement.Permitted),request,stop.Token);
        }
        // For a turn that ended as it should not: the step that left its cleanup unproven, from the worker's report at the end of the turn.
        async Task<string> CleanupReport(byte[] sample)
        {
            try
            {
                using var soon=new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await measured.WaitAsync(soon.Token);
                await measure.ReadExactlyAsync(sample,soon.Token);
                return "; cleanup: "+Cleanup(sample);
            }
            catch(Exception e) when(e is IOException or OperationCanceledException){return "; no report from the worker";}
        }
        string phase="broker activation";
        try
        {
            if(worker==null)throw new InvalidDataException("No fixture relay was activated");
            var workerExit=worker.WaitForExitAsync(timeout.Token);
            var early=await Task.WhenAny(workerExit,ready,execution).WaitAsync(timeout.Token);
            if(early==workerExit && !execution.IsCompleted)
            {
                try {await execution.WaitAsync(TimeSpan.FromSeconds(2));}
                catch(TimeoutException){throw new InvalidDataException($"{seat.Name}/{mode}: early relay exit {worker.ExitCode}; metrics-connected={measured.IsCompletedSuccessfully}");}
            }
            phase="launcher outcome";
            string? expectedCode=mode switch {"stale-image"=>seat.Contained is {} other?other.Name+".client-unrecognised":"runtime.executable_changed","wrong-sid"=>"runtime.attestation_failed",
                "policy-user-key" or "policy-directory"=>ManagedPolicy.Diagnostic,_=>null};
            string? expectedReason=mode switch {"policy-user-key"=>"claude.user_policy_key","policy-directory"=>"claude.managed_settings_directory",_=>null};
            if(expectedCode!=null)
            {
                var denied=await execution.WaitAsync(timeout.Token);
                if(denied.Status!=TurnStatus.Denied || denied.DiagnosticCode!=expectedCode)
                    throw new InvalidDataException($"{seat.Name}/{mode}: unexpected pre-start outcome {denied.Status}/{denied.DiagnosticCode}{await CleanupReport(new byte[MetricsFrame])}");
                phase="pre-start measurement";
                await measured.WaitAsync(timeout.Token);
                var bytes=new byte[MetricsFrame];
                await measure.ReadExactlyAsync(bytes,timeout.Token);
                if(worker==null)throw new InvalidDataException("No authenticated stale-image broker");
                await worker.WaitForExitAsync(timeout.Token);
                var (reason,state)=PolicyReason(bytes);
                Program.Require(denied.Status==TurnStatus.Denied && denied.DiagnosticCode==expectedCode && denied.Answer==null &&
                    worker.ExitCode==0 && !ready.IsCompleted && bytes.Take(12).All(b=>b==0) && reason==expectedReason &&
                    state==(expectedReason==null?ManagedSourceState.Absent:ManagedSourceState.Present),
                    $"{seat.Name}: {mode} refused before child start or job measurement (internal reason {reason??"none"})");
                return;
            }
            await Task.WhenAny(ready,execution).WaitAsync(timeout.Token);
            if(!ready.IsCompletedSuccessfully && execution.IsCompleted)
            {
                var missing=await execution;
                throw new InvalidDataException($"{seat.Name}/{mode}: no attested fixture report ({missing.Status}/{missing.DiagnosticCode}); worker exited={worker?.HasExited}{await CleanupReport(new byte[MetricsFrame])}");
            }
            phase="child observation";
            await ready;
            using var reader=new BinaryReader(report);
            // Nothing in this fixed stand-in accepts a caller-selected path/command. Read only its bounded observation.
            byte[] status=new byte[4];await report.ReadExactlyAsync(status,timeout.Token);
            int stage=BitConverter.ToInt32(status);
            if(stage!=0)throw new InvalidDataException($"{seat.Name}/{mode}: fixed boundary probe failed at stage {stage}.");
            int parent=reader.ReadInt32(), child=reader.ReadInt32(); uint flags=reader.ReadUInt32(),processes=reader.ReadUInt32();
            long processBytes=reader.ReadInt64(),jobBytes=reader.ReadInt64();
            var scratchId=new Guid(reader.ReadBytes(16));
            string scratchName="PoeRoom-"+scratchId.ToString("N");
            string scratch=Path.Combine(own.Root,"AppData","Local",scratchName);
            bool ScratchPresent()=>Directory.EnumerateFileSystemEntries(Path.Combine(own.Root,"AppData","Local"),scratchName).Any();
            if(!complete)Program.Require(ScratchPresent(),$"{seat.Name}/{mode}: original scratch exists while child is running");
            Program.Require(flags==0x2308 && processes==seat.Limits.Processes && processBytes==seat.Limits.ProcessBytes && jobBytes==seat.Limits.JobBytes,
                $"{seat.Name}/{mode}: real job flags=0x{flags:X}, process limit={processes}, process bytes={processBytes}, job bytes={jobBytes}");
            Program.Require(parent>0 && (complete?child==0:child>0 && child!=parent),
                $"{seat.Name}/{mode}: expected seat SID, isolated profile, no inherited canary handle, protected config/database/key and denied unauthenticated Rooms API");
            if(record!=null)Program.Require(recordedFirst,$"{seat.Name}/{mode}: the seat's record named the running worker before its client existed, and its launch did not count as ended");
            using var first=complete?null:Pin(parent,seat.Executable);
            using var descendant=complete?null:Pin(child,seat.Executable);
            string image=Path.GetFileName(seat.Executable);
            if(mode is "worker-ended" or "stuck")
            {
                phase="report of the client's processes";
                // Not by reading the record again and again: that could get in the way of the write it waits for.
                while(!joined.Contains((uint)parent) || !joined.Contains((uint)child))await Task.Delay(50,timeout.Token);
                Program.Require(record!.Names((uint)parent,image) && record.Names((uint)child,image),
                    $"{seat.Name}/{mode}: the worker reported the client and its descendant, and the seat's record names both");
            }
            if(mode=="stuck")
            {
                phase="a descendant that does not go";
                using(var stuck=await StuckProcess.HoldAsync(child))
                {
                    stop.Cancel();
                    var left=await execution.WaitAsync(timeout.Token);
                    string said=await CleanupReport(new byte[MetricsFrame]);
                    await worker!.WaitForExitAsync(timeout.Token);
                    Program.Require(left is {Status:TurnStatus.Unknown,DiagnosticCode:"runtime.cleanup_unverified",Answer:null} && stuck.Stuck && WaitForSingleObject(first!,5000)==0 &&
                        said.Contains("the job's last process",StringComparison.Ordinal),
                        $"{seat.Name}/{mode}: a turn with a descendant that Windows cannot finish ending is {left.Status} ({left.DiagnosticCode??"ok"}), expected Unknown{said}");
                    Program.Require(record!.Names((uint)child,image) && !record.Ended && !await record.EndAsync(TimeSpan.FromSeconds(1)),
                        $"{seat.Name}/{mode}: its launch cannot be ended in the record although the worker and the client have gone");
                }
                Program.Require(WaitForSingleObject(descendant!,5000)==0 && await record.EndAsync(TimeSpan.FromSeconds(30)),$"{seat.Name}/{mode}: once the descendant has gone it can");
                await WindowsLaunchRecord.RemoveAsync(()=>WindowsIdentity.RunImpersonated(account.Token,()=>{if(Directory.Exists(scratch))Directory.Delete(scratch,true);}));
                return;
            }
            if(mode=="worker-ended")
            {
                phase="end of the worker";
                bool running=!record!.Ended;
                // The worker alone, as by a crash. Nothing ends its client but Windows, through the job that only the worker held.
                worker!.Kill();
                var lost=await execution.WaitAsync(timeout.Token);
                Program.Require(lost is {Status:TurnStatus.Unknown,DiagnosticCode:"runtime.cleanup_unverified",Answer:null},
                    $"{seat.Name}/{mode}: a turn whose worker was killed is {lost.Status} ({lost.DiagnosticCode??"ok"}), expected Unknown");
                Program.Require(running && await record.EndAsync(TimeSpan.FromSeconds(30)) && WaitForSingleObject(first!,5000)==0 && WaitForSingleObject(descendant!,5000)==0,
                    $"{seat.Name}/{mode}: its launch could not be ended in the record while the worker ran, and could once it had gone; Windows ended both pinned client processes");
                await WindowsLaunchRecord.RemoveAsync(()=>WindowsIdentity.RunImpersonated(account.Token,()=>Directory.Delete(scratch,true)));
                return;
            }
            phase="verified cleanup";
            // held: the turn's folder stays open in the seat's own account, the only one it admits, until the turn is over. In held-folder the
            // client answers as in orphan, so there is an answer to lose. In held-cancel the turn is stopped.
            using var holder=mode is "held-folder" or "held-cancel"?WindowsIdentity.RunImpersonated(account.Token,()=>HoldFolder(scratch)):null;
            // limit: the client has reported a usage limit and still runs. The stop must not lose it.
            if(mode is "cancel" or "ignored-cancel" or "limit" or "held-cancel")stop.Cancel();
            var result=await execution.WaitAsync(timeout.Token);
            var (expected,code)=holder!=null?(TurnStatus.Unknown,"runtime.cleanup_unverified"):seat.Contained is {} client?ContainedDrill.Expected(client,mode):
                (mode switch{"complete" or "orphan" or "tools"=>TurnStatus.Success,"cancel"=>TurnStatus.Cancelled,"limit"=>TurnStatus.UsageLimited,_=>TurnStatus.TimedOut},null);
            bool returned=result.Status==expected && (code==null || result.DiagnosticCode==code) && (expected!=TurnStatus.Success || (mounted?result.Answer!.Contains(DrillTools.Text):result.Answer=="synthetic seat response"));
            byte[] sample=new byte[MetricsFrame];
            string cleanup=returned?"":await CleanupReport(sample);
            Program.Require(returned,$"{seat.Name}/{mode}: launcher returned {result.Status} ({result.DiagnosticCode??"ok"}), expected {expected}{cleanup}");
            if(tools!=null)Program.Require(tools.Reads==1 && await tools.LastTokenStatus()==401,
                $"{seat.Name}/{mode}: the seat's own account read one room message through the broker, and its token is dead once the turn has ended");
            if(holder!=null)
            {
                Program.Require(ScratchPresent() && result.Answer==null,$"{seat.Name}/{mode}: a scratch that stays in use is still there, and the turn is {result.Status} without an answer");
                holder.Dispose();
                WindowsIdentity.RunImpersonated(account.Token,()=>Directory.Delete(scratch,true));
            }
            Program.Require(!ScratchPresent(),$"{seat.Name}/{mode}: own reported scratch removed before profile retirement");
            if(first!=null && descendant!=null)
                Program.Require(WaitForSingleObject(first,0)==0 && WaitForSingleObject(descendant,0)==0,
                    $"{seat.Name}/{mode}: confirmed exit of both independently pinned process handles");
            await measured.WaitAsync(timeout.Token);
            await measure.ReadExactlyAsync(sample,timeout.Token);
            uint count=BitConverter.ToUInt32(sample);long peak=BitConverter.ToInt64(sample,4);
            Program.Require(count>=(complete?1:2) && peak>0 && PolicyReason(sample).Reason==null,
                $"{seat.Name}/{mode}: total processes={count}, peak job memory={peak} bytes, no managed policy finding");
            Program.Require(Cleanup(sample).EndsWith(", Win32 32")==(holder!=null),$"{seat.Name}/{mode}: the worker reported its cleanup: {Cleanup(sample)}");
            if(worker==null)throw new InvalidOperationException("Missing fixture relay");
            await worker.WaitForExitAsync(timeout.Token);
            Program.Require(worker.ExitCode==0,$"{seat.Name}/{mode}: authenticated relay finished");
            if(record!=null)Program.Require(await record.EndAsync(TimeSpan.FromSeconds(10)),$"{seat.Name}/{mode}: once the relay had gone, its launch could be ended in the record");
        }
        catch(OperationCanceledException) when(timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"{seat.Name}/{mode}: {phase}; relay={(worker?.HasExited==true ? worker.ExitCode.ToString() : "running")}, metrics={measured.IsCompletedSuccessfully}, child={ready.IsCompletedSuccessfully}, outcome={execution.Status}");
        }
        finally
        {
            stop.Cancel();
            if(worker!=null){if(!worker.HasExited){worker.Kill(true);worker.WaitForExit();}worker.Dispose();}
        }
    }

    [DllImport("kernel32.dll",SetLastError=true)] static extern bool SetHandleInformation(SafeFileHandle handle,uint mask,uint flags);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool GetHandleInformation(SafeFileHandle handle,out uint flags);
    [DllImport("kernel32.dll",SetLastError=true)] static extern SafeProcessHandle OpenProcess(uint access,bool inherit,int id);
    [DllImport("kernel32.dll",ExactSpelling=true,CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool QueryFullProcessImageNameW(SafeProcessHandle handle,uint flags,StringBuilder path,ref int size);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(SafeProcessHandle handle,uint milliseconds);
    static SafeProcessHandle Pin(int pid,string image)
    {
        var handle=OpenProcess(0x00101000,false,pid);
        try
        {
            if(handle.IsInvalid)throw new Win32Exception(Marshal.GetLastWin32Error(),"Could not pin fixed process");
            var path=new StringBuilder(512);int size=path.Capacity;
            if(!QueryFullProcessImageNameW(handle,0,path,ref size) || !path.ToString().Equals(image,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unexpected process image");
            return handle;
        }
        catch {handle.Dispose();throw;}
    }
}
