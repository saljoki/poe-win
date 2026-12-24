using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using GoogleProviderChecks;
using Poe.Contracts;
using Poe.Providers;
using Poe.Providers.Google;

if (Scenarios.Stub(args)) return;
if (OperatorTool.Run(args)) return;

int passes = 0;
void Check(bool good, string name) { if (!good) throw new InvalidOperationException("FAIL " + name); passes++; Console.WriteLine("PASS " + name); }
string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "poe-google-" + Guid.NewGuid().ToString("N"))).FullName;
try
{
    // ---- Parity with the merged overnight adapter ----
    Parity.Run(root, Check);

    // ---- Transcript: Rooms-specific decisions ----
    string cwd = Directory.CreateDirectory(Path.Combine(root, "transcript")).FullName;
    TurnResult Outcome(string name) => Parity.RoomsOutcome(name, cwd);
    Check(Outcome("success") is { Status: TurnStatus.Success, Answer: Scenarios.Answer, Usage: { InputTokens: 100, OutputTokens: 25 } },
        "usage: when total_tokens shows cached input inside input_tokens, input is input_tokens and thinking counts as output");
    Check(Outcome("success-usage-separate").Usage is { InputTokens: 140, OutputTokens: 25 },
        "usage: when total_tokens shows cached input counted separately, it is added to input");
    Check(Outcome("success-usage-inconsistent") is { Status: TurnStatus.Success, Usage: null },
        "usage: counters that total_tokens does not reconcile stay unknown and do not change the outcome");
    Check(Outcome("init-only") is { Status: TurnStatus.Unknown, DiagnosticCode: "antigravity.no-result" } &&
          Outcome("init-then-crash") is { Status: TurnStatus.Unknown, DiagnosticCode: "antigravity.no-result" },
        "a session that started and reported no result is Unknown, never a clean failure");
    foreach (string tool in new[] { "tool-step", "tool-name-field", "tool-info-field", "subagent-field" })
        Check(Outcome(tool) is { Status: TurnStatus.Failed, DiagnosticCode: AntigravityTranscript.ToolCall }, $"tool or subagent activity fails the turn ({tool})");
    Check(Outcome("request-review-permissions") is { Status: TurnStatus.Failed, DiagnosticCode: "antigravity.setup.init-permissions" } &&
          Outcome("always-proceed-permissions") is { Status: TurnStatus.Failed, DiagnosticCode: "antigravity.setup.init-permissions" },
        "a session that does not confirm strict permissions is refused before the turn");
    Check(Outcome("answer-over-contract-limit") is { Status: TurnStatus.Failed, DiagnosticCode: "antigravity.turn.answer-too-large" },
        "an answer over the contract's 16 KiB message limit fails the turn instead of being truncated");
    var leaked = Outcome("credential-in-error");
    string wire = Encoding.UTF8.GetString(Wire.Encode(leaked));
    Check(leaked.Status == TurnStatus.AuthRequired && !wire.Contains("ya29") && !wire.Contains("AIza") && !wire.Contains("FIXTURE-SECRET"),
        "a sign-in stop is classified, and neither the CLI's error text nor stderr reaches the result");
    Check(!Encoding.UTF8.GetString(Wire.Encode(Outcome("success"))).Contains("conv-fixture"), "the native conversation ID never reaches the result");
    foreach (string tools in new[] { "init-tools-advertised", "init-tools-missing", "init-tools-not-array" })
        Check(Outcome(tools) is { Status: TurnStatus.Failed, DiagnosticCode: "antigravity.setup.init-tools" }, $"init must attest an empty tool list ({tools})");
    Check(Outcome("usage-google-example") is { Status: TurnStatus.Success, Usage: { InputTokens: 10418, OutputTokens: 589 } },
        "usage: Google's own streaming example gives input 10,418 and output 589 (thinking and cache reads already included)");
    Check(Outcome("usage-invalid-thinking") is { Status: TurnStatus.Success, Usage: null } && Outcome("usage-negative-cache") is { Status: TurnStatus.Success, Usage: null },
        "usage: a present but invalid thinking or cache counter makes usage unknown instead of counting as zero");
    Check(Outcome("usage-thinking-exceeds-output") is { Status: TurnStatus.Success, Usage: null },
        "usage: thinking larger than the output it would be included in is not a reading (0/0/99/total 0 stays unknown)");
    Check(Outcome("usage-one-reading-fits") is { Status: TurnStatus.Success, Usage: { InputTokens: 10, OutputTokens: 7 } },
        "usage: when only one reading fits inside its parent counts, it is reported (10/2/5/5/total 17 gives 10/7)");
    Check(Outcome("usage-cache-exceeds-input") is { Status: TurnStatus.Success, Usage: null },
        "usage: cache reads larger than the input they would be included in are not a reading (0/10/cache 50/total 10 stays unknown)");
    Check(Outcome("usage-cache-reading-fits") is { Status: TurnStatus.Success, Usage: { InputTokens: 7, OutputTokens: 5 } },
        "usage: the reading whose cache reads cannot fit inside input is dropped (3/5/4/4/total 12 gives 7/5)");
    Check(Outcome("error-usage-no-detail") is { Status: TurnStatus.Failed, DiagnosticCode: "antigravity.turn.failed", Usage: { InputTokens: 10, OutputTokens: 2 } } &&
          Outcome("error-usage-with-detail") is { Status: TurnStatus.Failed, DiagnosticCode: "antigravity.turn.failed", Usage: { InputTokens: 10, OutputTokens: 2 } },
        "a failed terminal result keeps its measured usage with or without an error detail");
    Check(Outcome("init-then-eof-quota-stderr") is { Status: TurnStatus.Unknown, DiagnosticCode: "antigravity.no-result" } &&
          Outcome("quota-after-init") is { Status: TurnStatus.UsageLimited } && Outcome("signin-stderr-only") is { Status: TurnStatus.AuthRequired } &&
          Outcome("malformed-before-init-quota-stderr") is { Status: TurnStatus.UsageLimited },
        "a started session that ends without a result stays Unknown despite quota text on stderr; terminal and pre-session stops still classify");
    foreach (var (scenario, status, code) in new[] { ("quota-after-init-then-more", TurnStatus.UsageLimited, "antigravity.limit"), ("quota-after-init-then-blank", TurnStatus.UsageLimited, "antigravity.limit"),
        ("quota-after-init-then-cut-off", TurnStatus.UsageLimited, "antigravity.limit"), ("signin-after-init-then-more", TurnStatus.AuthRequired, "antigravity.auth"),
        ("error-after-init-then-more", TurnStatus.Failed, "antigravity.turn.data_after_result"), ("data-after-result", TurnStatus.Failed, "antigravity.turn.data_after_result"),
        ("success-then-cut-off", TurnStatus.Failed, "antigravity.turn.data_after_result"), ("cut-off-after-init", TurnStatus.Unknown, "antigravity.no-result"),
        ("cut-off-in-a-character", TurnStatus.Unknown, "antigravity.no-result"),
        ("cut-off-before-init", TurnStatus.Failed, "antigravity.setup.no-result"), ("cut-off-before-init-quota-stderr", TurnStatus.UsageLimited, "antigravity.limit"),
        ("success-without-newline", TurnStatus.Success, null) })
    {
        var end = Outcome(scenario);
        Check(end.Status == status && end.DiagnosticCode == code, $"how the output ends: {scenario} is {status} {code ?? "ok"} ({end.Status}, {end.DiagnosticCode ?? "ok"})");
    }
    {
        // The reported stop decides before any size check, also when the result came just inside the limit and what follows is past it.
        string Past(string scenario)
        {
            byte[] first = Scenarios.For(scenario, cwd).Stdout;
            try { AntigravityStream.ReadAsync(new LingeringStream([.. first, .. first], first.Length), cwd, AntigravityInvocation.InitModels, first.Length, default).GetAwaiter().GetResult(); return "read"; }
            catch (AntigravityStreamException e) { return e.Stop + " " + e.Code; }
        }
        Check(Past("quota-after-init") == "Limit limit" && Past("quota-before-init") == "Limit limit" && Past("success") == "Turn data_after_result" && Past("init-only") == "Turn stream_too_large",
            $"output past the size limit after a result leaves a quota stop in it standing ({Past("quota-after-init")}, {Past("quota-before-init")}, {Past("success")}, {Past("init-only")})");
        // The same when one read brings the end of the result together with what crosses the limit, wherever the limit then falls.
        string Together(string scenario, int spare)
        {
            byte[] first = Scenarios.For(scenario, cwd).Stdout;
            if (first.Length + spare + 100 > 8192) return "more than one read";
            try { AntigravityStream.ReadAsync(new MemoryStream([.. first, .. new byte[spare + 100]]), cwd, AntigravityInvocation.InitModels, first.Length + spare, default).GetAwaiter().GetResult(); return "read"; }
            catch (AntigravityStreamException e) { return e.Stop + " " + e.Code; }
        }
        foreach (int spare in new[] { 0, 1, 50 })
            Check(Together("quota-after-init", spare) == "Limit limit" && Together("quota-before-init", spare) == "Limit limit" && Together("success", spare) == "Turn data_after_result",
                $"one read that holds the result and crosses the limit {spare} bytes behind it leaves a quota stop standing ({Together("quota-after-init", spare)}, {Together("quota-before-init", spare)}, {Together("success", spare)})");
    }
    // The public reader: neither its result nor its stops expose the CLI's error text.
    var secretRun = Scenarios.For("credential-in-error", cwd);
    var reading = AntigravityStream.ReadAsync(new MemoryStream(secretRun.Stdout), cwd, AntigravityInvocation.InitModels, AntigravityTranscript.MaxOutputBytes, default)
        .GetAwaiter().GetResult();
    Check(!reading.ToString().Contains("ya29") && !reading.ToString().Contains("AIza") && reading.Text == null && reading.Classify("") == "auth" &&
          typeof(AntigravityReading).GetProperties().Where(p => p.GetMethod!.IsPublic).All(p => p.Name is "Text" or "Finished" or "Initialized" or "Usage"),
        "the public reading has no member or ToString holding the CLI's error text; classification still sees it");
    Check(AntigravityStream.ClassifyFailure("Usage limit reached. Please sign in to buy more") == "limit" && AntigravityStream.ClassifyFailure("UNAUTHENTICATED: RESOURCE_EXHAUSTED") == "limit" &&
          AntigravityStream.ClassifyFailure("Authentication required") == "auth" && AntigravityStream.ClassifyFailure("internal") == "fail", "a limit that is named together with the sign-in is a limit");
    var earlyRun = Scenarios.For("credential-error-before-init-then-more", cwd);
    AntigravityStreamException? preSession = null;
    try { AntigravityStream.ReadAsync(new MemoryStream(earlyRun.Stdout), cwd, AntigravityInvocation.InitModels, AntigravityTranscript.MaxOutputBytes, default).GetAwaiter().GetResult(); }
    catch (AntigravityStreamException e) { preSession = e; }
    Check(preSession is { Stop: AntigravityStop.Auth } && !preSession.ToString().Contains("ya29") && !preSession.Code.Contains("ya29"),
        "a stop from an error before the session carries only a fixed code");
    using (var cancelled = new CancellationTokenSource())
    {
        // Complete output, both pipes closed, and an exit the launcher has not yet established.
        var full = Scenarios.For("success", cwd);
        var pendingExit = new TaskCompletionSource<int?>();
        var capture = AntigravityTranscript.CaptureAsync(new MemoryStream(full.Stdout), new MemoryStream(), pendingExit.Task, cwd, cancelled.Token);
        Thread.Sleep(200);
        cancelled.Cancel();
        Check(!capture.IsCompleted, "a cancelled capture leaves it to the launcher to end the process");
        pendingExit.SetResult(null);
        bool stopped = Task.WhenAny(capture, Task.Delay(TimeSpan.FromSeconds(5))).GetAwaiter().GetResult() == capture;
        Check(stopped, "cancellation ends a capture that has read all output but is still waiting for the process to exit");
        bool cancelledOut = false;
        try { capture.GetAwaiter().GetResult(); } catch (OperationCanceledException) { cancelledOut = true; }
        Check(cancelledOut, "that capture ends as cancelled, for the adapter to report");
    }
    using (var cancelled = new CancellationTokenSource())
    {
        var never = new TaskCompletionSource<int?>();
        var pipe = new LingeringStream([]);
        var capture = AntigravityTranscript.CaptureAsync(pipe, new MemoryStream(), never.Task, cwd, cancelled.Token);
        cancelled.Cancel();
        pipe.End(); never.SetResult(null);
        bool threw = false;
        try { capture.GetAwaiter().GetResult(); } catch (OperationCanceledException) { threw = true; }
        Check(threw, "cancellation stops a capture that is still reading");
    }
    // Cancelled before the CLI is gone, and then ended by the launcher: what the CLI has said by then decides. A quota stop holds the account, and
    // a session without a result leaves it unknown what was used. Everything else ends as cancelled.
    const string Quota = "Error: RESOURCE_EXHAUSTED";
    foreach (var (scenario, more, stderr, open, errorOpen, kept, when) in new[] {
        ("quota-after-init", "", "", true, false, TurnStatus.UsageLimited, "its output is still open"),
        ("quota-after-init", "", "", false, false, TurnStatus.UsageLimited, "it has not exited"),
        ("quota-before-init", "", "", true, false, TurnStatus.UsageLimited, "its output is still open"),
        ("quota-before-init", "{}\n", "", false, false, TurnStatus.UsageLimited, "it has not exited, having written on"),
        ("no-output", "", Quota, false, false, TurnStatus.UsageLimited, "it has not exited, with the quota on stderr"),
        ("error-usage-no-detail", "", Quota, false, false, TurnStatus.UsageLimited, "it has not exited, with the quota on stderr"),
        ("error-usage-no-detail", "", Quota, true, false, TurnStatus.UsageLimited, "its output is still open, with the quota on stderr"),
        ("error-usage-with-detail", "", Quota, true, true, TurnStatus.UsageLimited, "both its pipes are still open, with the quota on stderr"),
        ("malformed-before-init", "", Quota, true, true, TurnStatus.UsageLimited, "both its pipes are still open, with the quota on stderr"),
        ("init-only", "", "", false, false, TurnStatus.Unknown, "it has not exited, having ended its output without a result"),
        ("init-only", "", Quota, false, false, TurnStatus.Unknown, "it has not exited, having ended its output without a result, with the quota on stderr"),
        ("init-only", "", Quota, false, true, TurnStatus.Unknown, "stderr is still open, having ended its output without a result, with the quota on stderr"),
        ("init-only", "", Quota, true, true, TurnStatus.Cancelled, "its session is still open, with the quota on stderr"),
        ("no-output", "", Quota, true, true, TurnStatus.Cancelled, "its output holds no result yet, with the quota on stderr"),
        ("no-output", "", "Error: disk full", false, false, TurnStatus.Cancelled, "it has not exited, with something else on stderr"),
        ("error-usage-no-detail", "", "Error: RESOURCE_EXH", true, true, TurnStatus.Cancelled, "stderr has not named the quota yet"),
        ("success", "", Quota, false, false, TurnStatus.Cancelled, "it has not exited, with an answer and the quota on stderr"),
        ("success", "", Quota, true, true, TurnStatus.Cancelled, "its output is still open, with an answer and the quota on stderr"),
        ("quota-after-init", "{", "", true, false, TurnStatus.UsageLimited, "it writes on after its result"),
        ("quota-after-init", "\n", "", true, true, TurnStatus.UsageLimited, "it has written an empty line after its result"),
        ("error-usage-no-detail", "{", Quota, true, false, TurnStatus.Cancelled, "it writes on after its result, with the quota on stderr"),
        ("no-output", "{\"event\":\"in", Quota, true, true, TurnStatus.Cancelled, "its first line is not complete, with the quota on stderr"),
        ("init-only", "{\"event\":\"re", Quota, true, true, TurnStatus.Cancelled, "its next line is not complete, with the quota on stderr"),
        ("init-only", "{\"event\":\"re", Quota, false, false, TurnStatus.Unknown, "it has not exited, having ended its output in the middle of a line"),
        ("malformed-after-init", "", Quota, true, true, TurnStatus.Cancelled, "both its pipes are still open, with the quota on stderr after a session that broke the protocol"),
        ("tool-step", "", Quota, true, true, TurnStatus.Cancelled, "both its pipes are still open, with the quota on stderr after a tool call"),
        ("signin-before-init", "", "", true, false, TurnStatus.Cancelled, "its output is still open"),
        ("success", "", "", true, false, TurnStatus.Cancelled, "its output is still open") })
    {
        using var cancelled = new CancellationTokenSource();
        var exit = new TaskCompletionSource<int?>();
        var pipes = new List<LingeringStream>();
        MemoryStream Pipe(byte[] bytes, bool open)
        {
            if (!open) return new MemoryStream(bytes);
            pipes.Add(new(bytes));
            return pipes[^1];
        }
        // Both streams answer at once, so when the call returns the capture has read everything there is and is waiting.
        var capture = AntigravityTranscript.CaptureAsync(Pipe([.. Scenarios.For(scenario, cwd).Stdout, .. Encoding.UTF8.GetBytes(more)], open),
            Pipe(Encoding.UTF8.GetBytes(stderr), errorOpen), exit.Task, cwd, cancelled.Token);
        bool waiting = !capture.IsCompleted;
        cancelled.Cancel();
        foreach (var pipe in pipes) pipe.End();
        exit.SetResult(null);
        TurnResult? ended = null;
        try { ended = capture.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        Check(waiting && (kept == TurnStatus.Cancelled ? ended is null :
                ended?.Status == kept && ended.DiagnosticCode == (kept == TurnStatus.Unknown ? "antigravity.no-result" : "antigravity.limit")),
            $"{scenario}: cancelled while {when}, the capture ends as {kept}");
    }

    // What stderr has delivered counts at once, whatever its size and wherever a read cuts it. The pipe stays open and the CLI does not exit.
    {
        string Padded(int size) => Quota.PadLeft(size);
        int[] sizes = [1023, 1024, 1025, 3072, 5120];
        foreach (int size in sizes)
        {
            var tail = new AntigravityTranscript.Tail();
            _ = tail.ReadAsync(new LingeringStream(Encoding.UTF8.GetBytes(Padded(size))));
            Check(tail.Text == Padded(size)[^Math.Min(size, 4096)..], $"stderr: a burst of {size} bytes is read while the pipe is open");
        }
        const string Split = "limite d\u00e9pass\u00e9e \u6f22\u5b57 \ud83d\ude80 " + Quota;
        var cut = new AntigravityTranscript.Tail();
        _ = cut.ReadAsync(new LingeringStream(Encoding.UTF8.GetBytes(Split), 1));
        Check(cut.Text == Split, "stderr: characters split across reads are read whole");
        var results = Task.WhenAll(sizes.Select(size => AntigravityTranscript.CaptureAsync(new LingeringStream(Scenarios.For("malformed-before-init", cwd).Stdout),
            new LingeringStream(Encoding.UTF8.GetBytes(Padded(size))), new TaskCompletionSource<int?>().Task, cwd, default))).GetAwaiter().GetResult();
        Check(results.All(r => r is { Status: TurnStatus.UsageLimited, DiagnosticCode: "antigravity.limit" }),
            $"stderr: a quota stop at the end of {string.Join(", ", sizes)} bytes decides a setup stop while the pipe is open");
    }

    // ---- Invocation, settings and environment ----
    var vector = AntigravityInvocation.Arguments();
    Check(!vector.Any(a => a is "--continue" or "-c" or "--conversation" or "--dangerously-skip-permissions" or "-p" or "--print" or "--agent"),
        "the vector never resumes a conversation, skips permissions or selects a custom agent");
    using (var settings = JsonDocument.Parse(AntigravityInvocation.Settings))
    {
        var s = settings.RootElement;
        Check(s.GetProperty("useG1Credits").ValueKind == JsonValueKind.False && s.GetProperty("toolPermission").GetString() == "strict" &&
              s.GetProperty("agentMode").GetString() == "" && s.GetProperty("allowNonWorkspaceAccess").ValueKind == JsonValueKind.False &&
              s.GetProperty("historySize").GetInt32() == 0 && !s.TryGetProperty("modelProvider", out _) && !s.TryGetProperty("gcp", out _) &&
              s.GetProperty("permissions").GetProperty("deny").EnumerateArray().Select(x => x.GetString()).Order()
                  .SequenceEqual(["command(*)", "execute_url(*)", "mcp(*)", "read_file(*)", "read_url(*)", "unsandboxed(*)", "write_file(*)"]),
            "settings: AI credits off, strict permissions, every tool family denied, no paid model provider");
    }
    var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) {
        ["PATH"] = "/bin", ["USERPROFILE"] = "C:\\Users\\agy", ["GEMINI_API_KEY"] = "AIza-fixture", ["GOOGLE_API_KEY"] = "fixture",
        ["GOOGLE_APPLICATION_CREDENTIALS"] = "C:\\key.json", ["GOOGLE_CLOUD_PROJECT"] = "paid-project", ["GEMINI_HOME"] = "C:\\elsewhere",
        ["HTTPS_PROXY"] = "http://127.0.0.1:9", ["ANTIGRAVITY_SETTINGS"] = "{}", ["OPENAI_API_KEY"] = "sk-fixture" };
    AntigravityInvocation.FilterEnvironment(environment);
    Check(environment.Keys.Order().SequenceEqual(["PATH", "USERPROFILE"]),
        "environment: Gemini and Google API keys, Cloud credentials and projects, GEMINI_HOME, proxies and other keys never reach the CLI");
    using (var line = JsonDocument.Parse(AntigravityInvocation.StdinLine("prompt \"quoted\"\nline")))
        Check(line.RootElement.GetProperty("event").GetString() == "user" &&
              line.RootElement.GetProperty("message").GetProperty("content").GetString() == "prompt \"quoted\"\nline",
            "stdin: the rendered prompt is one user event");

    // ---- Profile: the overnight rules, reused unchanged, refuse every paid route ----
    string Home(string name, Action<string>? populate = null)
    {
        string home = Directory.CreateDirectory(Path.Combine(root, "home-" + name)).FullName;
        Directory.CreateDirectory(Path.Combine(home, ".gemini", "antigravity-cli"));
        Directory.CreateDirectory(Path.Combine(home, ".gemini", "config"));
        populate?.Invoke(home);
        Directory.CreateDirectory(Path.Combine(home, "tmp", "turn"));
        return home;
    }
    void Settings(string home, string json) => File.WriteAllText(Path.Combine(home, ".gemini", "antigravity-cli", "settings.json"), json);
    string? Profile(string home) => AntigravityInvocation.CheckProfile(home, Path.Combine(home, "tmp", "turn"));
    Check(Profile(Home("clean")) == null && Profile(Home("credits-off", h => Settings(h, "{\"useG1Credits\":false,\"toolPermission\":\"strict\"}"))) == null,
        "profile: a clean profile, or one with AI credits explicitly off, passes");
    foreach (var (name, json) in new[] {
        ("credits-on", "{\"useG1Credits\":true}"), ("api-key-provider", "{\"modelProvider\":\"gemini\"}"),
        ("cloud-project", "{\"gcp\":{\"project\":\"paid\"}}"), ("custom-models", "{\"customModelsConfig\":{}}"),
        ("auto-mode", "{\"agentMode\":\"auto\"}"), ("always-proceed", "{\"toolPermission\":\"always-proceed\"}"),
        ("non-workspace", "{\"allowNonWorkspaceAccess\":true}") })
        Check(Profile(Home(name, h => Settings(h, json))) is { } refusal && refusal.StartsWith("antigravity.profile"),
            $"profile: {name} is refused before launch");
    foreach (string file in new[] { "mcp_config.json", "hooks.json" })
        Check(Profile(Home("config-" + file, h => File.WriteAllText(Path.Combine(h, ".gemini", "config", file), "{}"))) is { } r && r.StartsWith("antigravity.profile"),
            $"profile: a shared {file} is refused before launch");
    string busy = Home("busy-workspace");
    File.WriteAllText(Path.Combine(busy, "tmp", "turn", "GEMINI.md"), "instructions");
    Check(Profile(busy) is { } workspaceRefusal && workspaceRefusal.StartsWith("antigravity.workspace"), "profile: a turn directory that is not empty is refused");

    // ---- Adapter ----
    // Starts at the real time: the synthetic Claude and Codex adapters check deadlines against the system clock.
    var clock = new ManualClock(DateTimeOffset.UtcNow);
    Guid room = Guid.NewGuid();
    var agent = new AgentRegistration(Guid.NewGuid(), Guid.NewGuid(), AntigravityInvocation.Model, [Capability.StructuredResponse],
        AntigravityAdapter.FixtureProfile, true, Entitlement.Permitted);
    AntigravityRoomPolicy? Approved(Guid id) => new(id, true, true);
    var prompt = new RoomPrompt(value => value.Contains("ghp_"));
    var launcher = new FixtureLauncher(prompt, root, "success");
    var adapter = new AntigravityAdapter(agent, Approved, launcher, clock);
    Message Said(Guid sender, SenderKind kind, long sequence, string content) =>
        new(Guid.NewGuid(), room, sequence, kind, sender, [], kind == SenderKind.Operator ? MessageKind.Question : MessageKind.Proposal, null,
            kind == SenderKind.Operator ? null : Guid.NewGuid(), clock.GetUtcNow(), content, [], kind == SenderKind.Operator ? "operator" : "agent", Visibility.Room);
    Guid owner = Guid.NewGuid();
    TurnRequest Turn(AgentRegistration who, string role, TurnPurpose purpose = TurnPurpose.InitialAssessment, int round = 1, ImmutableArray<Message>? messages = null,
        RoomMode mode = RoomMode.Roundtable, ImmutableArray<Capability>? capabilities = null, Guid? roomId = null, TimeSpan? deadline = null) =>
        new(roomId ?? room, Guid.NewGuid(), who.AgentId, round, purpose, mode, role,
            new(messages ?? [Said(owner, SenderKind.Operator, 1, "Non-sensitive brief: compare two caching strategies.")], false, null),
            clock.GetUtcNow().Add(deadline ?? TimeSpan.FromMinutes(5)), capabilities ?? []);
    TurnResult Invoke(IProviderAdapter a, TurnRequest t, CancellationToken c = default) => a.InvokeAsync(t, c).GetAwaiter().GetResult();

    var discovered = adapter.DiscoverAsync(default).GetAwaiter().GetResult();
    Check(discovered.Enabled && discovered.Capabilities.SequenceEqual([Capability.StructuredResponse]) &&
          adapter.HealthAsync(default).GetAwaiter().GetResult() == ProviderHealth.Ready, "fixture route: discovered enabled and ready, text only");
    var happy = Invoke(adapter, Turn(agent, "devil's advocate"));
    Check(happy is { Status: TurnStatus.Success, Answer: Scenarios.Answer } && launcher.Lines.Count == 1 &&
          launcher.Lines[0].Contains("devil's advocate") && launcher.Lines[0].Contains("compare two caching strategies"),
        "a turn carries the room-assigned role and the room context through the shared prompt renderer");
    Check(Invoke(adapter, Turn(agent, "planner")) is { Status: TurnStatus.Success } && launcher.Lines[1].Contains("planner"),
        "no fixed role: the same participant takes whatever role the room assigns");

    var leakTurn = Turn(agent, "critic", messages: [Said(owner, SenderKind.Operator, 1, "token ghp_" + new string('x', 30))]);
    bool denied = false;
    // This fake throws, which holds its adapter; the seat launcher answers Denied (runtime.prompt_rejected) and holds nothing.
    try { Invoke(new AntigravityAdapter(agent, Approved, launcher, clock), leakTurn); } catch (ContractException e) when (e.Code == ErrorCode.Denied) { denied = true; }
    Check(denied && launcher.Lines.Count == 2, "a room message holding a credential is refused before anything reaches the CLI");

    Check(Invoke(new AntigravityAdapter(agent with { Enabled = false }, Approved, launcher, clock), Turn(agent, "r")) is { Status: TurnStatus.Denied, DiagnosticCode: "antigravity.enable-explicitly" } &&
          Invoke(new AntigravityAdapter(agent with { PolicyStatus = Entitlement.Unknown }, Approved, launcher, clock), Turn(agent, "r")) is { Status: TurnStatus.Denied } &&
          Invoke(new AntigravityAdapter(agent with { ModelId = "gemini-4-hydrogen" }, Approved, launcher, clock), Turn(agent, "r")) is { Status: TurnStatus.Denied, DiagnosticCode: "antigravity.model-not-verified" } &&
          Invoke(new AntigravityAdapter(agent with { ExecutionProfile = AntigravityAdapter.NativeProfile }, Approved, launcher, clock), Turn(agent, "r")) is { Status: TurnStatus.Denied },
        "a disabled, unpermitted, other-model or native-profile registration is refused on the public route");
    Check(Invoke(new AntigravityAdapter(agent, _ => null, launcher, clock), Turn(agent, "r")) is { Status: TurnStatus.Denied, DiagnosticCode: "room.export-not-approved" } &&
          Invoke(new AntigravityAdapter(agent, id => new(id, false, true), launcher, clock), Turn(agent, "r")) is { Status: TurnStatus.Denied } &&
          Invoke(new AntigravityAdapter(agent, id => new(id, true, false), launcher, clock), Turn(agent, "r")) is { Status: TurnStatus.Denied } &&
          Invoke(new AntigravityAdapter(agent, _ => new(Guid.NewGuid(), true, true), launcher, clock), Turn(agent, "r")) is { Status: TurnStatus.Denied },
        "a room without non-sensitive classification and export approval for this provider is refused");
    Check(Invoke(adapter, Turn(agent, "r", capabilities: [Capability.ReadOnlyTools])) is { Status: TurnStatus.Denied, DiagnosticCode: "turn.capability-not-supported" } &&
          Invoke(adapter, Turn(agent, "r", capabilities: [Capability.Streaming])) is { Status: TurnStatus.Denied } &&
          Invoke(adapter, Turn(agent, "r", mode: RoomMode.Debate)) is { Status: TurnStatus.Denied, DiagnosticCode: "turn.mode-not-supported" } &&
          Invoke(adapter, Turn(agent with { AgentId = Guid.NewGuid() }, "r")) is { Status: TurnStatus.Denied, DiagnosticCode: "turn.wrong-agent" },
        "tool, streaming, other-mode and other-agent turns are refused");
    Check(launcher.Lines.Count == 2, "no refused turn reached the CLI");

    // The native subscription route stays off until every enrollment item is established and a client is verified.
    var native = agent with { ExecutionProfile = AntigravityAdapter.NativeProfile };
    // A friend cannot construct a routine grant; these refusal steps wrap synthetic items through its private constructor.
    static AntigravityRoutineEnrollment Grant(AntigravityEnrollment items) => (AntigravityRoutineEnrollment)typeof(AntigravityRoutineEnrollment)
        .GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Single().Invoke([items]);
    var steps = new (AntigravityEnrollment Enrollment, string Code)[] {
        (new(false, false, false, null, false), "antigravity.permission-not-established"),
        (new(true, false, false, null, false), "antigravity.subscription-login-not-verified"),
        (new(true, true, false, null, false), "antigravity.paid-route-not-excluded"),
        (new(true, true, true, null, false), "antigravity.client-not-verified"),
        (new(true, true, true, "1.5.21", true), "antigravity.client-not-verified") };
    foreach (var (enrollment, code) in steps)
    {
        var seat = AntigravityAdapter.ForWindowsSeat(native, Grant(enrollment), Approved, launcher, clock, new TestHold());
        Check(Invoke(seat, Turn(native, "r")) is { Status: TurnStatus.Denied } refused && refused.DiagnosticCode == code &&
              !seat.DiscoverAsync(default).GetAwaiter().GetResult().Enabled && seat.HealthAsync(default).GetAwaiter().GetResult() == ProviderHealth.Denied,
            $"native route refused with {code}");
    }
    // The C27 handoff with genuine evidence: pilot-only evidence carries the same items as a proven routine enrollment of
    // another record (the reviewed case), but the only routine grant it yields refuses before the client-pin gate, so it
    // stays refused when a pin is reviewed. The structural half (nothing else reaches the routine factory) is in Enrollment.
    var evidence = Enrollment.Evidence();
    var pilotOnly = evidence.PilotOnly.ReviewedPilot(evidence.Pin, evidence.Approvals, evidence.Now);
    var proven = evidence.Piloted.ReviewedRoutine(evidence.Pin, evidence.Approvals, evidence.Now);
    Check(pilotOnly.Eligible && proven.Permitted && pilotOnly.Items == proven.Items,
        "handoff: pilot-only eligibility and a proven routine enrollment hold equal items (only the grant type tells them apart)");
    var fromPilotEvidence = evidence.PilotOnly.ReviewedRoutine(evidence.Pin, evidence.Approvals, evidence.Now);
    var pilotSeat = AntigravityAdapter.ForWindowsSeat(native, fromPilotEvidence, Approved, launcher, clock, new TestHold());
    Check(!fromPilotEvidence.Permitted && Invoke(pilotSeat, Turn(native, "r")) is { Status: TurnStatus.Denied, DiagnosticCode: "antigravity.paid-route-not-excluded" } &&
          !pilotSeat.DiscoverAsync(default).GetAwaiter().GetResult().Enabled,
        "handoff: pilot-only evidence gives no routine seat, refused ahead of the client-pin gate so a future pin cannot open it");
    Check(AntigravityAdapter.VerifiedClientVersion == null, "no client version is verified yet, so the native route cannot be enabled by configuration alone");
    Check(!Enum.GetNames<AntigravityRoute>().Any(n => n.Contains("Gemini", StringComparison.OrdinalIgnoreCase)) &&
          typeof(AntigravityAdapter).GetMethod("ForWindowsSeat", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
              .GetParameters().All(p => p.ParameterType != typeof(AntigravityRoute)),
        "the Gemini API is not a route of this adapter, and the seat factory takes no route");
    // The only constructor that takes a route is private. Any pairing but fixture+fixture or native+native is refused.
    var ctor = typeof(AntigravityAdapter).GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Single();
    foreach (var (route, profileName, who) in new[] { (AntigravityRoute.Fixture, AntigravityAdapter.NativeProfile, native),
        ((AntigravityRoute)99, AntigravityAdapter.NativeProfile, native), ((AntigravityRoute)99, AntigravityAdapter.FixtureProfile, agent),
        (AntigravityRoute.NativeSubscription, AntigravityAdapter.FixtureProfile, agent) })
    {
        var odd = (AntigravityAdapter)ctor.Invoke([route, profileName, who, new AntigravityEnrollment(false, false, false, null, false), (Func<Guid, AntigravityRoomPolicy?>)Approved, launcher, clock, new TestHold()]);
        Check(Invoke(odd, Turn(who, "r")) is { Status: TurnStatus.Denied, DiagnosticCode: "provider.unsupported" } &&
              !odd.DiscoverAsync(default).GetAwaiter().GetResult().Enabled && odd.HealthAsync(default).GetAwaiter().GetResult() == ProviderHealth.Denied,
            $"route {(int)route} with {profileName} is refused and discovered disabled");
    }
    Check(launcher.Lines.Count == 2, "no native or API turn reached a launcher");

    // Stops: usage limit and sign-in are returned once, without retry or another billing route.
    foreach (var (scenario, status) in new[] { ("quota-after-init", TurnStatus.UsageLimited), ("signin-before-init", TurnStatus.AuthRequired), ("quota-before-init", TurnStatus.UsageLimited) })
    {
        var stops = new FixtureLauncher(prompt, root, scenario);
        var stopped = Invoke(new AntigravityAdapter(agent, Approved, stops, clock), Turn(agent, "r"));
        Check(stopped.Status == status && stops.Lines.Count == 1, $"{scenario}: {status} after exactly one launch, with no fallback");
    }

    static bool Throws<T>(Action action) where T : Exception { try { action(); return false; } catch (T) { return true; } }
    // The turn is stopped while the exit of the CLI is awaited. What its finished output has already settled holds the seat for every room,
    // in this adapter and in a rebuilt one, until the host recovers it. The stand-in would answer a second launch.
    foreach (var (scenario, stderr, open, kept, what) in new (string, string, bool, TurnStatus?, string)[] {
        ("no-output", "Error: RESOURCE_EXHAUSTED", false, TurnStatus.UsageLimited, "a quota stop on stderr without any output"),
        ("error-usage-no-detail", "Error: RESOURCE_EXHAUSTED", true, TurnStatus.UsageLimited, "a quota stop on stderr with both pipes open"),
        ("quota-after-init", "", false, TurnStatus.UsageLimited, "a quota stop in the result"),
        ("init-then-eof-quota-stderr", "Error: RESOURCE_EXHAUSTED", false, TurnStatus.Unknown, "a session without a result and the quota on stderr"),
        ("init-only", "", false, TurnStatus.Unknown, "a session without a result"),
        ("init-only", "Error: RESOURCE_EXHAUSTED", true, null, "a session that is still open"),
        ("no-output", "Error: disk full", false, null, "something else on stderr"), ("success", "", false, null, "an answer") })
    foreach (bool expires in new[] { false, true })
    {
        using var caller = new CancellationTokenSource();
        var store = new TestHold();
        var stopping = new StoppingLauncher(root, scenario, stderr, open, () => { if (expires) clock.Advance(TimeSpan.FromSeconds(31)); else caller.Cancel(); });
        TurnRequest Elsewhere() { var other = Guid.NewGuid(); return Turn(agent, "r", roomId: other, messages: [Said(owner, SenderKind.Operator, 1, "Another non-sensitive room.") with { RoomId = other }]); }
        AntigravityAdapter first = new(agent, Approved, stopping, clock, store), rebuilt = new(agent, Approved, stopping, clock, store);
        bool Refuses(AntigravityAdapter a) => a.HealthAsync(default).GetAwaiter().GetResult() == ProviderHealth.UsageLimited &&
            Invoke(a, Elsewhere()) is { Status: TurnStatus.UsageLimited, DiagnosticCode: "antigravity.usage-hold" };
        var told = Invoke(first, Turn(agent, "r", deadline: TimeSpan.FromSeconds(30)), caller.Token);
        string name = $"usage hold: {what}, {(expires ? "past its deadline" : "cancelled by its caller")} before the exit is seen,";
        Check(stopping.Waited && (told.Status, told.DiagnosticCode) == (kept == TurnStatus.Unknown ? (TurnStatus.Unknown, "antigravity.no-result") :
                (expires ? TurnStatus.TimedOut : TurnStatus.Cancelled, null)), name + " is " + told.Status + " for its caller");
        if (kept is null)
        {
            Check(store is { Held: false, Pending.Count: 0 } && Invoke(rebuilt, Elsewhere()) is { Status: TurnStatus.Success } && stopping.Calls == 2, name + " ends the launch and holds nothing");
            continue;
        }
        Check(store.Held == (kept == TurnStatus.UsageLimited) && store.Pending.Count == (kept == TurnStatus.Unknown ? 1 : 0),
            name + (kept == TurnStatus.Unknown ? " leaves the launch unended and is no quota stop" : " records the hold"));
        Check(Refuses(first) && Refuses(rebuilt) && stopping.Calls == 1, name + " blocks this adapter and a rebuilt one in another room, after one launch");
        store.Recover();
        Check(Invoke(rebuilt, Elsewhere()) is { Status: TurnStatus.Success } && stopping.Calls == 2, name + " is released only by the host's recovery");
    }
    // Usage-limit hold: after a usage-limit stop the seat launches nothing more, in any room, until the host releases it in
    // its durable store. The native factories require that store; only the fixture route may keep it in memory.
    {
        var store = new TestHold();
        var limited = new FixtureLauncher(prompt, root, "quota-after-init");
        var held = new AntigravityAdapter(agent, Approved, limited, clock, store);
        Check(Invoke(held, Turn(agent, "r")) is { Status: TurnStatus.UsageLimited } && store.Held && held.UsageHeld &&
              held.HealthAsync(default).GetAwaiter().GetResult() == ProviderHealth.UsageLimited,
            "usage hold: a usage-limit stop is recorded in the host's store and health reports UsageLimited");
        var again = Invoke(held, Turn(agent, "r"));
        Guid second = Guid.NewGuid();
        var otherRoom = Invoke(held, Turn(agent, "r", roomId: second, messages: [Said(owner, SenderKind.Operator, 1, "Another non-sensitive room.") with { RoomId = second }]));
        Check(again is { Status: TurnStatus.UsageLimited, DiagnosticCode: "antigravity.usage-hold" } &&
              otherRoom is { Status: TurnStatus.UsageLimited, DiagnosticCode: "antigravity.usage-hold" } && limited.Lines.Count == 1,
            "usage hold: later turns, in this room or another, are deferred as UsageLimited without launching (no probe of a spent quota)");
        store.Recover();
        Check(!held.UsageHeld && Invoke(held, Turn(agent, "r")) is { Status: TurnStatus.UsageLimited } && limited.Lines.Count == 2,
            "usage hold: only the host's release in its store lets the next turn launch");
        var restored = new FixtureLauncher(prompt, root, "success");
        var restart = new AntigravityAdapter(agent, Approved, restored, clock, new TestHold { Held = true });
        Check(Invoke(restart, Turn(agent, "r")) is { Status: TurnStatus.UsageLimited, DiagnosticCode: "antigravity.usage-hold" } && restored.Lines.Count == 0,
            "usage hold: a new adapter over a store that already holds (a restart) launches nothing");
        var unreadable = new FixtureLauncher(prompt, root, "success");
        var broken = new AntigravityAdapter(agent, Approved, unreadable, clock, new TestHold { FailRead = true });
        Check(Invoke(broken, Turn(agent, "r")) is { Status: TurnStatus.UsageLimited, DiagnosticCode: "antigravity.usage-hold" } && unreadable.Lines.Count == 0 &&
              broken.HealthAsync(default).GetAwaiter().GetResult() == ProviderHealth.UsageLimited,
            "usage hold: a store that cannot be read counts as held, so nothing launches");
        var unrecorded = new TestHold { FailEnd = true };
        var limitedAgain = new FixtureLauncher(prompt, root, "quota-after-init");
        var latching = new AntigravityAdapter(agent, Approved, limitedAgain, clock, unrecorded);
        Check(Invoke(latching, Turn(agent, "r")) is { Status: TurnStatus.UsageLimited } && !unrecorded.Held &&
              Invoke(latching, Turn(agent, "r")) is { DiagnosticCode: "antigravity.usage-hold" } && limitedAgain.Lines.Count == 1,
            "usage hold: if the store fails to record the hold, the adapter still never launches again");
        // Codex's reproduction: the end of that launch was never recorded, so a new adapter over the same store (a restart)
        // must not launch either, until the host recovers the store.
        var successAfterRestart = new FixtureLauncher(prompt, root, "success");
        var rebuilt = new AntigravityAdapter(agent, Approved, successAfterRestart, clock, unrecorded);
        Check(unrecorded.Pending.Count == 1 && Invoke(rebuilt, Turn(agent, "r")) is { Status: TurnStatus.UsageLimited, DiagnosticCode: "antigravity.usage-hold" } &&
              Invoke(rebuilt, Turn(agent, "r")) is { DiagnosticCode: "antigravity.usage-hold" } && successAfterRestart.Lines.Count == 0 &&
              rebuilt.HealthAsync(default).GetAwaiter().GetResult() == ProviderHealth.UsageLimited,
            "usage hold: after a failed hold write, a reconstructed adapter over the same store launches nothing (zero launches)");
        unrecorded.Recover();
        Check(Invoke(rebuilt, Turn(agent, "r")) is { Status: TurnStatus.Success } && successAfterRestart.Lines.Count == 1,
            "usage hold: only the host's explicit recovery of the store lets the reconstructed seat launch again");
        var unbegun = new FixtureLauncher(prompt, root, "success");
        var noBegin = new TestHold { FailBegin = true };
        Check(Invoke(new AntigravityAdapter(agent, Approved, unbegun, clock, noBegin), Turn(agent, "r")) is { Status: TurnStatus.UsageLimited, DiagnosticCode: "antigravity.usage-hold-unavailable" } &&
              unbegun.Lines.Count == 0 && noBegin.Pending.Count == 0,
            "usage hold: if the launch cannot be recorded as begun, nothing is launched");
        var cleanEnds = new TestHold();
        var ordinary = new FixtureLauncher(prompt, root, "success");
        var normal = new AntigravityAdapter(agent, Approved, ordinary, clock, cleanEnds);
        Check(Invoke(normal, Turn(agent, "r")) is { Status: TurnStatus.Success } && cleanEnds.Pending.Count == 0 && !cleanEnds.Held &&
              Invoke(new AntigravityAdapter(agent, Approved, ordinary, clock, cleanEnds), Turn(agent, "r")) is { Status: TurnStatus.Success },
            "usage hold: a completed turn records its end, so a reconstructed adapter is not held");
        var crashed = new TestHold();
        crashed.Pending[Guid.NewGuid()] = Guid.NewGuid();
        var afterCrash = new FixtureLauncher(prompt, root, "success");
        Check(Invoke(new AntigravityAdapter(agent, Approved, afterCrash, clock, crashed), Turn(agent, "r")) is { DiagnosticCode: "antigravity.usage-hold" } && afterCrash.Lines.Count == 0,
            "usage hold: a launch an earlier process began and never ended (a crash) holds the seat until recovery");
        var hangingHold = new TestHold();
        var slow = new HangingLauncher();
        var concurrent = new AntigravityAdapter(agent, Approved, slow, clock, hangingHold);
        using (var cancelSlow = new CancellationTokenSource())
        {
            var first = concurrent.InvokeAsync(Turn(agent, "r"), cancelSlow.Token);
            slow.Started.Task.GetAwaiter().GetResult();
            Check(hangingHold.Pending.Count == 1 && !concurrent.UsageHeld, "usage hold: this adapter's own launch in flight does not hold it");
            cancelSlow.Cancel();
            Check(first.GetAwaiter().GetResult() is { Status: TurnStatus.Cancelled } && hangingHold.Pending.Count == 0,
                "usage hold: a cancelled launch records its end");
        }
        // An uncertain ending may have left a client running, so neither this adapter nor a reconstructed one starts another.
        foreach (var (uncertain, name) in new[] { (new EndingLauncher(new(TurnStatus.Unknown, null, null, "runtime.cleanup_unverified", [])), "an Unknown turn"), (new EndingLauncher(null), "a launch that throws") })
        {
            var openHold = new TestHold();
            var unsure = new AntigravityAdapter(agent, Approved, uncertain, clock, openHold);
            TurnStatus? ending = null;
            try { ending = Invoke(unsure, Turn(agent, "r")).Status; } catch (IOException) { }
            var never = new FixtureLauncher(prompt, root, "success");
            Check(ending == uncertain.Ending?.Status && openHold.Pending.Count == 1 && !openHold.Held && unsure.UsageHeld &&
                  Invoke(unsure, Turn(agent, "r")) is { DiagnosticCode: "antigravity.usage-hold" } &&
                  Invoke(new AntigravityAdapter(agent, Approved, never, clock, openHold), Turn(agent, "r")) is { DiagnosticCode: "antigravity.usage-hold" } && never.Lines.Count == 0,
                "usage hold: " + name + " stays unended and holds the seat until recovery");
            openHold.Recover();
            Check(Invoke(new AntigravityAdapter(agent, Approved, never, clock, openHold), Turn(agent, "r")) is { Status: TurnStatus.Success },
                "usage hold: after the host's recovery from " + name + " a reconstructed seat launches again");
        }
        var refusedPrompt = new TestHold();
        var refusing = new AntigravityAdapter(agent, Approved, new EndingLauncher(new(TurnStatus.Denied, null, null, "runtime.prompt_rejected", [])), clock, refusedPrompt);
        Check(Invoke(refusing, Turn(agent, "r")) is { Status: TurnStatus.Denied } && refusedPrompt.Pending.Count == 0 && !refusing.UsageHeld,
            "usage hold: a turn the launcher refused holds nothing");
        // Codex's case: the store commits the admission and loses its acknowledgement. Neither this adapter nor a
        // reconstructed one launches until the host recovers the store.
        var lostAck = new TestHold { LoseAdmitAckOnce = true };
        var afterLostAck = new FixtureLauncher(prompt, root, "success");
        var sameInstance = new AntigravityAdapter(agent, Approved, afterLostAck, clock, lostAck);
        Check(Invoke(sameInstance, Turn(agent, "r")) is { Status: TurnStatus.UsageLimited, DiagnosticCode: "antigravity.usage-hold-unavailable" } &&
              Invoke(sameInstance, Turn(agent, "r")) is { DiagnosticCode: "antigravity.usage-hold" } && afterLostAck.Lines.Count == 0 && lostAck.Pending.Count == 1,
            "usage hold: an admission committed with a lost acknowledgement holds the same adapter (zero launches)");
        var reconstructed = new AntigravityAdapter(agent, Approved, afterLostAck, clock, lostAck);
        Check(Invoke(reconstructed, Turn(agent, "r")) is { DiagnosticCode: "antigravity.usage-hold" } && afterLostAck.Lines.Count == 0 &&
              reconstructed.HealthAsync(default).GetAwaiter().GetResult() == ProviderHealth.UsageLimited,
            "usage hold: the unresolved admission also holds a reconstructed adapter (zero launches)");
        lostAck.Recover();
        Check(Invoke(reconstructed, Turn(agent, "r")) is { Status: TurnStatus.Success } && afterLostAck.Lines.Count == 1 && lostAck.Pending.Count == 0,
            "usage hold: after the host's explicit recovery the reconstructed seat launches again");
        // Codex's End race: turn 1 runs and stops UsageLimited, and its End fails; turn 2 is inside its admission. End and its
        // failure latch take the same gate as admission, so they cannot interleave: turn 1's completion waits for turn 2's
        // admission decision, and once turn 1's End has failed no later turn launches.
        {
            var endRace = new TestHold { FailQuotaEnd = true };
            var gated = new GatedLauncher();
            var shared = new AntigravityAdapter(agent, Approved, gated, clock, endRace);
            var turn1 = shared.InvokeAsync(Turn(agent, "r"), default);
            gated.FirstStarted.Task.GetAwaiter().GetResult();
            var inside = new ManualResetEventSlim(); var release = new ManualResetEventSlim();
            endRace.BeforeAdmit = () => { inside.Set(); release.Wait(TimeSpan.FromSeconds(10)); };
            var turn2 = Task.Run(() => Invoke(shared, Turn(agent, "r")));
            inside.Wait(TimeSpan.FromSeconds(10));
            gated.ReleaseFirst.SetResult();
            bool turn1Waited = !turn1.Wait(TimeSpan.FromMilliseconds(300));
            endRace.BeforeAdmit = null;
            release.Set();
            var r2 = turn2.GetAwaiter().GetResult(); var r1 = turn1.GetAwaiter().GetResult();
            Check(turn1Waited && r1.Status == TurnStatus.UsageLimited && r2.Status == TurnStatus.Success && gated.Calls == 2 && shared.UsageHeld &&
                  Invoke(shared, Turn(agent, "r")) is { DiagnosticCode: "antigravity.usage-hold" } && gated.Calls == 2,
                "usage hold: a failed End waits for an admission already deciding, then holds the seat; no later turn launches");
            // The other order (Codex's fixture): turn 1's End fails first; a turn arriving afterwards is refused.
            var endFirst = new TestHold { FailQuotaEnd = true };
            var gated2 = new GatedLauncher();
            var seat = new AntigravityAdapter(agent, Approved, gated2, clock, endFirst);
            var first = seat.InvokeAsync(Turn(agent, "r"), default);
            gated2.FirstStarted.Task.GetAwaiter().GetResult();
            gated2.ReleaseFirst.SetResult();
            Check(first.GetAwaiter().GetResult().Status == TurnStatus.UsageLimited && seat.HealthAsync(default).GetAwaiter().GetResult() == ProviderHealth.UsageLimited &&
                  Invoke(seat, Turn(agent, "r")) is { DiagnosticCode: "antigravity.usage-hold" } && gated2.Calls == 1 && endFirst.Pending.Count == 1,
                "usage hold: a quota stop whose End fails prevents every later reservation from launching (one launch in total)");
            Check(LatchAudit.LatchTouchers(typeof(AntigravityAdapter), writesOnly: false).SequenceEqual(["AntigravityAdapter.Latch", "AntigravityAdapter.get_UsageHeld"]) &&
                  LatchAudit.LatchTouchers(typeof(AntigravityAdapter), writesOnly: true).SequenceEqual(["AntigravityAdapter.Latch"]),
                "usage hold audit: only Latch writes the latch and only UsageHeld reads it, both under the admission gate");
        }
        // Codex's overlapping case on one adapter: turn B is inside its admission (which will commit and lose its
        // acknowledgement) while turn A, past its first hold check, waits to be admitted. B latches the adapter; A must then
        // be refused, with zero launches, even though the store would accept the reservation under the same owner.
        {
            var overlapping = new TestHold { LoseAdmitAckOnce = true };
            var inside = new ManualResetEventSlim(); var release = new ManualResetEventSlim();
            int calls = 0;
            overlapping.BeforeAdmit = () => { if (Interlocked.Increment(ref calls) == 1) { inside.Set(); release.Wait(TimeSpan.FromSeconds(10)); } };
            var both = new FixtureLauncher(prompt, root, "success");
            var shared = new AntigravityAdapter(agent, Approved, both, clock, overlapping);
            var b = Task.Run(() => Invoke(shared, Turn(agent, "r")));
            inside.Wait(TimeSpan.FromSeconds(10));
            var a = Task.Run(() => Invoke(shared, Turn(agent, "r")));
            Thread.Sleep(200);
            bool aWaited = !a.IsCompleted;
            release.Set();
            var bResult = b.GetAwaiter().GetResult(); var aResult = a.GetAwaiter().GetResult();
            Check(aWaited && bResult is { DiagnosticCode: "antigravity.usage-hold-unavailable" } && aResult is { Status: TurnStatus.UsageLimited, DiagnosticCode: "antigravity.usage-hold" } &&
                  both.Lines.Count == 0 && overlapping.Pending.Count == 1 && calls == 1,
                "usage hold: a turn waiting while another turn's admission becomes uncertain is refused with zero launches (one adapter, two turns)");
            overlapping.Recover();
            Check(Invoke(new AntigravityAdapter(agent, Approved, both, clock, overlapping), Turn(agent, "r")) is { Status: TurnStatus.Success } && both.Lines.Count == 1,
                "usage hold: after recovery a reconstructed seat launches again");
        }
        // The admission write takes most of the turn's time: the launch timeout is built from what remains afterwards.
        {
            var slowAdmit = new TestHold();
            slowAdmit.BeforeAdmit = () => clock.Advance(TimeSpan.FromMinutes(4));
            var hangs = new HangingLauncher();
            var pending = new AntigravityAdapter(agent, Approved, hangs, clock, slowAdmit).InvokeAsync(Turn(agent, "r", deadline: TimeSpan.FromMinutes(5)), default);
            hangs.Started.Task.GetAwaiter().GetResult();
            clock.Advance(TimeSpan.FromSeconds(61));
            bool done = Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(5))).GetAwaiter().GetResult() == pending;
            Check(done && pending.GetAwaiter().GetResult() is { Status: TurnStatus.TimedOut } && slowAdmit.Pending.Count == 0,
                "deadline: after a slow admission write the turn times out at its own deadline, not one computed before the write");
        }
        // Codex's race: a hold commits after the adapter's first read and before the admission. Admission is atomic, so
        // nothing launches.
        var raced = new TestHold();
        raced.BeforeAdmit = () => raced.Held = true;
        var racing = new FixtureLauncher(prompt, root, "success");
        Check(Invoke(new AntigravityAdapter(agent, Approved, racing, clock, raced), Turn(agent, "r")) is { Status: TurnStatus.UsageLimited, DiagnosticCode: "antigravity.usage-hold" } &&
              racing.Lines.Count == 0 && raced.Pending.Count == 0,
            "usage hold: a hold committed between the first read and the admission stops the turn with zero launches");
        var foreign = new TestHold();
        foreign.BeforeAdmit = () => foreign.Pending[Guid.NewGuid()] = Guid.NewGuid();
        Check(Invoke(new AntigravityAdapter(agent, Approved, racing, clock, foreign), Turn(agent, "r")) is { DiagnosticCode: "antigravity.usage-hold" } && racing.Lines.Count == 0,
            "usage hold: another adapter's unended launch recorded before the admission stops the turn with zero launches");
        // The admission write takes time: the deadline is recomputed and cancellation rechecked before the launcher.
        var slowWrite = new TestHold();
        slowWrite.BeforeAdmit = () => clock.Advance(TimeSpan.FromMinutes(10));
        Check(Invoke(new AntigravityAdapter(agent, Approved, racing, clock, slowWrite), Turn(agent, "r", deadline: TimeSpan.FromMinutes(5))) is { Status: TurnStatus.TimedOut } &&
              racing.Lines.Count == 0 && slowWrite.Pending.Count == 0,
            "usage hold: a turn whose deadline passed during the admission write times out with zero launches, and its end is recorded");
        using (var duringAdmit = new CancellationTokenSource())
        {
            var cancelling = new TestHold();
            cancelling.BeforeAdmit = duringAdmit.Cancel;
            Check(Invoke(new AntigravityAdapter(agent, Approved, racing, clock, cancelling), Turn(agent, "r"), duringAdmit.Token) is { Status: TurnStatus.Cancelled } &&
                  racing.Lines.Count == 0 && cancelling.Pending.Count == 0,
                "usage hold: a turn cancelled during the admission write launches nothing, and its end is recorded");
        }
        var signin = new FixtureLauncher(prompt, root, "signin-before-init");
        var unheld = new AntigravityAdapter(agent, Approved, signin, clock);
        Check(Invoke(unheld, Turn(agent, "r")) is { Status: TurnStatus.AuthRequired } && !unheld.UsageHeld && Invoke(unheld, Turn(agent, "r")) is { Status: TurnStatus.AuthRequired } &&
              signin.Lines.Count == 2, "usage hold: a sign-in stop is not a usage hold (re-signing in spends nothing)");
        var disabled = new AntigravityAdapter(agent with { Enabled = false }, Approved, limited, clock, new TestHold { Held = true });
        Check(Invoke(disabled, Turn(agent, "r")) is { Status: TurnStatus.Denied } && disabled.HealthAsync(default).GetAwaiter().GetResult() == ProviderHealth.Denied,
            "usage hold: a refused seat still reports Denied, ahead of any hold");
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        Check(new[] { "ForWindowsSeat", "ForPilotSeat" }.All(n => typeof(AntigravityAdapter).GetMethod(n, flags)!.GetParameters()
                  .Single(p => p.ParameterType == typeof(IAntigravityUsageHold)) is { HasDefaultValue: false }) &&
              Throws<ArgumentNullException>(() => AntigravityAdapter.ForWindowsSeat(agent with { ExecutionProfile = AntigravityAdapter.NativeProfile },
                  Grant(new(true, true, true, null, true)), Approved, limited, clock, null!)),
            "usage hold: the native seat factories require the host's store, with no default and no null");
    }

    // Cancellation, deadline and Unknown.
    using (var early = new CancellationTokenSource())
    {
        early.Cancel();
        Check(Invoke(adapter, Turn(agent, "r"), early.Token) is { Status: TurnStatus.Cancelled } && launcher.Lines.Count == 2, "cancelled before launch: Cancelled, nothing launched");
    }
    Check(Invoke(adapter, Turn(agent, "r", deadline: TimeSpan.FromSeconds(-1))) is { Status: TurnStatus.TimedOut }, "deadline already passed: TimedOut, nothing launched");
    var hanging = new HangingLauncher();
    using (var caller = new CancellationTokenSource())
    {
        var pending = new AntigravityAdapter(agent, Approved, hanging, clock).InvokeAsync(Turn(agent, "r"), caller.Token);
        hanging.Started.Task.GetAwaiter().GetResult();
        caller.Cancel();
        Check(pending.GetAwaiter().GetResult() is { Status: TurnStatus.Cancelled }, "cancelled in flight: Cancelled");
    }
    var timed = new HangingLauncher();
    var late = new AntigravityAdapter(agent, Approved, timed, clock).InvokeAsync(Turn(agent, "r", deadline: TimeSpan.FromSeconds(30)), default);
    timed.Started.Task.GetAwaiter().GetResult();
    clock.Advance(TimeSpan.FromSeconds(31));
    Check(late.GetAwaiter().GetResult() is { Status: TurnStatus.TimedOut }, "deadline in flight: TimedOut");
    var unknown = new HangingLauncher { OnCancel = new TurnResult(TurnStatus.Unknown, null, null, "antigravity.no-result", []) };
    using (var caller = new CancellationTokenSource())
    {
        var pending = new AntigravityAdapter(agent, Approved, unknown, clock).InvokeAsync(Turn(agent, "r"), caller.Token);
        unknown.Started.Task.GetAwaiter().GetResult();
        caller.Cancel();
        Check(pending.GetAwaiter().GetResult() is { Status: TurnStatus.Unknown, DiagnosticCode: "antigravity.no-result" },
            "an Unknown outcome is kept even when cancellation fired meanwhile (Amendment 3)");
    }

    // ---- Three peers: Antigravity with synthetic Claude and Codex, sharing one room's context ----
    // v1 rooms admit exactly two participants; the engine's 3+ participant path waits for C26/C13. This drives
    // the adapters directly over a shared, growing context to show peer context and independent roles.
    var peers = new FixtureLauncher(prompt, root, "success");
    var antigravity = new AntigravityAdapter(agent, Approved, peers, clock);
    var claude = NativeAdapter.CreateSynthetic(Guid.NewGuid(), Guid.NewGuid());
    var codex = NativeAdapter.CreateSynthetic(Guid.NewGuid(), Guid.NewGuid());
    var members = new (IProviderAdapter Adapter, AgentRegistration Who, string Role)[] {
        (claude, claude.DiscoverAsync(default).GetAwaiter().GetResult(), "architect"),
        (codex, codex.DiscoverAsync(default).GetAwaiter().GetResult(), "implementer"),
        (antigravity, agent, "reviewer") };
    var context = new List<Message> { Said(owner, SenderKind.Operator, 1, "Non-sensitive brief: choose a cache eviction policy.") };
    foreach (var (round, purpose) in new[] { (1, TurnPurpose.InitialAssessment), (2, TurnPurpose.PeerReply) })
        foreach (var (peer, who, role) in members)
        {
            var result = Invoke(peer, Turn(who, role, purpose, round, [.. context]));
            Check(result.Status == TurnStatus.Success, $"round {round}: {role} answered");
            context.Add(Said(who.AgentId, SenderKind.Agent, context.Count + 1, result.Answer!));
        }
    Check(peers.Lines.Count == 2 && peers.Lines[1].Contains("Synthetic initial assessment.") && peers.Lines[1].Contains("Synthetic peer reply.") &&
          peers.Lines[1].Contains(Scenarios.Answer) && peers.Lines[1].Contains("reviewer"),
        "Antigravity's second-round prompt carries both peers' answers, its own first answer and its room role");
    Check(context.Count == 7 && context.Skip(1).Select(m => m.SenderId).Distinct().Count() == 3, "three distinct participants contributed to one shared context");

    Enrollment.Run(root, Check);
    Acceptance.Run(root, Check);
    Console.WriteLine($"{passes} checks passed");
}
finally
{
    try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
}

namespace GoogleProviderChecks
{
    internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        DateTimeOffset now = start;
        readonly List<(DateTimeOffset Due, Action Fire)> timers = [];
        public override DateTimeOffset GetUtcNow() { lock (timers) return now; }
        public void Advance(TimeSpan by)
        {
            List<Action> due;
            lock (timers) { now += by; due = timers.Where(t => t.Due <= now).Select(t => t.Fire).ToList(); timers.RemoveAll(t => t.Due <= now); }
            foreach (var fire in due) fire();
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (timers) timers.Add((now + dueTime, () => callback(state)));
            return new NoTimer();
        }
        sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    // Stands in for the C27 seat launcher: renders the prompt with the shared renderer, records the stdin line the CLI
    // would receive, and feeds a scenario's output through the real transcript.
    internal sealed class FixtureLauncher(RoomPrompt prompt, string root, string scenario) : ITurnLauncher
    {
        public List<string> Lines { get; } = [];
        public async Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation)
        {
            // What the CLI would read: the content of the single stdin event, decoded as the CLI decodes it.
            using (var line = JsonDocument.Parse(AntigravityInvocation.StdinLine(prompt.Render(request))))
                Lines.Add(line.RootElement.GetProperty("message").GetProperty("content").GetString()!);
            string cwd = Directory.CreateDirectory(Path.Combine(root, "launch-" + request.TurnId.ToString("N"))).FullName;
            var run = Scenarios.For(scenario, cwd);
            return await AntigravityTranscript.CaptureAsync(new MemoryStream(run.Stdout), new MemoryStream(Encoding.UTF8.GetBytes(run.Stderr)),
                Task.FromResult<int?>(run.Exit), cwd, cancellation);
        }
    }

    // Stops the first turn once the capture has read all there is and waits, and then ends the process. A second launch would succeed.
    internal sealed class StoppingLauncher(string root, string scenario, string stderr, bool open, Action stop) : ITurnLauncher
    {
        public int Calls;
        public bool Waited;
        public async Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation)
        {
            if (++Calls > 1) return new(TurnStatus.Success, Scenarios.Answer, null, null, []);
            string cwd = Directory.CreateDirectory(Path.Combine(root, "launch-" + request.TurnId.ToString("N"))).FullName;
            byte[] output = Scenarios.For(scenario, cwd).Stdout, error = Encoding.UTF8.GetBytes(stderr);
            var exit = new TaskCompletionSource<int?>();
            LingeringStream lingering = new(output), errors = new(error);
            var capture = AntigravityTranscript.CaptureAsync(open ? lingering : new MemoryStream(output), open ? errors : new MemoryStream(error), exit.Task, cwd, cancellation);
            Waited = !capture.IsCompleted;
            stop();
            lingering.End(); errors.End(); exit.SetResult(null);
            return await capture;
        }
    }

    internal sealed class TestHold : IAntigravityUsageHold
    {
        public bool Held, FailRead, FailBegin, FailEnd, LoseAdmitAckOnce, FailQuotaEnd;
        public readonly Dictionary<Guid, Guid> Pending = [];
        // Runs inside the admission transaction, before its decision: models another turn's result committing meanwhile.
        public Action? BeforeAdmit;
        public AntigravityUsageHoldState Read() => FailRead ? throw new IOException("store unreadable") : new(Held, [.. Pending.Select(p => new AntigravityPendingLaunch(p.Key, p.Value))]);
        public AntigravityUsageAdmission TryBegin(Guid owner, Guid launch)
        {
            BeforeAdmit?.Invoke();
            if (FailBegin) throw new IOException("store unwritable");
            if (Held) return AntigravityUsageAdmission.Held;
            if (Pending.Values.Any(o => o != owner)) return AntigravityUsageAdmission.ForeignLaunch;
            Pending[launch] = owner;
            // Committed, but the acknowledgement is lost on its way back to the adapter.
            if (LoseAdmitAckOnce) { LoseAdmitAckOnce = false; throw new IOException("commit acknowledgement lost"); }
            return AntigravityUsageAdmission.Admitted;
        }
        public void End(Guid launch, bool usageLimited) { if (FailEnd || FailQuotaEnd && usageLimited) throw new IOException("store unwritable"); Pending.Remove(launch); Held |= usageLimited; }
        // The host's recovery after operator review: clears the hold and every unended launch.
        public void Recover() { Held = false; Pending.Clear(); FailEnd = false; }
    }


    internal static class LatchAudit
    {
        // Audit: the latch field is touched by exactly two members, the UsageHeld getter (the one reader) and Latch (the one
        // writer), and both take admitGate; every other path (failed admission, failed End) goes through Latch. Scans the
        // IL of the adapter and its compiler-generated types (the async state machine) for ldfld/ldflda/stfld of the field.
        internal static string[] LatchTouchers(Type adapter, bool writesOnly)
        {
            var field = adapter.GetField("latched", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var token = BitConverter.GetBytes(field.MetadataToken);
            var types = adapter.Assembly.GetTypes().Where(t => t == adapter || t.DeclaringType == adapter);
            const System.Reflection.BindingFlags All = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;
            var found = new List<string>();
            foreach (var method in types.SelectMany(t => t.GetMethods(All).Cast<System.Reflection.MethodBase>().Concat(t.GetConstructors(All))))
            {
                var il = method.GetMethodBody()?.GetILAsByteArray();
                if (il is null) continue;
                for (int i = 0; i + 4 < il.Length; i++)
                    if ((writesOnly ? il[i] is 0x7C or 0x7D : il[i] is 0x7B or 0x7C or 0x7D) && il.AsSpan(i + 1, 4).SequenceEqual(token))
                    { found.Add(method.DeclaringType!.Name + "." + method.Name); break; }
            }
            return [.. found.Distinct().Order(StringComparer.Ordinal)];
        }
    }

    // First launch waits for ReleaseFirst and then stops UsageLimited; later launches succeed at once.
    internal sealed class GatedLauncher : ITurnLauncher
    {
        public int Calls;
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation)
        {
            if (Interlocked.Increment(ref Calls) == 1)
            {
                FirstStarted.TrySetResult();
                await ReleaseFirst.Task;
                return new TurnResult(TurnStatus.UsageLimited, null, null, "antigravity.limit", []);
            }
            return new TurnResult(TurnStatus.Success, "fixture answer", null, null, []);
        }
    }

    // Ends as told, or throws when there is no ending.
    internal sealed class EndingLauncher(TurnResult? ending) : ITurnLauncher
    {
        public TurnResult? Ending => ending;
        public Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation) =>
            ending is null ? throw new IOException("the launcher failed") : Task.FromResult(ending);
    }

    internal sealed class HangingLauncher : ITurnLauncher
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TurnResult? OnCancel { get; init; }
        public async Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancellation); }
            catch (OperationCanceledException) when (OnCancel != null) { return OnCancel; }
            throw new InvalidOperationException("unreachable");
        }
    }

    // Gives its bytes, at most so many in one read, and then stays open until it is ended, as the output of a CLI that has not exited.
    internal sealed class LingeringStream(byte[] bytes, int most = int.MaxValue) : MemoryStream(bytes)
    {
        readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void End() => ended.TrySetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == Length) await ended.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer[..Math.Min(most, buffer.Length)], cancellationToken);
        }
    }
}
