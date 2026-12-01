using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace PoeWin;

internal static class OperatorFile
{
    [DllImport("kernel32", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32", SetLastError=true)]
    static extern uint GetFileType(SafeFileHandle file);
    [DllImport("kernel32", SetLastError=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoHandle info);
    [StructLayout(LayoutKind.Sequential)]
    struct FileInfoHandle
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    internal static FileStream OpenRead(string path, FileShare share = FileShare.Read)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Linked file");
            return new FileStream(path,FileMode.Open,FileAccess.Read,share);
        }
        // Read only the regular file addressed under the protected parent directory.
        // Request the reparse point itself and validate the very same OS handle.
        var handle=CreateFileW(path,0x80000000,(uint)share,IntPtr.Zero,3,0x00200000,IntPtr.Zero);
        if (handle.IsInvalid || GetFileType(handle)!=1 || !GetFileInformationByHandle(handle,out var info) ||
            (info.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory))!=0 || info.Links!=1)
        {
            handle.Dispose();
            throw new IOException("Unsafe or missing regular file");
        }
        return new FileStream(handle,FileAccess.Read);
    }
}
