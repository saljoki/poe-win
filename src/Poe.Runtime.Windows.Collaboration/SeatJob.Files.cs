using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Poe.Runtime.Windows.Collaboration;

internal static partial class SeatJob
{
    [StructLayout(LayoutKind.Sequential)] struct FileTag { public FileAttributes Attributes; public uint Tag; }
    [StructLayout(LayoutKind.Sequential)] struct SecurityAttributes { public int Size; public nint Descriptor; public int Inherit; }
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint share,nint security,uint disposition,uint flags,nint template);
    [DllImport("kernel32",SetLastError=true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file,int kind,out FileTag info,int length);
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool CreateDirectoryW(string path,ref SecurityAttributes security);

    // Pin every checked component. Existing writers/deleters prevent a pin; reparse points are
    // inspected as entries rather than followed. The executable and script stay pinned through exit.
    sealed class Pins : IDisposable
    {
        readonly List<SafeFileHandle> handles=[];
        SafeFileHandle Open(string path,bool directory)
        {
            var handle=CreateFileW(path,directory?0x80u:0x80000000u,(uint)FileShare.Read,0,3,
                0x00200000u|(directory?0x02000000u:0),0);
            if(handle.IsInvalid)
            {
                int code=Marshal.GetLastPInvokeError();handle.Dispose();
                throw new Win32Exception(code,"open pinned entry");
            }
            handles.Add(handle);
            Require(GetFileInformationByHandleEx(handle,9,out var tag,Marshal.SizeOf<FileTag>()),"inspect pinned entry");
            if ((tag.Attributes & (FileAttributes.ReparsePoint|FileAttributes.Device))!=0 ||
                ((tag.Attributes & FileAttributes.Directory)!=0)!=directory)throw new InvalidDataException("Unexpected entry type");
            return handle;
        }

        internal void DirectoryPath(string path)
        {
            var root=Path.GetPathRoot(path);
            if (root is not {Length:3} || root[1]!=':' || root[2]!='\\' ||
                !Path.GetFullPath(path).Equals(path,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Expected a canonical local directory");
            string current=root;
            foreach(var part in path[root.Length..].Split('\\',StringSplitOptions.RemoveEmptyEntries))
            {
                if(part.Contains(':'))throw new InvalidDataException("Invalid directory component");
                current=Path.Combine(current,part);Open(current,true);
            }
        }

        internal void Image(string path,string expected)
        {
            DirectoryPath(Path.GetDirectoryName(path)??throw new InvalidDataException("Missing image directory"));
            var handle=Open(path,false);
            // Pins owns the underlying handle beyond the lifetime of this hash stream.
            using var view=new SafeFileHandle(handle.DangerousGetHandle(),false);
            using var file=new FileStream(view,FileAccess.Read);
            if(!WindowsSeat.MatchesDigest(file,expected))throw new InvalidDataException("Executable pin mismatch");
        }

        public void Dispose()
        {
            for(int i=handles.Count-1;i>=0;i--)handles[i].Dispose();
        }
    }

    static string CreateScratch(string local,SecurityIdentifier sid)
    {
        string path=Path.Combine(local,"PoeRoom-"+Guid.NewGuid().ToString("N"));
        var acl=new DirectorySecurity();
        acl.SetOwner(sid);acl.SetAccessRuleProtection(true,false);
        var inherit=InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit;
        acl.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,inherit,PropagationFlags.None,AccessControlType.Allow));
        var descriptor=GCHandle.Alloc(acl.GetSecurityDescriptorBinaryForm(),GCHandleType.Pinned);
        try
        {
            var security=new SecurityAttributes{Size=Marshal.SizeOf<SecurityAttributes>(),Descriptor=descriptor.AddrOfPinnedObject()};
            Require(CreateDirectoryW(path,ref security),"create exclusive seat scratch");
            return path;
        }
        finally{descriptor.Free();}
    }

    [DllImport("kernel32",SetLastError=true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle file,int kind,ref uint flags,int length);

    static void RemoveScratch(string path)
    {
        // Work as the seat. Hold each directory against replacement, open the reparse entry
        // itself, and unlink by handle. Even a read-only hard link is removed without changing
        // the attributes of the underlying file or traversing a junction.
        int count=0;
        void RemoveEntry(string entry,int depth)
        {
            if(depth>64 || ++count>16384)throw new IOException("Scratch exceeds cleanup budget");
            using var handle=CreateFileW(entry,0x10080,(uint)FileShare.Read,0,3,0x02200000,0);
            Require(!handle.IsInvalid,"open cleanup entry");
            Require(GetFileInformationByHandleEx(handle,9,out var info,Marshal.SizeOf<FileTag>()),"inspect cleanup entry");
            if((info.Attributes&(FileAttributes.ReparsePoint|FileAttributes.Directory))==FileAttributes.Directory)
                foreach(var child in Directory.EnumerateFileSystemEntries(entry))RemoveEntry(child,depth+1);
            uint disposition=0x13; // DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE
            Require(SetFileInformationByHandle(handle,21,ref disposition,sizeof(uint)),"unlink exact scratch entry");
        }
        RemoveEntry(path,0);
    }
}
