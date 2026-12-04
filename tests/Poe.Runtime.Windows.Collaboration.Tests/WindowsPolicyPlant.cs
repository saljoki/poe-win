using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

// Plants one Claude managed-policy source for the seat boundary drill on a disposable machine.
// It creates each entry exclusively and removes only the entries it created.
[SupportedOSPlatform("windows")]
internal sealed class WindowsPolicyPlant : IDisposable
{
    const int AlreadyExists=183, CreatedNewKey=1, KeyReadWrite=0x20019|0x20006;
    static readonly nint Users=unchecked((nint)0x80000003);
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool CreateDirectoryW(string path,nint security);
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool RemoveDirectoryW(string path);
    [DllImport("advapi32",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int RegCreateKeyExW(nint root,string subKey,int reserved,string? type,int options,int access,nint security,out nint key,out int disposition);
    [DllImport("advapi32",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int RegDeleteKeyW(nint root,string subKey);
    [DllImport("advapi32")] static extern int RegCloseKey(nint key);

    readonly List<string> directories=[];
    string? key;
    internal string Reason {get;}
    WindowsPolicyPlant(string reason)=>Reason=reason;

    // Refuses to continue when any managed source of either family exists, before anything is planted.
    internal static void RequireNone(string sid,string stage)
    {
        var probe=new WindowsManagedPolicyProbe(sid);
        foreach(var family in Enum.GetValues<NativeFamily>())
        {
            var found=ManagedPolicy.Inspect(family,probe);
            if(found!=null)throw new InvalidOperationException(
                $"Managed policy source {found.Source.Reason} is {found.State} {stage}; the drill refuses to run on this machine.");
        }
    }

    // A key in the seat's own hive: HKEY_USERS\<seat SID>\SOFTWARE\Policies\ClaudeCode.
    internal static WindowsPolicyPlant UserKey(string sid)
    {
        var plant=new WindowsPolicyPlant("claude.user_policy_key");
        string path=sid+@"\SOFTWARE\Policies\ClaudeCode";
        int status=RegCreateKeyExW(Users,path,0,null,0,KeyReadWrite,0,out var handle,out int disposition);
        if(status!=0)throw new Win32Exception(status,"Could not plant the seat policy key");
        RegCloseKey(handle);
        if(disposition!=CreatedNewKey)throw new InvalidOperationException("Seat policy key already existed; the drill did not create it and will not remove it.");
        plant.key=path;
        return plant;
    }

    // %ProgramFiles%\ClaudeCode\managed-settings.d, and ClaudeCode itself only when it was absent.
    internal static WindowsPolicyPlant SettingsDirectory()
    {
        var plant=new WindowsPolicyPlant("claude.managed_settings_directory");
        try
        {
            string parent=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"ClaudeCode");
            if(CreateDirectoryW(parent,0))plant.directories.Add(parent);
            else if(Marshal.GetLastPInvokeError()!=AlreadyExists)throw new Win32Exception(Marshal.GetLastPInvokeError(),"Could not create ClaudeCode");
            string drop=Path.Combine(parent,"managed-settings.d");
            if(!CreateDirectoryW(drop,0))throw new Win32Exception(Marshal.GetLastPInvokeError(),"Could not plant managed-settings.d exclusively");
            plant.directories.Add(drop);
            return plant;
        }
        catch{plant.Dispose();throw;}
    }

    public void Dispose()
    {
        var failures=new List<string>();
        if(key!=null)
        {
            int status=RegDeleteKeyW(Users,key);
            if(status!=0)failures.Add($"seat policy key (Win32 {status})");
            else key=null;
        }
        for(int i=directories.Count-1;i>=0;i--)
        {
            // Non-recursive: a directory that gained content it did not plant stays, and the drill fails.
            if(!RemoveDirectoryW(directories[i]))failures.Add($"{directories[i]} (Win32 {Marshal.GetLastPInvokeError()})");
            else directories.RemoveAt(i);
        }
        if(failures.Count>0)throw new IOException("Could not remove planted managed policy: "+string.Join(", ",failures));
    }
}

// Keeps a disposable seat's registry hive loaded while the drill plants a key in it.
[SupportedOSPlatform("windows")]
internal sealed class LoadedSeatHive : IDisposable
{
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct ProfileInfo
    {
        public int Size, Flags;
        public string UserName;
        public string? ProfilePath, DefaultPath, ServerName, PolicyPath;
        public nint Profile;
    }
    [DllImport("userenv.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool LoadUserProfileW(SafeAccessTokenHandle token,ref ProfileInfo info);
    [DllImport("userenv.dll",SetLastError=true)]
    static extern bool UnloadUserProfile(SafeAccessTokenHandle token,nint profile);

    readonly SafeAccessTokenHandle token;
    readonly nint profile;
    LoadedSeatHive(SafeAccessTokenHandle token,nint profile){this.token=token;this.profile=profile;}

    internal static LoadedSeatHive Load(FixtureAccount account)
    {
        var info=new ProfileInfo {Size=Marshal.SizeOf<ProfileInfo>(),Flags=1,UserName=account.Name}; // PI_NOUI
        if(!LoadUserProfileW(account.Token,ref info))
            throw new Win32Exception(Marshal.GetLastPInvokeError(),"Could not load the disposable seat hive");
        return new(account.Token,info.Profile);
    }

    public void Dispose()
    {
        if(!UnloadUserProfile(token,profile))
            throw new Win32Exception(Marshal.GetLastPInvokeError(),"Could not unload the disposable seat hive");
    }
}

// Decision 18: a Codex seat needs %ProgramData%\OpenAI owned by Administrators with no create or write
// right for anyone else. The drill creates it that way when it is absent and removes only what it created.
[SupportedOSPlatform("windows")]
internal sealed class ProgramDataGuardFixture : IDisposable
{
    readonly string? created;
    ProgramDataGuardFixture(string? created)=>this.created=created;
    internal static string Path=>System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"OpenAI");

    internal static ProgramDataGuardFixture Ensure()
    {
        var evidence=WindowsManagedPolicyProbe.ReadFolder(Path);
        if(evidence.Exists)
        {
            if(!ProgramDataAccess.Safe(evidence))
                throw new InvalidOperationException(Path+" exists and lets another account write to it; the drill refuses to run on this machine.");
            Program.Require(true,"existing "+Path+" grants no write right outside Administrators, SYSTEM and TrustedInstaller");
            return new(null);
        }
        var acl=new System.Security.AccessControl.DirectorySecurity();
        acl.SetOwner(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid,null));
        acl.SetAccessRuleProtection(true,false);
        foreach(var (type,rights) in new[]{(System.Security.Principal.WellKnownSidType.LocalSystemSid,System.Security.AccessControl.FileSystemRights.FullControl),
            (System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid,System.Security.AccessControl.FileSystemRights.FullControl),
            (System.Security.Principal.WellKnownSidType.BuiltinUsersSid,System.Security.AccessControl.FileSystemRights.ReadAndExecute)})
            acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier(type,null),rights,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit|System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None,System.Security.AccessControl.AccessControlType.Allow));
        new DirectoryInfo(Path).Create(acl);
        var fixture=new ProgramDataGuardFixture(Path);
        try
        {
            Program.Require(ProgramDataAccess.Safe(WindowsManagedPolicyProbe.ReadFolder(Path)),"created "+Path+" with no write right outside Administrators and SYSTEM");
            return fixture;
        }
        catch{fixture.Dispose();throw;}
    }

    public void Dispose()
    {
        if(created!=null)Directory.Delete(created,recursive:false);
    }
}
