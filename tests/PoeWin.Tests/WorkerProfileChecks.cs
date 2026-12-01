using PoeWin;

internal static class WorkerProfileChecks
{
    internal static void Run(string directory,Action<bool,string> check)
    {
        const string sid="S-1-5-21-111-222-333-1001";
        var installation=Guid.NewGuid();
        var name=WorkerRegistration.NameFor(sid,installation);
        check(name==WorkerRegistration.NameFor(sid,installation) && name!=WorkerRegistration.NameFor(sid+"0",installation) &&
            name!=WorkerRegistration.NameFor(sid,Guid.NewGuid()) && name.Length<=64,
            "package registration is stable for one installation and distinct across workers and reinstalls");
        try {WorkerRegistration.NameFor("S-1-5-18",installation);throw new Exception("Unexpected package for SYSTEM");}
        catch(InvalidDataException) {}
        if (!OperatingSystem.IsWindows()) return;

        string parent=Directory.CreateDirectory(Path.Combine(directory,"package-retention")).FullName;
        string original=Directory.CreateDirectory(Path.Combine(parent,"store")).FullName;
        string work=Directory.CreateDirectory(Path.Combine(original,"LocalState")).FullName;
        string archive=Path.Combine(parent,"retained");
        File.WriteAllText(Path.Combine(work,"run.txt"),"retained output");
        string id;
        using(var store=WorkerDirectory.Open(original))
        {
            id=store.Id;
            using var active=WorkerDirectory.Open(work, expectedParentId:id);
            try { using var mismatch=WorkerDirectory.Open(work, expectedParentId:new string('0',48));throw new Exception("Accepted store replacement");}
            catch(IOException) {}
        }
        using(var selected=WorkerDirectory.Open(original,forRename:true)) selected.Rename(archive);
        using(var retained=WorkerDirectory.Open(archive))
            check(retained.Id==id && !Directory.Exists(original) && File.ReadAllText(Path.Combine(archive,"LocalState","run.txt"))=="retained output",
                "worker package retention moves the same directory and preserves its payload");
        Directory.CreateDirectory(original);
        File.WriteAllText(Path.Combine(original,"untouched"),"source retained on conflict");
        using(var selected=WorkerDirectory.Open(original,forRename:true))
        {
            try { selected.Rename(archive);throw new Exception("Replaced an existing archive"); }
            catch(System.ComponentModel.Win32Exception) {}
        }
        check(File.Exists(Path.Combine(original,"untouched")) && File.Exists(Path.Combine(archive,"LocalState","run.txt")),
            "archive conflict leaves both source and original retained store intact");
        string link=Path.Combine(parent,"linked-store");
        try {Directory.CreateSymbolicLink(link,archive);}
        catch(UnauthorizedAccessException) {Console.WriteLine("SKIP package directory symlink test requires Windows symlink privileges");return;}
        try { using var linked=WorkerDirectory.Open(Path.Combine(link,"LocalState"));throw new Exception("Followed a linked package ancestor");}
        catch(IOException) {}
        check(File.Exists(Path.Combine(archive,"LocalState","run.txt")),"a linked worker package ancestor is refused before touching its target");
    }
}
