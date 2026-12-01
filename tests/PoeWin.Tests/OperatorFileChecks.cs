using System.Runtime.InteropServices;
using PoeWin;

internal static class OperatorFileChecks
{
    [DllImport("kernel32", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern bool CreateHardLinkW(string link,string target,IntPtr security);

    internal static void Run(string dir, Action<bool,string> check)
    {
        string original=Path.Combine(dir,"original"),link=Path.Combine(dir,"linked-note");
        File.WriteAllText(original,"visible");
        check(Pipeline.MarkerNote(original)=="visible","single-link operator note is readable");
        if (OperatingSystem.IsWindows())
        {
            if (!CreateHardLinkW(link,original,IntPtr.Zero)) throw new IOException("Cannot create NTFS link fixture");
            check(Pipeline.MarkerNote(original)==null && Pipeline.MarkerNote(link)==null,"hard-linked notes refused through either name");
            File.Delete(link);
        }
        try { File.CreateSymbolicLink(link,original); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            Console.WriteLine("SKIP symbolic-link note fixture requires Windows symlink privileges");
            return;
        }
        check(Pipeline.MarkerNote(link)==null,"symbolic-link operator note refused");
    }
}
