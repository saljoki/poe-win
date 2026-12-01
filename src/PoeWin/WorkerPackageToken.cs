using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PoeWin;

[SupportedOSPlatform("windows")]
internal static class WorkerPackageToken
{
    // TOKEN_INFORMATION_CLASS and PROC_THREAD_ATTRIBUTE values are from the Windows SDK.
    const int TokenIsAppContainer = 29, TokenCapabilities = 30, TokenAppContainerSid = 31;
    const int TokenIsLessPrivilegedAppContainer = 46;

    [StructLayout(LayoutKind.Sequential)]
    internal struct SecurityCapabilities
    {
        public IntPtr AppContainerSid, Capabilities;
        public uint CapabilityCount, Reserved;
    }

    // Check the kernel's token and job assignment before the first worker instruction.
    // Closing the owning job on any error terminates the suspended process.
    internal static void Verify(SafeFileHandle process, SafeFileHandle job, SecurityIdentifier worker, SecurityIdentifier package)
    {
        if (!IsProcessInJob(process, job, out bool member)) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!member) throw new InvalidDataException("Worker was created outside the supervisor job");
        if (!OpenProcessToken(process, 0x0008, out var token)) throw new Win32Exception(Marshal.GetLastWin32Error());
        using (token)
        {
            bool identityValid = Query(token, 1, (data, length) => length >= IntPtr.Size && HasSid(data, worker)) &&
                Query(token, TokenAppContainerSid, (data, length) => length >= IntPtr.Size && HasSid(data, package));
            if (!identityValid || !WordIs(token, TokenIsAppContainer, 1) ||
                !WordIs(token, TokenIsLessPrivilegedAppContainer, 1) || !WordIs(token, TokenCapabilities, 0))
                throw new InvalidDataException("Windows did not apply the requested worker isolation");
        }
    }

    static bool HasSid(IntPtr data, SecurityIdentifier expected)
    {
        var sid = Marshal.ReadIntPtr(data);
        return sid != IntPtr.Zero && expected.Equals(new SecurityIdentifier(sid));
    }

    static bool WordIs(SafeAccessTokenHandle token, int kind, int expected) =>
        Query(token, kind, (data, length) => length >= sizeof(int) && Marshal.ReadInt32(data) == expected);

    static bool Query(SafeAccessTokenHandle token, int kind, Func<IntPtr,int,bool> check)
    {
        GetTokenInformation(token, kind, IntPtr.Zero, 0, out int needed);
        int error = Marshal.GetLastWin32Error();
        if (error != 122) throw new Win32Exception(error);
        if (needed <= 0 || needed > 65536) throw new InvalidDataException("Invalid worker token information length");
        IntPtr data = Marshal.AllocHGlobal(needed);
        try
        {
            if (!GetTokenInformation(token, kind, data, needed, out int size)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return size > 0 && size <= needed && check(data, size);
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    [DllImport("kernel32", SetLastError=true)]
    static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, out bool member);
    [DllImport("advapi32", SetLastError=true)]
    static extern bool OpenProcessToken(SafeFileHandle process, uint rights, out SafeAccessTokenHandle token);
    [DllImport("advapi32", SetLastError=true)]
    static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr data, int size, out int needed);
}
