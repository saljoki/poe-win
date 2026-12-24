using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace Poe.Alpha.Onboarding;

/// <summary>
/// Runs the folder commands (C2) and the backup and restore commands (H1, H2) of alpha-onboarding.md in Windows PowerShell 5.1,
/// as they stand in the guide, on a temporary folder and with the current account in the place of poe-rooms.
/// </summary>
internal static class GuideCommands
{
    const string Rooms = @"C:\Program Files\PoeWin\rooms", Data = Rooms + @"\data";
    const string HostSid = "(Get-LocalUser -Name 'poe-rooms').SID.Value", Profile = "[Environment]::GetFolderPath('UserProfile')";
    const string Printed = "<the folder that H1, step 2 printed before the upgrade>";

    public static void Run(string scratch, Action<bool, string> check)
    {
        string guide = File.ReadAllText(Guide());
        string[] blocks = [.. Regex.Matches(guide, @"^ *```powershell\r?\n(.*?)^ *```", RegexOptions.Multiline | RegexOptions.Singleline).Select(m => m.Groups[1].Value)];
        string folder = blocks.Single(b => b.Contains("icacls $rooms /grant")), backup = blocks.Single(b => b.Contains("-Destination $backup")), restore = blocks.Single(b => b.Contains("-Destination $data"));
        check(folder.Contains($"'{Rooms}'") && folder.Contains(HostSid) && backup.Contains($"'{Data}'") && backup.Contains(Profile) && restore.Contains($"'{Data}'") && restore.Contains($"'{Printed}'"),
            "the guide has one set of folder, backup and restore commands, for the installed Rooms folder");
        if (!OperatingSystem.IsWindows()) Console.WriteLine("SKIP running the guide's folder, backup and restore commands needs Windows");
        else if (Preflight.IsElevated()) Execute(Path.Combine(scratch, "guide"), folder, backup, restore, check);
        else if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true") throw new InvalidOperationException("Windows CI must run the guide's commands elevated.");
        else Console.WriteLine("SKIP running the guide's folder, backup and restore commands needs an elevated window");
    }

    static string Guide()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Path.Combine(dir.FullName, "docs", "collaboration", "alpha-onboarding.md") is var file && File.Exists(file)) return file;
        throw new FileNotFoundException("Run the self-tests from a checkout: alpha-onboarding.md was not found.");
    }

    [SupportedOSPlatform("windows")]
    static void Execute(string scratch, string folder, string backup, string restore, Action<bool, string> check)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var host = identity.User!;
        string rooms = Path.Combine(scratch, "rooms"), data = Path.Combine(rooms, "data");
        Directory.CreateDirectory(scratch);

        PowerShell(scratch, folder.Replace(Rooms, rooms).Replace(HostSid, $"'{host.Value}'"));
        var acl = new DirectoryInfo(rooms).GetAccessControl();
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        FileSystemRights Rights(Func<FileSystemAccessRule, bool> which) => rules.Where(r => r.IdentityReference.Equals(host) && which(r)).Aggregate(default(FileSystemRights), (all, r) => all | r.FileSystemRights);
        const FileSystemRights read = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize;
        const InheritanceFlags below = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        Console.WriteLine("Rooms folder rules: " + acl.GetSecurityDescriptorSddlForm(AccessControlSections.Access).Replace(host.Value, "<host>"));
        check(Rights(r => r.PropagationFlags != PropagationFlags.InheritOnly) == (read | FileSystemRights.CreateDirectories) && Rights(r => r.InheritanceFlags == below) == read,
            "C2 lets the host account read the Rooms folder and create a folder in it, and only read what is below");
        check(acl.AreAccessRulesProtected && rules.All(r => r.IdentityReference.Value == host.Value || r.IdentityReference.Value is "S-1-5-18" or "S-1-5-32-544") &&
            acl.GetOwner(typeof(SecurityIdentifier))?.Value == "S-1-5-32-544", "C2 admits only the host account, SYSTEM and Administrators, and Administrators own the folder");

        // As RoomsPilot.OpenRoomStore creates it. HostFeatureChecks in the Rooms integration tests checks these rules on the host.
        var own = new DirectorySecurity();
        own.SetAccessRuleProtection(true, false);
        own.AddAccessRule(new FileSystemAccessRule(host, FileSystemRights.FullControl, below, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(data).Create(own);
        string Descriptor(string path) => (Directory.Exists(path) ? (FileSystemSecurity)new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl())
            .GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner);
        void Write(params string[] files) { foreach (string f in files) File.WriteAllText(Path.Combine(data, f), f + Guid.NewGuid()); }
        static string Read(string path) => string.Join('|', Directory.GetFiles(path).Order(StringComparer.Ordinal).Select(f => Path.GetFileName(f) + "=" + File.ReadAllText(f)));
        Write("alpha-usage.sqlite", "rooms.lock", "rooms.sqlite", "rooms.sqlite-shm", "rooms.sqlite-wal");
        string before = Read(data), folderRules = Descriptor(data), fileRules = Descriptor(Path.Combine(data, "rooms.sqlite"));
        // The host keeps rooms.lock open like this while it runs.
        FileStream Running() => new(Path.Combine(data, "rooms.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        string kept = Path.Combine(scratch, "kept"), partial = Path.Combine(scratch, "partial");
        int Backup(string profile) => PowerShell(scratch, backup.Replace(Data, data).Replace(Profile, $"'{profile}'"));
        int Restore(string from) => PowerShell(scratch, restore.Replace(Data, data).Replace(Printed, from));
        int stopped = Backup(kept);
        string copy = Directory.GetDirectories(Path.Combine(kept, "poe-rooms-backup")).Single();
        check(stopped == 0 && Read(copy) == before, "H1 copies every file of a stopped host's data, with the lock and the -wal and -shm files");
        using (Running()) check(Backup(partial) != 0, "H1 reports an error while the host runs");

        Write("alpha-usage.sqlite", "later.sqlite", "rooms.sqlite");
        File.Delete(Path.Combine(data, "rooms.sqlite-wal"));
        string after;
        using (Running())
        {
            after = string.Join('|', Directory.GetFiles(data).Order(StringComparer.Ordinal));
            check(Restore(copy) != 0 && string.Join('|', Directory.GetFiles(data).Order(StringComparer.Ordinal)) == after, "H2 deletes nothing while the host runs");
        }
        after = Read(data);
        check(Restore(kept) == 0 && Read(data) == after, "H2 changes nothing when the folder it is given holds no backup");
        check(Restore(copy) == 0 && Read(data) == before, "H2 puts back exactly the files of the backup");
        check(Descriptor(data) == folderRules && Directory.GetFiles(data).All(f => Descriptor(f) == fileRules), "H2 keeps the data folder's rules, and each file has the owner and rules of one that the host wrote");
    }

    [SupportedOSPlatform("windows")]
    static int PowerShell(string scratch, string commands)
    {
        string file = Path.Combine(scratch, "guide.ps1");
        File.WriteAllText(file, commands, Encoding.UTF8);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")) { UseShellExecute = false };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file }) start.ArgumentList.Add(argument);
        // CI starts this from PowerShell 7, whose module path would make Windows PowerShell load the wrong modules.
        start.Environment.Remove("PSModulePath");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Windows PowerShell.");
        if (!process.WaitForExit(TimeSpan.FromMinutes(2))) { process.Kill(true); throw new TimeoutException("The guide's commands did not finish."); }
        return process.ExitCode;
    }
}
