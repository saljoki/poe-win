using System.Collections.Immutable;
using Poe.Host.Linux;

// The supported-login gate for Linux seats, offline. Every check starts from one machine on which a login could be
// offered and changes one fact, so each refusal is attributed to its own guard.
internal static partial class HostChecks
{
    const uint SeatUid = 990, SeatGid = 990, SeatHostUid = 995, SeatHostGid = 995;
    const string Decision = "https://github.com/saljoki/poe-win/issues/124#issuecomment-0";
    static readonly string GoodPin = new('a', 64);

    sealed class SeatFixture
    {
        internal readonly Dictionary<string, Entry> Entries = [];
        internal string Record;
        internal string ClientHash = GoodPin;
        internal List<string> Passwd = ["root:x:0:0:root:/root:/bin/bash", $"poe-rooms:x:{SeatHostUid}:{SeatHostGid}:Poe Rooms host:/nonexistent:/usr/sbin/nologin",
            $"poe-seat-claude:x:{SeatUid}:{SeatGid}:Poe seat:/var/lib/poe-rooms-seats/claude-code:/usr/sbin/nologin"];
        internal List<string> Group = ["root:x:0:", $"poe-rooms:x:{SeatHostGid}:", $"poe-seat-claude:x:{SeatGid}:"];

        internal SeatFixture()
        {
            foreach (string dir in new[] { "/", "/var", "/var/lib", "/var/lib/poe-rooms-seats", "/etc", "/etc/poe-rooms", "/etc/poe-rooms/seat-login",
                "/usr", "/usr/local", "/usr/local/lib", "/usr/local/lib/poe-rooms-seats", "/usr/local/lib/poe-rooms-seats/claude-code" })
                Entries[dir] = new(EntryKind.Directory, 0, 0x1ed, 2);
            Entries["/var/lib/poe-rooms-seats/claude-code"] = new(EntryKind.Directory, SeatUid, 0x1c0, 2);
            Entries["/var/lib/poe-rooms-seats/claude-code/.claude"] = new(EntryKind.Directory, SeatUid, 0x1c0, 2);
            Entries["/var/lib/poe-rooms-seats/claude-code/.claude/.credentials.json"] = new(EntryKind.Regular, SeatUid, 0x180, 1);
            Entries["/etc/poe-rooms/seat-login/claude-code.json"] = new(EntryKind.Regular, 0, 0x1a4, 1);
            Entries["/usr/local/lib/poe-rooms-seats/claude-code/claude"] = new(EntryKind.Regular, 0, 0x1ed, 1);
            Record = RecordJson();
        }

        internal static string RecordJson(string provider = "claude-code", string decision = Decision, string decided = "2026-12-08T00:00:00+00:00",
            string? pin = null, string extra = "", int version = 1) =>
            $"{{\"SchemaVersion\":{version},\"Provider\":\"{provider}\",\"OwnerDecision\":\"{decision}\",\"DecidedUtc\":\"{decided}\",\"ClientSha256\":\"{pin ?? GoodPin}\"{extra}}}";

        internal SeatMachine Machine() => new(path => Entries.TryGetValue(path, out var e) ? e : new(EntryKind.Missing, 0, 0, 0),
            path => path == "/etc/poe-rooms/seat-login/claude-code.json" ? System.Text.Encoding.UTF8.GetBytes(Record) : throw new FileNotFoundException(path),
            path => path == "/usr/local/lib/poe-rooms-seats/claude-code/claude" ? ClientHash : throw new FileNotFoundException(path),
            [.. Passwd], [.. Group], SeatHostUid, SeatHostGid);
    }

    static readonly SeatSpec Claude = SeatCatalog.Find("claude-code")!;
    static readonly DateTimeOffset SeatNow = DateTimeOffset.Parse("2026-12-09T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    static SeatLoginDecision Seat(SeatFixture f, SeatSpec? spec = null, bool route = true, bool decision = true, bool pin = true)
    {
        var provider = (spec ?? Claude).Provider;
        var decisions = decision ? ImmutableDictionary<SeatProvider, string>.Empty.Add(provider, Decision) : ImmutableDictionary<SeatProvider, string>.Empty;
        var pins = pin ? ImmutableDictionary<SeatProvider, string>.Empty.Add(provider, GoodPin) : ImmutableDictionary<SeatProvider, string>.Empty;
        return SeatLoginGate.Evaluate(spec ?? Claude, f.Machine(), SeatNow, decisions, pins, route);
    }

    static void SeatRefuses(Action<SeatFixture> change, string reasonPart, string description)
    {
        var f = new SeatFixture();
        change(f);
        var d = Seat(f);
        Check(!d.Permitted && d.Account == null && d.Reason.Contains(reasonPart, StringComparison.Ordinal), description + " (" + d.Reason + ")");
    }

    static void SeatLogin()
    {
        SeatRealReaders();
        // The shipped build: no provider can be signed in.
        Check(!SeatApprovals.LoginRouteEnabled && SeatApprovals.OwnerDecisions.IsEmpty && SeatApprovals.ClientPins.IsEmpty,
            "seat login: the official route is off and no owner decision or client pin is recorded");
        foreach (var spec in SeatCatalog.All)
        {
            var shipped = SeatLoginGate.Evaluate(spec, new SeatFixture().Machine(), SeatNow, SeatApprovals.OwnerDecisions, SeatApprovals.ClientPins,
                SeatApprovals.LoginRouteEnabled);
            Check(!shipped.Permitted && shipped.Reason.StartsWith("No owner decision", StringComparison.Ordinal), "seat login: shipped build refuses " + spec.Id);
        }
        Check(SeatCatalog.All.Select(s => s.Account).Distinct().Count() == 4 && SeatCatalog.All.All(s => s.Account != "poe-rooms" &&
            s.Home.StartsWith(SeatCatalog.Root + "/", StringComparison.Ordinal) && s.Executable.StartsWith(SeatCatalog.Clients + "/", StringComparison.Ordinal)),
            "seat login: each provider has its own account, home outside host state and root-owned client path");
        Check(SeatCatalog.Find("codex-cli")!.LoginArguments.SequenceEqual(["-c", "cli_auth_credentials_store=\"file\"", "login", "--device-auth"]) &&
            SeatCatalog.Find("grok-build")!.LoginArguments.SequenceEqual(["login", "--device-auth"]) &&
            SeatCatalog.Find("claude-code")!.LoginArguments.SequenceEqual(["auth", "login"]),
            "seat login: catalogue uses the official login commands only");
        Check(SeatCatalog.Find("unknown") == null && SeatCatalog.All.All(s => s.LoginArguments.All(a => !a.Contains("key", StringComparison.OrdinalIgnoreCase) &&
            !a.Contains("token", StringComparison.OrdinalIgnoreCase))), "seat login: no login argument names an API key or token");

        // The entry point.
        Check(Program.SeatLogin("claude-code", new SeatFixture().Machine(), euid: 1000) == 2, "seat login: refuses a non-root caller");
        Check(Program.SeatLogin("other", new SeatFixture().Machine(), euid: 0) == 2, "seat login: refuses an unknown provider");
        Check(Program.SeatLogin("claude-code", new SeatFixture().Machine(), euid: 0) == 3, "seat login: shipped entry point refuses with exit 3");
        Check(Program.SeatLogin("claude-code", new SeatFixture().Machine(), euid: 0,
            ImmutableDictionary<SeatProvider, string>.Empty.Add(SeatProvider.ClaudeCode, Decision),
            ImmutableDictionary<SeatProvider, string>.Empty.Add(SeatProvider.ClaudeCode, GoodPin)) == 3,
            "seat login: entry point refuses through the compiled route switch even when every prerequisite holds");

        // A machine where every prerequisite holds: only the route switch decides.
        var good = Seat(new SeatFixture());
        Check(good.Permitted && good.Account == new SeatAccount(SeatUid, SeatGid, Claude.Home, "/usr/sbin/nologin"), "seat login: all prerequisites met");
        var off = Seat(new SeatFixture(), route: false);
        Check(!off.Permitted && off.Reason == "The official login route is disabled in this build.", "seat login: the route switch refuses when off");
        var unsigned = new SeatFixture();
        unsigned.Entries.Remove(Claude.Home + "/.claude/.credentials.json");
        Check(Seat(unsigned).Permitted, "seat login: a seat not yet signed in passes");
        unsigned.Entries.Remove(Claude.Home + "/.claude");
        Check(Seat(unsigned).Permitted, "seat login: a seat without its profile directory passes");

        // Host-owned references and the store kind.
        var undecided = Seat(new SeatFixture(), decision: false);
        Check(!undecided.Permitted && undecided.Reason.StartsWith("No owner decision", StringComparison.Ordinal), "seat login: refuses without the owner decision");
        var unpinned = Seat(new SeatFixture(), pin: false);
        Check(!unpinned.Permitted && unpinned.Reason.StartsWith("No reviewed client pin", StringComparison.Ordinal), "seat login: refuses without a reviewed client pin");
        var agy = Seat(new SeatFixture(), SeatCatalog.Find("antigravity-cli"));
        Check(!agy.Permitted && agy.Reason.Contains("Secret Service", StringComparison.Ordinal), "seat login: refuses a Secret Service login store");

        // The owner's record.
        const string rec = "/etc/poe-rooms/seat-login/claude-code.json";
        SeatRefuses(f => f.Entries.Remove(rec), "record is missing or invalid", "seat login: refuses a missing record");
        SeatRefuses(f => f.Entries[rec] = new(EntryKind.Regular, 0, 0x1b4, 1), "record is missing or invalid", "seat login: refuses a group-writable record");
        SeatRefuses(f => f.Entries[rec] = new(EntryKind.Regular, 1000, 0x1a4, 1), "record is missing or invalid", "seat login: refuses a record owned by another account");
        SeatRefuses(f => f.Entries[rec] = new(EntryKind.Link, 0, 0x1a4, 1), "record is missing or invalid", "seat login: refuses a linked record");
        SeatRefuses(f => f.Entries[rec] = new(EntryKind.Directory, 0, 0x1a4, 1), "record is missing or invalid", "seat login: refuses a directory in place of the record");
        SeatRefuses(f => f.Entries[rec] = new(EntryKind.Regular, 0, 0x1a4, 2), "record is missing or invalid", "seat login: refuses a hard-linked record");
        SeatRefuses(f => f.Entries["/etc/poe-rooms"] = new(EntryKind.Directory, 0, 0x1fd, 2), "record is missing or invalid", "seat login: refuses a record under a group-writable directory");
        SeatRefuses(f => f.Record = "{", "record is missing or invalid", "seat login: refuses malformed JSON");
        SeatRefuses(f => f.Record = SeatFixture.RecordJson(extra: ",\"ApiKey\":\"x\""), "record is missing or invalid", "seat login: refuses an unknown record field");
        SeatRefuses(f => f.Record = SeatFixture.RecordJson(version: 2), "record is missing or invalid", "seat login: refuses another record version");
        SeatRefuses(f => f.Record = SeatFixture.RecordJson(pin: new string('A', 64)), "record is missing or invalid", "seat login: refuses an upper-case pin");
        SeatRefuses(f => f.Record = SeatFixture.RecordJson(decided: "2026-12-08T05:00:00+05:00"), "record is missing or invalid", "seat login: refuses a non-UTC decision time");
        SeatRefuses(f => f.Record = SeatFixture.RecordJson() + new string(' ', 4096), "record is missing or invalid", "seat login: refuses a record over 4 KiB");
        SeatRefuses(f => f.Record = "{\"SchemaVersion\":1,\"Provider\":\"claude-code\",\"OwnerDecision\":\"" + Decision + "\",\"DecidedUtc\":\"2026-12-08T00:00:00+00:00\"}",
            "record is missing or invalid", "seat login: refuses a record without its pin");
        SeatRefuses(f => f.Record = SeatFixture.RecordJson().Replace("\"Provider\":\"claude-code\",", "\"Provider\":\"claude-code\",\"Provider\":\"claude-code\",", StringComparison.Ordinal),
            "record is missing or invalid", "seat login: refuses a record with a duplicated member");
        SeatRefuses(f => f.Record = SeatFixture.RecordJson(provider: "codex-cli"), "does not repeat", "seat login: refuses a record for another provider");
        SeatRefuses(f => f.Record = SeatFixture.RecordJson(decision: Decision + "1"), "does not repeat", "seat login: refuses a record naming another decision");
        SeatRefuses(f => f.Record = SeatFixture.RecordJson(pin: new string('b', 64)), "does not repeat", "seat login: refuses a record naming another pin");
        SeatRefuses(f => f.Record = SeatFixture.RecordJson(decided: "2026-12-10T00:00:00+00:00"), "does not repeat", "seat login: refuses a record dated in the future");

        // The official client.
        const string exe = "/usr/local/lib/poe-rooms-seats/claude-code/claude";
        SeatRefuses(f => f.Entries.Remove(exe), "not a protected root-owned file", "seat login: refuses a missing client");
        SeatRefuses(f => f.Entries[exe] = new(EntryKind.Regular, 1000, 0x1ed, 1), "not a protected root-owned file", "seat login: refuses a client owned by another account");
        SeatRefuses(f => f.Entries[exe] = new(EntryKind.Regular, 0, 0x1fd, 1), "not a protected root-owned file", "seat login: refuses a group-writable client");
        SeatRefuses(f => f.Entries[exe] = new(EntryKind.Regular, 0, 0x1a4, 1), "not a protected root-owned file", "seat login: refuses a client that is not executable");
        SeatRefuses(f => f.Entries[exe] = new(EntryKind.Regular, 0, 0x9ed, 1), "not a protected root-owned file", "seat login: refuses a setuid client");
        SeatRefuses(f => f.Entries[exe] = new(EntryKind.Link, 0, 0x1ed, 1), "not a protected root-owned file", "seat login: refuses a linked client");
        SeatRefuses(f => f.Entries["/usr/local/lib/poe-rooms-seats"] = new(EntryKind.Link, 0, 0x1ed, 1), "not a protected root-owned file",
            "seat login: refuses a client reached through a linked directory");
        SeatRefuses(f => f.Entries["/usr/local/lib/poe-rooms-seats"] = new(EntryKind.Directory, 1000, 0x1ed, 2), "not a protected root-owned file",
            "seat login: refuses a client under a directory owned by another account");
        SeatRefuses(f => f.ClientHash = new string('c', 64), "does not match its reviewed pin", "seat login: refuses a client that does not match its pin");

        // The seat account.
        const string seatLine = "poe-seat-claude:x:990:990:Poe seat:/var/lib/poe-rooms-seats/claude-code:/usr/sbin/nologin";
        void Line(SeatFixture f, string line) { f.Passwd.RemoveAll(l => l.StartsWith("poe-seat-claude:", StringComparison.Ordinal)); f.Passwd.Add(line); }
        SeatRefuses(f => f.Passwd.RemoveAll(l => l.StartsWith("poe-seat-claude:", StringComparison.Ordinal)), "missing or duplicated", "seat login: refuses a missing seat account");
        SeatRefuses(f => f.Passwd.Add(seatLine), "missing or duplicated", "seat login: refuses a duplicated seat account");
        // A 0700 home and a 0600 login isolate by numeric UID, so no other account may share the seat's UID.
        SeatRefuses(f => f.Passwd.Add("poe-seat-codex:x:990:991:Poe seat:/var/lib/poe-rooms-seats/codex-cli:/usr/sbin/nologin"), "shares its UID",
            "seat login: refuses a seat whose UID another seat account shares");
        SeatRefuses(f => f.Passwd.Add("backup-tool:x:990:34:backup:/var/backups:/usr/sbin/nologin"), "shares its UID",
            "seat login: refuses a seat whose UID an unrelated account shares");
        SeatRefuses(f => f.Passwd.Add("backup-tool:x:0990:34:backup:/var/backups:/usr/sbin/nologin"), "shares its UID",
            "seat login: refuses a UID shared through a leading-zero spelling (glibc reads 0990 as 990)");
        SeatRefuses(f => f.Passwd.Add("backup-tool:x:99O:34:backup:/var/backups:/usr/sbin/nologin"), "unreadable passwd entry",
            "seat login: refuses when another passwd entry has a malformed UID");
        SeatRefuses(f => f.Passwd.Add("backup-tool:x:4294967296:34:backup:/var/backups:/usr/sbin/nologin"), "unreadable passwd entry",
            "seat login: refuses when another passwd entry has an overflowing UID");
        SeatRefuses(f => f.Passwd.Add("short:x:5"), "unreadable passwd entry", "seat login: refuses when another passwd entry is truncated");
        var padded = new SeatFixture();
        padded.Passwd.Add("backup-tool:x:0991:34:backup:/var/backups:/usr/sbin/nologin");
        Check(Seat(padded).Permitted, "seat login: a distinct UID spelt with a leading zero is allowed");
        var distinct = new SeatFixture();
        distinct.Passwd.Add("poe-seat-codex:x:991:991:Poe seat:/var/lib/poe-rooms-seats/codex-cli:/usr/sbin/nologin");
        Check(Seat(distinct).Permitted, "seat login: two seats with distinct UIDs are both allowed");
        SeatRefuses(f => Line(f, seatLine.Replace(":990:990:", ":0:990:", StringComparison.Ordinal)), "own unprivileged account", "seat login: refuses a root seat UID");
        SeatRefuses(f => Line(f, seatLine.Replace(":990:990:", ":990:0:", StringComparison.Ordinal)), "own unprivileged account", "seat login: refuses a root seat group");
        SeatRefuses(f => Line(f, seatLine.Replace(":990:990:", ":995:990:", StringComparison.Ordinal)), "own unprivileged account", "seat login: refuses the host's UID");
        SeatRefuses(f => Line(f, seatLine.Replace(":990:990:", ":990:995:", StringComparison.Ordinal)), "own unprivileged account", "seat login: refuses the host's group");
        SeatRefuses(f => Line(f, seatLine.Replace(":990:990:", ":61184:990:", StringComparison.Ordinal)), "own unprivileged account", "seat login: refuses a UID in systemd's dynamic range (low end)");
        SeatRefuses(f => Line(f, seatLine.Replace(":990:990:", ":65519:990:", StringComparison.Ordinal)), "own unprivileged account", "seat login: refuses a UID in systemd's dynamic range (high end)");
        SeatRefuses(f => Line(f, seatLine.Replace("/usr/sbin/nologin", "/bin/bash", StringComparison.Ordinal)), "no-login shell", "seat login: refuses a login shell");
        SeatRefuses(f => Line(f, seatLine.Replace("/var/lib/poe-rooms-seats/claude-code", "/home/seat", StringComparison.Ordinal)), "no-login shell", "seat login: refuses another home");
        SeatRefuses(f => f.Group[1] = $"poe-rooms:x:{SeatHostGid}:someone,poe-seat-claude", "host's group", "seat login: refuses a seat in the host's group (launcher socket)");
        var outside = new SeatFixture();
        outside.Group[1] = $"poe-rooms:x:{SeatHostGid}:poe-seat-claudex";
        Check(Seat(outside).Permitted, "seat login: group membership matches whole account names only");

        // The seat profile.
        string home = Claude.Home, dir = home + "/.claude", file = dir + "/.credentials.json";
        SeatRefuses(f => f.Entries["/var/lib"] = new(EntryKind.Directory, 0, 0x1ff, 2), "seat root and its ancestors", "seat login: refuses a writable seat-root ancestor");
        SeatRefuses(f => f.Entries["/var/lib/poe-rooms-seats"] = new(EntryKind.Directory, 1000, 0x1ed, 2), "seat root and its ancestors", "seat login: refuses a seat root owned by another account");
        SeatRefuses(f => f.Entries["/var/lib/poe-rooms-seats"] = new(EntryKind.Link, 0, 0x1ed, 1), "seat root and its ancestors", "seat login: refuses a linked seat root");
        SeatRefuses(f => f.Entries[home] = new(EntryKind.Directory, SeatHostUid, 0x1c0, 2), "seat home", "seat login: refuses a home owned by the host account");
        SeatRefuses(f => f.Entries[home] = new(EntryKind.Directory, SeatUid, 0x1e8, 2), "seat home", "seat login: refuses a group-readable home");
        SeatRefuses(f => f.Entries[home] = new(EntryKind.Directory, SeatUid, 0x140, 2), "seat home", "seat login: refuses a home whose owner mode is not 0700");
        SeatRefuses(f => f.Entries[home] = new(EntryKind.Directory, SeatUid, 0x5c0, 2), "seat home", "seat login: refuses a setgid or sticky home");
        SeatRefuses(f => f.Entries[home] = new(EntryKind.Link, SeatUid, 0x1c0, 1), "seat home", "seat login: refuses a linked home");
        SeatRefuses(f => f.Entries.Remove(home), "seat home", "seat login: refuses a missing home");
        SeatRefuses(f => f.Entries[dir] = new(EntryKind.Directory, SeatUid, 0x1e8, 2), "profile directory", "seat login: refuses a group-readable profile directory");
        SeatRefuses(f => f.Entries[dir] = new(EntryKind.Directory, 0, 0x1c0, 2), "profile directory", "seat login: refuses a profile directory owned by another account");
        SeatRefuses(f => f.Entries[dir] = new(EntryKind.Link, SeatUid, 0x1c0, 1), "profile directory", "seat login: refuses a linked profile directory");
        SeatRefuses(f => f.Entries[file] = new(EntryKind.Regular, SeatUid, 0x1a0, 1), "seat login file", "seat login: refuses a group-readable login file");
        SeatRefuses(f => f.Entries[file] = new(EntryKind.Regular, SeatHostUid, 0x180, 1), "seat login file", "seat login: refuses a login file owned by the host account");
        SeatRefuses(f => f.Entries[file] = new(EntryKind.Link, SeatUid, 0x180, 1), "seat login file", "seat login: refuses a linked login file");
        SeatRefuses(f => f.Entries[file] = new(EntryKind.Directory, SeatUid, 0x180, 1), "seat login file", "seat login: refuses a directory in place of the login file");
        SeatRefuses(f => f.Entries[file] = new(EntryKind.Regular, SeatUid, 0x180, 2), "seat login file", "seat login: refuses a hard-linked login file");
    }

    // The production readers, against a real temporary tree: they read regular files only and never follow a link.
    static void SeatRealReaders()
    {
        string dir = TempDirectory();
        try
        {
            var machine = SeatMachine.Real(SeatHostUid, SeatHostGid);
            string record = Path.Combine(dir, "record.json"), link = Path.Combine(dir, "link.json"), big = Path.Combine(dir, "big.json");
            File.WriteAllText(record, SeatFixture.RecordJson());
            File.CreateSymbolicLink(link, record);
            File.WriteAllBytes(big, new byte[SeatLoginRecord.MaxBytes + 1]);
            Check(System.Text.Encoding.UTF8.GetString(machine.ReadRecord(record)) == SeatFixture.RecordJson(), "seat login: the real record reader returns the file's bytes");
            Check(machine.Sha256(record) == Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(record))),
                "seat login: the real client hash is the file's SHA-256");
            Refuses<UnauthorizedAccessException>(() => machine.ReadRecord(link), "seat login: the real record reader never follows a link");
            Refuses<UnauthorizedAccessException>(() => machine.Sha256(link), "seat login: the real client hash never follows a link");
            Refuses<InvalidDataException>(() => machine.ReadRecord(big), "seat login: the real record reader refuses more than 4 KiB");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
