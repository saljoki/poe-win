using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Text;

namespace PoeWin;

public sealed class RepositoryTestFailure(string diagnostic, uint? workerExit = null, bool outputConnected = false) : Exception("Repository test failed")
{
    public string Diagnostic { get; }=diagnostic;
    // This diagnostic may be shown to an operator; keep child-supplied output separate.
    internal string? WorkerResult => workerExit.HasValue
        ? $"worker exit 0x{workerExit.Value:X8}, output pipe {(outputConnected ? "connected" : "unconnected")}" : null;
}

[SupportedOSPlatform("windows")]
internal sealed class TestOutput : IDisposable
{
    internal string Name { get; }="PoeWin.Test."+Guid.NewGuid().ToString("N");
    readonly NamedPipeServerStream server;
    readonly CancellationTokenSource lifetime=new();
    readonly Task<string> read;
    internal volatile bool Connected;

    internal TestOutput(string worker)
    {
        var acl=new PipeSecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),PipeAccessRights.FullControl,AccessControlType.Deny));
        foreach (var sid in new[]{new SecurityIdentifier(worker),new SecurityIdentifier("S-1-9-"+worker["S-1-5-".Length..])})
            acl.AddAccessRule(new PipeAccessRule(sid,PipeAccessRights.ReadWrite,AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null),PipeAccessRights.FullControl,AccessControlType.Allow));
        server=NamedPipeServerStreamAcl.Create(Name,PipeDirection.In,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous|PipeOptions.FirstPipeInstance,16384,0,acl);
        read=Read();
    }

    async Task<string> Read()
    {
        await server.WaitForConnectionAsync(lifetime.Token);
        Connected=true;
        using var reader=new StreamReader(server,Encoding.UTF8,leaveOpen:true);
        return await SubscriptionCli.ReadTail(reader,lifetime.Token);
    }

    internal string Finish()
    {
        try { return read.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is IOException or TimeoutException) { return "Worker exited without diagnostics"; }
    }
    public void Dispose() { lifetime.Cancel(); server.Dispose(); lifetime.Dispose(); }
}
