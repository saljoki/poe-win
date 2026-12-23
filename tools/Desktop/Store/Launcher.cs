// Windows 11 includes .NET Framework 4.8. The build uses its x64 compiler.
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

public static class PoeStoreLauncher
{
    const string Family = "Microsoft.PowerShell_8wekyb3d8bbwe";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int GetPackagesByPackageFamily(string family, ref uint count,
        [Out] IntPtr[] names, ref uint length, IntPtr buffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int GetPackagePathByFullName(string name, ref uint length, StringBuilder path);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBox(IntPtr owner, string text, string title, uint type);

    // Ask Windows for this user's registered stable release on each launch, including after updates.
    // Never resolve PowerShell against the working directory, a writable alias or PATH.
    static string[] RegisteredNames()
    {
        uint count = 0, length = 0;
        const int insufficientBuffer = 122;
        if (GetPackagesByPackageFamily(Family, ref count, null, ref length, IntPtr.Zero) != insufficientBuffer ||
            count == 0 || count > 64 || length == 0 || length > 16384) return null;
        var names = new IntPtr[count];
        var buffer = Marshal.AllocHGlobal(checked((int)length * 2));
        try
        {
            if (GetPackagesByPackageFamily(Family, ref count, names, ref length, buffer) != 0) return null;
            var registered = new string[count];
            for (int i = 0; i < count; i++)
                registered[i] = Marshal.PtrToStringUni(names[i]);
            return registered;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    static string RegisteredPath(string name)
    {
        var path = new StringBuilder(32768);
        uint size = (uint)path.Capacity;
        return GetPackagePathByFullName(name, ref size, path) == 0 ? path.ToString() : null;
    }

    static Version EngineVersion(string shell)
    {
        if (String.IsNullOrEmpty(shell) || !File.Exists(shell)) return null;
        // pwsh.exe is a .NET apphost. Check the adjacent PowerShell engine version.
        try
        {
            var engine = Path.Combine(Path.GetDirectoryName(shell), "System.Management.Automation.dll");
            var version = FileVersionInfo.GetVersionInfo(engine);
            return new Version(version.FileMajorPart, version.FileMinorPart);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static string StoreShell()
    {
        return StoreShell(RegisteredNames(), RegisteredPath, EngineVersion);
    }

    public static string StoreShell(string[] names, Func<string, string> lookup, Func<string, Version> version)
    {
        if (names == null) return null;
        string selected = null;
        foreach (string name in names)
        {
            if (!IsStableShell(name)) continue;
            if (selected != null) return null;
            selected = name;
        }
        if (selected == null) return null;
        var path = lookup(selected);
        if (String.IsNullOrEmpty(path)) return null;
        var shell = Path.Combine(path, "pwsh.exe");
        return Supported(version(shell)) ? shell : null;
    }

    static bool Supported(Version version)
    {
        return version != null && version.Major == 7 && version.Minor >= 4;
    }

    public static string SelectShell(string standard, Func<string, Version> version, Func<string> store)
    {
        return Supported(version(standard)) ? standard : store();
    }

    public static bool IsStableShell(string name)
    {
        return name != null && Regex.IsMatch(name,
            @"\AMicrosoft\.PowerShell_[0-9]+(?:\.[0-9]+){3}_x64__8wekyb3d8bbwe\z");
    }

    public static ProcessStartInfo StartInfo(string[] args, string directory, string shell)
    {
        if (args.Length != 0 && (args.Length != 1 || args[0] != "--check-layout")) return null;
        var script = Path.Combine(directory, "Start-PoeDesktop.ps1");
        return new ProcessStartInfo(shell, "-NoLogo -NoProfile -NonInteractive -STA -File \"" +
            script + "\"" + (args.Length == 1 ? " -CheckLayout" : ""))
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true
        };
    }

    static int Main(string[] args)
    {
        bool started = false;
        try
        {
            using (var user = WindowsIdentity.GetCurrent())
                if (user.IsSystem || new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
                    return Refuse(args, "Open Poe from Start with an ordinary Windows account.");

            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string shell = String.IsNullOrEmpty(programFiles) ? null :
                Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe");
            shell = SelectShell(shell, EngineVersion, StoreShell);
            if (!File.Exists(shell)) return Refuse(args, "Poe needs PowerShell 7.4 or later (x64) from Microsoft Store or Program Files.");
            var start = StartInfo(args, AppDomain.CurrentDomain.BaseDirectory, shell);
            if (start == null) return 2;
            using (var child = Process.Start(start))
            {
                started = true;
                child.WaitForExit();
                if (child.ExitCode == 0) return 0;
            }
        }
        catch (Exception) { /* Never display process output, paths or account details. */ }
        if (started) return Refuse(args, "Poe exited with an error. Reopen Poe to check the saved review before starting another one.");
        return Refuse(args, "Poe could not start. Check PowerShell 7.4 or later and your organization's application policy. Keep Windows security settings unchanged.");
    }

    static int Refuse(string[] args, string reason)
    {
        if (args.Length == 0) MessageBox(IntPtr.Zero, reason, "Poe Desktop", 0x10);
        return 1;
    }
}
