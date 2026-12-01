using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace PoeWin;

[SupportedOSPlatform("windows")]
internal static class WorkerRegistryCapability
{
    // Windows resolves the documented registryRead capability to its own SID.
    // Never import a capability name or SID from the repository or its target.
    internal static SecurityIdentifier Resolve()
    {
        if (!DeriveCapabilitySidsFromName("registryRead", out IntPtr groups, out uint groupCount,
            out IntPtr capabilities, out uint count))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (count != 1 || capabilities == IntPtr.Zero) throw new InvalidDataException("Unexpected registryRead capability count");
            var sid = new SecurityIdentifier(Marshal.ReadIntPtr(capabilities));
            if (!sid.Value.StartsWith("S-1-15-3-", StringComparison.Ordinal))
                throw new InvalidDataException("Windows returned an invalid capability SID");
            return sid;
        }
        finally
        {
            FreeSids(capabilities, count);
            FreeSids(groups, groupCount);
        }
    }

    static void FreeSids(IntPtr entries, uint count)
    {
        if (entries == IntPtr.Zero) return;
        for (int i=0; i<count; i++) LocalFree(Marshal.ReadIntPtr(entries, checked(i * IntPtr.Size)));
        LocalFree(entries);
    }

    [DllImport("kernelbase", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern bool DeriveCapabilitySidsFromName(string name, out IntPtr groups, out uint groupCount,
        out IntPtr capabilities, out uint count);
    [DllImport("kernel32")] static extern IntPtr LocalFree(IntPtr memory);
}
