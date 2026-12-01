using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PoeWin;

// Pin the checked directory and all parents for the duration of a launch or
// retention operation. Do not traverse entries inside a worker-owned directory.
[SupportedOSPlatform("windows")]
internal sealed class WorkerDirectory : IDisposable
{
    readonly List<SafeFileHandle> handles = [];
    internal string Path {get;}
    internal string Id {get;private set;} = "";

    WorkerDirectory(string path) => Path=path;

    internal static WorkerDirectory Open(string path, bool forRename=false, string? expectedParentId=null)
    {
        string full=System.IO.Path.GetFullPath(path);
        string? root=System.IO.Path.GetPathRoot(full);
        if (!string.Equals(full,path,StringComparison.OrdinalIgnoreCase) || root is not {Length:3} ||
            root[1]!=':' || root[2]!='\\' || full.Length<=root.Length)
            throw new InvalidDataException("Expected a canonical local drive path");
        var instance=new WorkerDirectory(full);
        try
        {
            string current=root;
            string[] parts=full[root.Length..].Split('\\');
            for(int i=0;i<parts.Length;i++)
            {
                if (parts[i].Length==0 || parts[i].Contains(':')) throw new InvalidDataException("Invalid directory component");
                current=System.IO.Path.Combine(current,parts[i]);
                bool final=i==parts.Length-1;
                var handle=CreateFileW(current,0x80u|(final&&forRename?0x10000u:0u),
                    (uint)FileShare.Read, IntPtr.Zero,3,0x02000000|0x00200000,IntPtr.Zero);
                if(handle.IsInvalid)
                {
                    int error=Marshal.GetLastWin32Error();
                    handle.Dispose();
                    throw new Win32Exception(error,"Open plain worker directory");
                }
                instance.handles.Add(handle);
                if (!GetFileInformationByHandleEx(handle,9,out FileTag tag,8)) throw Error("Inspect worker directory");
                if ((tag.Attributes & (FileAttributes.Directory|FileAttributes.ReparsePoint))!=FileAttributes.Directory)
                    throw new IOException("Refused reparse point or non-directory in worker path");
                if (final || (i==parts.Length-2 && expectedParentId!=null))
                {
                    if (!GetFileInformationByHandleEx(handle,18,out FileId id,24)) throw Error("Identify worker directory");
                    string key=$"{id.Volume:X16}{id.Low:X16}{id.High:X16}";
                    if (final) instance.Id=key;
                    else if (key!=expectedParentId) throw new IOException("Worker package directory identity changed");
                }
            }
            return instance;
        }
        catch {instance.Dispose();throw;}
    }

    internal static bool Exists(string path)
    {
        try { _=File.GetAttributes(path); return true; }
        catch(FileNotFoundException) {return false;}
        catch(DirectoryNotFoundException) {return false;}
    }

    // Windows x64 FILE_RENAME_INFO. ReplaceIfExists=false. The caller also
    // holds a verified parent-directory lease on the private destination.
    internal void Rename(string destination)
    {
        if (IntPtr.Size!=8) throw new PlatformNotSupportedException("Requires x64 Windows");
        byte[] name=Encoding.Unicode.GetBytes(destination);
        int length=checked(20+name.Length+2);
        var rename=new byte[Math.Max(24,length)];
        BitConverter.TryWriteBytes(rename.AsSpan(16),name.Length);
        name.CopyTo(rename,20);
        if (!SetFileInformationByHandle(handles[^1],3,rename,(uint)rename.Length))
            throw Error("Retain worker package on the same volume");
    }

    public void Dispose()
    {
        for(int i=handles.Count-1;i>=0;i--) handles[i].Dispose();
        handles.Clear();
    }
    static Win32Exception Error(string operation)=>new(Marshal.GetLastWin32Error(),operation);
    [StructLayout(LayoutKind.Sequential)] struct FileTag {public FileAttributes Attributes; public uint Tag;}
    [StructLayout(LayoutKind.Sequential)] struct FileId {public ulong Volume,Low,High;}
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32",SetLastError=true)] static extern bool GetFileInformationByHandleEx(SafeFileHandle handle,int info,out FileTag data,uint length);
    [DllImport("kernel32",SetLastError=true)] static extern bool GetFileInformationByHandleEx(SafeFileHandle handle,int info,out FileId data,uint length);
    [DllImport("kernel32",SetLastError=true)] static extern bool SetFileInformationByHandle(SafeFileHandle handle,int info,byte[] data,uint length);
}
