using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

// Revision 3, decision 25 as amended after the audit of Part A: an administrator opens a drill window on
// a seat by writing <family>.json into rooms-drill under the installation folder, a folder the host
// account cannot create anything in. The worker honours it only if the folder and the file each pass the
// enrolment record's rule (plain, owned by Administrators, SYSTEM or TrustedInstaller, writable by nobody
// else), the file parses strictly, OpenedUtc <= now < ExpiresUtc and the span is at most two hours.
// Anything else means no window, silently.
internal static class DrillWindow
{
    internal const string FolderName = "rooms-drill";
    internal const int MaxBytes = 256;
    internal static readonly TimeSpan Longest = TimeSpan.FromHours(2);
    static readonly Regex UtcInstant = new(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?Z\z", RegexOptions.CultureInvariant);
    static readonly JsonSerializerOptions Strict = new() {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };
    sealed record Document(string OpenedUtc, string ExpiresUtc);

    internal static string FileName(string family) => family is "claude" or "codex" ? family + ".json" : throw new ArgumentException("Unknown seat family");

    static DateTimeOffset Instant(string value) =>
        UtcInstant.IsMatch(value) ? DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)
            : throw new FormatException("Not a UTC instant ending in Z.");

    // folder describes rooms-drill and evidence the window file in it; read is called only when both pass
    // the rule. Returns the expiry of an open window, or null.
    internal static DateTimeOffset? Open(Func<FolderEvidence> folder, Func<FolderEvidence> evidence, Func<byte[]> read, DateTimeOffset now)
    {
        try
        {
            // Safe also requires that the entry exists and is plain.
            if (!ProgramDataAccess.Safe(folder())) return null;
            if (!ProgramDataAccess.Safe(evidence())) return null;
            byte[] bytes = read();
            if (bytes.Length > MaxBytes) return null;
            // A UTF-8 byte-order mark, as Windows PowerShell 5.1 writes, is allowed; UTF-16 still opens nothing.
            ReadOnlySpan<byte> text = bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? bytes.AsSpan(3) : bytes;
            var document = JsonSerializer.Deserialize<Document>(text, Strict);
            if (document is null) return null;
            var opened = Instant(document.OpenedUtc);
            var expiry = Instant(document.ExpiresUtc);
            return opened <= now && now < expiry && expiry - opened <= Longest ? expiry : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    // The worker's decision: a record exists only inside an open window. Outside one, nothing observes the turn.
    internal static SeatTurnRecord? Begin(string family, Func<FolderEvidence> folder, Func<FolderEvidence> evidence, Func<byte[]> read, DateTimeOffset now) =>
        Open(folder, evidence, read, now) is null ? null : new SeatTurnRecord(family, now);
}

// What the worker saw of one turn, inside a drill window only. Outside a window the worker has none and
// nothing here is created or kept.
internal sealed class SeatTurnRecord(string family, DateTimeOffset start)
{
    internal string Family { get; } = family;
    internal DateTimeOffset Start { get; } = start;
    internal WindowsSeat? Seat { get; set; }
    internal IReadOnlyList<string> EnvironmentNames { get; set; } = [];
    internal bool ClientCreated { get; set; }
    internal string? StoppedAt { get; private set; }
    internal string? StopReason { get; private set; }
    internal string? PolicySource { get; set; }
    internal string? PolicyState { get; set; }
    internal IReadOnlyList<string> BusyImages { get; set; } = [];
    internal int? ExitCode { get; set; }
    internal NativeOutput? Output { get; set; }
    internal TurnResult? Result { get; set; }
    internal SeatMetrics? Metrics { get; set; }

    // The first place the turn stopped is kept; a later, more general catch does not overwrite it.
    internal void Stop(string stage, string reason)
    {
        if (StoppedAt != null) return;
        StoppedAt = stage;
        StopReason = reason.Length > 512 ? reason[..512] : reason;
    }

    internal static string Describe(Exception e) => e.GetType().Name + ": " + e.Message;
}

// The capture file. Flat, versioned and stable: docs/collaboration/windows-runtime.md lists every member
// for the operator drill that reads it. Standard output and the standard error head are base64.
internal sealed record DrillCaptureFile(
    int SchemaVersion, string Family, string StartUtc, string EndUtc,
    string? Executable, string? ExecutableSha256, string? Script, string? ScriptSha256, string? RecognisedBuild,
    IReadOnlyList<string> Arguments, IReadOnlyList<string> EnvironmentNames,
    bool ClientCreated, string? StoppedAt, string? StopReason, string? PolicySource, string? PolicyState, IReadOnlyList<string> BusyImages,
    int? ExitCode, string? StdoutBase64, long StdoutLength, bool StdoutOverLimit, bool StdoutScreened,
    string? StderrHeadBase64, long StderrLength, bool StderrScreened,
    string? Status, string? Diagnostic, string? ReaderStatus, string? ReaderDiagnostic, long? InputTokens, long? OutputTokens,
    IReadOnlyDictionary<string, int> CensusEvents, IReadOnlyDictionary<string, int> CensusItems, int CensusToolCalls, int CensusLines,
    int CensusMalformedLines, string? ClaudeVersion, IReadOnlyList<string>? ClaudeTools, IReadOnlyList<string>? ClaudeMcpServers,
    string? ClaudeKeySource, long? ProcessesStarted, long? PeakJobBytes, long? PeakProcessBytes, long? LimitProcesses, long? LimitProcessBytes, long? LimitJobBytes);

// Decision 25 as amended: the worker's screen for captures only, stricter than the host's. It withholds what
// the host's predicate matches, and also a JSON Web Token, a Bearer token, or a token, key, secret, password
// or cookie given as a name and a value. Prose that names a password without giving one passes.
internal static class CaptureScreen
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(2);
    const RegexOptions Flags = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    static readonly Regex Jwt = new(@"eyJ[A-Za-z0-9_-]*\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+", RegexOptions.CultureInvariant, Bound);
    static readonly Regex Bearer = new(@"\bBearer\s+[A-Za-z0-9._~+/=-]{20,}", Flags, Bound);
    static readonly Regex Named = new(
        @"[""']?(?:access_token|refresh_token|id_token|api_key|apikey|secret|password|authorization|set-cookie|cookie)[""']?\s*[:=]\s*(?:""[^""]{8,}""|'[^']{8,}'|[^\s""',;]{8,})",
        Flags, Bound);

    internal static bool Withholds(string text, Func<string, bool> host)
    {
        try { return host(text) || Jwt.IsMatch(text) || Bearer.IsMatch(text) || Named.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return true; }
    }
}

internal static class DrillCapture
{
    internal const int SchemaVersion = 1, MaxFiles = 64;
    // Decision 25 as amended after the audit of Part B: rooms-drill\<family> under the installation folder,
    // created by enrolment owned by Administrators, in which the seat may list and create files and nothing
    // more. Every folder on the path is one only an administrator can change, so the administrator's drill
    // that reads and deletes captures cannot be led elsewhere. %LOCALAPPDATA% is not used.
    // The most the seat's entry on its family folder may grant: list, create files, traverse, read attributes and
    // permissions, synchronize. Creating files is its one write right; it must hold list and create files.
    internal const int SeatFolderRights = 0x1 | 0x2 | 0x20 | 0x80 | 0x20000 | 0x100000;
    // OWNER RIGHTS, on the family folder for files only (object inherit, inherit only): READ_CONTROL. A file the
    // worker creates there gives its owner, the seat, no right to write, delete, rename or re-rule it; the worker
    // writes through the handle that created it.
    internal const string OwnerRights = "S-1-3-4";
    internal const int OwnerRightsMask = 0x20000, OwnerRightsFlags = 0x1 | 0x8;

    internal static string FamilyFolder(string home, string family) =>
        family is "claude" or "codex" ? Path.Combine(home, DrillWindow.FolderName, family) : throw new ArgumentException("Unknown seat family");

    // The worker writes a capture only when rooms-drill passes the window rule and the family folder is a plain
    // folder owned by Administrators, SYSTEM or TrustedInstaller whose only allow entries are SYSTEM,
    // Administrators, exactly one OWNER RIGHTS entry as above and exactly one entry for this seat (the worker's
    // own SID) on the folder only, granting at most SeatFolderRights and at least list and create files.
    internal static bool FolderSafe(FolderEvidence drill, FolderEvidence family, string seatSid) =>
        ProgramDataAccess.Safe(drill) && family.Exists && family.PlainDirectory && ProgramDataAccess.IsTrusted(family.OwnerSid) && family.DaclPresent &&
        family.Aces.Where(ace => ace.Allow).All(ace => ace.Sid is ProgramDataAccess.SystemSid or ProgramDataAccess.Administrators || OwnerEntry(ace) || SeatEntry(ace, seatSid)) &&
        family.Aces.Count(ace => ace.Allow && OwnerEntry(ace)) == 1 && family.Aces.Count(ace => ace.Allow && SeatEntry(ace, seatSid)) == 1;

    static bool OwnerEntry(FolderAce ace) => ace.Sid == OwnerRights && ace.Mask == OwnerRightsMask && (ace.Flags & 0x1F) == OwnerRightsFlags;
    static bool SeatEntry(FolderAce ace, string seatSid) =>
        !string.IsNullOrEmpty(seatSid) && string.Equals(ace.Sid, seatSid, StringComparison.OrdinalIgnoreCase) && (ace.Flags & 0xB) == 0 &&
        (ace.Mask & ~SeatFolderRights) == 0 && (ace.Mask & 0x3) == 0x3;
    internal const string Withheld = "[withheld by Poe: matched the capture credential screen]";
    static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
    static string Name(TurnStatus status) => JsonNamingPolicy.CamelCase.ConvertName(status.ToString());

    // Standard output and standard error pass the capture screen (the host's predicate and CaptureScreen)
    // before anything is kept; on a match the bytes are replaced by a marker. Strings the census took from the
    // client, the reason the turn stopped and the names taken from other processes pass it one by one.
    internal static byte[] Serialize(SeatTurnRecord record, DateTimeOffset end, Func<string, bool> hostScreen)
    {
        Func<string, bool> screen = text => CaptureScreen.Withholds(text, hostScreen);
        var lossy = new UTF8Encoding(false, false);
        (string? Text, bool Screened) Bytes(byte[]? bytes)
        {
            if (bytes is null) return (null, false);
            return screen(lossy.GetString(bytes)) ? (Convert.ToBase64String(Encoding.UTF8.GetBytes(Withheld)), true) : (Convert.ToBase64String(bytes), false);
        }
        string? Clean(string? value) => value is null ? null : screen(value) ? Withheld : value;
        IReadOnlyList<string>? CleanAll(IEnumerable<string>? values) => values?.Select(v => Clean(v)!).ToList();
        IReadOnlyDictionary<string, int> Counts(IReadOnlyDictionary<string, int>? counts)
        {
            var clean = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var (key, count) in counts ?? new Dictionary<string, int>())
            {
                string name = Clean(key)!;
                clean[name] = clean.TryGetValue(name, out int sum) ? sum + count : count;
            }
            return clean;
        }
        var output = record.Output;
        var stdout = Bytes(output?.Stdout);
        var stderr = Bytes(output?.StderrHead);
        var census = output?.Census;
        var seat = record.Seat;
        var family = seat?.Family;
        var file = new DrillCaptureFile(SchemaVersion, record.Family, Utc(record.Start), Utc(end),
            seat?.Executable, seat?.ExecutableSha256, seat?.Script, seat?.ScriptSha256,
            family is { } f && NativeInvocation.Recognise(f, seat!.ExecutableSha256) is { } build ? build.Package + "@" + build.PackageVersion : null,
            family is { } g ? NativeInvocation.Arguments(g) : [], record.EnvironmentNames,
            record.ClientCreated, record.StoppedAt, Clean(record.StopReason), Clean(record.PolicySource), Clean(record.PolicyState), CleanAll(record.BusyImages)!,
            record.ExitCode, stdout.Text, output?.StdoutLength ?? 0, output?.StdoutOverLimit ?? false, stdout.Screened,
            stderr.Text, output?.StderrLength ?? 0, stderr.Screened,
            record.Result is { } result ? Name(result.Status) : null, record.Result?.DiagnosticCode,
            output?.Result is { } read ? Name(read.Status) : null, output?.Result?.DiagnosticCode,
            output?.Result?.Usage?.InputTokens, output?.Result?.Usage?.OutputTokens,
            Counts(census?.Events), Counts(census?.Items), census?.ToolCalls ?? 0, census?.Lines ?? 0, census?.MalformedLines ?? 0,
            Clean(census?.Init?.Version), CleanAll(census?.Init?.Tools), CleanAll(census?.Init?.McpServers), Clean(census?.Init?.KeySource),
            record.Metrics?.ProcessCount, record.Metrics?.PeakJobBytes, record.Metrics?.PeakProcessBytes,
            seat?.Limits.Processes, seat?.Limits.ProcessBytes, seat?.Limits.JobBytes);
        return JsonSerializer.SerializeToUtf8Bytes(file, Options);
    }

    // Writes one new capture into folder, never over an existing file, and none once the folder holds
    // 64 entries. The caller has checked folder with FolderSafe; the seat cannot create a link in it.
    internal static bool Write(string folder, byte[] json, DateTimeOffset now, string? suffix = null)
    {
        if (Directory.EnumerateFileSystemEntries(folder).Take(MaxFiles).Count() >= MaxFiles) return false;
        string name = "capture-" + now.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture) + "-" + (suffix ?? Guid.NewGuid().ToString("N")) + ".json";
        using var file = new FileStream(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(json);
        return true;
    }

    // Failing to write a capture never changes a turn's result.
    internal static void Save(SeatTurnRecord? record, Func<string, bool> screen, Func<byte[], bool> write, DateTimeOffset end)
    {
        if (record is null) return;
        try { write(Serialize(record, end, screen)); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }
}
