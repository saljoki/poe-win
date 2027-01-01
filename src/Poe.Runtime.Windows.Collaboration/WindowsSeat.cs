using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

public sealed record SeatLimits(uint Processes=16, long ProcessBytes=1L<<30, long JobBytes=2L<<30)
{
    internal const int MaxProcesses=32;
    internal void Validate()
    {
        if (Processes is 0 or >MaxProcesses || ProcessBytes is <=0 or >(2L<<30) || JobBytes < ProcessBytes || JobBytes > (4L<<30))
            throw new ArgumentOutOfRangeException(nameof(SeatLimits));
    }
}

// Supplied by the trusted coordinator, never decoded from a turn request.
public sealed record WindowsSeat(NativeFamily Family, Guid AgentId, Guid ProviderId, string ModelId,
    string AccountSid, string Executable, string ExecutableSha256, DateTimeOffset OperatorConsentUtc,
    SeatLimits Limits, string? Script=null, string? ScriptSha256=null)
{
    internal string FamilyName => Family switch {
        NativeFamily.Claude=>"claude", NativeFamily.Codex=>"codex", _=>throw new ArgumentOutOfRangeException(nameof(Family))
    };
    internal static bool SafeFile(string? path) => path is {Length:>3 and <=260} &&
        Regex.IsMatch(path,@"\A[A-Za-z]:\\(?:[^\\/:*?""<>|\x00-\x1f]+\\)*[^\\/:*?""<>|\x00-\x1f]+\z",RegexOptions.CultureInvariant) &&
        path.Split('\\').Skip(1).All(s=>!s.EndsWith('.') && !s.EndsWith(' ') &&
            !Regex.IsMatch(s,@"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³])(?:\.|\z)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant));
    static bool Digest(string? value)=>value is {Length:64} && value.All(char.IsAsciiHexDigit);
    internal static bool LocalAccount(string? value)=>value is {Length:>0 and <90} &&
        Regex.IsMatch(value,@"\AS-1-5-21-(?:[1-9][0-9]{0,9}-){3}[1-9][0-9]{0,9}\z",RegexOptions.CultureInvariant) &&
        value.Split('-').Skip(4).All(s=>uint.TryParse(s,out _)) && uint.Parse(value.Split('-')[^1])>=1000;

    internal void Validate(DateTimeOffset now,bool fixture=false)
    {
        if (!Enum.IsDefined(Family) || AgentId==Guid.Empty || ProviderId==Guid.Empty ||
            string.IsNullOrWhiteSpace(ModelId) || ModelId.Length>128 || !LocalAccount(AccountSid) ||
            OperatorConsentUtc==default || OperatorConsentUtc.Offset!=TimeSpan.Zero || OperatorConsentUtc>now ||
            !SafeFile(Executable) || !Digest(ExecutableSha256) || Limits is null)
            throw new ArgumentException("Invalid Windows seat enrollment");
        Limits.Validate();
        string name=Executable.Split('\\')[^1];
        if (Script is null && ScriptSha256 is null && name.Equals(fixture ? "Poe.Rooms.SeatFixture.exe" : FamilyName+".exe",StringComparison.OrdinalIgnoreCase)) return;
        if (!fixture && name.Equals("node.exe",StringComparison.OrdinalIgnoreCase) && SafeFile(Script) && Digest(ScriptSha256) &&
            Regex.IsMatch(Script!,@"\.(?:js|cjs|mjs)\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)) return;
        throw new ArgumentException("An enrolled native executable or pinned Node entry point is required");
    }

    // tools: this launcher can open the room tools for a turn.
    internal bool Admits(AgentRegistration agent, TurnRequest turn, bool fixture, bool tools=false) =>
        agent.Enabled && agent.PolicyStatus==Entitlement.Permitted && agent.AgentId==AgentId && turn.AgentId==AgentId &&
        agent.ProviderId==ProviderId && agent.ModelId==ModelId && agent.ExecutionProfile==(fixture?"fixture.":"native.")+FamilyName &&
        turn.Mode==RoomMode.Roundtable && agent.Capabilities.All(c=>c==Capability.StructuredResponse || tools && c==Capability.ReadOnlyTools) &&
        turn.AllowedCapabilities.All(c=>agent.Capabilities.Contains(c));

    // The worker's own check of the request it read from the pipe.
    internal bool Accepts(TurnRequest turn, bool fixture) =>
        turn.AgentId==AgentId && turn.Mode==RoomMode.Roundtable && turn.AllowedCapabilities.All(c=>c==Capability.StructuredResponse ||
            SeatTools.Allowed(fixture) && c==Capability.ReadOnlyTools);

    internal static bool MatchesDigest(Stream stream,string expected) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream),Convert.FromHexString(expected));
}

internal static class SeatEnvironment
{
    // Revision 3, decision 28: a variable is added only with the pinned version's documentation, as a
    // fixed value. providers.md cites each one.
    internal static IReadOnlyDictionary<string,string> Fixed(NativeFamily family) => family switch {
        // Documented to switch off auto-updates, telemetry, error reporting and other nonessential traffic,
        // and, separately, the automatic registration of the official plugin marketplace, which the first
        // variable does not cover.
        NativeFamily.Claude => new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase) {
            ["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"]="1",["CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL"]="1" },
        NativeFamily.Codex => new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase),
        _ => throw new ArgumentOutOfRangeException(nameof(family))
    };

    internal static Dictionary<string,string> Build(NativeFamily family,string windows,string profile,string roaming,string local,string scratch)
    {
        var values=Base(windows,profile,roaming,local,scratch);
        foreach(var (key,value) in Fixed(family))values.Add(key,value);
        return values;
    }

    // What every isolated client starts with. No variable of the worker is inherited.
    internal static Dictionary<string,string> Base(string windows,string profile,string roaming,string local,string scratch) =>
        new(StringComparer.OrdinalIgnoreCase) {
            ["SystemRoot"]=windows,["WINDIR"]=windows,["USERPROFILE"]=profile,["HOME"]=profile,
            ["APPDATA"]=roaming,["LOCALAPPDATA"]=local,["TEMP"]=scratch,["TMP"]=scratch
        };

    // The block for a client whose own package completes the environment.
    internal static string Block(IReadOnlyDictionary<string,string?> values)
    {
        if(values.Any(pair=>pair.Key.Length==0 || pair.Key.Contains('=') || pair.Key.Contains('\0') || pair.Value is null || pair.Value.Contains('\0')))
            throw new InvalidDataException("Invalid seat environment");
        return string.Join('\0',values.OrderBy(pair=>pair.Key,StringComparer.OrdinalIgnoreCase).Select(pair=>pair.Key+"="+pair.Value))+"\0\0";
    }
}
