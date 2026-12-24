using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace Poe.Alpha.Onboarding;

/// <summary>
/// Runs the folder commands (C2) and the backup and restore commands (H1, H2) of alpha-onboarding.md as they stand in the guide,
/// on a temporary folder and with the current account in the place of poe-rooms. On Windows all of them run in Windows PowerShell 5.1.
/// Elsewhere the backup and restore commands run in PowerShell 7, which shows their order and their refusals but not access rules.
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
        // A window runs a pasted block one statement at a time and goes on after an error. Only a single statement stops as a whole.
        check(Statement(backup) && Statement(restore), "the backup commands and the restore commands are one statement each");

        scratch = Path.Combine(scratch, "guide");
        string data = Path.Combine(scratch, "rooms", "data");
        bool windows = OperatingSystem.IsWindows(), ci = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";
        if (windows && !Preflight.IsElevated())
        {
            if (ci) throw new InvalidOperationException("Windows CI must run the guide's commands elevated.");
            Console.WriteLine("SKIP running the guide's folder, backup and restore commands needs an elevated window");
            return;
        }
        string? shell = windows ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
            : Environment.GetEnvironmentVariable("PATH")?.Split(':').Select(p => Path.Combine(p, "pwsh")).FirstOrDefault(File.Exists);
        if (shell is null)
        {
            if (ci) throw new InvalidOperationException("CI must run the guide's commands, and pwsh was not found.");
            Console.WriteLine("SKIP running the guide's backup and restore commands needs PowerShell");
            return;
        }
        Directory.CreateDirectory(scratch);
        if (OperatingSystem.IsWindows()) Folders(shell, scratch, data, folder, check);
        else
        {
            Console.WriteLine("SKIP running the guide's folder commands and checking access rules needs Windows");
            Directory.CreateDirectory(data);
        }
        Copies(shell, scratch, data, backup, restore, check);
    }

    static string Guide()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Path.Combine(dir.FullName, "docs", "collaboration", "alpha-onboarding.md") is var file && File.Exists(file)) return file;
        throw new FileNotFoundException("Run the self-tests from a checkout: alpha-onboarding.md was not found.");
    }

    static bool Statement(string block)
    {
        string[] lines = [.. block.Split('\n').Select(l => l.TrimEnd()).Where(l => l != "")];
        int indent = lines[0].Length - lines[0].TrimStart().Length;
        return lines.Where(l => l.Length - l.TrimStart().Length <= indent).Select(l => l.Trim()).SequenceEqual(["try {", "} catch {", "} finally {", "}"]);
    }

    [SupportedOSPlatform("windows")]
    static void Folders(string shell, string scratch, string data, string folder, Action<bool, string> check)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var host = identity.User!;
        string rooms = Path.GetDirectoryName(data)!;
        PowerShell(shell, scratch, folder.Replace(Rooms, rooms).Replace(HostSid, $"'{host.Value}'"));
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
    }

    static void Copies(string shell, string scratch, string data, string backup, string restore, Action<bool, string> check)
    {
        static string Descriptor(string path) => !OperatingSystem.IsWindows() ? ""
            : (Directory.Exists(path) ? (FileSystemSecurity)new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl())
                .GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner);
        void Write(params string[] files) { foreach (string f in files) File.WriteAllText(Path.Combine(data, f), f + Guid.NewGuid()); }
        // rooms.lock is empty, and the commands hold it instead of copying it.
        static string Read(string path) => string.Join('|', Directory.GetFiles(path, "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) != "rooms.lock").Order(StringComparer.Ordinal).Select(f => Path.GetRelativePath(path, f) + "=" + File.ReadAllText(f)));
        // The host keeps rooms.lock open like this while it runs. Any other file stands for another program that has it open.
        static FileStream Hold(string path, string file) => new(Path.Combine(path, file), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        (int Exit, string Said) Backup(string profile) => PowerShell(shell, scratch, backup.Replace(Data, data).Replace(Profile, $"'{profile}'"));
        (int Exit, string Said) Restore(string from) => PowerShell(shell, scratch, restore.Replace(Data, data).Replace(Printed, from));
        static bool NoBackup((int Exit, string Said) run) => run.Exit != 0 && run.Said.Contains("There is no backup.") && !run.Said.Contains("Backup complete") && !run.Said.Contains("poe-rooms-backup");
        static bool Refused((int Exit, string Said) run) => run.Exit != 0 && run.Said.Contains("Nothing was changed.") && !run.Said.Contains("Restore complete");

        static bool Incomplete((int Exit, string Said) run) => run.Exit != 0 && run.Said.Contains("The data is incomplete. Do not start the host.") && !run.Said.Contains("Restore complete");

        File.WriteAllText(Path.Combine(data, "rooms.lock"), "");
        Write("alpha-usage.sqlite", "rooms.sqlite", "rooms.sqlite-shm", "rooms.sqlite-wal");
        string before = Read(data), folderRules = Descriptor(data), fileRules = Descriptor(Path.Combine(data, "rooms.sqlite"));
        string kept = Path.Combine(scratch, "kept"), live = Path.Combine(scratch, "live"), partial = Path.Combine(scratch, "partial");

        var made = Backup(kept);
        string copy = Directory.GetDirectories(Path.Combine(kept, "poe-rooms-backup")).Single();
        check(made.Exit == 0 && made.Said.Replace('\\', '/').Contains("Backup complete: " + copy.Replace('\\', '/')) && Read(copy) == before && !File.Exists(Path.Combine(copy, "rooms.lock")),
            "H1 copies every file of a stopped host's data except the lock, and prints the folder");
        using (Hold(data, "rooms.lock")) check(NoBackup(Backup(live)) && !Directory.Exists(live), "H1 copies nothing and names no folder while the host runs");
        using (Hold(data, "rooms.sqlite-wal")) check(NoBackup(Backup(partial)), "H1 names no folder when one file could not be copied");
        string unfinished = Directory.GetDirectories(Path.Combine(partial, "poe-rooms-backup")).Single();
        check(File.Exists(Path.Combine(unfinished, "INCOMPLETE")) && Read(data) == before, "H1 marks an unfinished copy, and leaves the data as it was");

        Write("alpha-usage.sqlite", "later.sqlite", "rooms.sqlite");
        File.Delete(Path.Combine(data, "rooms.sqlite-wal"));
        string after = Read(data);
        (int Exit, string Said) run;
        using (Hold(data, "rooms.lock")) run = Restore(copy);
        check(Refused(run) && Read(data) == after, "H2 changes nothing while the host runs");
        // The file whose copy failed is missing here, so only the mark can stop this.
        File.Copy(Path.Combine(copy, "rooms.sqlite"), Path.Combine(unfinished, "rooms.sqlite"), true);
        check(Refused(Restore(kept)) && Refused(Restore(unfinished)) && Read(data) == after, "H2 changes nothing when the folder it is given holds no complete backup");
        Overlaps(shell, scratch, data, () => Read(Path.GetDirectoryName(data)!), from => Refused(Restore(from)), check);

        // Only Windows refuses to delete a file that another program has open.
        if (OperatingSystem.IsWindows())
        {
            using (Hold(data, "later.sqlite")) run = Restore(copy);
            check(Incomplete(run) && !File.Exists(Path.Combine(data, "rooms.sqlite-wal")), "H2 says that the data is incomplete, and copies nothing, when one file could not be deleted");
        }
        using (Hold(copy, "rooms.sqlite-shm")) run = Restore(copy);
        check(Incomplete(run) && Read(data) != before, "H2 says that the data is incomplete when one file could not be copied");
        // A backup made by hand, as storage.md describes, holds a copy of the lock. Only a lock that is in use shows the data folder.
        File.WriteAllText(Path.Combine(copy, "rooms.lock"), "");
        run = Restore(copy);
        check(run.Exit == 0 && run.Said.Contains("Restore complete.") && Read(data) == before && Read(copy) == before, "H2, run again, puts back exactly the files of the backup, also of one that holds a copy of the lock");
        if (OperatingSystem.IsWindows())
            check(Descriptor(data) == folderRules && Directory.GetFiles(data).All(f => Descriptor(f) == fileRules), "H2 keeps the data folder's rules, and each file has the owner and rules of one that the host wrote");
    }

    /// <summary>H2 is given the data folder itself, a folder in it or a folder around it, also under another name.</summary>
    static void Overlaps(string shell, string scratch, string data, Func<string> read, Func<string, bool> refused, Action<bool, string> check)
    {
        string Link(string name, string target) => Directory.CreateSymbolicLink(Path.Combine(scratch, name), target).FullName;
        void Unchanged(string from, string what)
        {
            string was = read();
            // Any path that does not lead to a backup is refused, so each name must work.
            bool works = File.Exists(Path.Combine(scratch, from, "rooms.sqlite"));
            check(works && refused(from) && read() == was, $"H2 changes nothing when {what}: {from.Replace(scratch, "...")}");
        }
        string rooms = Path.GetDirectoryName(data)!, inside = Path.Combine(data, "old"), around = Path.Combine(rooms, "rooms.sqlite");
        List<string> names = [data, data + Path.DirectorySeparatorChar, Path.Combine(rooms, ".", "data"), Path.GetRelativePath(scratch, data), Link("data-link", data)];
        if (OperatingSystem.IsWindows())
            names.AddRange([@"\\?\" + data, PowerShell(shell, scratch, $"(New-Object -ComObject Scripting.FileSystemObject).GetFolder('{data}').ShortPath").Said.Trim()]);
        foreach (string name in names) Unchanged(name, "the folder it is given is the data folder itself");

        File.WriteAllText(around, "around");
        Unchanged(rooms, "the data folder is in the folder it is given");
        File.Delete(around);

        Directory.CreateDirectory(inside);
        File.WriteAllText(Path.Combine(inside, "rooms.sqlite"), "inside");
        foreach (string name in new[] { inside, Link("inside-link", inside) }) Unchanged(name, "the backup is in the data folder");
        Directory.Delete(inside, true);
    }

    static (int Exit, string Said) PowerShell(string shell, string scratch, string commands)
    {
        string file = Path.Combine(scratch, "guide.ps1");
        File.WriteAllText(file, commands, Encoding.UTF8);
        var start = new ProcessStartInfo(shell) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = scratch };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-OutputFormat", "Text", "-File", file }) start.ArgumentList.Add(argument);
        // CI starts this from PowerShell 7, whose module path would make Windows PowerShell load the wrong modules.
        start.Environment.Remove("PSModulePath");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start PowerShell.");
        var output = Task.WhenAll(process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        if (!process.WaitForExit(TimeSpan.FromMinutes(2))) { process.Kill(true); throw new TimeoutException("The guide's commands did not finish."); }
        string said = string.Join(Environment.NewLine, output.GetAwaiter().GetResult());
        Console.WriteLine(said.Trim());
        return (process.ExitCode, said);
    }
}
