using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace PoeWin;

internal static class WorkerEnvironment
{
    internal sealed record MachineFolders(string Windows,string System,string Programs,string ProgramsX86,
        string CommonFiles,string CommonFilesX86,string ProgramData,string Public,string ComputerName);

    [SupportedOSPlatform("windows")]
    internal static string Build(string workerProfile,string scratch,string installedApp)
    {
        static string Folder(Environment.SpecialFolder folder) =>
            Environment.GetFolderPath(folder,Environment.SpecialFolderOption.DoNotVerify);
        // These are Windows known folders. Never enumerate/copy an environment
        // block from the supervisor, user profile or machine registry.
        Guid publicFolder = new("dfdf76a2-c82a-4d63-906a-5644ac457385");
        Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(ref publicFolder,0x4000,IntPtr.Zero,out var value));
        try
        {
            var machine=new MachineFolders(Folder(Environment.SpecialFolder.Windows),Environment.SystemDirectory,
                Folder(Environment.SpecialFolder.ProgramFiles),Folder(Environment.SpecialFolder.ProgramFilesX86),
                Folder(Environment.SpecialFolder.CommonProgramFiles),Folder(Environment.SpecialFolder.CommonProgramFilesX86),
                Folder(Environment.SpecialFolder.CommonApplicationData),
                Marshal.PtrToStringUni(value) ?? throw new InvalidDataException("Missing public profile directory"),
                Environment.MachineName);
            return Compose(workerProfile,scratch,installedApp,machine);
        }
        finally { Marshal.FreeCoTaskMem(value); }
    }

    internal static string Compose(string workerProfile,string scratch,string installedApp,MachineFolders machine)
    {
        foreach(string path in new[]{workerProfile,scratch,installedApp,machine.Windows,machine.System,machine.Programs,machine.ProgramsX86,
                machine.CommonFiles,machine.CommonFilesX86,machine.ProgramData,machine.Public})
            ValidateFolder(path);
        if(!Regex.IsMatch(machine.ComputerName,@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,62}\z"))
            throw new InvalidDataException("Invalid worker computer name");
        string store=workerProfile+@"\AppData\Local\Packages\";
        if (!scratch.StartsWith(store,StringComparison.OrdinalIgnoreCase) ||
            !Regex.IsMatch(scratch[store.Length..],@"\APoe\.Win\.Worker\.[0-9a-f]{40}\\AC(?:\\|\z)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
            throw new InvalidDataException("Worker scratch must be inside the registered package AC directory");
        string payload=machine.Programs+@"\PoeWin\";
        if (!installedApp.StartsWith(payload,StringComparison.OrdinalIgnoreCase) ||
            !Regex.IsMatch(installedApp[payload.Length..],@"\A[A-Fa-f0-9]{64}\z"))
            throw new InvalidDataException("Worker bundle location must be the installed version directory");
        // The trusted bootstrap may only load extracted assets from the
        // administrator-owned version directory. Payloads requiring a write
        // here fail closed. Repository subprocesses have their own scratch.
        // USERPROFILE and APPDATA identify the ordinary profile for Windows'
        // package activation. LPAC ACLs enforce the actual filesystem boundary.
        var vars=new SortedDictionary<string,string>(StringComparer.OrdinalIgnoreCase) {
            ["ALLUSERSPROFILE"]=machine.ProgramData, ["APPDATA"]=workerProfile+@"\AppData\Roaming",
            ["CommonProgramFiles"]=machine.CommonFiles, ["CommonProgramFiles(x86)"]=machine.CommonFilesX86,
            ["CommonProgramW6432"]=machine.CommonFiles, ["COMPUTERNAME"]=machine.ComputerName,
            ["ComSpec"]=machine.System+@"\cmd.exe", ["DOTNET_BUNDLE_EXTRACT_BASE_DIR"]=installedApp,
            ["HOMEDRIVE"]=workerProfile[..2], ["HOMEPATH"]=workerProfile[2..],
            ["LOCALAPPDATA"]=workerProfile+@"\AppData\Local", ["OS"]="Windows_NT", ["PATH"]=machine.System,
            ["ProgramData"]=machine.ProgramData, ["ProgramFiles"]=machine.Programs, ["ProgramFiles(x86)"]=machine.ProgramsX86,
            ["ProgramW6432"]=machine.Programs, ["PUBLIC"]=machine.Public, ["SystemDrive"]=machine.Windows[..2],
            ["SystemRoot"]=machine.Windows, ["TEMP"]=scratch, ["TMP"]=scratch, ["USERDOMAIN"]=machine.ComputerName,
            ["USERNAME"]="PoeWinWorker", ["USERPROFILE"]=workerProfile, ["WINDIR"]=machine.Windows
        };
        string block=string.Join('\0',vars.Select(v=>v.Key+"="+v.Value))+"\0\0";
        if(block.Length>32767) throw new InvalidDataException("Worker environment exceeds the supported size");
        return block;
    }

    static void ValidateFolder(string path)
    {
        if(path.Length<4 || path.Length>32767 || !char.IsAsciiLetter(path[0]) || path[1]!=':' || path[2]!='\\' ||
            path[3..].Any(c=>char.IsControl(c) || c is '<' or '>' or ':' or '"' or '/' or '|' or '?' or '*' or ';') ||
            path[3..].Split('\\').Any(part=>part.Length==0 || part.EndsWith('.') || part.EndsWith(' ')))
            throw new InvalidDataException("Expected a canonical local worker environment path");
    }

    [DllImport("shell32",ExactSpelling=true)]
    static extern int SHGetKnownFolderPath(ref Guid folder,uint flags,IntPtr token,out IntPtr path);
}
