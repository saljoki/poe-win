using PoeWin;

internal static class WorkerEnvironmentChecks
{
    internal static void Run(Action<bool,string> check)
    {
        const string profile=@"D:\Users\PoeWinWorker";
        string scratch=profile+@"\AppData\Local\Packages\Poe.Win.Worker."+new string('a',40)+@"\AC";
        var machine=new WorkerEnvironment.MachineFolders(@"C:\Windows",@"C:\Windows\System32",@"C:\Program Files",
            @"C:\Program Files (x86)",@"C:\Program Files\Common Files",@"C:\Program Files (x86)\Common Files",
            @"C:\ProgramData",@"D:\Users\Public","POE-HOST");
        string[] names=("ALLUSERSPROFILE APPDATA CommonProgramFiles CommonProgramFiles(x86) CommonProgramW6432 "+
            "COMPUTERNAME ComSpec DOTNET_BUNDLE_EXTRACT_BASE_DIR HOMEDRIVE HOMEPATH LOCALAPPDATA OS PATH ProgramData "+
            "ProgramFiles ProgramFiles(x86) ProgramW6432 PUBLIC SystemDrive SystemRoot TEMP TMP USERDOMAIN USERNAME USERPROFILE WINDIR").Split(' ');
        string? previous=Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS");
        string block;
        try
        {
            Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS","ambient-hook-canary");
            block=OperatingSystem.IsWindows() ? WorkerEnvironment.Build(profile,scratch) : WorkerEnvironment.Compose(profile,scratch,machine);
        }
        finally { Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS",previous); }
        string[] entries=block.Split('\0');
        var vars=entries[..^2].Select(v=>v.Split('=',2)).ToDictionary(x=>x[0],x=>x[1],StringComparer.OrdinalIgnoreCase);
        check(entries[^1]=="" && entries[^2]=="" && vars.Keys.SequenceEqual(names.Order(StringComparer.OrdinalIgnoreCase)) &&
            !block.Contains("ambient-hook-canary",StringComparison.Ordinal) && !vars.ContainsKey("DOTNET_STARTUP_HOOKS"),
            "worker environment is sorted, double-NUL terminated and contains exactly the allowed variables");
        check(vars["TEMP"]==scratch && vars["TMP"]==scratch && vars["DOTNET_BUNDLE_EXTRACT_BASE_DIR"]==scratch &&
            vars["USERPROFILE"]==profile && vars["LOCALAPPDATA"]==profile+@"\AppData\Local" && vars["APPDATA"]==profile+@"\AppData\Roaming" &&
            vars["HOMEDRIVE"]=="D:" && vars["HOMEPATH"]==@"\Users\PoeWinWorker" &&
            vars["ComSpec"]==vars["PATH"]+@"\cmd.exe" && !vars["PATH"].Contains(';'),
            "worker profile activates Windows while all bootstrap scratch paths stay inside its package");
        foreach(string target in new[]{scratch.Replace("AC","OTHER"),scratch+@"\..\elsewhere",scratch+"\0HOOK=bad",
            @"C:\Windows\Temp",@"\\server\share\AC",scratch+";C:\\ambient",scratch.Replace("PoeWinWorker","SomeoneElse")})
        {
            try{WorkerEnvironment.Compose(profile,target,machine);throw new Exception("Accepted an unsafe worker environment path");}
            catch(InvalidDataException){}
        }
        check(true,"worker environment refuses unsafe paths, different profile stores and malformed blocks");
    }
}
