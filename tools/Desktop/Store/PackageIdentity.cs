using System;
using System.Runtime.InteropServices;
using System.Text;

// Only used by the builder. Windows computes the publisher ID from the manifest publisher.
public static class PoeStoreIdentity
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PackageId
    {
        public uint Reserved, Architecture;
        public ulong Version;
        public string Name, Publisher, ResourceId, PublisherId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int PackageFamilyNameFromId(ref PackageId id, ref uint capacity, StringBuilder family);

    public static string Family(string name, string publisher)
    {
        // Architecture and version do not participate in the family name.
        var id = new PackageId { Name = name, Publisher = publisher, Architecture = 9, Version = 1UL << 48 };
        var family = new StringBuilder(128);
        uint capacity = (uint)family.Capacity;
        if (PackageFamilyNameFromId(ref id, ref capacity, family) != 0)
            throw new InvalidOperationException("Windows could not resolve the Store family.");
        return family.ToString();
    }
}
