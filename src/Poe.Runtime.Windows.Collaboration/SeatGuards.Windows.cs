using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Poe.Runtime.Windows.Collaboration;

// Decision 19. The Terminal Services list gives each process's owner from the service side, so a
// seat process that removed its own access rules is still attributed to the seat. A process that
// the list leaves without an owner is attributed by opening its token when the worker may do so;
// otherwise its owner is null and SeatOccupancy does not count it as the seat's. A non-administrator
// cannot do better, so this finds left-over processes, not hostile ones. Parent IDs come from a
// ToolHelp snapshot.
[SupportedOSPlatform("windows")]
internal sealed class WindowsSeatProcessProbe : ISeatProcessProbe
{
    [StructLayout(LayoutKind.Sequential)] struct WtsProcess { public uint Session, Pid; public nint Name, Sid; }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct Entry
    {
        public uint Size, Usage, Pid; public nuint Heap; public uint Module, Threads, Parent; public int Priority; public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)] public string Exe;
    }
    [DllImport("wtsapi32",SetLastError=true,CharSet=CharSet.Unicode,EntryPoint="WTSEnumerateProcessesW")]
    static extern bool Enumerate(nint server,uint reserved,uint version,out nint info,out uint count);
    [DllImport("wtsapi32")] static extern void WTSFreeMemory(nint memory);
    [DllImport("kernel32",SetLastError=true)] static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags,uint pid);
    [DllImport("kernel32",SetLastError=true,CharSet=CharSet.Unicode)] static extern bool Process32FirstW(SafeFileHandle snapshot,ref Entry entry);
    [DllImport("kernel32",SetLastError=true,CharSet=CharSet.Unicode)] static extern bool Process32NextW(SafeFileHandle snapshot,ref Entry entry);
    [DllImport("kernel32",SetLastError=true)] static extern SafeProcessHandle OpenProcess(uint access,bool inherit,uint pid);
    [DllImport("advapi32",SetLastError=true)] static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);

    // Number, parent and name only. Every account may read those, and no process is opened for them.
    internal static readonly ISeatProcessProbe Names=new NameList();
    sealed class NameList:ISeatProcessProbe { public IReadOnlyList<SeatProcess> List()=>Snapshot(_=>null); }

    public IReadOnlyList<SeatProcess> List()
    {
        var owners=new Dictionary<uint,string?>();
        if(!Enumerate(0,0,1,out var info,out var count))throw new Win32Exception(Marshal.GetLastPInvokeError(),"list processes");
        try
        {
            int size=Marshal.SizeOf<WtsProcess>();
            for(int i=0;i<count;i++)
            {
                var item=Marshal.PtrToStructure<WtsProcess>(info+i*size);
                owners[item.Pid]=item.Sid==0?null:new SecurityIdentifier(item.Sid).Value;
            }
        }
        finally{WTSFreeMemory(info);}
        // A process that started after the first list is in the snapshot with its own token owner.
        return Snapshot(pid=>owners.GetValueOrDefault(pid)??TokenOwner(pid));
    }

    // Every process, or an error: a list that ends early would show a running process as gone.
    static List<SeatProcess> Snapshot(Func<uint,string?> owner)
    {
        var result=new List<SeatProcess>();
        using var snapshot=CreateToolhelp32Snapshot(2,0);
        if(snapshot.IsInvalid)throw new Win32Exception(Marshal.GetLastPInvokeError(),"snapshot processes");
        var entry=new Entry{Size=(uint)Marshal.SizeOf<Entry>()};
        if(!Process32FirstW(snapshot,ref entry))throw new Win32Exception(Marshal.GetLastPInvokeError(),"read process snapshot");
        do result.Add(new(entry.Pid,entry.Parent,entry.Exe,owner(entry.Pid)));
        while(Process32NextW(snapshot,ref entry));
        int end=Marshal.GetLastPInvokeError();
        return end==18/*ERROR_NO_MORE_FILES*/ ? result : throw new Win32Exception(end,"read process snapshot");
    }

    static string? TokenOwner(uint pid)
    {
        using var process=OpenProcess(0x1000,false,pid);
        if(process.IsInvalid)return null;
        if(!OpenProcessToken(process,0x8,out var token))return null;
        using(token)
        using(var identity=new WindowsIdentity(token.DangerousGetHandle()))return identity.User?.Value;
    }
}

// Decision 26: every group SID and every privilege in the current token, whatever their attributes.
// WindowsIdentity.Groups leaves out deny-only groups, so the token is read directly.
// TOKEN_GROUPS is a DWORD count followed by SID_AND_ATTRIBUTES entries aligned to a pointer; TOKEN_PRIVILEGES
// is a DWORD count followed by LUID_AND_ATTRIBUTES entries, 12 bytes each with 4-byte packing (winnt.h,
// pshpack4). Privilege names come from LookupPrivilegeNameW. Anything that cannot be read throws, and the
// host refuses.
[SupportedOSPlatform("windows")]
internal static class HostToken
{
    [StructLayout(LayoutKind.Sequential)] struct SidAndAttributes { public nint Sid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential,Pack=4)] internal struct Luid { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential,Pack=4)] internal struct LuidAndAttributes { public Luid Luid; public uint Attributes; }
    [DllImport("advapi32",SetLastError=true)]
    static extern bool GetTokenInformation(SafeAccessTokenHandle token,int kind,nint buffer,int length,out int needed);
    [DllImport("advapi32",SetLastError=true,CharSet=CharSet.Unicode,EntryPoint="LookupPrivilegeNameW")]
    static extern bool LookupPrivilegeName(string? system,ref Luid luid,char[]? name,ref int length);

    internal static HostTokenFacts Read()
    {
        if(Marshal.SizeOf<LuidAndAttributes>()!=12)throw new InvalidOperationException("Unexpected LUID_AND_ATTRIBUTES layout.");
        using var identity=WindowsIdentity.GetCurrent();
        var token=identity.AccessToken;
        var groups=Query(token,2,"token groups",buffer=>{ // TokenGroups
            int count=Marshal.ReadInt32(buffer);
            int size=Marshal.SizeOf<SidAndAttributes>();
            var list=new List<HostTokenEntry>(count);
            for(int i=0;i<count;i++)
            {
                var entry=Marshal.PtrToStructure<SidAndAttributes>(buffer+IntPtr.Size+i*size);
                list.Add(new(new SecurityIdentifier(entry.Sid).Value,entry.Attributes));
            }
            return list;
        });
        var privileges=Query(token,3,"token privileges",buffer=>{ // TokenPrivileges
            int count=Marshal.ReadInt32(buffer);
            var list=new List<HostTokenEntry>(count);
            for(int i=0;i<count;i++)
            {
                var entry=Marshal.PtrToStructure<LuidAndAttributes>(buffer+sizeof(uint)+i*12);
                list.Add(new(Name(entry.Luid),entry.Attributes));
            }
            return list;
        });
        return new(groups,privileges);
    }

    static string Name(Luid luid)
    {
        int length=0;
        LookupPrivilegeName(null,ref luid,null,ref length);
        if(length<=0 || length>1024)throw new Win32Exception(Marshal.GetLastPInvokeError(),"size a privilege name");
        var name=new char[length+1];
        int capacity=name.Length;
        if(!LookupPrivilegeName(null,ref luid,name,ref capacity))throw new Win32Exception(Marshal.GetLastPInvokeError(),"name a privilege");
        return new string(name,0,capacity);
    }

    static List<HostTokenEntry> Query(SafeAccessTokenHandle token,int kind,string what,Func<nint,List<HostTokenEntry>> parse)
    {
        GetTokenInformation(token,kind,0,0,out int needed);
        if(needed<=0)throw new Win32Exception(Marshal.GetLastPInvokeError(),"size the "+what);
        nint buffer=Marshal.AllocHGlobal(needed);
        try
        {
            if(!GetTokenInformation(token,kind,buffer,needed,out needed))throw new Win32Exception(Marshal.GetLastPInvokeError(),"read the "+what);
            return parse(buffer);
        }
        finally{Marshal.FreeHGlobal(buffer);}
    }
}
