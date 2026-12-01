using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PoeWin;

internal static class TargetCatalog
{
    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive=true, RespectNullableAnnotations=true, RespectRequiredConstructorParameters=true,
        UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties=false
    };

    internal sealed record Settings(int MaxUnitsPerRun = 4);

    internal static int MaxUnits(string state)
    {
        var path=Path.Combine(state,"overnight.json");
        if (!File.Exists(path)) return 4;
        var settings=JsonSerializer.Deserialize<Settings>(File.ReadAllText(path),Json);
        return settings?.MaxUnitsPerRun is >=1 and <=16 ? settings.MaxUnitsPerRun :
            throw new InvalidDataException("MaxUnitsPerRun must be an integer from 1 to 16");
    }

    internal static IReadOnlyDictionary<string,Target> Load(string state, bool allowUnconfigured=false)
    {
        if (OperatorConsole.Present(Path.Combine(state,"overnight-rollback")) || OperatorConsole.Present(Path.Combine(state,"overnight-roles-pending")))
            throw new InvalidDataException("Incomplete overnight enrollment. Rerun Enable-Overnight to recover the previous settings.");
        // A crash between Windows directory renames leaves the complete old generation here.
        string active=Path.Combine(state,"targets");
        string? directory=GenerationDirectory(active) ?? GenerationDirectory(active+".previous");
        var entries=new SortedDictionary<string,Target>(StringComparer.Ordinal);
        var repoNames=new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string name,string path)
        {
            if (!Regex.IsMatch(name,@"\A[a-z0-9][a-z0-9-]{0,40}\z") || entries.Count>=8 ||
                File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Invalid target file or more than eight targets");
            var target=JsonSerializer.Deserialize<Target>(File.ReadAllText(path),Json) ?? throw new InvalidDataException("Missing target");
            if (!Regex.IsMatch(target.Repository,@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,99}/[A-Za-z0-9][A-Za-z0-9_-]{0,99}\z") ||
                !ProjectFiles.Safe(target.Base) || target.Base.StartsWith("poe/",StringComparison.OrdinalIgnoreCase) ||
                target.EditRoots.Length==0 || target.EditRoots.Any(r=>string.IsNullOrEmpty(r)||!ProjectFiles.Safe(r)) ||
                target.MaxDiffLines is <1 or >1000000 || !Exe(target.TestExe) || target.TestArgs.Any(a=>a==null) ||
                (target.SetupExe!=null && !Exe(target.SetupExe)) || (target.SetupExe==null && target.SetupArgs!=null) ||
                target.SetupArgs?.Any(a=>a==null)==true)
                throw new InvalidDataException("Invalid configuration for target "+name);
            if (!repoNames.Add(target.Repository.Split('/')[1]) || !entries.TryAdd(name,target))
                throw new InvalidDataException("Duplicate target or colliding repository name");
        }

        if (directory!=null)
        {
            foreach (var file in Directory.EnumerateFiles(directory,"*.json")) Add(Path.GetFileNameWithoutExtension(file),file);
        }
        else if (allowUnconfigured && !OperatorConsole.Present(Path.Combine(state,"target.json"))) return entries;
        else Add("default",Path.Combine(state,"target.json"));
        if (entries.Count==0) throw new InvalidDataException("Configure at least one target");
        return entries;
    }

    static string? GenerationDirectory(string path)
    {
        FileAttributes attributes;
        try { attributes=File.GetAttributes(path); }
        catch(FileNotFoundException) { return null; }
        catch(DirectoryNotFoundException) { return null; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new InvalidDataException("Invalid targets directory");
        return path;
    }

    static bool Exe(string path) => Regex.IsMatch(path,@"\A[A-Za-z]:\\(?:[^<>:""/\\|?*\x00-\x1f]+\\)*[^<>:""/\\|?*\x00-\x1f]+\.exe\z",RegexOptions.IgnoreCase) &&
        !path.Split('\\').Any(part=>part is "." or "..");
}
