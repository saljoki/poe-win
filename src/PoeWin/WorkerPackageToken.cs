using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace PoeWin;

[SupportedOSPlatform("windows")]
internal static class WorkerPackageToken
{
    // TOKEN_INFORMATION_CLASS and PROC_THREAD_ATTRIBUTE values are from the Windows SDK.
    const int TokenIsAppContainer = 29, TokenCapabilities = 30, TokenAppContainerSid = 31;

    [StructLayout(LayoutKind.Sequential)]
    internal struct SecurityCapabilities
    {
        public IntPtr AppContainerSid, Capabilities;
        public uint CapabilityCount, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Group { public IntPtr Sid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    struct TokenGroup { public uint Count; public Group Entry; }

    // Check the kernel's token and job assignment before the first worker instruction.
    // Closing the owning job on any error terminates the suspended process.
    internal static SafeAccessTokenHandle OpenVerified(SafeFileHandle process, SafeFileHandle job, SecurityIdentifier worker, SecurityIdentifier package, SecurityIdentifier capability)
    {
        if (!IsProcessInJob(process, job, out bool member)) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!member) throw new InvalidDataException("Worker was created outside the supervisor job");
        if (!OpenProcessToken(process, 0x0008 | 0x0002, out var token)) throw new Win32Exception(Marshal.GetLastWin32Error());
        using (token)
        {
            bool identityValid = Query(token, 1, (data, length) => length >= IntPtr.Size && HasSid(data, worker)) &&
                Query(token, TokenAppContainerSid, (data, length) => length >= IntPtr.Size && HasSid(data, package));
            if (!identityValid || !WordIs(token, TokenIsAppContainer, 1) ||
                !Query(token, TokenCapabilities, (data, length) => {
                    if (length < Marshal.SizeOf<TokenGroup>()) return false;
                    var group = Marshal.PtrToStructure<TokenGroup>(data);
                    const uint enabled = 4, denyOnly = 0x10;
                    return group.Count == 1 && (group.Entry.Attributes & (enabled | denyOnly)) == enabled &&
                        group.Entry.Sid != IntPtr.Zero && capability.Equals(new SecurityIdentifier(group.Entry.Sid));
                }))
                throw new InvalidDataException("Windows did not apply the requested worker isolation");
            // Test the actual suspended token against two descriptors. Windows
            // Server may reject TokenIsLessPrivilegedAppContainer with error 87.
            if (!DuplicateToken(token, 2, out var impersonation)) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (!GrantsRead(impersonation, package.Value) || GrantsRead(impersonation, "S-1-15-2-1"))
                    throw new InvalidDataException("Worker token failed the package access boundary");
                return impersonation;
            }
            catch { impersonation.Dispose(); throw; }
        }
    }

    internal static void VerifyPrivateRegistry()
    {
        // Use the package resource selected by Windows for this token. A missing
        // mapping or a different failure is not proof that writes are denied.
        const uint query = 1, set = 2, createChild = 4, createLink = 0x20, delete = 0x10000;
        const uint writeDacl = 0x40000, writeOwner = 0x80000;
        const int denied = unchecked((int)0x80070005);
        int result = GetAppContainerRegistryLocation(query, out var readable);
        using (readable)
        {
            if (result != 0 || readable.IsInvalid)
                throw new InvalidDataException($"Cannot verify the worker package registry (0x{result:X8})");
        }
        foreach (uint access in new[] {set, createChild, createLink, delete, writeDacl, writeOwner})
        {
            int hr = GetAppContainerRegistryLocation(access, out var key);
            using (key)
            {
                if (hr != denied) throw new InvalidDataException("Worker package registry is not sealed against changes");
            }
        }
    }

    [DllImport("userenv", ExactSpelling=true)]
    static extern int GetAppContainerRegistryLocation(uint requested, out SafeRegistryHandle key);

    // These are private, immutable in-memory descriptors. Everyone satisfies the
    // normal user check. The package half of an LPAC token must match its own SID
    // and exclude the All Application Packages group.
    static bool GrantsRead(SafeAccessTokenHandle token, string allowedPackage)
    {
        const uint read = 1;
        var descriptor = new RawSecurityDescriptor($"O:SYG:SYD:(A;;0x1;;;WD)(A;;0x1;;;{allowedPackage})");
        byte[] bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        var mapping = new GenericMapping { Read=read, Write=2, Execute=4, All=7 };
        byte[] privileges = new byte[1024];
        uint length = (uint)privileges.Length;
        if (!AccessCheck(bytes, token, read, ref mapping, privileges, ref length, out uint granted, out bool allowed))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return allowed && (granted & read) != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GenericMapping { public uint Read, Write, Execute, All; }
    [DllImport("advapi32", SetLastError=true)]
    static extern bool AccessCheck([In] byte[] descriptor, SafeAccessTokenHandle token, uint requested,
        ref GenericMapping mapping, [Out] byte[] privileges, ref uint size, out uint granted, out bool allowed);
    [DllImport("advapi32", SetLastError=true)]
    static extern bool DuplicateToken(SafeAccessTokenHandle token, int level, out SafeAccessTokenHandle result);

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
