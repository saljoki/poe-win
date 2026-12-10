using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Poe.Host.Linux;

// Supported provider login for Linux seats: the offline, provable part only (docs/collaboration/linux-runtime.md).
// The official interactive login is performed by the owner, as a dedicated per-provider seat account, with the
// provider's own CLI. Nothing here runs a provider CLI, reads a credential or touches the network. The gate below
// decides whether a login could be offered; in this build it always refuses (LoginRouteEnabled is false, and no
// owner decision or client pin is recorded), so the route stays disabled.

internal enum SeatProvider { ClaudeCode, CodexCli, AntigravityCli, GrokBuild }

// Where the official CLI keeps its login on Linux, from the provider's documentation.
internal enum CredentialStore { ProfileFile, SecretService }

internal sealed record SeatSpec(SeatProvider Provider, string Id, string Account, string Executable,
    ImmutableArray<string> LoginArguments, CredentialStore Store, ImmutableArray<string> CredentialFiles)
{
    internal string Home => SeatCatalog.Root + "/" + Id;
}

internal static class SeatCatalog
{
    // Seat homes live outside the host's state, so the host account cannot traverse them.
    internal const string Root = "/var/lib/poe-rooms-seats";
    // Reviewed official client binaries are placed here by the owner, root-owned, and pinned by SHA-256.
    internal const string Clients = "/usr/local/lib/poe-rooms-seats";
    internal const string Records = "/etc/poe-rooms/seat-login";

    internal static readonly ImmutableArray<SeatSpec> All = [
        // Claude Code: `claude auth login`; on Linux the login is ~/.claude/.credentials.json, mode 0600.
        new(SeatProvider.ClaudeCode, "claude-code", "poe-seat-claude", Clients + "/claude-code/claude",
            ["auth", "login"], CredentialStore.ProfileFile, [".claude/.credentials.json"]),
        // Codex CLI: `codex login --device-auth`; the login is $CODEX_HOME/auth.json (default ~/.codex), written 0600.
        // The seat pins file storage: the keyring and auto modes need a desktop Secret Service.
        new(SeatProvider.CodexCli, "codex-cli", "poe-seat-codex", Clients + "/codex-cli/codex",
            ["-c", "cli_auth_credentials_store=\"file\"", "login", "--device-auth"], CredentialStore.ProfileFile, [".codex/auth.json"]),
        // Antigravity CLI: an interactive `agy` sign-in; tokens go to the Secret Service over D-Bus, not a file.
        new(SeatProvider.AntigravityCli, "antigravity-cli", "poe-seat-agy", Clients + "/antigravity-cli/agy",
            [], CredentialStore.SecretService, []),
        // Grok Build: `grok login --device-auth`; the login is ~/.grok/auth.json, written 0600.
        new(SeatProvider.GrokBuild, "grok-build", "poe-seat-grok", Clients + "/grok-build/grok",
            ["login", "--device-auth"], CredentialStore.ProfileFile, [".grok/auth.json"]),
    ];

    internal static SeatSpec? Find(string id) => All.SingleOrDefault(s => s.Id == id);
}

// Host-owned references, changed only by a reviewed commit. A record on disk can repeat them but never supply them.
internal static class SeatApprovals
{
    // The owner's decision permitting an official login for that provider's Linux seat. None is recorded.
    internal static readonly ImmutableDictionary<SeatProvider, string> OwnerDecisions = ImmutableDictionary<SeatProvider, string>.Empty;
    // SHA-256 of the reviewed official client binary. None is reviewed for Linux.
    internal static readonly ImmutableDictionary<SeatProvider, string> ClientPins = ImmutableDictionary<SeatProvider, string>.Empty;
    // The official login route itself. Off until the live acceptance in the doc is done and the owner approves.
    internal const bool LoginRouteEnabled = false;
}

// The owner's record for one seat: nonsecret evidence only, strict, at most 4 KiB.
internal sealed record SeatLoginRecord(int SchemaVersion, string Provider, string OwnerDecision, DateTimeOffset DecidedUtc, string ClientSha256)
{
    internal const int MaxBytes = 4096;
    static readonly Regex Pin = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    internal static SeatLoginRecord Parse(byte[] bytes)
    {
        if (bytes.Length > MaxBytes) throw new InvalidDataException("The seat login record is too large.");
        SeatLoginRecord? record;
        try
        {
            record = JsonSerializer.Deserialize<SeatLoginRecord>(bytes, new JsonSerializerOptions {
                UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
                AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true });
        }
        catch (JsonException e) { throw new InvalidDataException("Invalid seat login record.", e); }
        if (record is null || record.SchemaVersion != 1 || record.Provider is null || record.OwnerDecision is null ||
            record.ClientSha256 is null || !Pin.IsMatch(record.ClientSha256) || record.DecidedUtc.Offset != TimeSpan.Zero)
            throw new InvalidDataException("Invalid seat login record.");
        return record;
    }
}

internal sealed record SeatAccount(uint Uid, uint Gid, string Home, string Shell);

// Everything the gate reads from the machine, injectable for the offline tests.
internal sealed record SeatMachine(Func<string, Entry> Stat, Func<string, byte[]> ReadRecord, Func<string, string> Sha256,
    string[] Passwd, string[] Group, uint HostUid, uint HostGid)
{
    internal static SeatMachine Real(uint hostUid, uint hostGid) => new(Posix.Lstat, path => {
        using var input = Posix.OpenNoFollow(path);
        if (input.Length > SeatLoginRecord.MaxBytes) throw new InvalidDataException("The seat login record is too large.");
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }, path => {
        using var input = Posix.OpenNoFollow(path);
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }, File.ReadAllLines("/etc/passwd"), File.ReadAllLines("/etc/group"), hostUid, hostGid);
}

internal sealed record SeatLoginDecision(bool Permitted, string Reason, SeatAccount? Account);

internal static class SeatLoginGate
{
    const uint DynamicFirst = 61184, DynamicLast = 65519; // systemd DynamicUser= range

    // Every check runs; the first refusal is reported. Only when all pass does the route switch decide.
    internal static SeatLoginDecision Evaluate(SeatSpec spec, SeatMachine machine, DateTimeOffset now,
        IReadOnlyDictionary<SeatProvider, string> decisions, IReadOnlyDictionary<SeatProvider, string> pins, bool routeEnabled)
    {
        if (!decisions.TryGetValue(spec.Provider, out string? decision))
            return Refuse("No owner decision permits an official login for " + spec.Id + ".");
        if (!pins.TryGetValue(spec.Provider, out string? pin))
            return Refuse("No reviewed client pin exists for " + spec.Id + ".");
        if (spec.Store != CredentialStore.ProfileFile)
            return Refuse(spec.Id + " keeps its login in the Secret Service, which has no supported unattended unlock for a seat account.");

        SeatLoginRecord record;
        string recordPath = SeatCatalog.Records + "/" + spec.Id + ".json";
        try
        {
            RequireRootFile(machine.Stat, recordPath);
            record = SeatLoginRecord.Parse(machine.ReadRecord(recordPath));
        }
        catch (Exception e) when (e is UnauthorizedAccessException or InvalidDataException or IOException)
        { return Refuse("The owner's seat login record is missing or invalid: " + e.Message); }
        if (record.Provider != spec.Id || record.OwnerDecision != decision || record.ClientSha256 != pin || record.DecidedUtc > now)
            return Refuse("The owner's seat login record does not repeat the host-owned decision and pin for " + spec.Id + ".");

        try
        {
            RequireRootFile(machine.Stat, spec.Executable, executable: true);
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(machine.Sha256(spec.Executable)), Convert.FromHexString(pin)))
                return Refuse("The installed " + spec.Id + " client does not match its reviewed pin.");
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or FormatException)
        { return Refuse("The " + spec.Id + " client is not a protected root-owned file: " + e.Message); }

        SeatAccount account;
        try { account = Account(spec, machine); }
        catch (InvalidDataException e) { return Refuse(e.Message); }
        try { CheckProfile(spec, account, machine.Stat); }
        catch (UnauthorizedAccessException e) { return Refuse(e.Message); }

        return routeEnabled
            ? new(true, "Seat " + spec.Id + " may be signed in with the official client.", account)
            : Refuse("The official login route is disabled in this build.");

        static SeatLoginDecision Refuse(string reason) => new(false, reason, null);
    }

    // Exactly one passwd entry, a non-root UID outside systemd's dynamic range, not the host account, a no-login
    // shell, the fixed seat home, and no membership of the host's group (which can open the launcher socket).
    internal static SeatAccount Account(SeatSpec spec, SeatMachine machine)
    {
        var entries = machine.Passwd.Where(l => l.StartsWith(spec.Account + ":", StringComparison.Ordinal)).Select(l => l.Split(':')).ToArray();
        if (entries.Length != 1 || entries[0].Length != 7 ||
            !uint.TryParse(entries[0][2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uint uid) ||
            !uint.TryParse(entries[0][3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uint gid))
            throw new InvalidDataException("The seat account " + spec.Account + " is missing or duplicated.");
        var account = new SeatAccount(uid, gid, entries[0][5], entries[0][6]);
        if (uid == 0 || gid == 0 || uid == machine.HostUid || gid == machine.HostGid || uid is >= DynamicFirst and <= DynamicLast)
            throw new InvalidDataException("The seat account " + spec.Account + " must be its own unprivileged account.");
        // Homes and login files isolate by numeric UID: any other account with the same UID could read the login.
        // Compare numbers, as the C library does (it reads 0990 as 990); an entry whose UID cannot be read fails closed.
        foreach (var f in machine.Passwd.Where(l => l.Length != 0).Select(l => l.Split(':')))
        {
            if (f.Length != 7 || !uint.TryParse(f[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uint other))
                throw new InvalidDataException("The seat account " + spec.Account + " cannot be checked: unreadable passwd entry.");
            if (f[0] != spec.Account && other == uid)
                throw new InvalidDataException("The seat account " + spec.Account + " shares its UID with another account.");
        }
        if (account.Shell != "/usr/sbin/nologin" || account.Home != spec.Home)
            throw new InvalidDataException("The seat account " + spec.Account + " needs a no-login shell and the home " + spec.Home + ".");
        string? hostGroup = machine.Group.Select(l => l.Split(':')).Where(f => f.Length == 4 &&
            f[2] == machine.HostGid.ToString(System.Globalization.CultureInfo.InvariantCulture)).Select(f => f[3]).SingleOrDefault();
        if (hostGroup != null && hostGroup.Split(',').Contains(spec.Account))
            throw new InvalidDataException("The seat account " + spec.Account + " must not belong to the host's group.");
        return account;
    }

    // The seat root and its ancestors belong to root and nobody else can write them; the home is the seat's own,
    // mode 0700; any login file already present is the seat's own regular file, mode 0600, with one link, reached
    // through real directories owned by the seat that nobody else can read.
    internal static void CheckProfile(SeatSpec spec, SeatAccount account, Func<string, Entry> stat)
    {
        for (string? dir = SeatCatalog.Root; dir != null; dir = Path.GetDirectoryName(dir))
        {
            var entry = stat(dir);
            if (entry.Kind != EntryKind.Directory || entry.Uid != 0 || (entry.Permissions & 0x12) != 0)
                throw new UnauthorizedAccessException("The seat root and its ancestors must be root-owned directories nobody else can write: " + dir);
        }
        var home = stat(spec.Home);
        if (home.Kind != EntryKind.Directory || home.Uid != account.Uid || home.Permissions != 0x1c0)
            throw new UnauthorizedAccessException("The seat home must be a directory owned by " + spec.Account + " with mode 0700.");
        foreach (string relative in spec.CredentialFiles) CheckLoginFile(spec, account, stat, relative);
    }

    static void CheckLoginFile(SeatSpec spec, SeatAccount account, Func<string, Entry> stat, string relative)
    {
        string path = spec.Home;
        var parts = relative.Split('/');
        foreach (string part in parts[..^1])
        {
            path += "/" + part;
            var dir = stat(path);
            if (dir.Kind == EntryKind.Missing) return; // not signed in yet
            if (dir.Kind != EntryKind.Directory || dir.Uid != account.Uid || (dir.Permissions & 0x3f) != 0)
                throw new UnauthorizedAccessException("The seat profile directory " + path + " must be the seat's own and private.");
        }
        path += "/" + parts[^1];
        var file = stat(path);
        if (file.Kind == EntryKind.Missing) return;
        if (file.Kind != EntryKind.Regular || file.Uid != account.Uid || file.Permissions != 0x180 || file.Links != 1)
            throw new UnauthorizedAccessException("The seat login file " + path + " must be the seat's own regular file, mode 0600, with one link.");
    }

    static void RequireRootFile(Func<string, Entry> stat, string path, bool executable = false)
    {
        var entry = stat(path);
        if (entry.Kind != EntryKind.Regular || entry.Uid != 0 || entry.Links != 1 || (entry.Permissions & 0x12) != 0 ||
            (entry.Permissions & 0xe00) != 0 || (executable && (entry.Permissions & 0x40) == 0))
            throw new UnauthorizedAccessException(Path.GetFileName(path) + " must be a root-owned regular file nobody else can write.");
        for (string? dir = Path.GetDirectoryName(path); dir != null; dir = Path.GetDirectoryName(dir))
        {
            var parent = stat(dir);
            if (parent.Kind != EntryKind.Directory || parent.Uid != 0 || (parent.Permissions & 0x12) != 0)
                throw new UnauthorizedAccessException(dir + " must be a root-owned directory nobody else can write.");
        }
    }
}
