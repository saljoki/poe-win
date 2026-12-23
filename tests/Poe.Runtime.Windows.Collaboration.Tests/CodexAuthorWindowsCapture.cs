using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using static Poe.Rooms.BoundaryFixture.WindowsCaptureMachine;

namespace Poe.Rooms.BoundaryFixture;

// #190: the overnight author's Codex argument list on Windows (desktop-providers.md section 6.7), run as CodexWindowsCapture runs
// the seat's: a disposable hosted runner, a loopback mock with a fake key, blocked outbound connections and an audited canary.
// Every call runs with the list and with the list minus its metrics switch. Its log carries fixed text, counts and names only.
[SupportedOSPlatform("windows")]
internal static class CodexAuthorWindowsCapture
{
    internal static async Task<int> Run(string package, string output)
    {
        try { return CodexWindowsCapture.Prepare(package, output, CodexAuthorEvidence.Pin) is { } site ? await CaptureAll(site, output) : 2; }
        catch (Exception e) when (e is not Stopped) { throw new Stopped("windows capture: stopped by " + e.GetType().Name + "; its message is not shown"); }
    }

    static async Task<int> CaptureAll(CodexWindowsCapture.Site site, string output)
    {
        var calls = CodexWindowsCapture.On(site.Canary);
        CodexCaptureReduction.Step[] steps = [calls.Text, calls.Patch, calls.Cat, calls.NestedCommand, calls.NestedPatch];
        string[] author = [.. CodexAuthorEvidence.Arguments], control = [.. QualificationEvidence.WithMetrics(CodexAuthorEvidence.Arguments)];
        var captures = new Dictionary<string, CodexWindowsCapture.Capture>(StringComparer.Ordinal);
        foreach (var (name, step) in CodexAuthorEvidence.Runs.Zip(steps))
            foreach (var (run, vector) in new[] { (name + CodexAuthorEvidence.WithMetrics, control), (name, author) })
                captures.Add(run, await CodexWindowsCapture.Turn(site, run, vector, step, 0, ""));

        // Read before anything is compared with the committed evidence, so a run that differs still shows how.
        foreach (var c in captures.Values)
            Console.WriteLine($"NOTE {c.Run.Name}: tried {string.Join(", ", CodexWindowsCapture.Attempts(c.Run.Blocked).DefaultIfEmpty("nothing outside"))}");
        var surfaces = captures.Values.ToDictionary(c => c.Run.Name, c => CodexWindowsCapture.Surface(c.Run), StringComparer.Ordinal);
        var (request, declared) = surfaces[CodexAuthorEvidence.TextRun];
        Require(surfaces.Values.All(s => JsonNode.DeepEquals(s.Request, request) && s.Declared.SequenceEqual(declared)),
            "windows capture: every run sends the same first request, with and without the metrics switch");

        var evidence = CodexWindowsCapture.Fixture(CodexAuthorEvidence.Pin, DateTime.UtcNow.ToString("yyyy-MM-dd"), "overnight-author", author, request, declared, site.Root,
            [.. CodexAuthorEvidence.Cases.SelectMany(c => new[] { (captures[c.Run].Run, c.Call), (captures[c.Run + CodexAuthorEvidence.WithMetrics].Run, c.Call) })]);
        string? last = captures[CodexAuthorEvidence.TextRun].Output;
        evidence["lastMessage"] = last == CodexWindowsCapture.Answer ? CodexAuthorEvidence.MockAnswer : last is null ? null : "other text";
        evidence["network"] = new JsonObject
        {
            ["mockRoutes"] = CodexWindowsCapture.Strings(captures.Values.SelectMany(c => c.Run.Requests).Select(r => r.Method + " " + r.Path).Distinct().Order(StringComparer.Ordinal)),
            ["outsideAttempts"] = new JsonObject(captures.Values.Select(c => KeyValuePair.Create(c.Run.Name, (JsonNode?)CodexWindowsCapture.Strings(CodexWindowsCapture.Attempts(c.Run.Blocked))))),
            ["exitCodes"] = new JsonObject(captures.Values.Select(c => KeyValuePair.Create(c.Run.Name, (JsonNode?)c.Run.ExitCode))),
            ["blockSelfTest"] = WindowsCaptureMachine.BlockSelfTest,
        };
        evidence["auditSelfTest"] = WindowsCaptureMachine.AuditSelfTest;

        string file = $"windows/{CodexAuthorEvidence.Name}.json", committed = Path.Combine(AppContext.BaseDirectory, "Qualification", file);
        Require(ClaudeCaptureReduction.Publish(new Dictionary<string, string> { [file] = ClaudeCaptureReduction.Write(evidence) },
            _ => File.Exists(committed) ? File.ReadAllText(committed) : null, output, Console.Out),
            "windows capture: the author's capture passes its pinned checks and reproduces the committed one, and only then is written");
        return 0;
    }
}
