using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace PoeWin;

// USER32 must open a desktop even for a console executable started with CREATE_NO_WINDOW.
// Use fresh noninteractive objects. Never grant the worker access to the SYSTEM or operator desktop.
internal sealed class WorkerDesktop : IDisposable
{
    static readonly object StationLock = new();
    IntPtr station, desktop;
    internal IntPtr PathPointer { get; private set; }

    static void Require(bool success, string operation)
    {
        if (!success) {
            int code = Marshal.GetLastWin32Error();
            throw new Win32Exception(code, $"{operation} (Win32 {code})");
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal WorkerDesktop(WindowsIdentity identity, SecurityIdentifier restriction)
    {
        var logon = LogonSid(identity.AccessToken);
        string name = "PoeWorker-" + Guid.NewGuid().ToString("N");
        // GR/GW/GX permit USER32 initialization but exclude WRITE_DAC and WRITE_OWNER.
        string acl = $"D:P(A;;GA;;;SY)(A;;GRGWGX;;;{logon.Value})(A;;GRGWGX;;;{restriction.Value})";
        Require(ConvertStringSecurityDescriptorToSecurityDescriptorW(acl, 1, out var descriptor, out _), "Build worker desktop ACL");
        try
        {
            var security = new Security { Size = Marshal.SizeOf<Security>(), Descriptor = descriptor };
            lock (StationLock)
            {
                var previous = GetProcessWindowStation();
                Require(previous != IntPtr.Zero, "Get coordinator window station");
                var previousDesktop = GetThreadDesktop(GetCurrentThreadId());
                Require(previousDesktop != IntPtr.Zero, "Get coordinator thread desktop");
                // CWF_CREATE_ONLY rejects an existing named station.
                station = CreateWindowStationW(name, 1, 0x10000000, ref security);
                Require(station != IntPtr.Zero, "Create worker window station");
                Require(SetProcessWindowStation(station), "Select worker window station");
                try
                {
                    desktop = CreateDesktopW("Default", IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, ref security);
                    Require(desktop != IntPtr.Zero, "Create worker desktop");
                }
                finally
                {
                    Require(SetProcessWindowStation(previous), "Restore coordinator window station");
                    Require(SetThreadDesktop(previousDesktop), "Restore coordinator thread desktop");
                }
            }
            PathPointer = Marshal.StringToHGlobalUni(name + @"\Default");
        }
        catch { Dispose(); throw; }
        finally { LocalFree(descriptor); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TokenLogonGroup { public uint Count; public IntPtr Sid; public uint Attributes; }

    // WindowsIdentity.Groups omits groups marked SE_GROUP_LOGON_ID. TokenLogonSid
    // returns the group for this particular logon, even for a newly created token.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static SecurityIdentifier LogonSid(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token)
    {
        const int tokenLogonSid = 28;
        const uint logonId = 0xc0000000;
        GetTokenInformation(token, tokenLogonSid, IntPtr.Zero, 0, out int size);
        Require(Marshal.GetLastWin32Error() == 122, "Size worker logon SID");
        if (size < Marshal.SizeOf<TokenLogonGroup>() || size > 65536)
            throw new InvalidDataException("Invalid worker logon SID size");
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Require(GetTokenInformation(token, tokenLogonSid, buffer, size, out _), "Read worker logon SID");
            var group = Marshal.PtrToStructure<TokenLogonGroup>(buffer);
            if (group.Count != 1 || group.Sid == IntPtr.Zero || (group.Attributes & logonId) != logonId)
                throw new InvalidDataException("Worker token lacks a logon SID");
            return new SecurityIdentifier(group.Sid);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("advapi32", SetLastError=true)]
    static extern bool GetTokenInformation(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token,
        int kind, IntPtr buffer, int length, out int returned);

    public void Dispose()
    {
        if (PathPointer != IntPtr.Zero) { Marshal.FreeHGlobal(PathPointer); PathPointer = IntPtr.Zero; }
        if (desktop != IntPtr.Zero) { CloseDesktop(desktop); desktop = IntPtr.Zero; }
        if (station != IntPtr.Zero) { CloseWindowStation(station); station = IntPtr.Zero; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Security { public int Size; public IntPtr Descriptor; public int Inherit; }

    [DllImport("advapi32", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr descriptor, out uint size);
    [DllImport("kernel32")] static extern IntPtr LocalFree(IntPtr pointer);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32", SetLastError=true)] static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32", SetLastError=true)] static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32", SetLastError=true)] static extern IntPtr GetProcessWindowStation();
    [DllImport("user32", SetLastError=true)] static extern bool SetProcessWindowStation(IntPtr station);
    [DllImport("user32", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern IntPtr CreateWindowStationW(string name, uint flags, uint access, ref Security security);
    [DllImport("user32", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr mode, uint flags, uint access, ref Security security);
    [DllImport("user32")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32")] static extern bool CloseWindowStation(IntPtr station);
}
