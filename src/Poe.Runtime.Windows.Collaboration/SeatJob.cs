using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

internal sealed record SeatMetrics(uint ProcessCount,long PeakJobBytes,long PeakProcessBytes=0);

// This predicate receives values read from the suspended process and its job by Attest.
// The executable and optional script are separately pinned by open, hash-verified file handles.
internal sealed record SeatAttestation(string? AccountSid,bool Elevated,bool Administrator,bool UnsplitToken,string ImagePath,
    bool InJob,uint JobFlags,uint Processes,ulong ProcessBytes,ulong JobBytes)
{
    internal bool Allows(WindowsSeat seat)=>Allows(seat.AccountSid,seat.Executable,seat.Limits);
    internal bool Allows(string sid,string executable,SeatLimits limits)=>AccountSid==sid && !Elevated && !Administrator && UnsplitToken &&
        string.Equals(ImagePath,executable,StringComparison.OrdinalIgnoreCase) && InJob && JobFlags==0x2308 &&
        Processes==limits.Processes && ProcessBytes==(ulong)limits.ProcessBytes && JobBytes==(ulong)limits.JobBytes;
}

[SupportedOSPlatform("windows")]
internal static partial class SeatJob
{
    static TurnResult Refuse(string code="runtime.attestation_failed")=>WindowsTurnLauncher.Stop(TurnStatus.Denied,code);
    static TurnResult Unknown()=>WindowsTurnLauncher.Stop(TurnStatus.Unknown,"runtime.cleanup_unverified");
    static TurnResult Cancelled()=>WindowsTurnLauncher.Stop(TurnStatus.Cancelled,"runtime.cancelled");
    static bool BoundaryFailure(Exception e)=>e is Win32Exception or IOException or InvalidDataException or UnauthorizedAccessException or
        System.Security.SecurityException or ArgumentException or InvalidOperationException or NotSupportedException;

    // record is given only inside an administrator's drill window (decision 25); it observes the turn and
    // changes nothing about it. unproven is for the boundary drill.
    internal static async Task<TurnResult> RunAsync(WindowsSeat seat,string prompt,CancellationToken cancel,Action<SeatMetrics>? measured=null,
        Action<ManagedPolicyFinding>? policyRefused=null,bool fixture=true,Action<IReadOnlyList<SeatProcess>>? seatBusy=null,SeatTurnRecord? record=null,
        SeatTools? tools=null,Action<SeatCleanup>? unproven=null,Action<IReadOnlyCollection<uint>>? joined=null)
    {
        if(record!=null)
        {
            var (measure,policy,busy)=(measured,policyRefused,seatBusy);
            measured=value=>{record.Metrics=value;measure?.Invoke(value);};
            policyRefused=finding=>{
                record.PolicySource=finding.Source.Reason;record.PolicyState=finding.State.ToString();
                record.Stop("managed_policy",finding.Source.Reason+" "+finding.State);policy?.Invoke(finding);};
            seatBusy=others=>{
                record.BusyImages=others.Select(p=>p.Name).ToList();
                record.Stop("seat_busy",others.Count==0?"the process list could not be read":string.Join(", ",record.BusyImages));busy?.Invoke(others);};
        }
        var result=await RunCoreAsync(seat,prompt,cancel,measured,policyRefused,fixture,seatBusy,record,tools,unproven,joined);
        if(record!=null)record.Result=result;
        return result;
    }

    static async Task<TurnResult> RunCoreAsync(WindowsSeat seat,string prompt,CancellationToken cancel,Action<SeatMetrics>? measured,
        Action<ManagedPolicyFinding>? policyRefused,bool fixture,Action<IReadOnlyList<SeatProcess>>? seatBusy,SeatTurnRecord? record,SeatTools? tools,
        Action<SeatCleanup>? unproven,Action<IReadOnlyCollection<uint>>? joined)
    {
        if(cancel.IsCancellationRequested){record?.Stop("cancelled","cancelled before the turn started");return Cancelled();}
        if(!Environment.Is64BitProcess)return Refuse();
        using var pins=new Pins();
        ScratchLease? lease=null;
        bool cleanupFailed=false;
        string failure="runtime.attestation_failed",stage="identity";
        TurnResult result;
        try
        {
            // The boundary drill runs the fixed fixture enrolment; the rooms-seat worker runs the production one.
            seat.Validate(DateTimeOffset.UtcNow,fixture);
            using var identity=WindowsIdentity.GetCurrent();
            var sid=new SecurityIdentifier(seat.AccountSid);
            var own=ObserveIdentity(identity);
            if(own.Sid!=sid.Value || own.Elevated || own.Admin || !own.Unsplit)
            {record?.Stop("identity","the worker's own token is not the seat's ordinary token");return Refuse();}
            string Folder(Environment.SpecialFolder name)
            {
                var value=Environment.GetFolderPath(name);
                pins.DirectoryPath(value);
                return value;
            }
            var profile=Folder(Environment.SpecialFolder.UserProfile);
            var local=Folder(Environment.SpecialFolder.LocalApplicationData);
            var roaming=Folder(Environment.SpecialFolder.ApplicationData);
            failure="runtime.executable_changed";stage="pin";
            pins.Image(seat.Executable,seat.ExecutableSha256);
            if(seat.Script!=null)pins.Image(seat.Script,seat.ScriptSha256!);
            failure="runtime.attestation_failed";stage="preflight";
            // Decision 19, then decisions 6a and 18: under the seat's own account, after the pin check and
            // before the scratch or the process exists, on every turn and whatever the executable is.
            result=await SeatPreflight.RunAsync(()=>SeatOccupancy.CheckAsync(new WindowsSeatProcessProbe(),(uint)Environment.ProcessId,
                seat.AccountSid,TimeSpan.FromSeconds(3),seatBusy,cancel),seat.Family,new WindowsManagedPolicyProbe(seat.AccountSid),policyRefused,async ()=>
            {
                // Nothing here waits before the client is created suspended.
                stage="scratch";
                lease=ScratchLease.Create(local,sid);
                using var scratchPin=lease.PinForExecution();
                string scratch=lease.Path;
                IReadOnlyDictionary<string,string> values=SeatEnvironment.Build(seat.Family,Environment.GetFolderPath(Environment.SpecialFolder.Windows),profile,roaming,local,scratch);
                IReadOnlyList<string> arguments=NativeInvocation.Arguments(seat.Family);
                if(tools!=null)
                {
                    failure="runtime.tools_refused";stage="tools";
                    var launch=tools.Launch(seat.Family,values);
                    (arguments,values)=(launch.Arguments,launch.Environment);
                    failure="runtime.attestation_failed";
                }
                if(record!=null)record.EnvironmentNames=values.Keys.Order(StringComparer.OrdinalIgnoreCase).ToList();
                if(values.Any(pair=>pair.Key.Contains('\0') || pair.Value.Contains('\0')))throw new InvalidDataException("Invalid seat environment");
                var environment=string.Join('\0',values.OrderBy(pair=>pair.Key,StringComparer.OrdinalIgnoreCase)
                    .Select(pair=>pair.Key+"="+pair.Value))+"\0\0";
                stage="job";
                return await RunInJobAsync(seat,arguments,scratch,environment,prompt,cancel,measured,record,tools?.Mounted,unproven,joined);
            });
        }
        catch(OperationCanceledException) when(cancel.IsCancellationRequested){record?.Stop("cancelled","cancelled at "+stage);result=Cancelled();}
        catch(Exception e) when(BoundaryFailure(e)){record?.Stop(stage,SeatTurnRecord.Describe(e));result=Refuse(failure);}
        finally
        {
            if(lease!=null)
            {
                try{await lease.RemoveAsync();}
                catch(Exception e) when(BoundaryFailure(e)){unproven?.Invoke(SeatCleanup.Of(e));cleanupFailed=true;}
                finally {lease.Dispose();}
            }
        }
        return cleanupFailed?Unknown():result;
    }

    static (string? Sid,bool Elevated,bool Admin,bool Unsplit) ObserveIdentity(WindowsIdentity identity)
    {
        var token=identity.AccessToken;
        Require(GetTokenInformation(token,20,out int elevated,sizeof(int),out var count) && count==sizeof(int),"read seat elevation");
        Require(GetTokenInformation(token,18,out int type,sizeof(int),out count) && count==sizeof(int),"read seat elevation type");
        return (identity.User?.Value,elevated!=0,new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),type==1);
    }

    static void Attest(SafeProcessHandle process,SafeFileHandle job,string sid,string executable,SeatLimits limits)
    {
        Require(IsProcessInJob(process,job,out bool inside),"attest create-time job membership");
        Require(OpenProcessToken(process,0xA,out var token),"open suspended process token");
        (string? Sid,bool Elevated,bool Admin,bool Unsplit) user;
        using(token)
        using(var child=new WindowsIdentity(token.DangerousGetHandle()))user=ObserveIdentity(child);
        int chars=32768;
        var actualPath=new StringBuilder(chars);
        Require(QueryFullProcessImageNameW(process,0,actualPath,ref chars),"read suspended process image");
        Require(QueryLimits(job,9,out var actual,Marshal.SizeOf<JobLimits>(),0),"read back kernel limits");
        var evidence=new SeatAttestation(user.Sid,user.Elevated,user.Admin,user.Unsplit,actualPath.ToString(),inside,
            actual.Basic.Flags,actual.Basic.Active,actual.ProcessMemory,actual.JobMemory);
        if(!evidence.Allows(sid,executable,limits))throw new UnauthorizedAccessException("Seat attestation refused");
    }

    static async Task<TurnResult> RunInJobAsync(WindowsSeat seat,IReadOnlyList<string> arguments,string scratch,string environment,string prompt,
        CancellationToken cancel,Action<SeatMetrics>? measured,SeatTurnRecord? record,MountedTools? mounted,Action<SeatCleanup>? unproven,
        Action<IReadOnlyCollection<uint>>? joined)
    {
        using var job=CreateJobObjectW(0,0);
        Require(!job.IsInvalid,"create seat job");
        var limits=new JobLimits {Basic=new BasicLimits {Flags=JobFlags,Active=seat.Limits.Processes},
            ProcessMemory=(nuint)seat.Limits.ProcessBytes,JobMemory=(nuint)seat.Limits.JobBytes};
        Require(SetInformationJobObject(job,9,ref limits,Marshal.SizeOf<JobLimits>()),"configure seat job");
        using var input=new AnonymousPipeServerStream(PipeDirection.Out,HandleInheritability.Inheritable);
        using var output=new AnonymousPipeServerStream(PipeDirection.In,HandleInheritability.Inheritable);
        using var error=new AnonymousPipeServerStream(PipeDirection.In,HandleInheritability.Inheritable);
        cancel.ThrowIfCancellationRequested();
        var child=StartSuspended(seat,arguments,job,scratch,environment,input,output,error);
        if(record!=null){record.ClientCreated=true;record.Output=new NativeOutput();}
        using var process=child.Process;
        using var thread=child.Thread;
        var watch=new SeatJobWatch(()=>Processes(job),joined);
        var exit=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? writing=null;
        Task<TurnResult>? capture=null;
        TurnResult outcome=Refuse();
        bool exited=false,clean=false;
        try
        {
            input.DisposeLocalCopyOfClientHandle();output.DisposeLocalCopyOfClientHandle();error.DisposeLocalCopyOfClientHandle();
            try{Attest(process,job,seat.AccountSid,seat.Executable,seat.Limits);}
            catch(Exception e) when(BoundaryFailure(e)){record?.Stop("attestation",SeatTurnRecord.Describe(e));throw;}
            cancel.ThrowIfCancellationRequested();
            Require(ResumeThread(thread)==1,"resume attested seat");
            // Anonymous pipes are synchronous Windows handles. Use independent threads for both
            // directions so a child filling stdout before reading stdin cannot block cancellation.
            capture=Task.Run(()=>NativeTranscript.CaptureAsync(seat.Family,output,error,exit.Task,CancellationToken.None,record?.Output,mounted));
            writing=Task.Run(async ()=>{
                try {await input.WriteAsync(Encoding.UTF8.GetBytes(prompt));}
                finally {input.Dispose();}
            });
            if(await SeatEnding.ExitAsync(()=>{watch.Look();return ExitCode(process);},cancel) is {} code)
            {
                if(record!=null)record.ExitCode=code;
                exit.TrySetResult(code);exited=true;
            }
            else outcome=Cancelled();
        }
        catch(OperationCanceledException) when(cancel.IsCancellationRequested){outcome=Cancelled();}
        catch(Exception e) when(BoundaryFailure(e)){record?.Stop("job",SeatTurnRecord.Describe(e));outcome=Refuse();}
        finally
        {
            // Terminate even on normal leader exit. A descendant can still own a pipe endpoint.
            clean=await StopTreeAsync(job,watch,measured,unproven);
            exit.TrySetResult(1);
        }
        if(capture!=null && writing!=null)
        {
            var io=Task.WhenAll(writing,capture);
            try
            {
                await io.WaitAsync(TimeSpan.FromSeconds(3));
                if(exited)outcome=await capture;
            }
            catch(Exception e) when(e is TimeoutException || BoundaryFailure(e))
            {
                _=io.ContinueWith(static t=>_ = t.Exception,CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
                if(exited){record?.Stop("job",e is TimeoutException?"standard input or output did not finish within 3 s of the exit":SeatTurnRecord.Describe(e));
                    outcome=WindowsTurnLauncher.Stop(TurnStatus.Failed,"runtime.io_failed");}
            }
        }
        return SeatEnding.Replacement(clean,cancel.IsCancellationRequested,outcome,capture is {IsCompletedSuccessfully:true}?capture.Result:null)??outcome;
    }

    // Null while the process runs.
    static int? ExitCode(SafeProcessHandle process)
    {
        uint state=WaitForSingleObject(process,0);
        if(state==258)return null;
        Require(state==0,"wait for client exit");
        Require(GetExitCodeProcess(process,out uint code),"read client exit status");
        return unchecked((int)code);
    }

    // The processes that Windows counts in the job and its child jobs. One that is ending is counted until it has gone or the job is terminated.
    static IReadOnlyCollection<uint> Processes(SafeFileHandle job)
    {
        const int Kind=3,Ids=8; // JobObjectBasicProcessIdList: two DWORD counts, then ULONG_PTR numbers.
        var data=new byte[Ids+SeatReply.MaxProcesses*sizeof(ulong)];
        Require(QueryProcesses(job,Kind,data,data.Length,0),"list the job's processes");
        return [..Enumerable.Range(0,BitConverter.ToInt32(data,4)).Select(i=>(uint)BitConverter.ToUInt64(data,Ids+i*sizeof(ulong))).Where(pid=>pid!=0)];
    }

    static async Task<bool> StopTreeAsync(SafeFileHandle job,SeatJobWatch? watch,Action<SeatMetrics>? measured,Action<SeatCleanup>? unproven)
    {
        if(!await SeatEnding.StopTreeAsync(new JobTree(job),watch,unproven))return false;
        if(measured!=null && QueryAccounting(job,1,out var stats,Marshal.SizeOf<Accounting>(),0) && QueryLimits(job,9,out var limits,Marshal.SizeOf<JobLimits>(),0))
            measured(new SeatMetrics(stats.Total,checked((long)limits.PeakJob),checked((long)limits.PeakProcess)));
        return true;
    }

    sealed class JobTree(SafeFileHandle job) : ISeatJobTree
    {
        // At its limit of processes, Windows ends a new one and does not take it into the job.
        public void Seal()
        {
            Require(QueryLimits(job,9,out var limits,Marshal.SizeOf<JobLimits>(),0),"read the job's limits");
            limits.Basic.Active=1;
            Require(SetInformationJobObject(job,9,ref limits,Marshal.SizeOf<JobLimits>()),"close the job to new processes");
        }

        public IReadOnlyCollection<uint> Processes()=>SeatJob.Processes(job);

        public ISeatJobProcess? Open(uint pid)
        {
            const uint Access=0x00101000; // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
            const int NoProcess=87;
            var process=OpenProcess(Access,false,pid);
            try
            {
                if(process.IsInvalid && Marshal.GetLastPInvokeError()==NoProcess)return null;
                Require(!process.IsInvalid,"open a process of the job");
                Require(IsProcessInJob(process,job,out bool inside),"check a process of the job");
                if(!inside)return null;
                var opened=new JobProcess(process);
                process=null;
                return opened;
            }
            finally {process?.Dispose();}
        }

        public void Terminate()=>Require(TerminateJobObject(job,1),"end the job");

        public uint Active()
        {
            Require(QueryAccounting(job,1,out var stats,Marshal.SizeOf<Accounting>(),0),"count the job's processes");
            return stats.Active;
        }
    }

    // Windows sets a process handle only when the process has ended. To wait for that is its documented way to be sure of it (TerminateProcess).
    sealed class JobProcess(SafeProcessHandle process) : ISeatJobProcess
    {
        public bool Ended=>WaitForSingleObject(process,0)==0;
        public void Dispose()=>process.Dispose();
    }
}
