using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Text.RegularExpressions;

namespace Poe.Runtime.Windows.Collaboration;

// Reads only metadata: whether each managed source exists. It never opens a file's contents
// or a registry value, and it does not follow a reparse point.
[SupportedOSPlatform("windows")]
internal sealed class WindowsManagedPolicyProbe : IManagedPolicyProbe
{
    const int FileNotFound=2, PathNotFound=3;
    const uint InvalidAttributes=0xFFFFFFFF, DirectoryAttribute=0x10, ReparseAttribute=0x400;
    const int KeyRead=0x20019, Wow64Key64=0x100, Wow64Key32=0x200;
    static readonly nint LocalMachine=unchecked((nint)0x80000002), Users=unchecked((nint)0x80000003);

    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern uint GetFileAttributesW(string path);
    [DllImport("advapi32",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int RegOpenKeyExW(nint root,string subKey,uint options,int access,out nint key);
    [DllImport("advapi32")] static extern int RegCloseKey(nint key);

    readonly string? userSid;

    // The seat's own hive is read through HKEY_USERS by SID. HKEY_CURRENT_USER silently maps to
    // the default hive when the profile is not loaded, which would read as a false absence.
    // A SID that is not a local account SID leaves the user source Unreadable, so the turn is
    // refused as policy-unverified; the machine sources are still probed as usual.
    internal WindowsManagedPolicyProbe(string? userSid)
    {
        this.userSid=userSid!=null && Regex.IsMatch(userSid,@"\AS-1-5-21-(?:[0-9]{1,10}-){3}[0-9]{1,10}\z",RegexOptions.CultureInvariant)
            ? userSid : null;
    }

    public ManagedSourceState Observe(ManagedPolicySource source) => source.Root switch {
        ManagedSourceRoot.MachineRegistry64 => Key(LocalMachine,source.Path,Wow64Key64),
        ManagedSourceRoot.MachineRegistry32 => Key(LocalMachine,source.Path,Wow64Key32),
        ManagedSourceRoot.UserRegistry => UserKey(source.Path),
        ManagedSourceRoot.ProgramFiles => Entry(Roots(Environment.SpecialFolder.ProgramFiles,@"C:\Program Files"),source.Path),
        ManagedSourceRoot.ProgramData => Entry(Roots(Environment.SpecialFolder.CommonApplicationData,@"C:\ProgramData"),source.Path),
        ManagedSourceRoot.UserProfile => Entry([Profile()],source.Path),
        ManagedSourceRoot.ProgramDataGuard => Guard(Roots(Environment.SpecialFolder.CommonApplicationData,@"C:\ProgramData"),source.Path),
        _ => ManagedSourceState.Unreadable
    };

    // The known folder and the literal path named in the vendor documentation, when they differ.
    static IEnumerable<string> Roots(Environment.SpecialFolder folder,string documented)
    {
        string known=Environment.GetFolderPath(folder,Environment.SpecialFolderOption.DoNotVerify);
        if(string.IsNullOrEmpty(known))throw new InvalidOperationException("Known folder unavailable");
        return new[]{known,documented}.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    // The profile of the account this worker runs as, which the seat environment also names.
    static string Profile()
    {
        string profile=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile,Environment.SpecialFolderOption.DoNotVerify);
        if(string.IsNullOrEmpty(profile) || !Path.IsPathFullyQualified(profile))throw new InvalidOperationException("Seat profile unavailable");
        return profile;
    }

    // Decision 18: every root's folder must satisfy ProgramDataAccess.Safe.
    static ManagedSourceState Guard(IEnumerable<string> roots,string name)
    {
        foreach(var root in roots)
            if(!ProgramDataAccess.Safe(ReadFolder(Path.Combine(root,name))))return ManagedSourceState.Present;
        return ManagedSourceState.Absent;
    }

    internal static FolderEvidence ReadFolder(string path)=>ReadEntry(path,directory:true);

    // The same evidence for a file: PlainDirectory then means a plain file that is not a link.
    internal static FolderEvidence ReadEntry(string path,bool directory)
    {
        uint attributes=GetFileAttributesW(path);
        if(attributes==InvalidAttributes)
        {
            int error=Marshal.GetLastPInvokeError();
            if(error is FileNotFound or PathNotFound)return new(false,false,null,false,[]);
            throw new System.ComponentModel.Win32Exception(error,"inspect "+path);
        }
        if(((attributes&DirectoryAttribute)!=0)!=directory || (attributes&ReparseAttribute)!=0)return new(true,false,null,false,[]);
        FileSystemSecurity security=directory
            ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner|AccessControlSections.Access)
            : new FileInfo(path).GetAccessControl(AccessControlSections.Owner|AccessControlSections.Access);
        var raw=new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(),0);
        var aces=new List<FolderAce>();
        if(raw.DiscretionaryAcl!=null)
            foreach(GenericAce entry in raw.DiscretionaryAcl)
                aces.Add(entry is CommonAce common && common.AceQualifier is AceQualifier.AccessAllowed or AceQualifier.AccessDenied
                    ? new(common.AceQualifier==AceQualifier.AccessAllowed,common.SecurityIdentifier.Value,common.AccessMask,
                        (common.AceFlags&AceFlags.InheritOnly)!=0,(int)common.AceFlags)
                    : new(true,"",-1,false));
        return new(true,true,raw.Owner?.Value,raw.DiscretionaryAcl!=null,aces);
    }

    static ManagedSourceState Entry(IEnumerable<string> roots,string relative)
    {
        var parts=relative.Split('\\');
        foreach(var root in roots)
        {
            var state=Walk(root,parts);
            if(state!=ManagedSourceState.Absent)return state;
        }
        return ManagedSourceState.Absent;
    }

    static ManagedSourceState Walk(string root,string[] parts)
    {
        string current=root;
        for(int i=0;i<parts.Length;i++)
        {
            current=Path.Combine(current,parts[i]);
            uint attributes=GetFileAttributesW(current);
            if(attributes==InvalidAttributes)
                return Marshal.GetLastPInvokeError() is FileNotFound or PathNotFound ? ManagedSourceState.Absent : ManagedSourceState.Unreadable;
            if(i==parts.Length-1)return ManagedSourceState.Present;
            // A containing folder that is a link or a file cannot be vouched for.
            if((attributes&ReparseAttribute)!=0 || (attributes&DirectoryAttribute)==0)return ManagedSourceState.Unreadable;
        }
        return ManagedSourceState.Unreadable;
    }

    static ManagedSourceState Key(nint root,string path,int view)
    {
        int status=RegOpenKeyExW(root,path,0,KeyRead|view,out var key);
        if(status==0){RegCloseKey(key);return ManagedSourceState.Present;}
        return status==FileNotFound ? ManagedSourceState.Absent : ManagedSourceState.Unreadable;
    }

    ManagedSourceState UserKey(string path)
    {
        if(userSid==null)return ManagedSourceState.Unreadable;
        // The seat's hive must be loaded and readable before its absence means anything.
        int status=RegOpenKeyExW(Users,userSid,0,KeyRead,out var hive);
        if(status!=0)return ManagedSourceState.Unreadable;
        try
        {
            status=RegOpenKeyExW(hive,path,0,KeyRead,out var key);
            if(status==0){RegCloseKey(key);return ManagedSourceState.Present;}
            return status==FileNotFound ? ManagedSourceState.Absent : ManagedSourceState.Unreadable;
        }
        finally{RegCloseKey(hive);}
    }
}
