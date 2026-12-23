using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Poe.Contracts;

namespace Poe.Runtime.Windows.Collaboration;

internal static partial class SeatJob
{
    // One turn of a client whose own package prepares the launch, as the seat's own account. The boundary is that of RunAsync:
    // the same token, folder, occupancy and scratch checks, the same suspended start inside a limited kill-on-close job, and the
    // same proof that the tree has ended. Two checks differ. The package checks the executable against its compiled-in pin, and
    // it checks the seat's own profile in place of the managed policy sources, which exist for Claude and Codex only.
    internal static async Task<TurnResult> RunContainedAsync(ContainedSeat seat,IContainedClient client,string prompt,CancellationToken cancel,
        Action<SeatMetrics>? measured=null,Action<IReadOnlyList<SeatProcess>>? seatBusy=null)
    {
        if(cancel.IsCancellationRequested)return Cancelled();
        if(!Environment.Is64BitProcess)return Refuse();
        using var pins=new Pins();
        ScratchLease? lease=null;
        bool cleanupFailed=false;
        TurnResult result;
        try
        {
            seat.Validate(DateTimeOffset.UtcNow);
            using var identity=WindowsIdentity.GetCurrent();
            var sid=new SecurityIdentifier(seat.AccountSid);
            var own=ObserveIdentity(identity);
            if(own.Sid!=sid.Value || own.Elevated || own.Admin || !own.Unsplit)return Refuse();
            string Folder(Environment.SpecialFolder name)
            {
                var value=Environment.GetFolderPath(name);
                pins.DirectoryPath(value);
                return value;
            }
            var profile=Folder(Environment.SpecialFolder.UserProfile);
            var local=Folder(Environment.SpecialFolder.LocalApplicationData);
            var roaming=Folder(Environment.SpecialFolder.ApplicationData);
            pins.DirectoryPath(Path.GetDirectoryName(seat.Executable)??throw new InvalidDataException("Missing image directory"));
            if(await SeatOccupancy.CheckAsync(new WindowsSeatProcessProbe(),(uint)Environment.ProcessId,seat.AccountSid,TimeSpan.FromSeconds(3),seatBusy,cancel) is { } busy)
                return busy;
            lease=ScratchLease.Create(local,sid);
            using var scratchPin=lease.PinForExecution();
            using var plan=client.Prepare(seat.Executable,profile,lease.Path,prompt,out string? refusal);
            if(plan is null)result=Refuse(refusal??"runtime.executable_changed");
            else
            {
                var values=new Dictionary<string,string?>(StringComparer.OrdinalIgnoreCase);
                foreach(var (key,value) in SeatEnvironment.Base(Environment.GetFolderPath(Environment.SpecialFolder.Windows),profile,roaming,local,lease.Path))values.Add(key,value);
                plan.ApplyEnvironment(values);
                result=await RunContainedInJobAsync(seat,plan,lease.Path,SeatEnvironment.Block(values),cancel,measured);
            }
        }
        catch(OperationCanceledException) when(cancel.IsCancellationRequested){result=Cancelled();}
        catch(Exception e) when(BoundaryFailure(e)){result=Refuse();}
        finally
        {
            if(lease!=null)
            {
                try{lease.Remove();}
                catch(Exception e) when(BoundaryFailure(e)){cleanupFailed=true;}
                finally {lease.Dispose();}
            }
        }
        return cleanupFailed?Unknown():result;
    }

    static async Task<TurnResult> RunContainedInJobAsync(ContainedSeat seat,IContainedPlan plan,string scratch,string environment,
        CancellationToken cancel,Action<SeatMetrics>? measured)
    {
        using var job=CreateJobObjectW(0,0);
        Require(!job.IsInvalid,"create contained job");
        var limits=new JobLimits {Basic=new BasicLimits {Flags=JobFlags,Active=seat.Limits.Processes},
            ProcessMemory=(nuint)seat.Limits.ProcessBytes,JobMemory=(nuint)seat.Limits.JobBytes};
        Require(SetInformationJobObject(job,9,ref limits,Marshal.SizeOf<JobLimits>()),"configure contained job");
        using var input=new AnonymousPipeServerStream(PipeDirection.Out,HandleInheritability.Inheritable);
        using var output=new AnonymousPipeServerStream(PipeDirection.In,HandleInheritability.Inheritable);
        using var error=new AnonymousPipeServerStream(PipeDirection.In,HandleInheritability.Inheritable);
        cancel.ThrowIfCancellationRequested();
        // Nothing waits between this and the start.
        if(plan.Confirm() is { } changed)return Refuse(changed);
        var child=StartSuspended(seat.Executable,[seat.Executable,..plan.Arguments],job,scratch,environment,input,output,error);
        using var process=child.Process;
        using var thread=child.Thread;
        var exit=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watching=new CancellationTokenSource();
        bool resumed=false,stopped=false;
        async Task<bool> StopAsync()
        {
            stopped=true;
            // Terminate even after a normal exit: a descendant can still hold a pipe or the scratch.
            bool clean=await StopTreeAsync(job,measured);
            await watching.CancelAsync();
            exit.TrySetResult(1);
            return clean;
        }
        async Task WatchAsync()
        {
            while(!watching.IsCancellationRequested)
            {
                uint state=WaitForSingleObject(process,0);
                if(state==0 && GetExitCodeProcess(process,out uint code)){exit.TrySetResult(unchecked((int)code));return;}
                // A wait that fails leaves the exit unknown. The tree is ended with the conversation or at the deadline.
                if(state!=258)return;
                await Task.Delay(30);
            }
        }
        var watch=Task.CompletedTask;
        TurnResult result;
        try
        {
            input.DisposeLocalCopyOfClientHandle();output.DisposeLocalCopyOfClientHandle();error.DisposeLocalCopyOfClientHandle();
            Attest(process,job,seat.AccountSid,seat.Executable,seat.Limits);
            plan.Dispose();
            cancel.ThrowIfCancellationRequested();
            uint suspended=ResumeThread(thread);
            resumed=suspended!=uint.MaxValue;
            Require(suspended==1,"resume attested contained seat");
            watch=WatchAsync();
            return await ContainedTurn.RunAsync(plan,input,output,error,exit.Task,StopAsync,cancel);
        }
        catch(OperationCanceledException) when(!resumed && cancel.IsCancellationRequested){result=Cancelled();}
        // Before resume nothing ran: refuse. After it the client may have reached its provider.
        catch(Exception e) when(BoundaryFailure(e)){result=resumed?WindowsTurnLauncher.Stop(TurnStatus.Unknown,"runtime.io_failed"):Refuse();}
        finally
        {
            if(!stopped && !await StopAsync())result=Unknown();
            await watch;
        }
        return result;
    }
}
