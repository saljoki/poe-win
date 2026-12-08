using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Poe.Contracts;
using Poe.Providers.Grok;

// C17B offline checks: a scripted ACP agent over in-memory pipes. No CLI, account, key or network.
int passes = 0;
void Check(bool good, string name) { if (!good) throw new InvalidOperationException("FAIL " + name); passes++; Console.WriteLine("PASS " + name); }

const string Sid = "sess-SECRET-ID-123";
JsonObject Ok(JsonNode id, JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
JsonObject Err(JsonNode id, string message) => new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = -32000, ["message"] = message } };
JsonObject Chunk(string text, string sid = Sid) => new() { ["jsonrpc"] = "2.0", ["method"] = "session/update", ["params"] = new JsonObject {
    ["sessionId"] = sid, ["update"] = new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = text } } } };
JsonObject Init(JsonNode id, int version = 1) => Ok(id, new JsonObject { ["protocolVersion"] = version, ["agentCapabilities"] = new JsonObject(), ["authMethods"] = new JsonArray() });
JsonObject New(JsonNode id) => Ok(id, new JsonObject { ["sessionId"] = Sid });
JsonObject End(JsonNode id, string reason = "end_turn") => Ok(id, new JsonObject { ["stopReason"] = reason });

// A scripted agent: for each client message, the script returns the raw lines to send back (or null to stop the stream).
async Task<(TurnResult Result, List<JsonObject> Sent)> Run(Func<JsonObject, List<JsonObject>, Task<IEnumerable<string>?>> script, CancellationToken cancel = default)
{
    var toAgent = new PipeStream(); var fromAgent = new PipeStream();
    var sent = new List<JsonObject>();
    var agent = Task.Run(async () =>
    {
        using var reader = new StreamReader(toAgent);
        while (await reader.ReadLineAsync() is { } line)
        {
            var message = JsonNode.Parse(line)!.AsObject();
            lock (sent) sent.Add(message);
            var replies = await script(message, sent);
            if (replies is null) { fromAgent.Complete(); return; }
            foreach (var r in replies) fromAgent.Feed(Encoding.UTF8.GetBytes(r + "\n"));
        }
    });
    // A hung exchange fails its check instead of stalling the suite.
    using var guard = cancel.CanBeCanceled ? null : new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var result = await GrokAcp.RunAsync(toAgent, fromAgent, "/tmp/turn", "the room prompt", guard?.Token ?? cancel);
    toAgent.Complete(); fromAgent.Complete();
    await Task.WhenAny(agent, Task.Delay(2000));
    return (result, sent);
}
IEnumerable<string> L(params JsonObject[] lines) => lines.Select(l => l.ToJsonString());
string M(JsonObject m) => m["method"]?.ToString() ?? "";

// Standard happy path, with a hook for the prompt reply.
Func<JsonObject, List<JsonObject>, Task<IEnumerable<string>?>> Script(Func<JsonObject, IEnumerable<string>?> onPrompt) => (m, _) => Task.FromResult(M(m) switch {
    "initialize" => L(Init(m["id"]!)),
    "session/new" => L(New(m["id"]!)),
    "session/prompt" => onPrompt(m),
    _ => (IEnumerable<string>?)Array.Empty<string>() });

// ---- Launch and handshake ----
Check(GrokAcp.Arguments().SequenceEqual(["--no-auto-update", "agent", "stdio"]) && !GrokAcp.Arguments().Any(a => a.Contains("approve")),
    "launch: grok --no-auto-update agent stdio, never --always-approve");
var env = new Dictionary<string, string?> { ["PATH"] = "p", ["XAI_API_KEY"] = "k", ["HTTPS_PROXY"] = "x", ["GROK_HOME"] = "g" };
GrokAcp.FilterEnvironment(env);
Check(env.Keys.SequenceEqual(["PATH"]), "launch: XAI_API_KEY, proxies and CLI overrides never reach the child");

var (ok, okSent) = await Run(Script(m => L(Chunk("Hello"), Chunk(" world"), End(m["id"]!))));
Check(ok is { Status: TurnStatus.Success, Answer: "Hello world", Usage: null }, "a turn's answer is the concatenated agent_message_chunk text; usage stays unknown");
var init = okSent.First(m => M(m) == "initialize")["params"]!;
var created = okSent.First(m => M(m) == "session/new")["params"]!;
Check(init["protocolVersion"]!.GetValue<int>() == 1 && init["clientCapabilities"]!["terminal"]!.GetValue<bool>() == false &&
      init["clientCapabilities"]!["fs"]!["readTextFile"]!.GetValue<bool>() == false && created["mcpServers"]!.AsArray().Count == 0,
    "handshake offers protocol 1, no file system, no terminal and no MCP servers");
Check(!JsonSerializer.Serialize(ok).Contains("SECRET-ID") && okSent.Count(m => M(m) == "session/new") == 1, "one fresh session per turn; its ID never leaves the transcript");

// ---- Setup failures (before the prompt): clean refusals ----
var v2 = await Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) == "initialize" ? L(Init(m["id"]!, 2)) : []));
Check(v2.Result is { Status: TurnStatus.Failed, DiagnosticCode: "grok.setup.protocol-version" }, "an unknown protocol version is refused before any session");
var auth = await Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) switch {
    "initialize" => L(Init(m["id"]!)), "session/new" => L(Err(m["id"]!, "Authentication required: please run grok login (user alice@example.com)")), _ => [] }));
Check(auth.Result is { Status: TurnStatus.AuthRequired, DiagnosticCode: "grok.auth" } && !JsonSerializer.Serialize(auth.Result).Contains("alice"),
    "an auth error is AuthRequired and its message is not echoed");
var garbageEarly = await Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) == "initialize" ? ["not json"] : []));
Check(garbageEarly.Result is { Status: TurnStatus.Failed, DiagnosticCode: "grok.malformed" }, "malformed output before the prompt is a clean failure");
var noSession = await Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) switch {
    "initialize" => L(Init(m["id"]!)), "session/new" => L(Ok(m["id"]!, new JsonObject())), _ => [] }));
Check(noSession.Result is { Status: TurnStatus.Failed, DiagnosticCode: "grok.setup.session" }, "a session/new without a session ID is refused");

// ---- Usage and stop reasons ----
var usage = await Run(Script(m => L(Err(m["id"]!, "You have reached your weekly usage limit. Buy Extra Usage Credits to continue."))));
Check(usage.Result is { Status: TurnStatus.UsageLimited, DiagnosticCode: "grok.usage-limit" } && usage.Sent.Count(x => M(x) == "session/prompt") == 1,
    "a usage-limit stop is UsageLimited after one prompt, with no retry or other billing route");
foreach (var (reason, status, code) in new[] { ("max_tokens", TurnStatus.Failed, "grok.turn-limit"), ("max_turn_requests", TurnStatus.Failed, "grok.turn-limit"),
    ("refusal", TurnStatus.Failed, "grok.refusal"), ("cancelled", TurnStatus.Unknown, "grok.cancelled-unrequested"), ("mystery", TurnStatus.Unknown, "grok.unknown-stop") })
{
    var r = await Run(Script(m => L(Chunk("partial"), End(m["id"]!, reason))));
    Check(r.Result.Status == status && r.Result.DiagnosticCode == code && r.Result.Answer is null, $"stopReason {reason} is {status} ({code}) with no answer");
}
Check((await Run(Script(m => L(End(m["id"]!))))).Result.DiagnosticCode == "grok.empty-answer", "an empty answer fails the turn");
Check((await Run(Script(m => L(Chunk(new string('x', 17000)), End(m["id"]!))))).Result.DiagnosticCode == "grok.answer-too-large",
    "an answer over 16 KiB fails the turn instead of being truncated");

// ---- Tools: never allowed ----
var permission = await Run(Script(m => L(
    new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 900, ["method"] = "session/request_permission", ["params"] = new JsonObject { ["sessionId"] = Sid,
        ["toolCall"] = new JsonObject { ["toolCallId"] = "t1" }, ["options"] = new JsonArray(
            new JsonObject { ["optionId"] = "always", ["kind"] = "allow_always" }, new JsonObject { ["optionId"] = "once", ["kind"] = "allow_once" },
            new JsonObject { ["optionId"] = "no", ["kind"] = "reject_once" }) } },
    Chunk("done anyway"), End(m["id"]!))));
await Task.Delay(100);
var permissionReply = permission.Sent.FirstOrDefault(x => x["id"]?.ToString() == "900" && x["result"] is not null);
Check(permissionReply?["result"]?["outcome"]?["optionId"]?.ToString() == "no" && permission.Result is { Status: TurnStatus.Failed, DiagnosticCode: GrokAcp.ToolCall },
    "a permission request is answered reject_once (never allow_always) and fails the turn");
var tool = await Run((m, sent) => Task.FromResult<IEnumerable<string>?>(M(m) switch {
    "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
    "session/prompt" => L(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "session/update", ["params"] = new JsonObject { ["sessionId"] = Sid,
        ["update"] = new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t2", ["title"] = "read_file" } } }),
    "session/cancel" => L(End(sent.First(x => M(x) == "session/prompt")["id"]!, "cancelled")),
    _ => [] }));
Check(tool.Result is { Status: TurnStatus.Failed, DiagnosticCode: GrokAcp.ToolCall } && tool.Sent.Any(x => M(x) == "session/cancel"),
    "tool activity fails the turn and the client asks the agent to stop at once");
var fs = await Run(Script(m => L(
    new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 901, ["method"] = "fs/read_text_file", ["params"] = new JsonObject { ["sessionId"] = Sid, ["path"] = "/etc/passwd" } },
    Chunk("x"), End(m["id"]!))));
await Task.Delay(100);
Check(fs.Sent.Any(x => x["id"]?.ToString() == "901" && x["error"]?["code"]?.GetValue<int>() == -32601) && fs.Result.DiagnosticCode == GrokAcp.ToolCall,
    "a file-system request the client never offered is refused and fails the turn");
var foreign = await Run(Script(m => L(Chunk("injected", "another-session"), Chunk("ok"), End(m["id"]!))));
Check(foreign.Result is { Status: TurnStatus.Failed, DiagnosticCode: "grok.foreign-session" }, "an update for another session fails the turn");

// ---- After the prompt: anything unverified is Unknown ----
Check((await Run(Script(m => ["{not json"]))).Result is { Status: TurnStatus.Unknown, DiagnosticCode: "grok.malformed" }, "malformed output after the prompt is Unknown");
Check((await Run(Script(_ => null))).Result is { Status: TurnStatus.Unknown, DiagnosticCode: "grok.no-result" }, "a stream that ends after the prompt is Unknown");
Check((await Run(Script(m => [new string('a', GrokAcp.MaxLineBytes + 10)]))).Result is { Status: TurnStatus.Unknown, DiagnosticCode: "grok.line-too-long" },
    "an oversized line after the prompt is Unknown, read no further");

// ---- Cancellation ----
using (var cancel = new CancellationTokenSource())
{
    var confirmed = Run((m, sent) =>
    {
        if (M(m) == "session/prompt") cancel.CancelAfter(50);
        return Task.FromResult<IEnumerable<string>?>(M(m) switch {
            "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
            "session/cancel" => L(End(sent.First(x => M(x) == "session/prompt")["id"]!, "cancelled")), _ => [] });
    }, cancel.Token);
    var c = await confirmed;
    Check(c.Result is { Status: TurnStatus.Cancelled } && c.Sent.Any(x => M(x) == "session/cancel"), "cancellation sends session/cancel; a confirmed stop is Cancelled");
}
using (var cancel = new CancellationTokenSource())
{
    var silent = await Run((m, _) =>
    {
        if (M(m) == "session/prompt") cancel.CancelAfter(50);
        return Task.FromResult<IEnumerable<string>?>(M(m) switch { "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)), _ => [] });
    }, cancel.Token);
    Check(silent.Result is { Status: TurnStatus.Unknown, DiagnosticCode: "grok.cancel-unconfirmed" }, "a cancel the agent never confirms is Unknown");
}

// ---- Adapter gates ----
var agentId = Guid.Parse("00000000-0000-4000-8000-0000000000c1");
var registration = new AgentRegistration(agentId, Guid.Parse("00000000-0000-4000-8000-0000000000c2"), "grok-build", [Capability.StructuredResponse],
    GrokAdapter.FixtureProfile, true, Entitlement.Permitted);
var room = Guid.Parse("00000000-0000-4000-8000-0000000000c3");
GrokRoomPolicy? Approved(Guid id) => id == room ? new(room, true, true) : null;
var launcher = new FakeLauncher();
TurnRequest Turn(AgentRegistration who, Guid? inRoom = null, RoomMode mode = RoomMode.Roundtable) => new(inRoom ?? room, Guid.NewGuid(), who.AgentId, 1,
    TurnPurpose.InitialAssessment, mode, "critic", new([], false, null), DateTimeOffset.UtcNow.AddMinutes(5), []);
var fixture = new GrokAdapter(registration, Approved, launcher);
Check((await fixture.InvokeAsync(Turn(registration), default)) is { Status: TurnStatus.Success } && launcher.Calls == 1, "the fixture route takes an approved room's turn");
Check((await fixture.InvokeAsync(Turn(registration, Guid.NewGuid()), default)).DiagnosticCode == "room.export-not-approved" &&
      (await fixture.InvokeAsync(Turn(registration, mode: RoomMode.Debate), default)).DiagnosticCode == "turn.mode-not-supported" && launcher.Calls == 1,
    "an unapproved room or another mode never reaches the CLI");
var native = registration with { ExecutionProfile = GrokAdapter.NativeProfile };
foreach (var (e, code) in new (GrokEnrollment, string)[] {
    (new(false, true, true, "1.0.92", true), "grok.permission-not-established"), (new(true, false, true, "1.0.92", true), "grok.subscription-login-not-verified"),
    (new(true, true, false, "1.0.92", true), "grok.paid-route-not-excluded"), (new(true, true, true, "1.0.92", true), "grok.client-not-verified") })
{
    var seat = GrokAdapter.ForWindowsSeat(native, e, Approved, launcher, null);
    Check((await seat.InvokeAsync(Turn(native), default)).DiagnosticCode == code && !(await seat.DiscoverAsync(default)).Enabled &&
          await seat.HealthAsync(default) == ProviderHealth.Denied, "native route refused: " + code);
}
Check(GrokAdapter.VerifiedClientVersion is null && launcher.Calls == 1, "no client is verified, so no native turn can reach a launcher");

// ---- Enrollment evidence (Enrollment.cs) ----
await Enrollment.Run(Check);

Console.WriteLine($"{passes} Grok checks passed");

// An in-memory one-way byte pipe.
sealed class PipeStream : Stream
{
    readonly Channel<byte[]> chunks = Channel.CreateUnbounded<byte[]>();
    byte[] current = []; int offset;
    public void Feed(byte[] data) => chunks.Writer.TryWrite(data);
    public void Complete() => chunks.Writer.TryComplete();
    public override bool CanRead => true; public override bool CanWrite => true; public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException(); public override long Position { get => 0; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int o, int count) => ReadAsync(buffer.AsMemory(o, count)).AsTask().GetAwaiter().GetResult();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (offset >= current.Length)
        {
            if (!await chunks.Reader.WaitToReadAsync(cancellationToken)) return 0;
            if (chunks.Reader.TryRead(out var next)) { current = next; offset = 0; }
        }
        int n = Math.Min(buffer.Length, current.Length - offset);
        current.AsMemory(offset, n).CopyTo(buffer);
        offset += n;
        return n;
    }
    public override void Write(byte[] buffer, int o, int count) => Feed(buffer.AsSpan(o, count).ToArray());
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { Feed(buffer.ToArray()); return ValueTask.CompletedTask; }
    public override long Seek(long o, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

sealed class FakeLauncher : ITurnLauncher
{
    public int Calls;
    public Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation)
    { Calls++; return Task.FromResult(new TurnResult(TurnStatus.Success, "fixture answer", null, null, [])); }
}
