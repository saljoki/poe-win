using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Runtime.Versioning;

namespace PoeWin;

public sealed record AgentRole(string Sid, string Executable, string? Provider = null)
{
    internal static string ProviderFor(string role, string? provider) => (role, provider) switch
    {
        ("Author", null or "codex") => "codex",
        ("Reviewer", null or "claude") => "claude",
        ("Author" or "Reviewer", "antigravity") => "antigravity",
        _ => throw new InvalidDataException("Unknown subscription provider for the agent role")
    };

    // The agent account supplies the reason. ProviderStop keeps only a known code and a plain entry name.
    // Setup stops come from the Antigravity adapter and, with a "policy" or "version" reason, from the Codex author's
    // managed-configuration and audited-build checks (#72); any other setup answer stays an ordinary failure.
    internal static ProviderStop? RelayedStop(string role,string? configured,AgentAnswer answer)
    {
        if (answer.Ok) return null;
        string provider=AgentRole.ProviderFor(role,configured);
        bool setup=answer.Text=="setup" && (provider=="antigravity" ||
            role=="Author" && provider=="codex" && answer.Reason is { } reason &&
            (reason.StartsWith("policy:",StringComparison.Ordinal) || reason=="version" || reason.StartsWith("version:",StringComparison.Ordinal)));
        return answer.Text is "auth" or "limit" || setup ? new ProviderStop(provider,answer.Text,answer.Reason) : null;
    }

    internal static AgentRole Read(string home,string role)
    {
        _ = ProviderFor(role,null);
        var settings=JsonSerializer.Deserialize<AgentRole>(File.ReadAllText(Path.Combine(home,"agent-"+role,"role.json"))) ??
            throw new InvalidDataException("Missing agent profile");
        return settings with { Provider=ProviderFor(role,settings.Provider) };
    }
}
public sealed record AgentTicket(string Pipe, DateTimeOffset Expires);
public sealed record AgentAnswer(bool Ok,string Text,string? Reason=null);

[SupportedOSPlatform("windows")]
public static class AgentBroker
{
    const int Limit=8*1024*1024;
    static string DirectoryFor(string role) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "PoeWin",role is "Author" or "Reviewer" ? "agent-"+role : throw new ArgumentException("Unknown agent role"));
    static AgentRole Role(string role) => AgentRole.Read(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"PoeWin"),role);

    static async Task Send<T>(Stream stream,T message,CancellationToken cancel)
    {
        byte[] data=JsonSerializer.SerializeToUtf8Bytes(message);
        if (data.Length>Limit) throw new InvalidDataException("Agent request too large");
        byte[] size=new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(size,data.Length);
        await stream.WriteAsync(size,cancel); await stream.WriteAsync(data,cancel); await stream.FlushAsync(cancel);
    }
    static async Task<T> Receive<T>(Stream stream,CancellationToken cancel)
    {
        byte[] size=new byte[4]; await stream.ReadExactlyAsync(size,cancel);
        int n=BinaryPrimitives.ReadInt32LittleEndian(size);
        if (n<1 || n>Limit) throw new InvalidDataException("Invalid agent frame size");
        byte[] data=new byte[n]; await stream.ReadExactlyAsync(data,cancel);
        return JsonSerializer.Deserialize<T>(data) ?? throw new InvalidDataException("Invalid agent frame");
    }

    public static async Task<string> Request(string role,string prompt,CancellationToken cancel)
    {
        var settings=Role(role);
        var sid=new SecurityIdentifier(settings.Sid);
        var acl=new PipeSecurity(); acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),PipeAccessRights.FullControl,AccessControlType.Deny));
        foreach (var type in new[]{WellKnownSidType.LocalSystemSid,WellKnownSidType.BuiltinAdministratorsSid})
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(type,null),PipeAccessRights.FullControl,AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(sid,PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions,AccessControlType.Allow));
        string name="PoeWin."+Guid.NewGuid().ToString("N");
        await using var server=NamedPipeServerStreamAcl.Create(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,16384,16384,acl);
        string ticket=Path.Combine(DirectoryFor(role),"ticket.json");
        RunStore.Atomic(ticket,JsonSerializer.Serialize(new AgentTicket(name,DateTimeOffset.UtcNow.AddMinutes(12))));
        try
        {
            var info=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"schtasks.exe")) { UseShellExecute=false };
            foreach (string arg in new[]{"/Run","/TN","PoeWin-"+role}) info.ArgumentList.Add(arg);
            using var task=Process.Start(info) ?? throw new IOException("Could not start agent task");
            await task.WaitForExitAsync(cancel);
            if (task.ExitCode!=0) throw new InvalidOperationException("Agent task refused to start");
            await server.WaitForConnectionAsync(cancel);
            await Send(server,prompt,cancel);
            var result=await Receive<AgentAnswer>(server,cancel);
            if (AgentRole.RelayedStop(role,settings.Provider,result) is { } stop) throw stop;
            if (!result.Ok) throw new InvalidOperationException(role+" CLI did not complete; check that account's login");
            return result.Text;
        }
        finally { File.Delete(ticket); }
    }

    public static async Task Serve(string role)
    {
        var settings=Role(role);
        using var identity=WindowsIdentity.GetCurrent();
        if (identity.User?.Value!=settings.Sid || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Dedicated nonadministrator agent identity required");
        var ticket=JsonSerializer.Deserialize<AgentTicket>(File.ReadAllText(Path.Combine(DirectoryFor(role),"ticket.json")))!;
        if (!Regex.IsMatch(ticket.Pipe,@"\APoeWin\.[a-f0-9]{32}\z") || ticket.Expires<=DateTimeOffset.UtcNow)
            throw new InvalidDataException("Expired or invalid agent ticket");
        using var limit=new CancellationTokenSource(TimeSpan.FromMinutes(12));
        await using var client=new NamedPipeClientStream(".",ticket.Pipe,PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions,
            PipeOptions.Asynchronous,TokenImpersonationLevel.Identification,HandleInheritability.None);
        await client.ConnectAsync(5000,limit.Token);
        var owner=client.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner==null || !(owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)))
            throw new UnauthorizedAccessException("Unexpected coordinator pipe owner");
        string prompt=await Receive<string>(client,limit.Token);
        try
        {
            if (settings.Provider=="antigravity") AntigravityCli.CheckProfile(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            if (role=="Author" && AgentRole.ProviderFor(role,settings.Provider)=="codex") CodexAuthorPolicy.Check(new Poe.Runtime.Windows.Collaboration.WindowsManagedPolicyProbe(settings.Sid));
            var disconnected=client.ReadAsync(new byte[1],limit.Token).AsTask();
            var response=SubscriptionCli.Invoke(role,settings.Executable,prompt,limit.Token,settings.Provider);
            if (await Task.WhenAny(response,disconnected)==disconnected)
            {
                await limit.CancelAsync();
                try { await response; } catch (OperationCanceledException) { }
                throw new OperationCanceledException("Coordinator disconnected");
            }
            await Send(client,new AgentAnswer(true,await response),limit.Token);
        }
        catch (ProviderStop stop) { await Send(client,new AgentAnswer(false,stop.Status,stop.Reason),limit.Token); }
        catch (OperationCanceledException) { throw; }
        catch { await Send(client,new AgentAnswer(false,"CLI failed"),limit.Token); throw; }
    }

}
