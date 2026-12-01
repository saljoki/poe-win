using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace PoeWin;

internal static class WorkerPassword
{
    // Decode the pipe independently of the console's OEM code page. Windows
    // PowerShell hosts may default to an encoding with a UTF-8 preamble.
    internal static string Read(Stream input)
    {
        using var reader=new StreamReader(input,new UTF8Encoding(false,true),detectEncodingFromByteOrderMarks:true,leaveOpen:true);
        return reader.ReadLine() ?? throw new InvalidDataException("Missing worker credential");
    }
}

internal sealed record WorkerRegistration(string WorkerSid, Guid Installation, string PackageName,
    string PackageSid, string? DirectoryId, string Phase, string? RegistryPhase = null, string? RegistryTree = null)
{
    internal bool ValidRegistryPhase() => RegistryPhase switch
    {
        null or "fresh" => RegistryTree == null && Phase is not ("restoring" or "restored"),
        "sealing" or "sealed" => Phase is "active" or "restoring" && ValidTree(),
        "restored" => Phase is "restored" or "retaining" && ValidTree(),
        _ => false
    };

    bool ValidTree() => RegistryTree != null && Regex.IsMatch(RegistryTree, @"\A[0-9A-F]{64}\z");

    internal static string NameFor(string workerSid, Guid installation)
    {
        if (!Regex.IsMatch(workerSid, @"\AS-1-5-21-(?:[0-9]{1,10}-){2}[0-9]{1,10}-[0-9]{1,10}\z") ||
            installation == Guid.Empty)
            throw new InvalidDataException("Invalid worker package identity");
        byte[] bytes = SHA256.HashData(Encoding.ASCII.GetBytes($"{workerSid}/{installation:N}"));
        return "Poe.Win.Worker." + Convert.ToHexString(bytes.AsSpan(0, 20)).ToLowerInvariant();
    }
}

// Hold this lease until the last Job Object process has stopped. In particular,
// never unload a hive while an inherited worker still has registry keys open.
[SupportedOSPlatform("windows")]
internal sealed class WorkerProfile : IDisposable
{
    const string Account = "PoeWinWorker";
    readonly SafeAccessTokenHandle token;
    readonly string worker;
    IntPtr hive;

    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    struct ProfileInfo
    {
        public uint Size, Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string User;
        public IntPtr ProfilePath, DefaultPath, Server, PolicyPath, Hive;
    }

    WorkerProfile(SafeAccessTokenHandle token, string expectedWorker, bool initialize = false)
    {
        this.token = token;
        try
        {
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            worker = identity.User?.Value ?? throw new InvalidDataException("Missing worker identity");
            if (worker != expectedWorker || !identity.Name.EndsWith("\\" + Account, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Refusing a different worker identity");
            if (initialize)
            {
                const int maxPath=260; // Use the character count verified by the native CreateProfile drill.
                int hr=CreateProfile(worker,Account,new StringBuilder(maxPath),maxPath);
                if (hr!=unchecked((int)0x800700B7)) CheckResult(hr,"Create ordinary worker profile");
            }
            var profile = new ProfileInfo { Size=(uint)Marshal.SizeOf<ProfileInfo>(), Flags=1, User=Account };
            if (!LoadUserProfileW(token, ref profile)) throw Error("Load worker profile");
            hive=profile.Hive;
        }
        catch { token.Dispose(); throw; }
    }

    internal static WorkerProfile Logon(string password, string expectedWorker, bool initialize = false)
    {
        if (!LogonUserW(Account,".",password,2,0,out var token)) throw Error("Log on package owner");
        return new WorkerProfile(token, expectedWorker, initialize);
    }

    internal static WorkerProfile Load(SafeFileHandle workerToken, string expectedWorker)
    {
        IntPtr self = GetCurrentProcess();
        if (!DuplicateHandle(self,workerToken,self,out var copy,0,false,2)) throw Error("Duplicate worker token");
        return new WorkerProfile(copy,expectedWorker);
    }

    static Win32Exception Error(string operation)
    {
        int code=Marshal.GetLastWin32Error();
        return new Win32Exception(code,$"{operation} (Win32 {code})");
    }
    static void CheckResult(int hr,string stage)
    {
        if (hr<0) throw new IOException($"{stage} (HRESULT 0x{(uint)hr:X8})",hr);
    }

    static string Receipt(string state) => Path.Combine(state,"worker-package.json");
    static void Save(string state, WorkerRegistration record) => RunStore.Atomic(Receipt(state), JsonSerializer.Serialize(record));

    WorkerRegistration Read(string state)
    {
        using var file=File.OpenRead(Receipt(state));
        if (file.Length > 4096) throw new InvalidDataException("Invalid worker package receipt");
        var r=JsonSerializer.Deserialize<WorkerRegistration>(file) ?? throw new InvalidDataException("Missing package receipt");
        if (!r.ValidRegistryPhase() || r.WorkerSid != worker || r.PackageName != WorkerRegistration.NameFor(worker,r.Installation) ||
            r.PackageSid != Derive(r.PackageName) ||
            (r.Phase switch {
                "registering" or "conflict" => r.DirectoryId != null,
                "active" or "restoring" or "restored" or "retaining" => r.DirectoryId == null || !Regex.IsMatch(r.DirectoryId,@"\A[0-9A-F]{48}\z"),
                _ => true
            }))
            throw new InvalidDataException("Worker package receipt does not match the installed identity");
        return r;
    }

    static string Derive(string name)
    {
        CheckResult(DeriveAppContainerSidFromAppContainerName(name, out var sid),"Derive worker package SID");
        try { return new SecurityIdentifier(sid).Value; }
        finally { FreeSid(sid); }
    }

    internal string UserProfileDirectory
    {
        get
        {
            uint size=0;
            GetUserProfileDirectoryW(token, null, ref size);
            if (size is 0 or > 32768) throw Error("Locate worker user profile");
            var path=new StringBuilder((int)size);
            if (!GetUserProfileDirectoryW(token,path,ref size)) throw Error("Locate worker user profile");
            return path.ToString();
        }
    }

    string PackageStore() => Path.Combine(UserProfileDirectory,"AppData","Local","Packages");

    string ResolveRoot(WorkerRegistration r)
    {
        string root=WindowsIdentity.RunImpersonated(token,() => {
            CheckResult(GetAppContainerFolderPath(r.PackageSid,out var value),"Locate registered worker package");
            try { return Marshal.PtrToStringUni(value) ?? throw new InvalidDataException("Missing registered package path"); }
            finally { Marshal.FreeCoTaskMem(value); }
        });
        string store=PackageStore();
        if (root.StartsWith(@"\\?\",StringComparison.Ordinal)) root=root[4..];
        root=Path.TrimEndingDirectorySeparator(root);
        string expected=Path.Combine(store,r.PackageName,"AC");
        if (!string.Equals(root,expected,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Package SID did not resolve to its canonical AC directory");
        return Path.Combine(store,r.PackageName);
    }

    // The caller holds supervisor.lock. The random installation nonce lives in
    // the administrator-only receipt before the first external registration.
    internal WorkerRegistration Provision(string state)
    {
        WorkerRegistration r;
        bool fresh=false;
        try { r=Read(state); }
        catch (FileNotFoundException)
        {
            var nonce=Guid.NewGuid();
            string name=WorkerRegistration.NameFor(worker,nonce);
            r=new WorkerRegistration(worker,nonce,name,Derive(name),null,"registering","fresh");
            Save(state,r);
            fresh=true;
        }
        if (r.Phase=="active")
        {
            if (r.RegistryPhase==null)
                throw new InvalidOperationException("Retire and re-enroll the worker package to establish a fresh registry inventory");
            using var existing=OpenWorkspace(state,out _);
            return r;
        }
        if (r.Phase!="registering") throw new InvalidOperationException("Worker package requires operator recovery");
        int hr=WindowsIdentity.RunImpersonated(token,() => {
            int result=CreateAppContainerProfile(r.PackageName,r.PackageName,"Poe isolated repository worker",
                IntPtr.Zero,0,out var sid);
            try
            {
                if (result>=0 && (sid==IntPtr.Zero || new SecurityIdentifier(sid).Value!=r.PackageSid))
                    throw new InvalidDataException("New package SID differs from the recorded identity");
                return result;
            }
            finally { if (sid!=IntPtr.Zero) FreeSid(sid); }
        });
        if (hr==unchecked((int)0x800700B7))
        {
            if (fresh)
            {
                Save(state,r with { Phase="conflict" });
                throw new InvalidOperationException("Refusing an existing worker package without an ownership receipt");
            }
        }
        else CheckResult(hr,"Register worker package");

        string root=ResolveRoot(r);
        using var package=WorkerDirectory.Open(root);
        using var verified=WorkerDirectory.Open(Path.Combine(root,"AC"),expectedParentId:package.Id);
        r=r with {DirectoryId=package.Id,Phase="active"};
        Save(state,r);
        return r;
    }

    internal WorkerDirectory OpenWorkspace(string state, out string packageSid)
    {
        var r=Read(state);
        if (r.Phase!="active") throw new InvalidOperationException("Worker package is not active");
        packageSid=r.PackageSid;
        return WorkerDirectory.Open(Path.Combine(ResolveRoot(r),"AC"), expectedParentId:r.DirectoryId);
    }

    // The caller holds supervisor.lock, has attested this suspended token and
    // has not resumed the first thread. Existing registrations predating the
    // write-ahead receipt may contain application-created registry links.
    internal void EnsureRegistrySealed(string state, SafeAccessTokenHandle verifiedImpersonation, SecurityIdentifier package)
    {
        var r=Read(state);
        if (r.Phase != "active" || package.Value != r.PackageSid || r.RegistryPhase == null)
            throw new InvalidDataException("A fresh installer-owned worker registry registration is required");
        using var keys = WorkerPrivateRegistry.Discover(verifiedImpersonation, new SecurityIdentifier(worker), package);
        if (r.RegistryPhase == "fresh")
        {
            keys.CaptureBaseline(state,r);
            r=r with { RegistryPhase="sealing", RegistryTree=keys.Fingerprint };
            Save(state,r);
        }
        if (r.RegistryTree != keys.Fingerprint)
            throw new InvalidDataException("Worker registry inventory differs from the protected receipt");
        keys.Reconcile(state,r,restore:false,allowChanges:r.RegistryPhase=="sealing");
        if (r.RegistryPhase=="sealing") Save(state,r with {RegistryPhase="sealed"});
    }

    // Called under the same supervisor lock that excludes ordinary launches.
    // Keep the package registered, its executable accessible, and its workspace
    // in place until a separately attested, never-resumed helper has restored
    // the exact descriptor of every key. The marker survives supervisor death.
    internal bool BeginRegistryRetirement(string state)
    {
        var r=Read(state);
        if (r.Phase=="restoring") return true;
        if (r.RegistryPhase is not ("sealing" or "sealed")) return false;
        if (r.Phase!="active") throw new InvalidDataException("Conflicting worker registry retirement state");
        Save(state,r with {Phase="restoring"});
        return true;
    }

    internal WorkerDirectory OpenRetirementWorkspace(string state,out string packageSid)
    {
        var r=Read(state);
        if (r.Phase!="restoring") throw new InvalidOperationException("Worker registry restoration was not started");
        packageSid=r.PackageSid;
        return WorkerDirectory.Open(Path.Combine(ResolveRoot(r),"AC"),expectedParentId:r.DirectoryId);
    }

    internal void RestoreRegistryForRetirement(string state,SafeAccessTokenHandle verifiedImpersonation,SecurityIdentifier package)
    {
        var r=Read(state);
        if (r.Phase!="restoring" || r.PackageSid!=package.Value)
            throw new InvalidDataException("Unexpected package registry restoration");
        using var keys=WorkerPrivateRegistry.Discover(verifiedImpersonation,new SecurityIdentifier(worker),package);
        keys.Reconcile(state,r,restore:true,allowChanges:true);
        Save(state,r with {Phase="restored",RegistryPhase="restored"});
    }

    // A same-volume directory rename by handle retains all data, including
    // reparse points, as opaque entries. No privileged recursive copy/delete.
    internal void Retire(string state)
    {
        var r=Read(state);
        // Windows can remove the profile mapping before reporting access
        // denied if deregistration is attempted against the sealed registry.
        // Preserve both the mapping and the directory for verified retirement.
        if (r.RegistryPhase is "sealing" or "sealed")
            throw new InvalidOperationException("The worker registry must complete its verified retirement before removing the package");
        if (r.Phase=="registering") r=Provision(state);
        // A fresh collision was explicitly refused, so no foreign registration
        // is removed during uninstall.
        if (r.Phase=="conflict") { File.Delete(Receipt(state)); return; }
        if (r.RegistryPhase is "sealing" or "sealed" || r.Phase is not ("active" or "restored" or "retaining"))
            throw new InvalidOperationException("Restore the worker package registry before removing its registration");
        string source=Path.Combine(PackageStore(),r.PackageName), archive=Path.Combine(state,"retained-"+r.PackageName);
        using var destination=WorkerDirectory.Open(state);
        if (r.Phase is "active" or "restored")
        {
            if (!string.Equals(ResolveRoot(r),source,StringComparison.OrdinalIgnoreCase)) throw new IOException("Unexpected registered package location");
            using var original=WorkerDirectory.Open(source);
            if (original.Id!=r.DirectoryId) throw new IOException("Worker package directory identity changed");
            if (WorkerDirectory.Exists(archive)) throw new IOException("Worker retention destination already exists");
            r=r with {Phase="retaining"}; Save(state,r);
        }
        if (!WorkerDirectory.Exists(archive))
        {
            using var original=WorkerDirectory.Open(source,forRename:true);
            if (original.Id!=r.DirectoryId) throw new IOException("Worker package directory identity changed");
            original.Rename(archive);
        }
        // This moves the tree without rewriting descendant ACLs. Existing
        // descendant permissions remain until their owning identity is retired.
        // Unregister only the verified per-user mapping under its owner.
        using var saved=WorkerDirectory.Open(archive);
        if (saved.Id!=r.DirectoryId || WorkerDirectory.Exists(source)) throw new IOException("Ambiguous worker package archive");
        int hr=WindowsIdentity.RunImpersonated(token,() => DeleteAppContainerProfile(r.PackageName));
        // Removal may already have completed before a lost receipt update.
        // Only tolerate absence after verifying the original archived object.
        if (hr!=unchecked((int)0x80070002) && hr!=unchecked((int)0x80070003)) CheckResult(hr,"Unregister worker package");
        File.Delete(WorkerPrivateRegistry.ReceiptPath(state,r));
        File.Delete(Receipt(state));
    }

    // The parent retains supervisor.lock while Task Scheduler performs restoration.
    // This second lock also serializes a surviving helper with a retried installer.
    static FileStream RetirementLock(string state) => new(Path.Combine(state,"worker-retirement.lock"),
        FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);

    internal static void RestoreAsSystem(string state)
    {
        using var caller=WindowsIdentity.GetCurrent();
        if(caller.User?.IsWellKnown(WellKnownSidType.LocalSystemSid)!=true)
            throw new UnauthorizedAccessException("Worker registry restoration requires SYSTEM");
        using var guard=RetirementLock(state);
        string version=File.ReadAllText(Path.Combine(state,"worker-package-version"));
        if(!Regex.IsMatch(version,@"\A[0-9A-Fa-f]{64}\z") ||
            !string.Equals(Environment.ProcessPath,Path.Combine(Path.GetDirectoryName(state)!,version,"PoeWin.exe"),StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected registry restoration executable");
        string errorFile=Path.Combine(state,"worker-retirement-error");
        File.Delete(errorFile);
        byte[] clear=Notifier.Unprotect(File.ReadAllBytes(Path.Combine(state,"worker.dpapi")));
        try
        {
            using var input=new MemoryStream(clear,false);
            WindowsJob.RestoreRegistry(WorkerPassword.Read(input),state);
        }
        catch(Exception e)
        {
            // Log only fixed program metadata for the administrator running uninstall.
            string method=e.TargetSite?.Name??"unknown";
            if (!Regex.IsMatch(method,@"\A[A-Za-z0-9_]{1,80}\z")) method="unknown";
            int code=e is Win32Exception w ? w.NativeErrorCode : e.HResult;
            RunStore.Atomic(errorFile,$"{e.GetType().Name} in {method} (0x{code:X8})");
            throw;
        }
        finally {CryptographicOperations.ZeroMemory(clear);}
    }

    internal static int Setup(string state,string operation)
    {
        using var guard=RetirementLock(state);
        if (operation is not ("provision" or "prepare-retire" or "retire")) throw new ArgumentException("Unknown worker package operation");
        string expected=File.ReadAllText(Path.Combine(state,"worker.sid"));
        string password=WorkerPassword.Read(Console.OpenStandardInput());
        using var owner=Logon(password,expected,initialize:operation=="provision");
        if (operation=="provision") Console.WriteLine(owner.Provision(state).PackageSid);
        else if (operation=="prepare-retire") Console.WriteLine(owner.BeginRegistryRetirement(state)?"restore":"ready");
        else owner.Retire(state);
        return 0;
    }

    public void Dispose()
    {
        if (hive==IntPtr.Zero) return;
        try
        {
            if (!UnloadUserProfile(token,hive)) throw Error("Unload worker profile");
        }
        finally { hive=IntPtr.Zero; token.Dispose(); }
    }

    [DllImport("kernel32")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32",SetLastError=true)] static extern bool DuplicateHandle(IntPtr source,SafeFileHandle original,IntPtr destination,out SafeAccessTokenHandle copy,uint access,bool inherit,uint options);
    [DllImport("advapi32",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)] static extern bool LogonUserW(string user,string domain,string password,int type,int provider,out SafeAccessTokenHandle token);
    [DllImport("userenv",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)] static extern bool LoadUserProfileW(SafeAccessTokenHandle token,ref ProfileInfo info);
    [DllImport("userenv",SetLastError=true)] static extern bool UnloadUserProfile(SafeAccessTokenHandle token,IntPtr hive);
    [DllImport("userenv",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)] static extern bool GetUserProfileDirectoryW(SafeAccessTokenHandle token,StringBuilder? path,ref uint size);
    [DllImport("userenv",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int CreateProfile(string sid,string user,StringBuilder path,uint size);
    [DllImport("userenv",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int CreateAppContainerProfile(string name,string display,string description,IntPtr capabilities,uint count,out IntPtr sid);
    [DllImport("userenv",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int DeleteAppContainerProfile(string name);
    [DllImport("userenv",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int DeriveAppContainerSidFromAppContainerName(string name,out IntPtr sid);
    [DllImport("userenv",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int GetAppContainerFolderPath(string sid,out IntPtr path);
    [DllImport("advapi32")] static extern IntPtr FreeSid(IntPtr sid);
}
