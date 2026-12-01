using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PoeWin;

// Only called for an attested suspended process. The installer records the
// fresh registration before it exists. No untrusted process has ever run with
// a writable key during inventory, partial sealing or retry.
[SupportedOSPlatform("windows")]
internal sealed class WorkerPrivateRegistry : IDisposable
{
    const int Read = 0x20019, WriteDac = 0x40000, OpenLink = 8;
    const int Mutate = 0xD0026; // DELETE, WRITE_DAC, WRITE_OWNER, KEY_SET_VALUE/CREATE_SUB_KEY/CREATE_LINK
    const int MaxNodes = 32, MaxDepth = 4, MaxName = 128;
    const int NoMoreItems = 259, FileNotFound = 2, InsufficientBuffer = 122;
    const uint OwnerInfo = 1, DaclInfo = 4;
    static readonly SecurityIdentifier OwnerRights = new("S-1-3-4");

    sealed record Node(string Path, SafeRegistryHandle Key, SecurityIdentifier Owner);

    readonly List<Node> nodes = [];
    readonly SecurityIdentifier worker, package;
    internal string Fingerprint { get; private set; } = "";

    WorkerPrivateRegistry(SecurityIdentifier worker, SecurityIdentifier package)
    {
        this.worker=worker;
        this.package=package;
    }

    internal static WorkerPrivateRegistry Discover(SafeAccessTokenHandle token, SecurityIdentifier worker, SecurityIdentifier package)
    {
        var registry=new WorkerPrivateRegistry(worker,package);
        try
        {
            using var scoped=WindowsIdentity.RunImpersonated(token, () =>
            {
                int hr=GetAppContainerRegistryLocation(Read,out var storage);
                if (hr<0) { storage?.Dispose(); throw new IOException($"Open worker package registry (HRESULT 0x{(uint)hr:X8})",hr); }
                return storage;
            });
            registry.Visit(Open(scoped,""),"",0);
            using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach(var node in registry.nodes.OrderBy(n => n.Path,StringComparer.Ordinal))
                digest.AppendData(Encoding.Unicode.GetBytes(node.Path+"\0"+node.Owner.Value+"\0"));
            registry.Fingerprint=Convert.ToHexString(digest.GetHashAndReset());
            return registry;
        }
        catch { registry.Dispose(); throw; }
    }

    static SafeRegistryHandle Open(SafeRegistryHandle parent,string name)
    {
        Check(RegOpenKeyExW(parent,name,OpenLink,Read|WriteDac,out var result),"Open exact registry key");
        return result;
    }

    void Visit(SafeRegistryHandle key,string path,int depth)
    {
        bool retained=false;
        try
        {
            if (depth>MaxDepth || nodes.Count>=MaxNodes)
                throw new InvalidDataException("Worker registry tree exceeds its enrollment limits");
            uint bytes=0;
            int status=RegQueryValueExW(key,"SymbolicLinkValue",IntPtr.Zero,out _,IntPtr.Zero,ref bytes);
            if (status!=FileNotFound) throw new InvalidDataException("Worker registry key is linked or unreadable");
            var descriptor=Security(key);
            var owner=descriptor.Owner ?? throw new InvalidDataException("Missing registry owner");
            if (!owner.Equals(worker) && !owner.Equals(package) && !owner.IsWellKnown(WellKnownSidType.LocalSystemSid) &&
                !owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid))
                throw new InvalidDataException("Unrecognized worker registry key owner");
            nodes.Add(new Node(path,key,owner));
            retained=true;
            for(uint index=0;;index++)
            {
                var name=new StringBuilder(MaxName+1);
                uint size=(uint)name.Capacity;
                status=RegEnumKeyExW(key,index,name,ref size,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero);
                if (status==NoMoreItems) break;
                Check(status,"Enumerate worker registry");
                string component=name.ToString();
                if (component.Length==0 || component.Length>MaxName || component.Any(char.IsControl) ||
                    component.Contains('\\') || component.Contains('/') || nodes.Count>=MaxNodes || depth>=MaxDepth)
                    throw new InvalidDataException("Invalid worker registry tree");
                Visit(Open(key,component),path+"\\"+component,depth+1);
            }
        }
        finally { if (!retained) key.Dispose(); }
    }

    static RawSecurityDescriptor Security(SafeRegistryHandle key)
    {
        int n=0;
        int rc=RegGetKeySecurity(key,OwnerInfo|DaclInfo,null,ref n);
        if (rc!=InsufficientBuffer || n<=0 || n>65536)
            throw new InvalidDataException("Invalid worker registry security descriptor");
        byte[] bytes=new byte[n];
        Check(RegGetKeySecurity(key,OwnerInfo|DaclInfo,bytes,ref n),"Read worker registry security");
        var sd=new RawSecurityDescriptor(bytes,0);
        if (sd.DiscretionaryAcl==null) throw new InvalidDataException("Worker registry has no DACL");
        return sd;
    }

    internal void EnsureDenials(bool apply)
    {
        // Children were opened before mutation, component by component with
        // OPEN_LINK. Explicit noninheriting denies never re-ACL other objects.
        foreach (var node in nodes.AsEnumerable().Reverse())
        {
            var sd=Security(node.Key);
            if (sd.Owner!=node.Owner) throw new IOException("Worker registry owner changed");
            if (!SetDenials(sd,worker,package,node.Owner,apply)) continue;
            byte[] bytes=new byte[sd.BinaryLength];
            sd.GetBinaryForm(bytes,0);
            Check(RegSetKeySecurity(node.Key,DaclInfo,bytes),"Seal worker registry");
            var confirmed=Security(node.Key);
            if (confirmed.Owner!=node.Owner) throw new IOException("Worker registry owner changed");
            SetDenials(confirmed,worker,package,node.Owner,false);
        }
        // Flush the hive once per enrollment, before its independent file
        // receipt advances to sealed. A partial run replays the same denies.
        if (apply) Check(RegFlushKey(nodes[0].Key),"Persist worker registry seal");
    }

    internal static bool SetDenials(RawSecurityDescriptor sd,SecurityIdentifier worker, SecurityIdentifier package,
        SecurityIdentifier owner,bool apply)
    {
        RawAcl acl=sd.DiscretionaryAcl!;
        bool changed=false;
        Require(worker,Mutate);
        Require(package,Mutate);
        if (owner.Equals(worker)||owner.Equals(package)) Require(OwnerRights,WriteDac);
        return changed;

        void Require(SecurityIdentifier sid,int mask)
        {
            for(int i=0;i<acl.Count;i++)
            {
                // Only a directly applicable denial before every allow counts.
                // An object-specific or inherited rule is not our marker.
                if (acl[i] is not CommonAce { AceQualifier:AceQualifier.AccessDenied, AceFlags:AceFlags.None, IsCallback:false } ace) break;
                if (ace.SecurityIdentifier.Equals(sid) && (ace.AccessMask&mask)==mask) return;
            }
            if (!apply) throw new InvalidDataException("Worker registry denial is missing");
            acl.InsertAce(0,new CommonAce(AceFlags.None,AceQualifier.AccessDenied,mask,sid,false,null));
            changed=true;
        }
    }

    public void Dispose()
    {
        foreach(var node in nodes) node.Key.Dispose();
        nodes.Clear();
    }

    static void Check(int status,string operation)
    {
        if(status!=0) throw new Win32Exception(status,$"{operation} (Win32 {status})");
    }

    [DllImport("userenv",ExactSpelling=true)]
    static extern int GetAppContainerRegistryLocation(int access,out SafeRegistryHandle key);
    [DllImport("advapi32",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int RegOpenKeyExW(SafeRegistryHandle key,string name,int options,int access,out SafeRegistryHandle result);
    [DllImport("advapi32",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int RegEnumKeyExW(SafeRegistryHandle key,uint index,StringBuilder name,ref uint nameLength,IntPtr reserved,IntPtr className,IntPtr classLength,IntPtr lastWrite);
    [DllImport("advapi32",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int RegQueryValueExW(SafeRegistryHandle key,string name,IntPtr reserved,out uint type,IntPtr data,ref uint size);
    [DllImport("advapi32",ExactSpelling=true)]
    static extern int RegGetKeySecurity(SafeRegistryHandle key,uint information,[Out] byte[]? descriptor,ref int bytes);
    [DllImport("advapi32",ExactSpelling=true)]
    static extern int RegSetKeySecurity(SafeRegistryHandle key,uint information,byte[] descriptor);
    [DllImport("advapi32",ExactSpelling=true)]
    static extern int RegFlushKey(SafeRegistryHandle key);
}
