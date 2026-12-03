using System.Buffers.Binary;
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

// The coordinator owns the local server and the seat connects as a client, as in AgentBroker.
// The fixed seat task is activated out of band; no password crosses this interface.
internal static class SeatBroker
{
    static readonly TimeSpan StopVerification=TimeSpan.FromSeconds(10);
    static TurnResult Unverified()=>WindowsTurnLauncher.Stop(TurnStatus.Unknown,"runtime.cleanup_unverified");

    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint pid);

    [SupportedOSPlatform("windows")]
    internal static async Task<TurnResult> RequestAsync(WindowsSeat seat,TurnRequest request,
        string brokerImage,Func<string,CancellationToken,Task> activate,CancellationToken ct)
    {
        using var host=WindowsIdentity.GetCurrent();
        var hostSid=host.User??throw new UnauthorizedAccessException();
        var seatSid=new SecurityIdentifier(seat.AccountSid);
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
        bool sent=false;
        try
        {
            await activate(name,ct).WaitAsync(ct);
            await pipe.WaitForConnectionAsync(ct);
            byte[] ready=new byte[1];
            await pipe.ReadExactlyAsync(ready,ct);
            SecurityIdentifier? peer=null;
            pipe.RunAsClient(()=>{using var identity=WindowsIdentity.GetCurrent();peer=identity.User;});
            if(ready[0]!=1 || peer!=seatSid || !GetNamedPipeClientProcessId(pipe.SafePipeHandle,out uint pid))
                return WindowsTurnLauncher.Stop(TurnStatus.Denied,"runtime.attestation_failed");
            using var broker=Process.GetProcessById(checked((int)pid));
            // Same-account processes may open their ticket. Require the expected trusted broker image.
            if(!string.Equals(broker.MainModule?.FileName,brokerImage,StringComparison.OrdinalIgnoreCase))
                return WindowsTurnLauncher.Stop(TurnStatus.Denied,"runtime.attestation_failed");
            sent=true;
            await WriteAsync(pipe,request,ct);
            using var read=new CancellationTokenSource();
            var reply=RoomPipeFrame.ReadAsync<TurnResult>(pipe,read.Token);
            try
            {
                return await reply.WaitAsync(ct);
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested)
            {
                read.CancelAfter(StopVerification);
                // Keep the connection alive until the seat returns proof of job cleanup.
                await pipe.WriteAsync(new byte[]{1},read.Token);
                await pipe.FlushAsync(read.Token);
                return await reply;
            }
            finally { await read.CancelAsync(); }
        }
        catch(Exception ex) when(ex is IOException or OperationCanceledException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or Win32Exception or ContractException)
        {
            if(sent) return Unverified();
            if(ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            return WindowsTurnLauncher.Stop(TurnStatus.Denied,"runtime.attestation_failed");
        }
    }

    [SupportedOSPlatform("windows")]
    internal static async Task ServeFixtureAsync(string pipeName,string hostSid,WindowsSeat seat,RoomPrompt renderer,
        Func<string,CancellationToken,Task<TurnResult>> run,CancellationToken workerShutdown)
    {
        seat.Validate(DateTimeOffset.UtcNow,fixture:true);
        if(!pipeName.StartsWith("PoeRooms.",StringComparison.Ordinal) || !Guid.TryParseExact(pipeName[9..],"N",out _))
            throw new ArgumentException("Invalid Rooms ticket");
        using var identity=WindowsIdentity.GetCurrent();
        if(identity.User?.Value!=seat.AccountSid || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Unprivileged enrolled seat required");
        using var bound=CancellationTokenSource.CreateLinkedTokenSource(workerShutdown);
        bound.CancelAfter(TimeSpan.FromMinutes(12)+StopVerification);
        await using var pipe=new NamedPipeClientStream(".",pipeName,PipeAccessRights.ReadWrite|PipeAccessRights.ReadPermissions,
            PipeOptions.Asynchronous,TokenImpersonationLevel.Identification,HandleInheritability.None);
        await pipe.ConnectAsync(5000,bound.Token);
        if((pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier)?.Value!=hostSid)
            throw new UnauthorizedAccessException("Unexpected Rooms coordinator");
        await pipe.WriteAsync(new byte[]{1},bound.Token);
        var request=await RoomPipeFrame.ReadAsync<TurnRequest>(pipe,bound.Token);
        if(request.AgentId!=seat.AgentId || request.Mode!=RoomMode.Roundtable || request.AllowedCapabilities.Any(c=>c!=Capability.StructuredResponse))
            throw new UnauthorizedAccessException("Request outside enrollment");
        using var controlRead=CancellationTokenSource.CreateLinkedTokenSource(bound.Token);
        var stop=pipe.ReadAsync(new byte[1],controlRead.Token).AsTask();
        try
        {
            var result=await ExecuteTurnAsync(request,renderer,run,stop,bound.Token);
            await WriteAsync(pipe,result,bound.Token);
        }
        finally
        {
            await controlRead.CancelAsync();
            try { await stop; } catch(OperationCanceledException) when(controlRead.IsCancellationRequested) { }
        }
    }

    internal static async Task<TurnResult> ExecuteTurnAsync(TurnRequest request,RoomPrompt renderer,
        Func<string,CancellationToken,Task<TurnResult>> run,Task stop,CancellationToken shutdown)
    {
        var budget=request.DeadlineUtc-DateTimeOffset.UtcNow;
        if(budget<=TimeSpan.Zero) return WindowsTurnLauncher.Stop(TurnStatus.TimedOut,"runtime.deadline");
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(720,budget.TotalSeconds)));
        using var turn=CancellationTokenSource.CreateLinkedTokenSource(shutdown,deadline.Token);
        string prompt;
        try { prompt=renderer.Render(request); }
        catch(ContractException e) when(e.Code is ErrorCode.Denied or ErrorCode.TooLarge)
        {
            return WindowsTurnLauncher.Stop(TurnStatus.Denied,e.Code==ErrorCode.Denied?"runtime.prompt_rejected":"runtime.prompt_too_large");
        }
        if(deadline.IsCancellationRequested || request.DeadlineUtc<=DateTimeOffset.UtcNow)
            return WindowsTurnLauncher.Stop(TurnStatus.TimedOut,"runtime.deadline");
        if(stop.IsCompleted || shutdown.IsCancellationRequested)
            return WindowsTurnLauncher.Stop(TurnStatus.Cancelled,"runtime.cancelled");
        var execution=run(prompt,turn.Token);
        if(await Task.WhenAny(execution,stop)==stop) await turn.CancelAsync();
        var result=await execution;
        return deadline.IsCancellationRequested && result.Status!=TurnStatus.Unknown
            ? WindowsTurnLauncher.Stop(TurnStatus.TimedOut,"runtime.deadline") : result;
    }

    static async Task WriteAsync<T>(Stream pipe,T value,CancellationToken ct) where T:IContract
    {
        byte[] payload=Wire.Encode(value);
        if(payload.Length>Wire.MaxFrameBytes) throw new ContractException(ErrorCode.TooLarge);
        byte[] size=new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(size,payload.Length);
        await pipe.WriteAsync(size,ct); await pipe.WriteAsync(payload,ct); await pipe.FlushAsync(ct);
    }
}
