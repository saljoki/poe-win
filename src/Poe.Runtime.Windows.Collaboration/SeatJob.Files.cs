using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Poe.Runtime.Windows.Collaboration;

internal static partial class SeatJob
{
    // A metadata-only open does not participate in Windows share checks. FILE_LIST_DIRECTORY
    // adds data access so an open with FileShare.Read also denies a competing rename/delete.
    const uint DirectoryRead = 0x80 | 0x01;
    [StructLayout(LayoutKind.Sequential)] struct FileTag { public FileAttributes Attributes; public uint Tag; }
    [StructLayout(LayoutKind.Sequential)] readonly record struct FileId(ulong Volume,ulong Low,ulong High);
    [StructLayout(LayoutKind.Sequential)] struct UnicodeName { public ushort Length,MaxLength; public nint Buffer; }
    [StructLayout(LayoutKind.Sequential)] struct ObjectAttributes
    { public uint Length; public nint Root,Name; public uint Flags; public nint Descriptor,SecurityQos; }
    [StructLayout(LayoutKind.Sequential)] struct IoStatus { public nint Status; public nuint Information; }
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint share,nint security,uint disposition,uint flags,nint template);
    [DllImport("kernel32",SetLastError=true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file,int kind,out FileTag info,int length);
    [DllImport("kernel32",EntryPoint="GetFileInformationByHandleEx",SetLastError=true)]
    static extern bool QueryId(SafeFileHandle file,int kind,out FileId id,int length);
    [DllImport("ntdll",ExactSpelling=true)]
    static extern int NtCreateFile(out SafeFileHandle file,uint access,ref ObjectAttributes attributes,out IoStatus io,
        nint allocation,uint fileAttributes,uint share,uint disposition,uint options,nint ea,uint eaSize);
    [DllImport("ntdll",ExactSpelling=true)] static extern uint RtlNtStatusToDosError(int status);

    // Pin every checked component. Existing writers/deleters prevent a pin; reparse points are
    // inspected as entries rather than followed. The executable and script stay pinned through exit.
    sealed class Pins : IDisposable
    {
        readonly List<SafeFileHandle> handles=[];
        SafeFileHandle Open(string path,bool directory)
        {
            var handle=CreateFileW(path,directory?DirectoryRead:0x80000000u,(uint)FileShare.Read,0,3,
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

        // #190: pins the image like Image and returns its SHA-256 (lower-case hex), for a caller that accepts a set of builds.
        internal string ImageDigest(string path)
        {
            DirectoryPath(Path.GetDirectoryName(path)??throw new InvalidDataException("Missing image directory"));
            var handle=Open(path,false);
            using var view=new SafeFileHandle(handle.DangerousGetHandle(),false);
            using var file=new FileStream(view,FileAccess.Read);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)).ToLowerInvariant();
        }

        public void Dispose()
        {
            for(int i=handles.Count-1;i>=0;i--)handles[i].Dispose();
        }
    }

    // The creation handle identifies the original object even if its former name is reused.
    // It shares delete so cleanup can acquire DELETE; the separate execution pin prevents
    // replacement while the path is in the child environment and current-directory arguments.
    internal sealed class ScratchLease : IDisposable
    {
        readonly SafeFileHandle original;
        internal string Path {get;}
        ScratchLease(string path,SafeFileHandle original) {Path=path;this.original=original;}

        internal static ScratchLease Create(string local,SecurityIdentifier sid)
        {
            string path=System.IO.Path.Combine(local,"PoeRoom-"+Guid.NewGuid().ToString("N"));
            var acl=new DirectorySecurity();
            acl.SetOwner(sid);acl.SetAccessRuleProtection(true,false);
            acl.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
            var descriptor=GCHandle.Alloc(acl.GetSecurityDescriptorBinaryForm(),GCHandleType.Pinned);
            nint buffer=0,name=0;
            try
            {
                // NtCreateFile(FILE_CREATE | FILE_DIRECTORY_FILE) atomically returns a handle
                // to a *new* directory. CreateDirectoryW followed by open would lose this identity.
                var ntPath=@"\??\"+path;
                buffer=Marshal.StringToHGlobalUni(ntPath);
                var length=checked((ushort)(ntPath.Length*sizeof(char)));
                var text=new UnicodeName {Length=length,MaxLength=checked((ushort)(length+sizeof(char))),Buffer=buffer};
                name=Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeName>());
                Marshal.StructureToPtr(text,name,false);
                var attributes=new ObjectAttributes {Length=(uint)Marshal.SizeOf<ObjectAttributes>(),Name=name,
                    Flags=0x40,Descriptor=descriptor.AddrOfPinnedObject()}; // OBJ_CASE_INSENSITIVE
                int status=NtCreateFile(out var handle,0x100080,ref attributes,out _,0,0,
                    (uint)(FileShare.ReadWrite|FileShare.Delete),2,0x00200021,0,0);
                if(status<0){handle.Dispose();throw new Win32Exception((int)RtlNtStatusToDosError(status),"create and pin exclusive scratch");}
                return new ScratchLease(path,handle);
            }
            finally{Marshal.FreeHGlobal(name);Marshal.FreeHGlobal(buffer);descriptor.Free();}
        }

        void CheckOriginal(SafeFileHandle entry)
        {
            Require(QueryId(original,18,out var expected,Marshal.SizeOf<FileId>()),"read original scratch identity");
            Require(QueryId(entry,18,out var found,Marshal.SizeOf<FileId>()),"read current scratch identity");
            Require(GetFileInformationByHandleEx(entry,9,out var tag,Marshal.SizeOf<FileTag>()),"inspect scratch root");
            if(expected!=found || (tag.Attributes & (FileAttributes.Directory|FileAttributes.ReparsePoint|FileAttributes.Device))!=FileAttributes.Directory)
                throw new InvalidDataException("Scratch root identity changed");
        }

        internal IDisposable PinForExecution()
        {
            var handle=CreateFileW(Path,DirectoryRead,(uint)FileShare.Read,0,3,0x02200000,0);
            try
            {
                Require(!handle.IsInvalid,"pin scratch for execution");CheckOriginal(handle);
                return handle;
            }
            catch{handle.Dispose();throw;}
        }

        internal Task RemoveAsync()=>SeatEnding.RemoveAsync(()=>RemoveScratch(Path,CheckOriginal));
        public void Dispose()=>original.Dispose();
    }

    // Decision 25 as amended after the audit of Part B: one capture into rooms-drill\<family> under the
    // installation folder. Both folders are Administrators' and are checked before the write; the seat may only
    // list and create files there. DrillCapture.Write never overwrites a file.
    internal static bool WriteCapture(string home,string family,byte[] json,DateTimeOffset now)
    {
        string folder=DrillCapture.FamilyFolder(home,family);
        string? self=WindowsIdentity.GetCurrent().User?.Value;
        if(self is null || !DrillCapture.FolderSafe(WindowsManagedPolicyProbe.ReadEntry(Path.Combine(home,DrillWindow.FolderName),directory:true),
            WindowsManagedPolicyProbe.ReadEntry(folder,directory:true),self))
            throw new InvalidDataException("The capture folder is not protected.");
        return DrillCapture.Write(folder,json,now);
    }

    [DllImport("kernel32",SetLastError=true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle file,int kind,ref uint flags,int length);

    static void RemoveScratch(string path,Action<SafeFileHandle> checkOriginal)
    {
        // Work as the seat. Hold each directory against replacement, open the reparse entry
        // itself, and unlink by handle. Even a read-only hard link is removed without changing
        // the attributes of the underlying file or traversing a junction.
        int count=0;
        // Windows removes a read-only entry this way only through a handle that may also write attributes ([MS-FSA] 2.1.5.15.4).
        // An entry whose own rules refuse that right is still opened as before.
        static SafeFileHandle OpenEntry(string entry)
        {
            var handle=CreateFileW(entry,0x10180,(uint)FileShare.Read,0,3,0x02200000,0);
            if(!handle.IsInvalid || Marshal.GetLastPInvokeError()!=5)return handle;
            handle.Dispose();
            return CreateFileW(entry,0x10080,(uint)FileShare.Read,0,3,0x02200000,0);
        }
        void RemoveEntry(string entry,int depth)
        {
            if(depth>64 || ++count>16384)throw new IOException("Scratch exceeds cleanup budget");
            using var handle=OpenEntry(entry);
            Require(!handle.IsInvalid,"open cleanup entry");
            if(depth==0)checkOriginal(handle);
            Require(GetFileInformationByHandleEx(handle,9,out var info,Marshal.SizeOf<FileTag>()),"inspect cleanup entry");
            if((info.Attributes&(FileAttributes.ReparsePoint|FileAttributes.Directory))==FileAttributes.Directory)
                foreach(var child in Directory.EnumerateFileSystemEntries(entry))RemoveEntry(child,depth+1);
            uint disposition=0x13; // DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE
            Require(SetFileInformationByHandle(handle,21,ref disposition,sizeof(uint)),"unlink exact scratch entry");
        }
        RemoveEntry(path,0);
    }
}
