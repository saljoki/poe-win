using System.Text;
using System.Text.Json;
using Poe.Providers.Google;

namespace GoogleProviderChecks;

// One synthetic CLI run: stdout bytes, stderr text and exit code. Built from the working directory the session must
// report. Both the overnight adapter (through the stub process) and the Rooms transcript read exactly these bytes.
internal sealed record Run(byte[] Stdout, string Stderr, int Exit);

internal static class Scenarios
{
    // Names that cannot be confused with real prompts; the stub reads the name from the prompt.
    internal static readonly string[] Names = [
        "success", "success-usage-separate", "success-usage-inconsistent", "success-bom", "success-checkpoint",
        "tool-step", "tool-name-field", "tool-info-field", "subagent-field",
        "wrong-model", "wrong-cwd", "request-review-permissions", "always-proceed-permissions",
        "quota-before-init", "signin-before-init", "signin-stderr-only", "quota-after-init", "structured-quota-after-init",
        "malformed-before-init-quota-stderr", "malformed-before-init", "malformed-after-init",
        "bad-utf8-before-init", "bad-utf8-after-init", "data-after-result", "duplicate-key", "unknown-event-after-init",
        "no-output", "init-only", "init-then-crash", "error-after-init", "success-then-exit-1", "empty-response",
        "success-before-init", "signin-result-before-init-then-more", "credential-in-error",
        "init-tools-advertised", "init-tools-missing", "init-tools-not-array", "init-then-eof-quota-stderr",
        "usage-google-example", "usage-invalid-thinking", "usage-negative-cache", "credential-error-before-init-then-more",
        "usage-thinking-exceeds-output", "usage-one-reading-fits", "error-usage-no-detail", "error-usage-with-detail",
        "usage-cache-exceeds-input", "usage-cache-reading-fits",
        "quota-after-init-then-more", "quota-after-init-then-blank", "quota-after-init-then-cut-off", "signin-after-init-then-more", "error-after-init-then-more",
        "cut-off-after-init", "cut-off-in-a-character", "cut-off-before-init", "cut-off-before-init-quota-stderr", "success-without-newline", "success-then-cut-off",
    ];

    // Both callers now use AntigravityStream, so the stricter rules (an empty init tool list; a started session with
    // no result is never a provider stop) hold for overnight too and those scenarios run through parity. Only the
    // contract's 16 KiB answer limit is Rooms-specific.
    internal static readonly string[] RoomsOnly = ["answer-over-contract-limit"];

    static byte[] Lines(params object[] events) =>
        Encoding.UTF8.GetBytes(string.Concat(events.Select(e => (e is string s ? s : JsonSerializer.Serialize(e)) + "\n")));

    static object Init(string cwd, string model = AntigravityInvocation.Model, string mode = "strict", object? tools = null) =>
        new { @event = "init", conversation_id = "conv-fixture-1", init = new { cwd, tools = tools ?? Array.Empty<string>(), permission_mode = mode, model } };
    static object Step(string type, string? text = null) =>
        new { @event = "step_update", step_update = new { conversation_id = "conv-fixture-1", step_index = 1, state = "DONE", step_type = type, text_delta = text ?? "" } };
    static object Success(string response, object? usage = null) =>
        new { @event = "result", result = new { conversation_id = "conv-fixture-1", status = "SUCCESS", response, duration_seconds = 1.5, num_turns = 1,
            usage = usage ?? new { input_tokens = 100, output_tokens = 20, thinking_tokens = 5, cache_read_tokens = 40, total_tokens = 125 } } };
    static object Error(object error) => new { @event = "result", result = new { status = "ERROR", error } };

    static readonly byte[] CutOff = "{\"event\":\"in"u8.ToArray();
    internal const string Answer = "Antigravity's synthetic room answer.";

    internal static Run For(string name, string cwd) => name switch {
        "success" => new(Lines(Init(cwd), Step("user_input"), Step("agent_response", "Antigravity's"), Success(Answer)), "", 0),
        "success-usage-separate" => new(Lines(Init(cwd), Success(Answer, new { input_tokens = 100, output_tokens = 20, thinking_tokens = 5, cache_read_tokens = 40, total_tokens = 165 })), "", 0),
        "success-usage-inconsistent" => new(Lines(Init(cwd), Success(Answer, new { input_tokens = 100, output_tokens = 20, total_tokens = 999 })), "", 0),
        "success-bom" => new([0xEF, 0xBB, 0xBF, .. Lines(Init(cwd), Success(Answer))], "", 0),
        "success-checkpoint" => new(Lines(Init(cwd), Step("checkpoint"), Success(Answer)), "", 0),
        "tool-step" => new(Lines(Init(cwd), Step("tool"), Success(Answer)), "", 0),
        "tool-name-field" => new(Lines(Init(cwd), new { @event = "step_update", step_update = new { step_type = "agent_response", tool_name = "run_command" } }, Success(Answer)), "", 0),
        "tool-info-field" => new(Lines(Init(cwd), new { @event = "step_update", step_update = new { step_type = "agent_response", tool_info = new { name = "read_file" } } }), "", 0),
        "subagent-field" => new(Lines(Init(cwd), new { @event = "step_update", step_update = new { step_type = "agent_response", subagent_info = new { subagents = Array.Empty<object>() } } }), "", 0),
        "wrong-model" => new(Lines(Init(cwd, model: "gemini-4-hydrogen"), Success(Answer)), "", 0),
        "wrong-cwd" => new(Lines(Init(cwd + "-elsewhere"), Success(Answer)), "", 0),
        "request-review-permissions" => new(Lines(Init(cwd, mode: "request-review"), Success(Answer)), "", 0),
        "always-proceed-permissions" => new(Lines(Init(cwd, mode: "always-proceed"), Success(Answer)), "", 0),
        "quota-before-init" => new(Lines(Error("RESOURCE_EXHAUSTED: quota")), "", 1),
        "signin-before-init" => new(Lines(Error("UNAUTHENTICATED")), "", 1),
        "signin-stderr-only" => new([], "Error: authentication required. Please sign in.", 1),
        "quota-after-init" => new(Lines(Init(cwd), Error("RESOURCE_EXHAUSTED")), "", 1),
        "structured-quota-after-init" => new(Lines(Init(cwd), Error(new { code = 429, status = "RESOURCE_EXHAUSTED" })), "", 1),
        "malformed-before-init-quota-stderr" => new(Lines("{not json"), "Error: RESOURCE_EXHAUSTED", 1),
        "malformed-before-init" => new(Lines("{not json"), "", 1),
        "malformed-after-init" => new(Lines(Init(cwd), "{not json"), "", 1),
        "bad-utf8-before-init" => new([0xC3, 0x28, (byte)'\n'], "", 1),
        "bad-utf8-after-init" => new([.. Lines(Init(cwd)), 0xC3, 0x28, (byte)'\n'], "", 1),
        "data-after-result" => new(Lines(Init(cwd), Success(Answer), Step("agent_response")), "", 0),
        "duplicate-key" => new(Lines("{\"event\":\"step_update\",\"event\":\"result\",\"result\":{\"status\":\"SUCCESS\",\"response\":\"wrong\"}}"), "", 0),
        "unknown-event-after-init" => new(Lines(Init(cwd), new { @event = "telemetry", telemetry = new { } }), "", 0),
        "no-output" => new([], "", 1),
        "init-only" => new(Lines(Init(cwd)), "", 0),
        "init-then-crash" => new(Lines(Init(cwd), Step("agent_response", "partial")), "", 3),
        "error-after-init" => new(Lines(Init(cwd), Error("failed")), "", 1),
        "success-then-exit-1" => new(Lines(Init(cwd), Success(Answer)), "", 1),
        "empty-response" => new(Lines(Init(cwd), Success(" ")), "", 0),
        "success-before-init" => new(Lines(Success(Answer)), "", 0),
        "signin-result-before-init-then-more" => new(Lines(Error("UNAUTHENTICATED"), Init(cwd)), "", 1),
        "credential-in-error" => new(Lines(Init(cwd), Error("UNAUTHENTICATED token ya29.FIXTURE-SECRET-TOKEN AIza" + new string('k', 35))), "ya29.FIXTURE-SECRET-STDERR", 1),
        "init-tools-advertised" => new(Lines(Init(cwd, tools: new[] { "ask_permission", "run_command", "write_to_file" }), Success(Answer)), "", 0),
        "init-tools-missing" => new(Lines(new { @event = "init", init = new { cwd, permission_mode = "strict", model = AntigravityInvocation.Model } }, Success(Answer)), "", 0),
        "init-tools-not-array" => new(Lines(Init(cwd, tools: "none"), Success(Answer)), "", 0),
        "init-then-eof-quota-stderr" => new(Lines(Init(cwd)), "Error: RESOURCE_EXHAUSTED while streaming", 1),
        // Google's own streaming example: thinking already inside output and cache reads already inside input.
        "usage-google-example" => new(Lines(Init(cwd), Success(Answer, new { input_tokens = 10418, output_tokens = 589, thinking_tokens = 551, cache_read_tokens = 8113, total_tokens = 11007 })), "", 0),
        "usage-invalid-thinking" => new(Lines(Init(cwd), Success(Answer, new { input_tokens = 100, output_tokens = 20, thinking_tokens = "5", total_tokens = 120 })), "", 0),
        "usage-negative-cache" => new(Lines(Init(cwd), Success(Answer, new { input_tokens = 100, output_tokens = 20, cache_read_tokens = -40, total_tokens = 120 })), "", 0),
        "credential-error-before-init-then-more" => new(Lines(Error("UNAUTHENTICATED ya29.FIXTURE-SECRET-TOKEN"), Init(cwd)), "", 1),
        // A part cannot exceed the count it would be included in (Codex's re-review of 2d1c161).
        "usage-thinking-exceeds-output" => new(Lines(Init(cwd), Success(Answer, new { input_tokens = 0, output_tokens = 0, thinking_tokens = 99, total_tokens = 0 })), "", 0),
        "usage-one-reading-fits" => new(Lines(Init(cwd), Success(Answer, new { input_tokens = 10, output_tokens = 2, thinking_tokens = 5, cache_read_tokens = 5, total_tokens = 17 })), "", 0),
        "usage-cache-exceeds-input" => new(Lines(Init(cwd), Success(Answer, new { input_tokens = 0, output_tokens = 10, cache_read_tokens = 50, total_tokens = 10 })), "", 0),
        "usage-cache-reading-fits" => new(Lines(Init(cwd), Success(Answer, new { input_tokens = 3, output_tokens = 5, thinking_tokens = 4, cache_read_tokens = 4, total_tokens = 12 })), "", 0),
        // A failed terminal result reports its usage with or without an error detail.
        "error-usage-no-detail" => new(Lines(Init(cwd), new { @event = "result", result = new { status = "ERROR", usage = new { input_tokens = 10, output_tokens = 2, total_tokens = 12 } } }), "", 1),
        "error-usage-with-detail" => new(Lines(Init(cwd), new { @event = "result", result = new { status = "ERROR", error = "fixture", usage = new { input_tokens = 10, output_tokens = 2, total_tokens = 12 } } }), "", 1),
        // The error a result reported decides, whatever follows it. Without one, output after the result fails the turn.
        "quota-after-init-then-more" => new(Lines(Init(cwd), Error("RESOURCE_EXHAUSTED"), Step("agent_response")), "", 1),
        "quota-after-init-then-blank" => new(Lines(Init(cwd), Error("RESOURCE_EXHAUSTED"), ""), "", 1),
        "quota-after-init-then-cut-off" => new([.. Lines(Init(cwd), Error("RESOURCE_EXHAUSTED")), .. CutOff], "", 1),
        "signin-after-init-then-more" => new(Lines(Init(cwd), Error("UNAUTHENTICATED"), Step("agent_response")), "", 1),
        "error-after-init-then-more" => new(Lines(Init(cwd), Error("failed"), Step("agent_response")), "", 1),
        // The CLI ended in the middle of a line. That line says nothing. One that lacks only its newline counts.
        "cut-off-after-init" => new([.. Lines(Init(cwd)), .. CutOff], "Error: RESOURCE_EXHAUSTED", 1),
        "cut-off-in-a-character" => new([.. Lines(Init(cwd)), .. "{\"event\":\""u8, 0xC3], "", 1),
        "cut-off-before-init" => new(CutOff, "", 1),
        "cut-off-before-init-quota-stderr" => new(CutOff, "Error: RESOURCE_EXHAUSTED", 1),
        "success-without-newline" => new(Lines(Init(cwd), Success(Answer))[..^1], "", 0),
        "success-then-cut-off" => new([.. Lines(Init(cwd), Success(Answer)), .. CutOff], "", 0),
        "answer-over-contract-limit" => new(Lines(Init(cwd), Success(new string('a', 17_000))), "", 0),
        _ => throw new ArgumentException("Unknown scenario " + name)
    };

    // The stub CLI. The overnight adapter starts it with its fixed vector and writes the scenario name as the prompt.
    // A vector other than the Rooms adapter's is reported as exit 97, so the parity checks also compare the vectors.
    internal static bool Stub(string[] args)
    {
        if (!args.Contains("--input-format")) return false;
        if (!args.SequenceEqual(AntigravityInvocation.Arguments())) { Console.Error.WriteLine("vector mismatch"); Environment.Exit(97); }
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        string? line = input.ReadLine();
        using var frame = JsonDocument.Parse(line ?? "{}");
        string name = frame.RootElement.GetProperty("message").GetProperty("content").GetString()!;
        var run = For(name, Environment.CurrentDirectory);
        using (var stdout = Console.OpenStandardOutput()) stdout.Write(run.Stdout);
        if (run.Stderr.Length > 0) Console.Error.Write(run.Stderr);
        Environment.Exit(run.Exit);
        return true;
    }

    internal static string StubExecutable(string directory)
    {
        if (OperatingSystem.IsWindows()) return Environment.ProcessPath!;
        var framework = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
        string dotnet = Path.Combine(framework.Parent!.Parent!.Parent!.FullName, "dotnet");
        string executable = Path.Combine(directory, "agy-stub");
        static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";
        File.WriteAllText(executable, "#!/bin/sh\nexec " + Quote(dotnet) + " " + Quote(Path.Combine(AppContext.BaseDirectory, "Poe.Providers.Google.Tests.dll")) + " \"$@\"\n");
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return executable;
    }
}
