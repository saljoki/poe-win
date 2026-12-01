using System.Text;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace PoeWin;

internal static class WorkerFailure
{
    // The trusted fixture records only managed type and method names and numeric
    // errors. Do not copy exception messages, arguments or worker output into state.
    static bool Symbol(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '_' or ':' or ' ' or '-';
    internal static int Record(Exception error, string[] args)
    {
        try
        {
            if (args is ["fixture", var id, _] && id.Length is > 0 and < 80 &&
                id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            {
                var parts = new List<string>();
                for (Exception? ex=error; ex != null && parts.Count < 5; ex=ex.InnerException)
                {
                    var type = ex is TypeInitializationException init ? init.TypeName : ex.GetType().FullName;
                    string item = $"{type} {ex.TargetSite?.DeclaringType?.Name}.{ex.TargetSite?.Name} {ex.HResult:X8}";
                    parts.Add(new string(item.Where(Symbol).Take(140).ToArray()));
                }
                if (OperatingSystem.IsWindows()) parts.Add(SystemLibrary());
                using var f=new FileStream(Path.Combine(Environment.CurrentDirectory,id+".boot"),FileMode.CreateNew,FileAccess.Write,FileShare.Read);
                f.Write(Encoding.ASCII.GetBytes(string.Join(" - ",parts)));
            }
        }
        catch { } // Diagnostic failures must preserve the original return code.
        return 0x47000000 | (error.GetBaseException().HResult & 0xffff);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static string SystemLibrary()
    {
        var dir = new StringBuilder(512);
        uint length = GetSystemDirectoryW(dir, (uint)dir.Capacity);
        if (length is 0 or >= 512) return "system directory unavailable";
        var path = Path.Combine(dir.ToString(),"bcrypt.dll");
        int file = 0, membership = -1;
        try { using var f = File.OpenRead(path); _ = f.ReadByte(); }
        catch (Exception err) { file = err.HResult & 0xffff; }
        try
        {
            using var id=WindowsIdentity.GetCurrent();
            membership = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.User) ? 1 : 0;
        }
        catch (Exception err) { membership = err.HResult; }
        var absolute = LoadLibraryExW(path,IntPtr.Zero,0x800);
        int absoluteError = absolute == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        if (absolute != IntPtr.Zero) FreeLibrary(absolute);
        var named = LoadLibraryExW("bcrypt.dll",IntPtr.Zero,0x800);
        int nameError = named == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        if (named != IntPtr.Zero) FreeLibrary(named);
        return $"bcrypt read {file} absolute {absoluteError} system32 {nameError} users {membership}";
    }
    [DllImport("kernel32", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern uint GetSystemDirectoryW(StringBuilder buffer, uint size);
    [DllImport("kernel32", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
    [DllImport("kernel32")] static extern bool FreeLibrary(IntPtr module);

    internal static string? Read(string workspace, string id)
    {
        try
        {
            using var f=OperatorFile.OpenRead(Path.Combine(workspace,id+".boot"));
            long length = f.Length;
            if (length is < 1 or > 1000) return null;
            var buffer=new byte[(int)length];
            f.ReadExactly(buffer);
            return buffer.All(b => b < 128 && Symbol((char)b)) ? Encoding.ASCII.GetString(buffer) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
