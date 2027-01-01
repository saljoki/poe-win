using System.Buffers.Binary;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

// What a worker sends back: the processes of its client's job, each time there is a new one, and last the turn's result.
internal sealed record SeatReply(ImmutableArray<uint> Processes,TurnResult? Result) : IContract
{
    internal const int MaxProcesses=2*SeatLimits.MaxProcesses; // More than a job can have.
    public void Validate()
    {
        if(Processes.IsDefault || Processes.Length>MaxProcesses || Processes.Contains(0u) || Processes.IsEmpty==(Result is null))
            throw new ContractException(ErrorCode.InvalidInput);
        Result?.Validate();
    }
}

// One turn of a worker. joined is given the processes of the client's job (SeatLaunchRecorder.Joined).
internal delegate Task<TurnResult> SeatRun(string prompt,SeatTools? tools,Action<IReadOnlyCollection<uint>> joined,CancellationToken cancel);

// The coordinator owns the local server and the seat connects as a client, as in AgentBroker.
// The fixed seat task is activated out of band; no password crosses this interface.
internal static class SeatBroker
{
    internal static readonly TimeSpan StopVerification=TimeSpan.FromSeconds(10);
    static TurnResult Unverified()=>WindowsTurnLauncher.Stop(TurnStatus.Unknown,"runtime.cleanup_unverified");

    static readonly TimeSpan ConnectBound=TimeSpan.FromSeconds(60),ReportBound=TimeSpan.FromSeconds(1),RecordAgain=TimeSpan.FromSeconds(1);
    const uint QueryLimited=0x1000; // PROCESS_QUERY_LIMITED_INFORMATION

    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint pid);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern SafeProcessHandle OpenProcess(uint access,bool inherit,uint pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool QueryFullProcessImageNameW(SafeProcessHandle process,uint flags,System.Text.StringBuilder path,ref int chars);
    [DllImport("kernel32.dll")] static extern nint GetCurrentProcess();
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern bool GetKernelObjectSecurity(nint handle,uint information,byte[]? descriptor,uint length,out uint needed);
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern bool SetKernelObjectSecurity(nint handle,uint information,byte[] descriptor);

    // Decision 16, host side: the image path of the pipe client, read through a handle opened with
    // only PROCESS_QUERY_LIMITED_INFORMATION. A worker that did not grant that right yields null.
    [SupportedOSPlatform("windows")]
    internal static string? ClientImage(uint pid)
    {
        using var process=OpenProcess(QueryLimited,false,pid);
        if(process.IsInvalid)return null;
        int chars=32768;
        var path=new System.Text.StringBuilder(chars);
        return QueryFullProcessImageNameW(process,0,path,ref chars) ? path.ToString() : null;
    }

    // Decision 16, worker side: before it connects, the worker adds one entry to its own process
    // DACL that gives the host account PROCESS_QUERY_LIMITED_INFORMATION and nothing else.
    [SupportedOSPlatform("windows")]
    internal static void GrantImageQuery(SecurityIdentifier host)
    {
        const uint Dacl=4;
        nint self=GetCurrentProcess();
        GetKernelObjectSecurity(self,Dacl,null,0,out uint needed);
        if(needed==0)throw new Win32Exception(Marshal.GetLastPInvokeError(),"read worker process DACL size");
        var bytes=new byte[needed];
        if(!GetKernelObjectSecurity(self,Dacl,bytes,needed,out _))throw new Win32Exception(Marshal.GetLastPInvokeError(),"read worker process DACL");
        var descriptor=new RawSecurityDescriptor(bytes,0);
        var dacl=descriptor.DiscretionaryAcl??throw new UnauthorizedAccessException("Worker process has no DACL");
        dacl.InsertAce(dacl.Count,new CommonAce(AceFlags.None,AceQualifier.AccessAllowed,(int)QueryLimited,host,false,null));
        descriptor.DiscretionaryAcl=dacl;
        var updated=new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(updated,0);
        if(!SetKernelObjectSecurity(self,Dacl,updated))throw new Win32Exception(Marshal.GetLastPInvokeError(),"grant host image query");
    }

    // Activation, connection and the worker's ready byte share one bound. When the bound expires the
    // OperationCanceledException leaves with the caller's token not cancelled, which RequestAsync
    // reports as Denied / runtime.attestation_failed; the caller's own cancellation stays its own.
    internal static async Task<bool> ConnectAsync(Func<CancellationToken,Task> activate,Func<CancellationToken,Task> connect,
        Stream pipe,TimeSpan bound,CancellationToken ct)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(bound);
        await activate(limit.Token).WaitAsync(limit.Token);
        await connect(limit.Token);
        byte[] ready=new byte[1];
        await pipe.ReadExactlyAsync(ready,limit.Token);
        return ready[0]==1;
    }

    [SupportedOSPlatform("windows")]
    internal static Task<TurnResult> RequestAsync(WindowsSeat seat,TurnRequest request,SeatTools? tools,
        string brokerImage,Func<string,CancellationToken,Task> activate,SeatLaunchRecorder? recorder,CancellationToken ct)=>
        RequestAsync(seat.AccountSid,request,tools,brokerImage,activate,recorder,ct);

    // recorder is given the authenticated worker's process before anything is sent to it, so before it can start a client, and then the
    // processes that the worker reports. The worker alone holds the client's kill-on-close job: when the worker goes, Windows ends the client.
    [SupportedOSPlatform("windows")]
    internal static async Task<TurnResult> RequestAsync(string accountSid,TurnRequest request,SeatTools? tools,
        string brokerImage,Func<string,CancellationToken,Task> activate,SeatLaunchRecorder? recorder,CancellationToken ct)
    {
        if((tools!=null)!=request.AllowedCapabilities.Contains(Capability.ReadOnlyTools))throw new ArgumentException("The room tools go with a request that allows them",nameof(tools));
        using var host=WindowsIdentity.GetCurrent();
        var hostSid=host.User??throw new UnauthorizedAccessException();
        var seatSid=new SecurityIdentifier(accountSid);
        if (seatSid==hostSid) return WindowsTurnLauncher.Stop(TurnStatus.Denied,"runtime.attestation_failed");
        var acl=new PipeSecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.SetOwner(hostSid);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),PipeAccessRights.FullControl,AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(hostSid,PipeAccessRights.FullControl,AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(seatSid,PipeAccessRights.ReadWrite|PipeAccessRights.ReadPermissions,AccessControlType.Allow));
        string name="PoeRooms."+Guid.NewGuid().ToString("N");
        await using var pipe=NamedPipeServerStreamAcl.Create(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous|PipeOptions.FirstPipeInstance,8192,8192,acl);
        return await ExchangeAsync(async ()=>{
            // A worker that never connects, or connects and stays silent, is refused before anything is sent.
            bool ready=await ConnectAsync(token=>activate(name,token),pipe.WaitForConnectionAsync,pipe,ConnectBound,ct);
            SecurityIdentifier? peer=null;
            pipe.RunAsClient(()=>{using var identity=WindowsIdentity.GetCurrent();peer=identity.User;});
            if(!ready || peer!=seatSid || !GetNamedPipeClientProcessId(pipe.SafePipeHandle,out uint pid))return null;
            // Same-account processes may open their ticket. Require the expected trusted broker image,
            // read without administrator rights (decision 16).
            return string.Equals(ClientImage(pid),brokerImage,StringComparison.OrdinalIgnoreCase) ? pid : null;
        },pipe,request,tools,recorder,ct);
    }

    // worker authenticates the worker at the other end of the pipe and gives its process, or null for one that is refused. Only
    // after recorder has taken that process is the turn sent. Tests call it with a stand-in for both ends.
    internal static async Task<TurnResult> ExchangeAsync(Func<Task<uint?>> worker,Stream pipe,TurnRequest request,SeatTools? tools,
        SeatLaunchRecorder? recorder,CancellationToken ct)
    {
        bool sent=false;
        try
        {
            if(await worker() is not {} pid)return WindowsTurnLauncher.Stop(TurnStatus.Denied,"runtime.attestation_failed");
            recorder?.Started(pid);
            sent=true;
            await WriteAsync(pipe,request,ct);
            if(tools!=null)await WriteAsync(pipe,tools,ct);
            return await ReplyAsync(pipe,recorder,StopVerification,ct);
        }
        catch(Exception ex) when(ex is IOException or OperationCanceledException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or Win32Exception or ContractException or InvalidDataException)
        {
            if(sent) return Unverified();
            if(ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            return WindowsTurnLauncher.Stop(TurnStatus.Denied,"runtime.attestation_failed");
        }
    }

    // Reads the worker's answer. A stop is passed on to the worker, which then has the time in verification to answer.
    internal static async Task<TurnResult> ReplyAsync(Stream pipe,SeatLaunchRecorder? recorder,TimeSpan verification,CancellationToken ct)
    {
        using var read=new CancellationTokenSource();
        var reply=AnswerAsync(pipe,recorder,read.Token);
        try
        {
            return await reply.WaitAsync(ct);
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested)
        {
            read.CancelAfter(verification);
            // Keep the connection alive until the seat returns proof of job cleanup.
            // A worker that has answered may be gone by now. Its answer is still in the pipe.
            try
            {
                await pipe.WriteAsync(new byte[]{1},read.Token);
                await pipe.FlushAsync(read.Token);
            }
            catch(IOException) { }
            return await reply;
        }
        finally { await read.CancelAsync(); }
    }

    // Everything the worker says up to its answer. What the record does not take of its processes is tried again every second, and once more
    // when the worker has answered or gone. It never costs the turn its answer: the record has the worker itself since before the turn.
    static async Task<TurnResult> AnswerAsync(Stream pipe,SeatLaunchRecorder? recorder,CancellationToken ct)
    {
        HashSet<uint> processes=[];
        void Record()
        {
            if(processes.Count==0)return;
            try { recorder?.Joined(processes); processes=[]; }
            catch(Exception e) when(e is not OutOfMemoryException) { }
        }
        try
        {
            while(true)
            {
                var next=RoomPipeFrame.ReadAsync<SeatReply>(pipe,ct);
                while(processes.Count!=0 && await Task.WhenAny(next,Task.Delay(RecordAgain,CancellationToken.None))!=next)Record();
                var said=await next;
                processes.UnionWith(said.Processes);
                if(said.Result is {} result)return result;
                Record();
            }
        }
        finally { Record(); }
    }

    [SupportedOSPlatform("windows")]
    internal static Task ServeFixtureAsync(string pipeName,string hostSid,WindowsSeat seat,RoomPrompt renderer,
        SeatRun run,CancellationToken workerShutdown) =>
        ServeAsync(pipeName,hostSid,seat,renderer,run,workerShutdown,fixture:true);

    [SupportedOSPlatform("windows")]
    internal static Task ServeAsync(string pipeName,string hostSid,WindowsSeat seat,RoomPrompt renderer,
        SeatRun run,CancellationToken workerShutdown,bool fixture)
    {
        seat.Validate(DateTimeOffset.UtcNow,fixture);
        return ServeAsync(pipeName,hostSid,seat.AccountSid,request=>seat.Accepts(request,fixture),renderer,run,workerShutdown);
    }

    [SupportedOSPlatform("windows")]
    internal static Task ServeContainedAsync(string pipeName,string hostSid,ContainedSeat seat,RoomPrompt renderer,
        Func<string,CancellationToken,Task<TurnResult>> run,CancellationToken workerShutdown)
    {
        seat.Validate(DateTimeOffset.UtcNow);
        return ServeAsync(pipeName,hostSid,seat.AccountSid,seat.Accepts,renderer,(prompt,_,_,ct)=>run(prompt,ct),workerShutdown);
    }

    [SupportedOSPlatform("windows")]
    static async Task ServeAsync(string pipeName,string hostSid,string accountSid,Func<TurnRequest,bool> accepts,RoomPrompt renderer,
        SeatRun run,CancellationToken workerShutdown)
    {
        if(!pipeName.StartsWith("PoeRooms.",StringComparison.Ordinal) || !Guid.TryParseExact(pipeName[9..],"N",out _))
            throw new ArgumentException("Invalid Rooms ticket");
        using var identity=WindowsIdentity.GetCurrent();
        if(identity.User?.Value!=accountSid || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Unprivileged enrolled seat required");
        GrantImageQuery(new SecurityIdentifier(hostSid));
        using var bound=CancellationTokenSource.CreateLinkedTokenSource(workerShutdown);
        bound.CancelAfter(TimeSpan.FromMinutes(12)+StopVerification);
        await using var pipe=new NamedPipeClientStream(".",pipeName,PipeAccessRights.ReadWrite|PipeAccessRights.ReadPermissions,
            PipeOptions.Asynchronous,TokenImpersonationLevel.Identification,HandleInheritability.None);
        await pipe.ConnectAsync(5000,bound.Token);
        if((pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier)?.Value!=hostSid)
            throw new UnauthorizedAccessException("Unexpected Rooms coordinator");
        await pipe.WriteAsync(new byte[]{1},bound.Token);
        var request=await RoomPipeFrame.ReadAsync<TurnRequest>(pipe,bound.Token);
        if(!accepts(request))throw new UnauthorizedAccessException("Request outside enrollment");
        var tools=request.AllowedCapabilities.Contains(Capability.ReadOnlyTools) ? await RoomPipeFrame.ReadAsync<SeatTools>(pipe,bound.Token) : null;
        using var controlRead=CancellationTokenSource.CreateLinkedTokenSource(bound.Token);
        var stop=pipe.ReadAsync(new byte[1],controlRead.Token).AsTask();
        try
        {
            // The job's own loop reports, and has ended before the result is there: one writer at a time.
            // A host that does not read must not keep that loop from a stop.
            void Joined(IReadOnlyCollection<uint> processes)
            {
                if(!pipe.WriteAsync(Frame(new SeatReply([..processes],null)),bound.Token).AsTask().Wait(ReportBound))throw new IOException("The host does not read");
            }
            var result=await ExecuteTurnAsync(request,renderer,(prompt,ct)=>run(prompt,tools,Joined,ct),stop,bound.Token);
            await WriteAsync(pipe,new SeatReply([],result),bound.Token);
        }
        finally
        {
            await controlRead.CancelAsync();
            try { await stop; } catch(OperationCanceledException) when(controlRead.IsCancellationRequested) { }
        }
    }

    internal static async Task<TurnResult> ExecuteTurnAsync(TurnRequest request,RoomPrompt renderer,
        Func<string,CancellationToken,Task<TurnResult>> run,Task stop,CancellationToken shutdown,TimeProvider? clock=null)
    {
        clock??=TimeProvider.System;
        var budget=request.DeadlineUtc-clock.GetUtcNow();
        if(budget<=TimeSpan.Zero) return WindowsTurnLauncher.Stop(TurnStatus.TimedOut,"runtime.deadline");
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(720,budget.TotalSeconds)),clock);
        using var turn=CancellationTokenSource.CreateLinkedTokenSource(shutdown,deadline.Token);
        string prompt;
        try { prompt=renderer.Render(request); }
        catch(ContractException e) when(e.Code is ErrorCode.Denied or ErrorCode.TooLarge)
        {
            return WindowsTurnLauncher.Stop(TurnStatus.Denied,e.Code==ErrorCode.Denied?"runtime.prompt_rejected":"runtime.prompt_too_large");
        }
        if(deadline.IsCancellationRequested || request.DeadlineUtc<=clock.GetUtcNow())
            return WindowsTurnLauncher.Stop(TurnStatus.TimedOut,"runtime.deadline");
        if(stop.IsCompleted || shutdown.IsCancellationRequested)
            return WindowsTurnLauncher.Stop(TurnStatus.Cancelled,"runtime.cancelled");
        var execution=run(prompt,turn.Token);
        if(await Task.WhenAny(execution,stop)==stop) await turn.CancelAsync();
        var result=await execution;
        return deadline.IsCancellationRequested && !WindowsTurnLauncher.Kept(result.Status)
            ? WindowsTurnLauncher.Stop(TurnStatus.TimedOut,"runtime.deadline") : result;
    }

    static byte[] Frame<T>(T value) where T:IContract
    {
        byte[] payload=Wire.Encode(value),size=new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size,payload.Length);
        return [..size,..payload];
    }

    static async Task WriteAsync<T>(Stream pipe,T value,CancellationToken ct) where T:IContract
    {
        await pipe.WriteAsync(Frame(value),ct); await pipe.FlushAsync(ct);
    }
}
