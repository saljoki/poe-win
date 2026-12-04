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
        var result=new List<SeatProcess>();
        using var snapshot=CreateToolhelp32Snapshot(2,0);
        if(snapshot.IsInvalid)throw new Win32Exception(Marshal.GetLastPInvokeError(),"snapshot processes");
        var entry=new Entry{Size=(uint)Marshal.SizeOf<Entry>()};
        if(!Process32FirstW(snapshot,ref entry))throw new Win32Exception(Marshal.GetLastPInvokeError(),"read process snapshot");
        do
        {
            owners.TryGetValue(entry.Pid,out var sid);
            result.Add(new(entry.Pid,entry.Parent,entry.Exe,sid??TokenOwner(entry.Pid)));
        } while(Process32NextW(snapshot,ref entry));
        // A process that started after the first list is in the snapshot with its own token owner.
        return result;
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

// Decision 26: every group SID in the current token, whatever its attributes. WindowsIdentity.Groups
// leaves out deny-only groups, so the token is read directly.
[SupportedOSPlatform("windows")]
internal static class HostToken
{
    [StructLayout(LayoutKind.Sequential)] struct SidAndAttributes { public nint Sid; public uint Attributes; }
    [DllImport("advapi32",SetLastError=true)]
    static extern bool GetTokenInformation(SafeAccessTokenHandle token,int kind,nint buffer,int length,out int needed);

    internal static IReadOnlyList<string> GroupSids()
    {
        using var identity=WindowsIdentity.GetCurrent();
        var token=identity.AccessToken;
        GetTokenInformation(token,2,0,0,out int needed); // TokenGroups
        if(needed<=0)throw new Win32Exception(Marshal.GetLastPInvokeError(),"size the token groups");
        nint buffer=Marshal.AllocHGlobal(needed);
        try
        {
            if(!GetTokenInformation(token,2,buffer,needed,out needed))throw new Win32Exception(Marshal.GetLastPInvokeError(),"read the token groups");
            int count=Marshal.ReadInt32(buffer);
            int size=Marshal.SizeOf<SidAndAttributes>();
            var sids=new List<string>(count);
            for(int i=0;i<count;i++)
                sids.Add(new SecurityIdentifier(Marshal.PtrToStructure<SidAndAttributes>(buffer+IntPtr.Size+i*size).Sid).Value);
            return sids;
        }
        finally{Marshal.FreeHGlobal(buffer);}
    }
}
