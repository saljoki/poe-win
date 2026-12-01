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
        else
        {
            File.CreateSymbolicLink(link,original);
            check(Pipeline.MarkerNote(link)==null,"linked operator note refused");
        }
    }
}
