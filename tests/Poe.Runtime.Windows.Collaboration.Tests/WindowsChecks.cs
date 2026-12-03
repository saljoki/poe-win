using Microsoft.Win32.SafeHandles;
using Poe.Contracts;
using Poe.Runtime.Windows.Collaboration;
using System.Security.Cryptography;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Poe.Rooms.BoundaryFixture;

// Fixed OS primitives only. No command, path, account, provider or payload
// is accepted from the caller. A failed OS check terminates the fixture.
[SupportedOSPlatform("windows")]
internal static class WindowsChecks
{
    static readonly SecurityIdentifier Admin = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    const string Text = "Synthetic room boundary fixture";

    internal static async Task Run()
    {
        using var operatorIdentity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(operatorIdentity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("An elevated administrator on an isolated disposable Windows machine is required");
        FixtureAccount.RequireStandaloneMachine();
        using var roomA = FixtureAccount.Create();
        using var peerA = FixtureAccount.Create();
        using var roomB = FixtureAccount.Create();
        Program.Require(new[]{roomA.Sid,peerA.Sid,roomB.Sid}.Distinct().Count()==3, "each room-agent pair has a distinct ordinary Windows SID");
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!Path.IsPathFullyQualified(programs) || Path.GetPathRoot(programs)?.Length != 3)
            throw new InvalidDataException("A local Program Files directory is required");
        for (var part = new DirectoryInfo(programs); part != null; part = part.Parent)
            if (part.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Linked Program Files directory");
        var root = new DirectoryInfo(Path.Combine(programs, "PoeC05-fixture-" + Guid.NewGuid().ToString("N")));
        const string sessionFile = "operator.session";
        const string probeFile = "provider-api-probe.ps1";
        var session = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string[] files = ["publisher.canary","control.canary","ledger.canary",sessionFile,
            "room-a-author.packet","room-a-peer.packet","room-b-author.packet",
            "room-a-author.login","room-a-peer.login","room-b-author.login"];
        if (root.Exists) throw new IOException("Fixture directory already exists");
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] {Admin, SystemSid})
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        foreach (var sid in new[] {roomA.Sid,peerA.Sid,roomB.Sid})
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Traverse, AccessControlType.Allow));
        root.Create(acl);
        try
        {
            foreach (var name in files) File.WriteAllText(Path.Combine(root.FullName, name), name==sessionFile ? session : Text);
            var pairs=new[]{(Account:roomA,Name:"room-a-author"),(Account:peerA,Name:"room-a-peer"),(Account:roomB,Name:"room-b-author")};
            Program.ProbeFinalGrants(pairs,pair=>
            {
                AllowRead(pair.Name+".packet",pair.Account.Sid);
                AllowRead(pair.Name+".login",pair.Account.Sid);
            },pair=>Probe(pair.Account,pair.Name));
            Program.Require(files.All(name => File.ReadAllText(Path.Combine(root.FullName, name)) == (name==sessionFile ? session : Text)),
                "operator retained every protected file and original contents");
            // CreateProcessWithLogonW limits a credentialed command line to 1,024 characters.
            // The ordinary SID receives read-only access to the fixed probe, never to the session secret.
            var probePath=Path.Combine(root.FullName,probeFile);
            File.WriteAllText(probePath,WindowsApiDrill.ProbeScript);
            AllowRead(probeFile,roomA.Sid);
            await WindowsApiDrill.Run(roomA,Path.Combine(root.FullName,sessionFile),session,probePath);
            await PipeProbe(roomA, roomB);
            await WindowsJobDrill.Run();
        }
        finally
        {
            foreach (var name in files.Append(probeFile).Append("created.fixture").Append("renamed.fixture")) File.Delete(Path.Combine(root.FullName, name));
            root.Delete(); // A foreign entry prevents deletion. Never recurse under elevation.
        }

        void AllowRead(string name, SecurityIdentifier sid)
        {
            var file = new FileInfo(Path.Combine(root.FullName,name));
            var permissions = file.GetAccessControl();
            permissions.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.Read,AccessControlType.Allow));
            file.SetAccessControl(permissions);
        }

        void Probe(FixtureAccount user, string own)
        {
            WindowsIdentity.RunImpersonated(user.Token, () =>
            {
                using var current = WindowsIdentity.GetCurrent();
                Program.Require(current.User == user.Sid && !new WindowsPrincipal(current).IsInRole(WindowsBuiltInRole.Administrator),
                    own + " opened under its expected standard SID");
                ExpectDenied(() => { using var file = new FileStream(Path.Combine(root.FullName,"created.fixture"),FileMode.CreateNew,FileAccess.Write); },
                    own + " denied new file in protected directory");
                foreach (string name in files)
                {
                    string path = Path.Combine(root.FullName,name);
                    if (name == own+".packet" || name == own+".login") Program.Require(File.ReadAllText(path) == Text, "allowed read of " + name);
                    else ExpectDenied(() => { using var file = File.OpenRead(path); }, "denied read of " + name);
                    ExpectDenied(() => { using var file = File.Open(path,FileMode.Open,FileAccess.Write); }, "denied write of " + name);
                    ExpectDenied(() => File.Delete(path), "denied delete of " + name);
                    // File.Move probes existence first and reports a hidden file as missing.
                    // Ask Windows to rename the known canary, then check the actual access decision.
                    if (MoveFileExW(path,Path.Combine(root.FullName,"renamed.fixture"),0))
                        throw new InvalidDataException("Unexpected rename of " + name);
                    int renameError=Marshal.GetLastWin32Error();
                    Program.Require(renameError==5,"denied rename of " + name + " (Win32 " + renameError + ")");
                }
            });
        }
    }

    [DllImport("kernel32.dll", ExactSpelling=true, CharSet=CharSet.Unicode, SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string existing,string destination,uint flags);

    static void ExpectDenied(Action action, string label)
    {
        try { action(); }
        catch (UnauthorizedAccessException) { Console.WriteLine("PASS " + label); return; }
        throw new InvalidDataException(label + " unexpectedly succeeded");
    }

    static async Task PipeProbe(FixtureAccount allowed, FixtureAccount other)
    {
        const PipeAccessRights access = PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions;
        string name = "Poe.C05.Fixture." + Guid.NewGuid().ToString("N");
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true,false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
            PipeAccessRights.FullControl,AccessControlType.Deny));
        foreach (var sid in new[] {Admin,SystemSid})
            security.AddAccessRule(new PipeAccessRule(sid,PipeAccessRights.FullControl,AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(allowed.Sid, access,AccessControlType.Allow));
        using var server = NamedPipeServerStreamAcl.Create(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,4096,4096,security);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task connected = server.WaitForConnectionAsync(deadline.Token);

        NamedPipeClientStream Client() => new(".",name,access,PipeOptions.None,TokenImpersonationLevel.Identification,HandleInheritability.None);
        WindowsIdentity.RunImpersonated(other.Token, () =>
            ExpectDenied(() => { using var wrong = Client(); wrong.Connect(1000); }, "unregistered SID denied by pipe DACL"));

        var command=new RoomCommand(1,Guid.NewGuid());
        var packet=Wire.Encode(command);
        using var client = WindowsIdentity.RunImpersonated(allowed.Token, () =>
        {
            var c = Client();
            try
            {
                c.Connect(1000);
                c.WriteByte(0x42);
                c.Write(Program.Frame(packet.Length,packet));
                return c; // Leave the client open while the server checks the last writer's SID.
            }
            catch { c.Dispose(); throw; }
        });
        await connected;
        // Read a fixed preamble to establish the impersonation context, then
        // verify the OS peer before parsing a length or consuming the payload.
        byte[] preamble = new byte[1];
        await server.ReadExactlyAsync(preamble, deadline.Token);
        SecurityIdentifier? peer = null;
        server.RunAsClient(() => { using var identity = WindowsIdentity.GetCurrent(true); peer = identity?.User; });
        Program.Require(peer == allowed.Sid && preamble[0] == 0x42, "registered pipe client identified by kernel SID");
        var frame = await RoomPipeFrame.ReadAsync<RoomCommand>(server,deadline.Token);
        Program.Require(frame==command, "registered client v1 frame received after the identity check");
        // The connected writer remains open and sends a single header byte; the server cannot finish the read.
        client.WriteByte(1);
        using var readDeadline=new CancellationTokenSource();
        var stalled=RoomPipeFrame.ReadAsync<RoomCommand>(server,readDeadline.Token);
        Program.Require(!stalled.IsCompleted,"actual named-pipe read blocked on partial header");
        readDeadline.CancelAfter(TimeSpan.FromMilliseconds(100));
        try { await stalled.WaitAsync(TimeSpan.FromSeconds(4)); throw new Exception("Pipe read ignored deadline"); }
        catch (OperationCanceledException) when (readDeadline.IsCancellationRequested)
        { Program.Require(true,"actual named-pipe read interrupted at deadline"); }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class FixtureAccount : IDisposable
{
    readonly string name;
    readonly string marker;
    internal string Name => name;
    internal string Password { get; }
    internal SecurityIdentifier Sid { get; }
    internal SafeAccessTokenHandle Token { get; }

    FixtureAccount(string name, string marker, string password, SafeAccessTokenHandle token)
    {
        this.name = name;
        this.marker = marker;
        Password = password;
        Token = token;
        using var identity = new WindowsIdentity(token.DangerousGetHandle());
        Sid = identity.User ?? throw new InvalidDataException("Missing fixture account SID");
    }

    internal static FixtureAccount Create()
    {
        string id = Guid.NewGuid().ToString("N");
        string name = "PoeC05" + id[..12];
        string marker = "Poe C05 disposable fixture " + id;
        string password = Guid.NewGuid().ToString("N") + "aA1!";
        uint expires=checked((uint)DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
        var info = new UserInfo2 { Name=name, Password=password, Privilege=1, Flags=0x0201, Comment=marker,
            Expires=expires, MaxStorage=uint.MaxValue, UnitsPerWeek=168 };
        int status = NetUserAdd(null,2,ref info,out _);
        if (status != 0) throw new Win32Exception(status, "Could not create an ordinary disposable account");
        try
        {
            int read = NetUserGetInfo(null,name,2,out var entry);
            if (read!=0) throw new Win32Exception(read,"Unable to verify fixture expiry");
            try
            {
                var stored=Marshal.PtrToStructure<UserInfo2>(entry);
                long secondsLeft=stored.Expires-DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Program.Require(stored.Expires==expires && secondsLeft is >3000 and <=3600,
                    "local account expiry confirmed from SAM at one hour");
            }
            finally { NetApiBufferFree(entry); }
            if (!LogonUserW(name,".",password,2,0,out var token))
                throw new Win32Exception(Marshal.GetLastPInvokeError(),"Fixture interactive logon failed");
            try { return new FixtureAccount(name,marker,password,token); }
            catch { token.Dispose(); throw; }
        }
        catch { Remove(name,marker); throw; }
    }

    internal static void RequireStandaloneMachine()
    {
        int status = DsRoleGetPrimaryDomainInformation(null,1,out IntPtr info);
        if (status != 0) throw new Win32Exception(status,"Unable to verify Windows machine role");
        try
        {
            if (Marshal.ReadInt32(info) is not (0 or 2)) // standalone workstation/server
                throw new InvalidOperationException("Use an isolated workgroup machine; domain roles are refused");
        }
        finally { DsRoleFreeMemory(info); }
    }

    public void Dispose() { Token.Dispose(); Remove(name,marker); }

    static void Remove(string name, string marker)
    {
        int status = NetUserGetInfo(null,name,10,out IntPtr data);
        if (status != 0) throw new Win32Exception(status,"Could not verify disposable account ownership for cleanup");
        try
        {
            var account = Marshal.PtrToStructure<UserInfo10>(data);
            if (account.Comment != marker) throw new InvalidOperationException("Disposable account ownership changed; cleanup refused");
        }
        finally { NetApiBufferFree(data); }
        status = NetUserDel(null,name);
        if (status != 0) throw new Win32Exception(status,"Could not remove disposable account");
    }

    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    struct UserInfo2
    {
        public string Name, Password;
        public int PasswordAge, Privilege;
        public string? Home, Comment;
        public int Flags;
        public string? Script;
        public uint AuthFlags;
        public string? FullName,UserComment,Parameters,Workstations;
        public uint LastLogon,LastLogoff,Expires,MaxStorage,UnitsPerWeek;
        public IntPtr LogonHours;
        public uint BadPasswords,Logons;
        public string? LogonServer;
        public uint CountryCode,CodePage;
    }

    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    struct UserInfo10 { public string? Name, Comment, UserComment, FullName; }

    [DllImport("netapi32", CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern int NetUserAdd(string? server,int level,ref UserInfo2 info,out int parameterError);
    [DllImport("netapi32", CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern int NetUserGetInfo(string? server,string name,int level,out IntPtr info);
    [DllImport("netapi32", CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern int NetUserDel(string? server,string name);
    [DllImport("netapi32")] static extern int NetApiBufferFree(IntPtr data);
    [DllImport("netapi32",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int DsRoleGetPrimaryDomainInformation(string? server,int level,out IntPtr info);
    [DllImport("netapi32")] static extern void DsRoleFreeMemory(IntPtr data);
    [DllImport("advapi32",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    static extern bool LogonUserW(string name,string domain,string password,int type,int provider,out SafeAccessTokenHandle token);
}
