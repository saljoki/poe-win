using System.Text;
using System.Text.Json;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

// Revision 3, decisions 25 and 26: the drill window rule, the capture format, the 64-file bound, the
// credential screen on captured text, and the host token rule. Portable: no account, ACL or client.
internal static class DrillChecks
{
    const string Host = "S-1-5-21-1111-2222-3333-1050", Seat = "S-1-5-21-1111-2222-3333-1061";

    // The documented members of a capture file (docs/collaboration/windows-runtime.md), in order.
    internal static readonly string[] Members = [
        "SchemaVersion","Family","StartUtc","EndUtc","Executable","ExecutableSha256","Script","ScriptSha256","RecognisedBuild",
        "Arguments","EnvironmentNames","ClientCreated","StoppedAt","StopReason","PolicySource","PolicyState","BusyImages",
        "ExitCode","StdoutBase64","StdoutLength","StdoutOverLimit","StdoutScreened","StderrHeadBase64","StderrLength","StderrScreened",
        "Status","Diagnostic","ReaderStatus","ReaderDiagnostic","InputTokens","OutputTokens",
        "CensusEvents","CensusItems","CensusToolCalls","CensusLines","CensusMalformedLines",
        "ClaudeVersion","ClaudeTools","ClaudeMcpServers","ClaudeKeySource",
        "ProcessesStarted","PeakJobBytes","LimitProcesses","LimitProcessBytes","LimitJobBytes"];

    static FolderEvidence Protected(string owner = "S-1-5-32-544", params FolderAce[] extra) => new(true, true, owner, true, [
        new(true, "S-1-5-18", 0x1F01FF, false), new(true, "S-1-5-32-544", 0x1F01FF, false),
        new(true, Host, 0x1200A9, false), new(true, Seat, 0x1200A9, false), .. extra]);

    internal static void Run(Action<bool, string> check)
    {
        var now = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        byte[] Window(string expiry, string opened = "2026-12-04T09:55:00Z") =>
            Encoding.UTF8.GetBytes("{\"OpenedUtc\":\"" + opened + "\",\"ExpiresUtc\":\"" + expiry + "\"}");
        int reads = 0;
        DateTimeOffset? OpenIn(FolderEvidence folder, FolderEvidence evidence, byte[] bytes) =>
            DrillWindow.Open(() => folder, () => evidence, () => { reads++; return bytes; }, now);
        DateTimeOffset? Open(FolderEvidence evidence, byte[] bytes) => OpenIn(Protected(), evidence, bytes);

        check(Open(Protected(), Window("2026-12-04T11:00:00Z")) == now.AddHours(1), "decision 25: a protected window file in a protected rooms-drill, opened before now and expiring within two hours of opening, opens a window");
        check(Open(Protected("S-1-5-18"), Window("2026-12-04T12:00:00Z", "2026-12-04T10:00:00Z")) == now.AddHours(2), "decision 25: a window of exactly two hours from now, owned by SYSTEM, is open");
        check(Open(Protected(), Window("2026-12-04T10:30:00.5Z")) == now.AddMinutes(30).AddMilliseconds(500), "decision 25: fractional seconds are accepted");
        check(Open(Protected(), Window("2026-12-04T10:00:01Z", "2026-12-04T10:00:00Z")) == now.AddSeconds(1), "decision 25: a window opened exactly now is open");
        reads = 0;
        foreach (var (name, evidence, bytes) in new (string, FolderEvidence, byte[])[] {
            ("expired", Protected(), Window("2026-12-04T09:59:59Z")),
            ("expiring now", Protected(), Window("2026-12-04T10:00:00Z")),
            ("too far ahead", Protected(), Window("2026-12-04T12:00:01Z", "2026-12-04T10:00:00Z")),
            ("opened in the future", Protected(), Window("2026-12-04T11:00:00Z", "2026-12-04T10:00:01Z")),
            ("spanning more than two hours with now inside its last two hours", Protected(), Window("2026-12-04T11:00:00Z", "2026-12-04T08:59:59Z")),
            ("expiring before it opens", Protected(), Window("2026-12-04T09:00:00Z", "2026-12-04T09:30:00Z")),
            ("owned by the host", Protected(Host), Window("2026-12-04T11:00:00Z")),
            ("owned by nobody", Protected(null!), Window("2026-12-04T11:00:00Z")),
            ("writable by the host", Protected(extra: new FolderAce(true, Host, 0x2, false)), Window("2026-12-04T11:00:00Z")),
            ("writable by the seat", Protected(extra: new FolderAce(true, Seat, 0x10000, false)), Window("2026-12-04T11:00:00Z")),
            ("with an entry it cannot read", Protected(extra: new FolderAce(true, "", -1, false)), Window("2026-12-04T11:00:00Z")),
            ("without a DACL", new FolderEvidence(true, true, "S-1-5-32-544", false, []), Window("2026-12-04T11:00:00Z")),
            ("a link or folder", new FolderEvidence(true, false, null, false, []), Window("2026-12-04T11:00:00Z")),
            ("malformed", Protected(), Encoding.UTF8.GetBytes("{\"ExpiresUtc\":")),
            ("with another member", Protected(), Encoding.UTF8.GetBytes("{\"OpenedUtc\":\"2026-12-04T09:55:00Z\",\"ExpiresUtc\":\"2026-12-04T11:00:00Z\",\"Seat\":\"claude\"}")),
            ("with a duplicate member", Protected(), Encoding.UTF8.GetBytes("{\"OpenedUtc\":\"2026-12-04T09:55:00Z\",\"ExpiresUtc\":\"2026-12-04T11:00:00Z\",\"ExpiresUtc\":\"2026-12-04T11:00:00Z\"}")),
            ("without OpenedUtc", Protected(), Encoding.UTF8.GetBytes("{\"ExpiresUtc\":\"2026-12-04T11:00:00Z\"}")),
            ("without ExpiresUtc", Protected(), Encoding.UTF8.GetBytes("{\"OpenedUtc\":\"2026-12-04T09:55:00Z\"}")),
            ("with a null OpenedUtc", Protected(), Encoding.UTF8.GetBytes("{\"OpenedUtc\":null,\"ExpiresUtc\":\"2026-12-04T11:00:00Z\"}")),
            ("empty", Protected(), Encoding.UTF8.GetBytes("{}")),
            ("null", Protected(), Encoding.UTF8.GetBytes("null")),
            ("with an offset", Protected(), Window("2026-12-04T11:00:00+00:00")),
            ("with an opening time with an offset", Protected(), Window("2026-12-04T11:00:00Z", "2026-12-04T09:55:00+00:00")),
            ("without Z", Protected(), Window("2026-12-04T11:00:00")),
            ("with a lower-case z", Protected(), Window("2026-12-04T11:00:00z")),
            ("as a number", Protected(), Encoding.UTF8.GetBytes("{\"OpenedUtc\":\"2026-12-04T09:55:00Z\",\"ExpiresUtc\":1}")),
            ("over 256 bytes", Protected(), Encoding.UTF8.GetBytes("{\"OpenedUtc\":\"2026-12-04T09:55:00Z\",\"ExpiresUtc\":\"2026-12-04T11:00:00Z\"" + new string(' ', 200) + "}")) })
            check(Open(evidence, bytes) == null, "decision 25: a window file " + name + " means no window");
        foreach (var (name, drillFolder) in new (string, FolderEvidence)[] {
            ("owned by the host", Protected(Host)),
            ("writable by another account", Protected(extra: new FolderAce(true, Host, 0x2, false))),
            ("with an inheritable create right for another account", Protected(extra: new FolderAce(true, Host, 0x2, true))),
            ("a link or a file", new FolderEvidence(true, false, null, false, [])),
            ("absent", new FolderEvidence(false, false, null, false, [])) })
            check(OpenIn(drillFolder, Protected(), Window("2026-12-04T11:00:00Z")) == null, "decision 25: rooms-drill " + name + " means no window");
        check(DrillWindow.Open(() => Protected(), () => new FolderEvidence(false, false, null, false, []), () => throw new InvalidOperationException("read"), now) == null,
            "decision 25: an absent window file means no window and is not read");
        int before = reads;
        check(Open(Protected(Host), Window("2026-12-04T11:00:00Z")) == null && OpenIn(Protected(Host), Protected(), Window("2026-12-04T11:00:00Z")) == null && reads == before,
            "decision 25: an unprotected window file, or one in an unprotected folder, is not read");
        check(DrillWindow.Open(() => throw new UnauthorizedAccessException("rules"), () => Protected(), () => Window("2026-12-04T11:00:00Z"), now) == null &&
            DrillWindow.Open(() => Protected(), () => throw new UnauthorizedAccessException("rules"), () => Window("2026-12-04T11:00:00Z"), now) == null &&
            DrillWindow.Open(() => Protected(), () => Protected(), () => throw new IOException("read"), now) == null,
            "decision 25: a window whose folder rules, file rules or contents cannot be read means no window, silently");
        check(DrillWindow.FileName("claude") == "claude.json" && DrillWindow.FileName("codex") == "codex.json" && DrillWindow.FolderName == "rooms-drill",
            "decision 25: the window is rooms-drill\\<family>.json");

        // The capture: flat, versioned, every documented member, bytes kept as base64.
        var seat = new WindowsSeat(NativeFamily.Claude, Guid.NewGuid(), Guid.NewGuid(), "m", Seat, @"C:\Tools\claude.exe",
            NativeInvocation.Pinned(NativeFamily.Claude).Sha256, now, new());
        byte[] stdoutBytes = [0xff, 0x00, 0x7b, 0x0a, 0xc3];
        string transcript = "{\"type\":\"system\",\"subtype\":\"init\",\"claude_code_version\":\"2.1.335\",\"tools\":[\"EndConversation\"],\"mcp_servers\":[],\"apiKeySource\":\"none\"}";
        var record = new SeatTurnRecord("claude", now) {
            Seat = seat, EnvironmentNames = ["HOME", "TEMP"], ClientCreated = true, ExitCode = 0,
            Output = new NativeOutput { Stdout = stdoutBytes, StdoutLength = 5, StderrHead = Encoding.UTF8.GetBytes("diagnostic line"), StderrLength = 99,
                Result = new TurnResult(TurnStatus.Success, "a", new TokenUsage(7, 3), null, []), Census = NativeCensus.Of(NativeFamily.Claude, transcript) },
            Result = new TurnResult(TurnStatus.Success, "a", new TokenUsage(7, 3), null, []), Metrics = new SeatMetrics(4, 123456) };
        using (var json = JsonDocument.Parse(DrillCapture.Serialize(record, now.AddSeconds(3), _ => false)))
        {
            var root = json.RootElement;
            var names = root.EnumerateObject().Select(p => p.Name).ToArray();
            check(names.SequenceEqual(Members), "decision 25: a capture has exactly the documented members, in order");
            check(root.GetProperty("SchemaVersion").GetInt32() == 1 && root.GetProperty("Family").GetString() == "claude" &&
                root.GetProperty("StartUtc").GetString() == "2026-12-04T10:00:00.000Z" && root.GetProperty("EndUtc").GetString() == "2026-12-04T10:00:03.000Z" &&
                root.GetProperty("Executable").GetString() == seat.Executable && root.GetProperty("RecognisedBuild").GetString() == "@anthropic-ai/claude-code-win32-x64@2.1.335" &&
                root.GetProperty("Arguments").EnumerateArray().Select(a => a.GetString()).SequenceEqual(NativeInvocation.Arguments(NativeFamily.Claude)) &&
                root.GetProperty("EnvironmentNames").GetArrayLength() == 2 && root.GetProperty("ClientCreated").GetBoolean() &&
                root.GetProperty("StoppedAt").ValueKind == JsonValueKind.Null && root.GetProperty("ExitCode").GetInt32() == 0,
                "decision 25: a capture records family, times, executable and recognised build, the argument vector, environment names and exit code");
            check(Convert.FromBase64String(root.GetProperty("StdoutBase64").GetString()!).SequenceEqual(stdoutBytes) && root.GetProperty("StdoutLength").GetInt64() == 5 &&
                Encoding.UTF8.GetString(Convert.FromBase64String(root.GetProperty("StderrHeadBase64").GetString()!)) == "diagnostic line" &&
                root.GetProperty("StderrLength").GetInt64() == 99 && !root.GetProperty("StdoutScreened").GetBoolean(),
                "decision 25: arbitrary stdout bytes and the stderr head survive as base64 with their lengths");
            check(root.GetProperty("Status").GetString() == "success" && root.GetProperty("ReaderStatus").GetString() == "success" &&
                root.GetProperty("InputTokens").GetInt64() == 7 && root.GetProperty("OutputTokens").GetInt64() == 3 &&
                root.GetProperty("CensusEvents").GetProperty("system/init").GetInt32() == 1 && root.GetProperty("ClaudeVersion").GetString() == "2.1.335" &&
                root.GetProperty("ClaudeTools")[0].GetString() == "EndConversation" && root.GetProperty("ClaudeKeySource").GetString() == "none" &&
                root.GetProperty("ProcessesStarted").GetInt64() == 4 && root.GetProperty("PeakJobBytes").GetInt64() == 123456 &&
                root.GetProperty("LimitProcesses").GetInt64() == 16 && root.GetProperty("LimitJobBytes").GetInt64() == 2L << 30,
                "decision 25: a capture records the result, the reader's result and usage, the census, processes and peak memory against the limits");
        }
        // The credential screen is applied to each captured text before anything is written.
        const string canary = "drill-canary-not-a-secret";
        record.Output!.Stdout = Encoding.UTF8.GetBytes("prefix " + canary);
        record.Output.StderrHead = Encoding.UTF8.GetBytes(canary);
        record.Output.Census = NativeCensus.Of(NativeFamily.Claude, transcript.Replace("EndConversation", canary));
        string screened = Encoding.UTF8.GetString(DrillCapture.Serialize(record, now, text => text.Contains(canary, StringComparison.Ordinal)));
        using (var json = JsonDocument.Parse(screened))
        {
            var root = json.RootElement;
            check(!screened.Contains(canary, StringComparison.Ordinal) && root.GetProperty("StdoutScreened").GetBoolean() && root.GetProperty("StderrScreened").GetBoolean() &&
                Encoding.UTF8.GetString(Convert.FromBase64String(root.GetProperty("StdoutBase64").GetString()!)) == DrillCapture.Withheld &&
                root.GetProperty("ClaudeTools")[0].GetString() == DrillCapture.Withheld,
                "decision 25: stdout, stderr and census strings that match the credential screen are replaced by a marker");
        }
        // A refusal before any client: where and why, with the seat's limits.
        var busy = new SeatTurnRecord("codex", now) { Seat = seat with { Family = NativeFamily.Codex, Executable = @"C:\Tools\codex.exe" } };
        busy.BusyImages = ["PING.EXE"]; busy.Stop("seat_busy", "PING.EXE"); busy.Stop("job", "later");
        busy.Result = new TurnResult(TurnStatus.Denied, null, null, "runtime.seat_busy", []);
        using (var json = JsonDocument.Parse(DrillCapture.Serialize(busy, now, _ => false)))
        {
            var root = json.RootElement;
            check(root.GetProperty("StoppedAt").GetString() == "seat_busy" && root.GetProperty("StopReason").GetString() == "PING.EXE" &&
                root.GetProperty("BusyImages")[0].GetString() == "PING.EXE" && !root.GetProperty("ClientCreated").GetBoolean() &&
                root.GetProperty("Status").GetString() == "denied" && root.GetProperty("Diagnostic").GetString() == "runtime.seat_busy" &&
                root.GetProperty("RecognisedBuild").ValueKind == JsonValueKind.Null && root.GetProperty("StdoutBase64").ValueKind == JsonValueKind.Null &&
                root.GetProperty("ReaderStatus").ValueKind == JsonValueKind.Null,
                "decision 25: a refused turn records where it stopped and the first reason, with no client output");
        }
        var early = new SeatTurnRecord("claude", now);
        early.Stop("worker.record", "UnauthorizedAccessException: The seat enrolment record is not protected.");
        using (var json = JsonDocument.Parse(DrillCapture.Serialize(early, now, _ => false)))
            check(json.RootElement.GetProperty("StoppedAt").GetString() == "worker.record" && json.RootElement.GetProperty("Executable").ValueKind == JsonValueKind.Null &&
                json.RootElement.GetProperty("Arguments").GetArrayLength() == 0, "decision 25: a worker refusal before it connects records its reason and nothing from the unread record");

        check(DrillWindow.Begin("claude", () => Protected(), () => Protected(), () => Window("2026-12-04T11:00:00Z"), now) is { Family: "claude" } begun && begun.Start == now &&
            DrillWindow.Begin("claude", () => Protected(), () => Protected(Host), () => Window("2026-12-04T11:00:00Z"), now) is null &&
            DrillWindow.Begin("claude", () => Protected(Host), () => Protected(), () => Window("2026-12-04T11:00:00Z"), now) is null &&
            DrillWindow.Begin("codex", () => Protected(), () => new FolderEvidence(false, false, null, false, []), () => Window("2026-12-04T11:00:00Z"), now) is null,
            "decision 25: the worker has a turn record inside an open window and none outside one");
        // Written inside a window only; never more than 64 files; a failed write changes nothing.
        int writes = 0;
        DrillCapture.Save(null, _ => false, _ => { writes++; return true; }, now);
        check(writes == 0, "decision 25: outside a window (no record) nothing is serialised or written");
        DrillCapture.Save(record, _ => false, _ => { writes++; return true; }, now);
        check(writes == 1, "decision 25: inside a window one capture is written per turn");
        bool quiet = true;
        try { DrillCapture.Save(record, _ => false, _ => throw new IOException("disk full"), now); DrillCapture.Save(record, _ => throw new InvalidOperationException("screen"), _ => true, now); }
        catch { quiet = false; }
        check(quiet, "decision 25: a capture that cannot be written or screened does not reach the turn");
        string folder = Directory.CreateTempSubdirectory("poe-drill-").FullName;
        try
        {
            for (int i = 0; i < DrillCapture.MaxFiles - 1; i++) File.WriteAllText(Path.Combine(folder, "old-" + i), "");
            check(DrillCapture.Write(folder, [1], now) && Directory.GetFiles(folder).Length == DrillCapture.MaxFiles, "decision 25: the 64th capture is written");
            check(!DrillCapture.Write(folder, [1], now) && Directory.GetFiles(folder).Length == DrillCapture.MaxFiles, "decision 25: none is written once the folder holds 64 files");
            string latest = Directory.GetFiles(folder, "capture-*").Single();
            check(Path.GetFileName(latest).StartsWith("capture-20261204T100000000Z-", StringComparison.Ordinal) && File.ReadAllBytes(latest).SequenceEqual(new byte[] { 1 }),
                "decision 25: a capture is a new file named by its UTC time and a random suffix");
        }
        finally { Directory.Delete(folder, true); }
        string fresh = Directory.CreateTempSubdirectory("poe-drill-").FullName;
        try
        {
            string taken = Path.Combine(fresh, "capture-20261204T100000000Z-" + new string('a', 32) + ".json");
            File.WriteAllText(taken, "earlier");
            bool refused = false;
            try { DrillCapture.Write(fresh, [1], now, new string('a', 32)); } catch (IOException) { refused = true; }
            check(refused && File.ReadAllText(taken) == "earlier", "decision 25: a capture is created new and never overwrites an existing file");
        }
        finally { Directory.Delete(fresh, true); }

        // Decision 26: the host token rule.
        check(!HostAdministrators.Carries(["S-1-1-0", "S-1-5-32-545", Host]) && HostAdministrators.Carries(["S-1-1-0", "S-1-5-32-544"]) &&
            HostAdministrators.Carries(["s-1-5-32-544"]) && !HostAdministrators.Carries([]),
            "decision 26: a token carries Administrators when the group appears in it at all");
    }
}
