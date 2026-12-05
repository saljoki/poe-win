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
        "ProcessesStarted","PeakJobBytes","PeakProcessBytes","LimitProcesses","LimitProcessBytes","LimitJobBytes"];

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
        check(Open(Protected(), [0xEF, 0xBB, 0xBF, .. Window("2026-12-04T11:00:00Z")]) == now.AddHours(1), "decision 25: a window file that begins with a UTF-8 byte-order mark opens a window");
        check(Open(Protected(), [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("{\"OpenedUtc\":\"2026-12-04T09:55:00Z\",\"ExpiresUtc\":\"2026-12-04T11:00:00Z\"}")]) == null &&
            Open(Protected(), [0xEF, 0xBB, 0xBF, 0xEF, 0xBB, 0xBF, .. Window("2026-12-04T11:00:00Z")]) == null,
            "decision 25: a UTF-16 window file, or one with two byte-order marks, opens nothing");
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
            Result = new TurnResult(TurnStatus.Success, "a", new TokenUsage(7, 3), null, []), Metrics = new SeatMetrics(4, 123456, 65432) };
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
                root.GetProperty("ProcessesStarted").GetInt64() == 4 && root.GetProperty("PeakJobBytes").GetInt64() == 123456 && root.GetProperty("PeakProcessBytes").GetInt64() == 65432 &&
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
        // Decision 25 as amended: the capture screen is stricter than the host's. Each pattern alone withholds.
        foreach (var (name, text) in new[] {
            ("a JSON Web Token", "token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl here"),
            ("a Bearer token", "Authorization header was Bearer abcdefghijklmnopqrstuvwxyz"),
            ("access_token with a value", "{\"access_token\": \"abcd1234efgh\"}"),
            ("refresh_token with a value", "refresh_token=abcd1234efgh"),
            ("id_token with a value", "ID_TOKEN: abcd1234efgh"),
            ("api_key with a value", "api_key = 'abcd1234efgh'"),
            ("apikey with a value", "apikey:abcd1234"),
            ("secret with a value", "client_secret=abcd1234efgh"),
            ("password with a value", "Password: correct-horse"),
            ("authorization with a value", "authorization=Basic-abcd1234"),
            ("cookie with a value", "Cookie: session=abcd1234efgh"),
            ("set-cookie with a value", "Set-Cookie: sid=abcd1234efgh") })
            check(CaptureScreen.Withholds(text, _ => false), "decision 25: the capture screen withholds " + name);
        foreach (var (name, text) in new[] {
            ("prose that mentions a password", "Enter your password to continue, then choose a secret question."),
            ("a password with a short value", "password: none"),
            ("Bearer with a short token", "Bearer abc"),
            ("a dotted name that is not a token", "eyJ is how a token begins; see config.toml"),
            ("ordinary model text", "Names that begin with a date are easier to scan.") })
            check(!CaptureScreen.Withholds(text, _ => false), "decision 25: the capture screen passes " + name);
        check(CaptureScreen.Withholds("plain", text => text == "plain"), "decision 25: the capture screen includes the host's predicate");
        // Each screened member, alone: a canary that only the host predicate matches is withheld there.
        const string bird = "member-canary-not-a-secret";
        bool Bird(string text) => text.Contains(bird, StringComparison.Ordinal);
        string tagged = "{\"type\":\"system\",\"subtype\":\"init\",\"claude_code_version\":\"V\",\"tools\":[\"T\"],\"mcp_servers\":[{\"name\":\"M\"}],\"apiKeySource\":\"K\"}\n{\"type\":\"E\"}\n" +
            "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"B\"}]}}";
        foreach (var (member, set) in new (string, Action<SeatTurnRecord>)[] {
            ("StdoutBase64", r => r.Output!.Stdout = Encoding.UTF8.GetBytes(bird)),
            ("StderrHeadBase64", r => r.Output!.StderrHead = Encoding.UTF8.GetBytes(bird)),
            ("CensusEvents", r => r.Output!.Census = NativeCensus.Of(NativeFamily.Claude, tagged.Replace("\"E\"", "\"" + bird + "\""))),
            ("CensusItems", r => r.Output!.Census = NativeCensus.Of(NativeFamily.Claude, tagged.Replace("\"B\"", "\"" + bird + "\""))),
            ("ClaudeVersion", r => r.Output!.Census = NativeCensus.Of(NativeFamily.Claude, tagged.Replace("\"V\"", "\"" + bird + "\""))),
            ("ClaudeTools", r => r.Output!.Census = NativeCensus.Of(NativeFamily.Claude, tagged.Replace("\"T\"", "\"" + bird + "\""))),
            ("ClaudeMcpServers", r => r.Output!.Census = NativeCensus.Of(NativeFamily.Claude, tagged.Replace("\"M\"", "\"" + bird + "\""))),
            ("ClaudeKeySource", r => r.Output!.Census = NativeCensus.Of(NativeFamily.Claude, tagged.Replace("\"K\"", "\"" + bird + "\""))),
            ("StopReason", r => r.Stop("job", "reason " + bird)),
            ("PolicySource", r => r.PolicySource = bird),
            ("PolicyState", r => r.PolicyState = bird),
            ("BusyImages", r => r.BusyImages = [bird]) })
        {
            var probe = new SeatTurnRecord("claude", now) { Seat = seat, Output = new NativeOutput { Census = NativeCensus.Of(NativeFamily.Claude, tagged) } };
            set(probe);
            string json = Encoding.UTF8.GetString(DrillCapture.Serialize(probe, now, Bird));
            check(!json.Contains(bird, StringComparison.Ordinal) && !json.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(bird)), StringComparison.Ordinal) &&
                (json.Contains(DrillCapture.Withheld, StringComparison.Ordinal) || json.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(DrillCapture.Withheld)), StringComparison.Ordinal)),
                "decision 25: " + member + " passes the capture screen");
        }
        var jwtRecord = new SeatTurnRecord("claude", now) { Seat = seat, Output = new NativeOutput { Stdout = Encoding.UTF8.GetBytes("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2ln") } };
        byte[]? written = null;
        DrillCapture.Save(jwtRecord, _ => false, bytes => { written = bytes; return true; }, now);
        check(written is { } w && !Encoding.UTF8.GetString(w).Contains(Convert.ToBase64String(jwtRecord.Output.Stdout), StringComparison.Ordinal) &&
            JsonDocument.Parse(w).RootElement.GetProperty("StdoutScreened").GetBoolean(),
            "decision 25: a saved capture withholds a JSON Web Token the host's predicate does not match");

        // Values pinned: the reader's diagnostic and usage come from the reader, not the job; over-limit stdout;
        // distinct process and job limits; the 512-character cut of StopReason.
        var split = new SeatTurnRecord("codex", now) {
            Seat = seat with { Family = NativeFamily.Codex, Limits = new SeatLimits(9, 300L << 20, 1500L << 20) }, ClientCreated = true, ExitCode = -1073741819,
            Output = new NativeOutput { Stdout = [0x7b], StdoutLength = NativeTranscript.MaxOutputBytes + 5, StdoutOverLimit = true,
                Result = new TurnResult(TurnStatus.Failed, null, new TokenUsage(5, 6), NativeTranscript.ClientUnverified, []) },
            Result = new TurnResult(TurnStatus.Failed, null, null, "runtime.io_failed", []) };
        split.Stop("job", new string('r', 600));
        using (var json = JsonDocument.Parse(DrillCapture.Serialize(split, now, _ => false)))
        {
            var root = json.RootElement;
            check(root.GetProperty("Diagnostic").GetString() == "runtime.io_failed" && root.GetProperty("ReaderDiagnostic").GetString() == NativeTranscript.ClientUnverified &&
                root.GetProperty("ReaderStatus").GetString() == "failed" && root.GetProperty("InputTokens").GetInt64() == 5 && root.GetProperty("OutputTokens").GetInt64() == 6,
                "decision 25: ReaderDiagnostic and the usage come from the reader's result, not the seat job's");
            check(root.GetProperty("StdoutOverLimit").GetBoolean() && root.GetProperty("StdoutLength").GetInt64() == NativeTranscript.MaxOutputBytes + 5,
                "decision 25: StdoutOverLimit and the full length are recorded");
            check(root.GetProperty("LimitProcesses").GetInt64() == 9 && root.GetProperty("LimitProcessBytes").GetInt64() == 300L << 20 &&
                root.GetProperty("LimitJobBytes").GetInt64() == 1500L << 20, "decision 25: LimitProcessBytes and LimitJobBytes are each the seat's own limit");
            check(root.GetProperty("ExitCode").GetInt32() == -1073741819, "decision 25: ExitCode is a signed 32-bit number, negative for a crash");
            check(root.GetProperty("StopReason").GetString() == new string('r', 512) && root.GetProperty("StoppedAt").GetString() == "job",
                "decision 25: StopReason is cut at 512 characters");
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
        // Decision 25 as amended after the audit of Part B: captures go to rooms-drill\<family>, a folder only an
        // administrator can change, in which the seat may list and create files only.
        const int SeatRights = 0x1 | 0x2 | 0x20 | 0x80 | 0x20000 | 0x100000;
        FolderAce OwnerRights(int mask = 0x20000, int flags = 0x9) => new(true, "S-1-3-4", mask, (flags & 0x8) != 0, flags);
        FolderEvidence Family(string owner = "S-1-5-32-544", int seatMask = SeatRights, bool plain = true, bool exists = true, int seatFlags = 0, params FolderAce[] extra) =>
            new(exists, plain, owner, true, [new(true, "S-1-5-18", 0x1F01FF, false, 3), new(true, "S-1-5-32-544", 0x1F01FF, false, 3), OwnerRights(),
                new(true, Seat, seatMask, (seatFlags & 0x8) != 0, seatFlags), ..extra]);
        check(DrillCapture.FamilyFolder(@"C:\Program Files\PoeWin", "codex") == Path.Combine(@"C:\Program Files\PoeWin", "rooms-drill", "codex"),
            "decision 25: a capture goes to rooms-drill\\<family> under the installation folder");
        bool unknownFamily = false;
        try { DrillCapture.FamilyFolder("C:\\x", "other"); } catch (ArgumentException) { unknownFamily = true; }
        check(unknownFamily, "decision 25: there is no capture folder for an unknown family");
        check(DrillCapture.FolderSafe(Protected(), Family(), Seat) && DrillCapture.FolderSafe(Protected(), Family("S-1-5-18"), Seat) && DrillCapture.FolderSafe(Protected(), Family(seatMask: 0x3), Seat),
            "decision 25: a protected rooms-drill and a family folder owned by Administrators or SYSTEM in which this seat may list and create files, with the OWNER RIGHTS entry, take a capture");
        check(!DrillCapture.FolderSafe(Protected(Host), Family(), Seat), "decision 25: no capture when rooms-drill has an untrusted owner");
        check(!DrillCapture.FolderSafe(Protected("S-1-5-32-544", new FolderAce(true, Seat, 0x2, false)), Family(), Seat), "decision 25: no capture when rooms-drill lets the seat create entries");
        check(!DrillCapture.FolderSafe(Protected(), Family(Seat), Seat), "decision 25: no capture when the seat owns its family folder");
        check(!DrillCapture.FolderSafe(Protected(), Family(plain: false), Seat), "decision 25: no capture when the family folder is a link or a file");
        check(!DrillCapture.FolderSafe(Protected(), Family(exists: false), Seat), "decision 25: no capture when the family folder is missing");
        foreach (var (mask, what) in new[] { (0x4, "create a subfolder"), (0x40, "delete a child"), (0x10000, "delete"), (0x40000, "change permissions"),
            (0x80000, "take ownership"), (0x100, "write attributes"), (0x10, "write extended attributes"), (0x10000000, "generic all"), (0x40000000, "generic write"), (0x8, "read extended attributes") })
            check(!DrillCapture.FolderSafe(Protected(), Family(seatMask: SeatRights | mask), Seat), $"decision 25: no capture when the seat may {what} in its family folder");
        check(!DrillCapture.FolderSafe(Protected(), Family(seatMask: 0x1), Seat), "decision 25: no capture when the seat may not create files in its family folder");
        check(!DrillCapture.FolderSafe(Protected(), new FolderEvidence(true, true, "S-1-5-32-544", false, []), Seat), "decision 25: no capture when the family folder has no DACL");
        // Item 3 of the second audit: the OWNER RIGHTS entry, and nothing else but SYSTEM, Administrators and this seat.
        FolderEvidence Without(Func<FolderAce, bool> drop) { var f = Family(); return f with { Aces = f.Aces.Where(a => !drop(a)).ToList() }; }
        check(!DrillCapture.FolderSafe(Protected(), Without(a => a.Sid == "S-1-3-4"), Seat), "decision 25: no capture when the family folder lacks the OWNER RIGHTS entry");
        check(!DrillCapture.FolderSafe(Protected(), Family(extra: OwnerRights()), Seat), "decision 25: no capture when the family folder has two OWNER RIGHTS entries");
        foreach (var (entry, what) in new[] { (OwnerRights(mask: 0x20000 | 0x2), "grants the owner more than READ_CONTROL"), (OwnerRights(flags: 0x1), "applies to the folder itself"),
            (OwnerRights(flags: 0xB), "is inherited by subfolders"), (OwnerRights(flags: 0x8), "is inherited by nothing") })
            check(!DrillCapture.FolderSafe(Protected(), Without(a => a.Sid == "S-1-3-4") with { Aces = [.. Without(a => a.Sid == "S-1-3-4").Aces, entry] }, Seat),
                $"decision 25: no capture when the OWNER RIGHTS entry {what}");
        check(!DrillCapture.FolderSafe(Protected(), Family(), "S-1-5-21-1111-2222-3333-1999"), "decision 25: no capture when the seat entry names another account than the worker's own");
        check(!DrillCapture.FolderSafe(Protected(), Family(), ""), "decision 25: no capture when the worker does not know its own SID");
        check(!DrillCapture.FolderSafe(Protected(), Family(extra: new FolderAce(true, Seat, 0x1, false)), Seat), "decision 25: no capture when the seat has two entries");
        check(!DrillCapture.FolderSafe(Protected(), Family(seatFlags: 0x1), Seat) && !DrillCapture.FolderSafe(Protected(), Family(seatFlags: 0x2), Seat),
            "decision 25: no capture when the seat entry is inherited by files or folders");
        foreach (var (sid, what) in new[] { (ProgramDataAccess.TrustedInstaller, "TrustedInstaller"), ("S-1-5-32-545", "Users"), ("S-1-3-0", "CREATOR OWNER"), (Host, "the host") })
            check(!DrillCapture.FolderSafe(Protected(), Family(extra: new FolderAce(true, sid, 0x1, false)), Seat), $"decision 25: no capture when {what} has an allow entry on the family folder");
        check(DrillCapture.FolderSafe(Protected(), Family(extra: new FolderAce(false, "S-1-1-0", 0x1F01FF, false)), Seat), "decision 25: a deny entry on the family folder only takes rights away");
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

        // Decision 26 as amended: the host token rule, groups and privileges, whatever their attributes.
        HostTokenEntry E(string name, uint attributes = 0x7) => new(name, attributes);
        HostTokenEntry[] ordinaryGroups = [E("S-1-1-0"), E("S-1-5-32-545"), E(Host), E("S-1-5-4"), E("S-1-5-11")];
        HostTokenEntry[] ordinaryPrivileges = [E("SeChangeNotifyPrivilege", 0x3), E("SeShutdownPrivilege", 0), E("SeUndockPrivilege", 0),
            E("SeIncreaseWorkingSetPrivilege", 0), E("SeTimeZonePrivilege", 0)];
        check(HostTokenRule.Refusal(new(ordinaryGroups, ordinaryPrivileges)) is null, "decision 26: an ordinary account's groups and privileges pass");
        check(HostTokenRule.Refusal(new([], [])) is null, "decision 26: an empty token passes the rule (it is read from the real token on Windows)");
        foreach (var (sid, name) in new[] { ("S-1-5-32-544", "Administrators"), ("S-1-5-32-551", "Backup Operators") })
        {
            check(HostTokenRule.Refusal(new([.. ordinaryGroups, E(sid)], ordinaryPrivileges)) == $"carries the {name} group (enabled or deny-only)",
                $"decision 26: a token that carries {name} alone is refused");
            check(HostTokenRule.Refusal(new([.. ordinaryGroups, E(sid, 0x10)], ordinaryPrivileges)) is not null,
                $"decision 26: a token that carries {name} as deny-only is refused");
            check(HostTokenRule.Refusal(new([E(sid.ToLowerInvariant())], [])) is not null, $"decision 26: {name} is recognised in any case");
        }
        check(HostTokenRule.Groups.SequenceEqual(["S-1-5-32-544", "S-1-5-32-551"]), "decision 26: the refused groups are Administrators and Backup Operators");
        string[] privileges = ["SeTcbPrivilege", "SeCreateTokenPrivilege", "SeAssignPrimaryTokenPrivilege", "SeLoadDriverPrivilege", "SeDebugPrivilege",
            "SeBackupPrivilege", "SeRestorePrivilege", "SeTakeOwnershipPrivilege", "SeImpersonatePrivilege"];
        check(HostTokenRule.Privileges.SequenceEqual(privileges), "decision 26: the refused privileges are the nine named by the amended decision");
        foreach (var privilege in privileges)
        {
            check(HostTokenRule.Refusal(new(ordinaryGroups, [.. ordinaryPrivileges, E(privilege, 0x3)])) == $"holds {privilege} (enabled or not)",
                $"decision 26: a token that holds {privilege} enabled is refused");
            check(HostTokenRule.Refusal(new(ordinaryGroups, [.. ordinaryPrivileges, E(privilege, 0)])) == $"holds {privilege} (enabled or not)",
                $"decision 26: a token that holds {privilege} disabled is refused");
        }
    }
}
