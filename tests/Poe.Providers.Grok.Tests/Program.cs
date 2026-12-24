using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Poe.Contracts;
using Poe.Providers.Grok;
using Poe.Rooms.BoundaryFixture;

// C17B offline checks: a scripted ACP agent over in-memory pipes. No CLI, account, key or network.
if (OperatorTool.Run(args)) return;
int passes = 0;
void Check(bool good, string name) { if (!good) throw new InvalidOperationException("FAIL " + name); passes++; Console.WriteLine("PASS " + name); }

const string Sid = "sess-SECRET-ID-123";
JsonObject Ok(JsonNode id, JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
JsonObject Err(JsonNode id, string message) => new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = -32000, ["message"] = message } };
JsonObject Chunk(string text, string sid = Sid) => new() { ["jsonrpc"] = "2.0", ["method"] = "session/update", ["params"] = new JsonObject {
    ["sessionId"] = sid, ["update"] = new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = text } } } };
JsonObject Init(JsonNode id, int version = 1) => Ok(id, new JsonObject { ["protocolVersion"] = version, ["agentCapabilities"] = new JsonObject(), ["authMethods"] = new JsonArray() });
const string TestModel = "grok-build-test";
JsonArray Options(string current) => new(new JsonObject { ["id"] = "model", ["name"] = "Model", ["category"] = "model", ["type"] = "select", ["currentValue"] = current,
    ["options"] = new JsonArray(new JsonObject { ["value"] = current, ["name"] = current }) });
JsonObject New(JsonNode id) => Ok(id, new JsonObject { ["sessionId"] = Sid, ["configOptions"] = Options("grok-default") });
JsonObject End(JsonNode id, string reason = "end_turn") => Ok(id, new JsonObject { ["stopReason"] = reason });

// A scripted agent: for each client message, the script returns the raw lines to send back (or null to stop the stream).
async Task<(TurnResult Result, List<JsonObject> Sent)> Run(Func<JsonObject, List<JsonObject>, Task<IEnumerable<string>?>> script, CancellationToken cancel = default,
    bool autoModel = true, string model = TestModel, Action<string, PipeStream>? sending = null, Task? gone = null, Steps? host = null)
{
    // A conforming agent: selecting the model returns the complete option list with it current. Scripts that test model
    // selection itself pass autoModel: false and answer session/set_config_option themselves.
    if (autoModel)
    {
        var inner = script;
        script = (m, sent) => M(m) == "session/set_config_option"
            ? Task.FromResult<IEnumerable<string>?>(L(Ok(m["id"]!, new JsonObject { ["configOptions"] = Options(m["params"]!["value"]!["value"]!.GetValue<string>()) })))
            : inner(m, sent);
    }
    var toAgent = new PipeStream(); var fromAgent = new PipeStream();
    if (sending != null) toAgent.Writing = line => sending(line, fromAgent);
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
    Task<TurnResult> Converse() => GrokAcp.RunAsync(toAgent, fromAgent, "/tmp/turn", "the room prompt", model, guard?.Token ?? cancel, gone);
    var result = await (host is null ? Converse() : host.Run(Converse));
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

// ---- The pinned model is selected and verified before any prompt ----
{
    int Prompts(List<JsonObject> sent) => sent.Count(x => M(x) == "session/prompt");
    var happy = await Run(Script(m => L(Chunk("answer"), End(m["id"]!))));
    var selects = happy.Sent.Where(x => M(x) == "session/set_config_option").ToArray();
    Check(happy.Result.Status == TurnStatus.Success && selects.Length == 1 && selects[0]["params"]!["configId"]!.GetValue<string>() == "model" &&
          selects[0]["params"]!["value"]!["value"]!.GetValue<string>() == TestModel &&
          happy.Sent.FindIndex(x => M(x) == "session/set_config_option") < happy.Sent.FindIndex(x => M(x) == "session/prompt"),
        "model: the pinned model is selected through the session's model option before the prompt");
    Func<JsonObject, List<JsonObject>, Task<IEnumerable<string>?>> Selecting(Func<JsonObject, IEnumerable<string>?> onSelect, Func<JsonObject, JsonObject>? onNew = null) =>
        (m, _) => Task.FromResult(M(m) switch {
            "initialize" => L(Init(m["id"]!)),
            "session/new" => L(onNew is null ? New(m["id"]!) : onNew(m)),
            "session/set_config_option" => onSelect(m),
            "session/prompt" => L(Chunk("answer"), End(m["id"]!)),
            _ => (IEnumerable<string>?)Array.Empty<string>() });
    // Codex's reproduction: the session reports a different model. No prompt is sent.
    var other = await Run(Selecting(m => L(Ok(m["id"]!, new JsonObject { ["configOptions"] = Options("grok-other-model") }))), autoModel: false);
    Check(other.Result is { Status: TurnStatus.Failed, DiagnosticCode: "grok.setup.model-mismatch" } && Prompts(other.Sent) == 0,
        "model: a session that reports another model after selection sends no prompt (Failed grok.setup.model-mismatch)");
    foreach (var (name, reply) in new (string, Func<JsonObject, IEnumerable<string>?>)[] {
        ("no option list", m => L(Ok(m["id"]!, new JsonObject()))),
        ("a bare array result", m => L(Ok(m["id"]!, new JsonObject { ["x"] = 1 }))),
        ("two model options", m => L(Ok(m["id"]!, new JsonObject { ["configOptions"] = new JsonArray(Options(TestModel)[0]!.DeepClone(), Options(TestModel)[0]!.DeepClone()) }))),
        ("a non-string current value", m => L(Ok(m["id"]!, new JsonObject { ["configOptions"] = new JsonArray(new JsonObject { ["id"] = "model", ["currentValue"] = 5 }) }))) })
    {
        var r = await Run(Selecting(reply), autoModel: false);
        Check(r.Result is { Status: TurnStatus.Failed, DiagnosticCode: "grok.setup.model-unverifiable" } && Prompts(r.Sent) == 0,
            "model: " + name + " after selection is unverifiable, and no prompt is sent");
    }
    var refused = await Run(Selecting(m => L(Err(m["id"]!, "model not allowed"))), autoModel: false);
    Check(refused.Result.Status == TurnStatus.Failed && Prompts(refused.Sent) == 0, "model: an agent that refuses the selection gets no prompt");
    var spent = await Run(Selecting(m => L(Err(m["id"]!, "weekly usage limit reached"))), autoModel: false);
    Check(spent.Result is { Status: TurnStatus.UsageLimited, DiagnosticCode: "grok.usage-limit" } && Prompts(spent.Sent) == 0,
        "model: a usage-limit error on selection is classified UsageLimited (so the seat holds), with no prompt");
    var noOption = await Run(Selecting(m => L(Ok(m["id"]!, new JsonObject { ["configOptions"] = Options(TestModel) })), m => Ok(m["id"]!, new JsonObject { ["sessionId"] = Sid })), autoModel: false);
    Check(noOption.Result is { Status: TurnStatus.Failed, DiagnosticCode: "grok.setup.model-unverifiable" } && Prompts(noOption.Sent) == 0 &&
          !noOption.Sent.Any(x => M(x) == "session/set_config_option"),
        "model: a session that offers no model option is refused before selection, with no prompt");
    var emptyPin = await Run(Script(m => L(Chunk("answer"), End(m["id"]!))), model: "");
    Check(emptyPin.Result is { Status: TurnStatus.Failed, DiagnosticCode: "grok.setup.model-unverifiable" } && Prompts(emptyPin.Sent) == 0,
        "model: with no pinned model nothing is started or prompted");
}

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
// The words for a limit come first: a client may name its login as the way to buy more. Rust's ACP crate puts the text of an internal error in data.
foreach (var (message, data, status) in new (string, JsonNode?, TurnStatus)[] {
    ("Weekly usage limit reached. Login to grok.com to buy credits", null, TurnStatus.UsageLimited), ("usage limit reached for the authorized account", null, TurnStatus.UsageLimited),
    ("Please login to use your weekly credits", null, TurnStatus.UsageLimited), ("Please login", null, TurnStatus.AuthRequired), ("You reached your usage limit", "HALF", TurnStatus.UsageLimited), ("Internal error", "HALF", TurnStatus.Unknown), ("Internal error", "usage limit reached", TurnStatus.UsageLimited),
    ("Internal error", new JsonObject { ["details"] = "weekly pool used up", ["retry"] = 3 }, TurnStatus.UsageLimited), ("Internal error", "error sending request for url (https://auth.example/token)", TurnStatus.Failed), ("Internal error", new JsonObject { ["details"] = new JsonArray(1) }, TurnStatus.Failed) })
{
    var (told, _) = await Run(Script(m => { var error = Err(m["id"]!, message); error["error"]!["data"] = data?.DeepClone(); return L(error).Select(line => line.Replace("HALF", "\\ud800")); }));
    Check(told.Status == status && told.Answer is null, $"the error '{message}' with the data {data?.ToJsonString() ?? "none"} is {status} ({told.Status})");
}
{
    var (told, _) = await Run(Script(m => { var error = Err(m["id"]!, "exceeded"); error["error"]!["code"] = -32003; return L(error); }));
    Check(told.Status == TurnStatus.UsageLimited, $"the code for an exceeded quota is a usage limit whatever the message says ({told.Status})");
}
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
// ACP lets an agent list its commands as soon as a session exists. That line can be read before this client has seen the session's ID.
JsonObject Commands(string session) => new() { ["jsonrpc"] = "2.0", ["method"] = "session/update", ["params"] = new JsonObject { ["sessionId"] = session,
    ["update"] = new JsonObject { ["sessionUpdate"] = "available_commands_update", ["availableCommands"] = new JsonArray() } } };
foreach (var (session, status, code, what) in new (string, TurnStatus, string?, string)[] {
    (Sid, TurnStatus.Success, null, "belongs to the turn"), ("another-session", TurnStatus.Failed, "grok.foreign-session", "for another session fails the turn") })
{
    int right = 0;
    for (int i = 0; i < 50; i++)
    {
        var behind = await Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) switch {
            "initialize" => L(Init(m["id"]!)), "session/new" => [string.Join("\n", L(New(m["id"]!), Commands(session)))], "session/prompt" => L(Chunk("ok"), End(m["id"]!)), _ => [] }));
        if (behind.Result.Status == status && behind.Result.DiagnosticCode == code) right++;
    }
    Check(right == 50, $"an update right behind the answer that opens the session {what} ({right} of 50)");
}
// Before that answer there is no session, so no update can belong to it, also not one that names none.
foreach (var (call, named) in new[] { ("initialize", false), ("initialize", true), ("session/new", false), ("session/new", true) })
{
    var none = Chunk("early"); if (!named) none["params"]!.AsObject().Remove("sessionId");
    var early = await Run((m, _) => Task.FromResult<IEnumerable<string>?>([.. M(m) == call ? L(none) : [], .. M(m) switch {
        "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)), "session/prompt" => L(Chunk("ok"), End(m["id"]!)), _ => [] }]));
    Check(early.Result is { Status: TurnStatus.Failed, DiagnosticCode: "grok.foreign-session" }, $"an update {(named ? "for the coming session" : "that names no session")} before the answer to {call} fails the turn ({early.Result.DiagnosticCode ?? "ok"})");
}
// The room gets what the agent said to the prompt: nothing from before it, such as a notice at the start, and nothing from after its answer.
foreach (string notice in new[] { "session/new", "session/set_config_option" })
foreach (var (text, expected) in new (string?, TurnResult)[] { ("ok", new(TurnStatus.Success, "ok", null, null, [])), (null, new(TurnStatus.Failed, null, null, "grok.empty-answer", [])) })
{
    int right = 0;
    for (int i = 0; i < 50; i++)
    {
        var (said, _) = await Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) switch {
            "initialize" => L(Init(m["id"]!)),
            "session/new" => [string.Join("\n", L([New(m["id"]!), .. notice == "session/new" ? [Chunk("Welcome, alice. ")] : Array.Empty<JsonObject>()]))],
            "session/set_config_option" => [string.Join("\n", L([Ok(m["id"]!, new JsonObject { ["configOptions"] = Options(TestModel) }),
                .. notice != "session/new" ? [Chunk("Model set for alice. ")] : Array.Empty<JsonObject>()]))],
            "session/prompt" => [string.Join("\n", L([.. text is null ? Array.Empty<JsonObject>() : [Chunk(text)], End(m["id"]!), .. Enumerable.Range(0, 40).Select(_ => Chunk("late"))]))], _ => [] }), autoModel: false);
        if ((said.Status, said.Answer, said.DiagnosticCode) == (expected.Status, expected.Answer, expected.DiagnosticCode)) right++;
    }
    Check(right == 50, $"text right behind the answer to {notice} and behind the answer to the prompt is no part of the answer: {expected.DiagnosticCode ?? "the answer alone"} ({right} of 50)");
}
// Only that answer names the session, and only a usable name counts.
{
    var toAgent = new PipeStream(); var fromAgent = new PipeStream();
    var session = new GrokAcp.Session(toAgent, fromAgent);
    int calls = 0;
    async Task Answer(string method, string id)
    {
        var call = session.Call(method, new JsonObject(), default);
        fromAgent.Feed(Encoding.UTF8.GetBytes(Ok(JsonValue.Create(++calls), new JsonObject { ["sessionId"] = id }).ToJsonString() + "\n"));
        await call.WaitAsync(TimeSpan.FromSeconds(10));
    }
    await Answer("initialize", "early"); string? early = session.SessionId;
    await Answer("session/new", new string('x', 257)); string? unusable = session.SessionId;
    await Answer("session/new", Sid); string? opened = session.SessionId;
    await Answer("session/set_config_option", "later"); string? later = session.SessionId;
    await session.DisposeAsync();
    Check(early is null && unusable is null && opened == Sid && later == Sid, "only the answer to session/new names the session, and only with a usable ID");
}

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

// ---- Hostile reply shapes (Antigravity review of b8ec5b8). Each must settle, never throw. ----
JsonObject Raw(JsonNode id, JsonNode? result) => new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
JsonObject ToolCallUpdate() => new() { ["jsonrpc"] = "2.0", ["method"] = "session/update", ["params"] = new JsonObject { ["sessionId"] = Sid,
    ["update"] = new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t9", ["title"] = "edit_file" } } };
async Task<TurnResult> Settles(Func<Task<(TurnResult Result, List<JsonObject> Sent)>> run)
{
    try { return (await run()).Result; }
    catch (Exception e) when (e is not OutOfMemoryException) { return new(TurnStatus.Success, "THREW " + e.GetType().Name, null, null, []); }
}
foreach (var (shape, result) in new (string, JsonNode?)[] { ("an array", new JsonArray()), ("a string", JsonValue.Create("bad")), ("a number", JsonValue.Create(7)) })
    Check(await Settles(() => Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) == "initialize" ? L(Raw(m["id"]!, result?.DeepClone())) : []))) is
          { Status: TurnStatus.Failed, DiagnosticCode: "grok.setup.protocol-version" }, $"B1a: an initialize result that is {shape} is a clean setup failure");
foreach (var version in new[] { "1.5", "1.0", "4294967297", "\"1\"", "true" })
    Check(await Settles(() => Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) == "initialize"
              ? ["{\"jsonrpc\":\"2.0\",\"id\":" + m["id"]!.ToJsonString() + ",\"result\":{\"protocolVersion\":" + version + "}}"] : []))) is
          { Status: TurnStatus.Failed, DiagnosticCode: "grok.setup.protocol-version" }, $"B1b: protocolVersion {version} is refused, not thrown");
foreach (var (shape, result) in new (string, JsonNode?)[] { ("a string", JsonValue.Create("bad")), ("an array", new JsonArray(JsonValue.Create(Sid))) })
    Check(await Settles(() => Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) switch {
              "initialize" => L(Init(m["id"]!)), "session/new" => L(Raw(m["id"]!, result?.DeepClone())), _ => [] }))) is
          { Status: TurnStatus.Failed, DiagnosticCode: "grok.setup.session" }, $"B1c: a session/new result that is {shape} is a clean setup failure");
Check(await Settles(() => Run(Script(m => L(Chunk("answer"), Raw(m["id"]!, new JsonArray()))))) is { Status: TurnStatus.Unknown, DiagnosticCode: "grok.unknown-stop" },
    "B1d: a session/prompt result that is not an object is Unknown");
using (var cancel = new CancellationTokenSource())
{
    var r = await Settles(() => Run((m, sent) =>
    {
        if (M(m) == "session/prompt") cancel.CancelAfter(50);
        return Task.FromResult<IEnumerable<string>?>(M(m) switch {
            "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
            "session/cancel" => L(Raw(sent.First(x => M(x) == "session/prompt")["id"]!, new JsonArray())), _ => [] });
    }, cancel.Token));
    Check(r is { Status: TurnStatus.Unknown, DiagnosticCode: "grok.cancel-unconfirmed" }, "B1e: a cancel reply whose result is not an object is Unknown, not Cancelled");
}
using (var cancel = new CancellationTokenSource())
{
    var r = await Settles(() => Run((m, sent) =>
    {
        if (M(m) == "session/prompt") cancel.CancelAfter(50);
        var promptId = sent.FirstOrDefault(x => M(x) == "session/prompt")?["id"];
        return Task.FromResult<IEnumerable<string>?>(M(m) switch {
            "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
            "session/cancel" => L(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = promptId!.DeepClone(), ["result"] = new JsonObject { ["stopReason"] = "cancelled" },
                ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "internal" } }), _ => [] });
    }, cancel.Token));
    Check(r is { Status: TurnStatus.Unknown, DiagnosticCode: "grok.cancel-unconfirmed" }, "B1e: a cancel reply that also carries an error is not a confirmed stop");
}
// The agent answers the cancelled prompt with an error. A usage limit holds the account whoever stopped the turn; no other error confirms a stop.
foreach (var (error, called, status, code) in new[] {
    ("You have reached your weekly usage limit", false, TurnStatus.UsageLimited, "grok.usage-limit"),
    ("You have reached your weekly usage limit", true, TurnStatus.Unknown, GrokAcp.ToolCall),
    ("Unauthorized", false, TurnStatus.Unknown, "grok.cancel-unconfirmed"), ("internal", false, TurnStatus.Unknown, "grok.cancel-unconfirmed") })
{
    using var cancel = new CancellationTokenSource();
    var scripted = new ScriptedLauncher(async stop => (await Run((m, sent) =>
    {
        if (M(m) == "session/prompt" && !called || called && M(m) == "session/cancel") cancel.Cancel();
        return Task.FromResult<IEnumerable<string>?>(M(m) switch {
            "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)), "session/prompt" when called => L(ToolCallUpdate()),
            // After a tool call this client asks twice: once for the call and once for the host's cancel.
            "session/cancel" when sent.Count(x => M(x) == "session/cancel") == (called ? 2 : 1) => L(new JsonObject { ["jsonrpc"] = "2.0",
                ["id"] = sent.First(x => M(x) == "session/prompt")["id"]!.DeepClone(), ["error"] = new JsonObject { ["code"] = -32000, ["message"] = error } }), _ => [] });
    }, stop)).Result);
    var hold = new TestHold();
    var who = new AgentRegistration(Guid.NewGuid(), Guid.NewGuid(), "fixture-model", [Capability.StructuredResponse], GrokAdapter.FixtureProfile, true, Entitlement.Permitted);
    var seat = new GrokAdapter(who, id => new(id, true, true), scripted, null, hold);
    TurnRequest Ask() => new(Guid.NewGuid(), Guid.NewGuid(), who.AgentId, 1, TurnPurpose.InitialAssessment, RoomMode.Roundtable, "critic", new([], false, null), DateTimeOffset.UtcNow.AddMinutes(5), []);
    var seen = await seat.InvokeAsync(Ask(), cancel.Token);
    bool limited = status == TurnStatus.UsageLimited;
    string name = $"a cancelled prompt{(called ? " with a tool call" : "")} that ends in the error '{error}'";
    Check(scripted.Last is { } last && last.Status == status && last.DiagnosticCode == code, $"{name} is {status} {code}");
    Check(seen.Status == (limited ? TurnStatus.Cancelled : TurnStatus.Unknown) && hold.Held == limited && hold.Pending.Count == (limited ? 0 : 1) &&
          (await seat.InvokeAsync(Ask(), default)) is { Status: TurnStatus.UsageLimited, DiagnosticCode: "grok.usage-hold" } && scripted.Calls == 1,
        $"usage hold: {name} is {seen.Status} for the caller, {(limited ? "holds the account at its limit" : "leaves the launch unended")}, and nothing more starts");
}
// The agent has answered and is gone when it is to be asked to stop. What it had said by then is still read.
// `cancelled` is no confirmation then: nobody had asked for it.
foreach (var (said, reply, status, code) in new (string, Func<JsonNode, JsonObject>?, TurnStatus, string?)[] {
    ("answered with a usage limit", id => Err(id, "You have reached your weekly usage limit"), TurnStatus.UsageLimited, "grok.usage-limit"),
    ("answered 'internal'", id => Err(id, "internal"), TurnStatus.Unknown, "grok.cancel-unconfirmed"),
    ("cancelled the turn itself", id => End(id, "cancelled"), TurnStatus.Unknown, "grok.cancelled-unrequested"),
    ("finished the turn", id => End(id), TurnStatus.Cancelled, null), ("said nothing", null, TurnStatus.Unknown, "grok.no-result") })
{
    using var cancel = new CancellationTokenSource();
    JsonNode? asked = null;
    var gone = await Run((m, _) =>
    {
        if (M(m) == "session/prompt") { asked = m["id"]!.DeepClone(); cancel.Cancel(); }
        return Task.FromResult<IEnumerable<string>?>(M(m) switch { "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)), _ => [] });
    }, cancel.Token, sending: (line, fromAgent) =>
    {
        if (!line.Contains("session/cancel")) return;
        if (reply != null) fromAgent.Feed(Encoding.UTF8.GetBytes(reply(asked!).ToJsonString() + "\n"));
        fromAgent.Complete();
        throw new IOException("the agent is gone");
    });
    Check(gone.Result.Status == status && gone.Result.DiagnosticCode == code, $"an agent that is gone when it is to be asked to stop, having {said}, is {status} {code}");
}
// A child of an agent that has gone can still take the request. That asks nobody either.
using (var cancel = new CancellationTokenSource())
{
    var gone = await Run((m, sent) =>
    {
        if (M(m) == "session/prompt") cancel.Cancel();
        return Task.FromResult<IEnumerable<string>?>(M(m) switch { "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
            "session/prompt" => L(End(m["id"]!, "cancelled")), _ => [] });
    }, cancel.Token, gone: Task.CompletedTask);
    Check(gone.Result is { Status: TurnStatus.Unknown, DiagnosticCode: "grok.cancelled-unrequested" } && !gone.Sent.Any(x => M(x) == "session/cancel"),
        "an agent whose process has ended is not asked to stop, and cannot confirm it");
}
// The turn ended by itself while the request to stop was on its way. Nothing is left running or unknown, so the seat is not held.
foreach (var (reason, status, code) in new (string, TurnStatus, string?)[] { ("end_turn", TurnStatus.Cancelled, null), ("max_tokens", TurnStatus.Cancelled, null),
    ("max_turn_requests", TurnStatus.Cancelled, null), ("refusal", TurnStatus.Cancelled, null), ("mystery", TurnStatus.Unknown, "grok.cancel-unconfirmed") })
{
    using var cancel = new CancellationTokenSource();
    var crossed = await Run((m, sent) =>
    {
        if (M(m) == "session/prompt") cancel.Cancel();
        return Task.FromResult<IEnumerable<string>?>(M(m) switch { "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
            "session/cancel" => L(Chunk("partial"), End(sent.First(x => M(x) == "session/prompt")["id"]!, reason)), _ => [] });
    }, cancel.Token);
    Check(crossed.Result.Status == status && crossed.Result.DiagnosticCode == code && crossed.Result.Answer is null, $"a stop that crosses the stopReason {reason} is {status} ({code ?? "ok"})");
}
// The stop comes while a setup call is unanswered. A usage limit in the answer still holds the account. Nothing else does, and no prompt is sent.
foreach (string call in new[] { "initialize", "session/new", "session/set_config_option" })
foreach (var (error, status, code) in new (string?, TurnStatus, string?)[] { ("You have reached your weekly usage limit", TurnStatus.UsageLimited, "grok.usage-limit"),
    ("Unauthorized", TurnStatus.Cancelled, null), (null, TurnStatus.Cancelled, null) })
{
    using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var host = new Steps();
    var setup = await Run(async (m, _) =>
    {
        // The stop meets a client that waits for this answer, not one that is still on its way there.
        if (M(m) == call) { await host.Idle(); cancel.Cancel(); return error is null ? [] : L(Err(m["id"]!, error)); }
        return M(m) switch { "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)), _ => [] };
    }, cancel.Token, autoModel: false, host: host);
    Check(setup.Result.Status == status && setup.Result.DiagnosticCode == code && !setup.Sent.Any(x => M(x) == "session/prompt"),
        $"a stop during {call}, which the agent {(error is null ? "leaves unanswered" : $"answers '{error}'")}, is {status} ({code ?? "ok"})");
}
// The last setup answer is in and the prompt has not been sent when the stop comes: just before the step that takes up the answer.
{
    using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    bool answered = false;
    var host = new Steps { Before = () => { if (Volatile.Read(ref answered)) cancel.Cancel(); } };
    var between = await Run(async (m, _) =>
    {
        if (M(m) == "session/set_config_option") { await host.Idle(); Volatile.Write(ref answered, true); }
        return M(m) switch { "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
            "session/set_config_option" => L(Ok(m["id"]!, new JsonObject { ["configOptions"] = Options(TestModel) })), _ => [] };
    }, cancel.Token, autoModel: false, host: host);
    Check(between.Result is { Status: TurnStatus.Cancelled, DiagnosticCode: null } && !between.Sent.Any(x => M(x) == "session/prompt"),
        $"a stop between the last setup answer and the prompt is Cancelled, and no prompt is sent ({between.Result.Status}, {between.Result.DiagnosticCode ?? "ok"})");
}
// The agent's answer to the prompt is in, and the stop comes just before the step that takes it up. The answer decides, as without a stop.
foreach (var (reply, name, status, code) in new (Func<JsonNode, JsonObject>, string, TurnStatus, string?)[] {
    (id => End(id), "end_turn", TurnStatus.Success, null), (id => End(id, "max_tokens"), "max_tokens", TurnStatus.Failed, "grok.turn-limit"),
    (id => End(id, "cancelled"), "cancelled", TurnStatus.Unknown, "grok.cancelled-unrequested"), (id => Err(id, "internal"), "the error 'internal'", TurnStatus.Failed, "grok.turn-error") })
{
    using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    bool answered = false;
    var host = new Steps { Before = () => { if (Volatile.Read(ref answered)) cancel.Cancel(); } };
    var after = await Run(async (m, _) =>
    {
        if (M(m) != "session/prompt") return M(m) switch { "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)), _ => [] };
        await host.Idle(); Volatile.Write(ref answered, true);
        return L(Chunk("ok"), reply(m["id"]!));
    }, cancel.Token, host: host);
    Check(cancel.IsCancellationRequested && after.Result.Status == status && after.Result.DiagnosticCode == code && !after.Sent.Any(x => M(x) == "session/cancel"),
        $"a stop behind the answer {name} changes nothing ({after.Result.Status}, {after.Result.DiagnosticCode ?? "ok"})");
}
// An agent that goes while the prompt is written may have read it.
{
    var (gone, _) = await Run(Script(_ => []), sending: (line, _) => { if (line.Contains("\"session/prompt\"")) throw new IOException("the agent is gone"); });
    Check(gone is { Status: TurnStatus.Unknown, DiagnosticCode: "grok.stream-closed" }, $"a prompt whose write was refused is Unknown ({gone.Status}, {gone.DiagnosticCode ?? "ok"})");
}
// The agent breaks the rules during the setup and carries on as if nothing had happened. It gets no prompt.
foreach (var (broke, code) in new[] { (ToolCallUpdate(), GrokAcp.ToolCall), (FileRequest(), GrokAcp.ToolCall), (Chunk("injected", "another-session"), "grok.foreign-session") })
{
    var (end, sent) = await Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) switch { "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
        "session/set_config_option" => L(broke, Ok(m["id"]!, new JsonObject { ["configOptions"] = Options(TestModel) })), "session/prompt" => L(Chunk("ok"), End(m["id"]!)), _ => [] }), autoModel: false);
    Check(end.Status == TurnStatus.Failed && end.DiagnosticCode == code && !sent.Any(x => M(x) == "session/prompt"), $"{code} during the setup: the turn is Failed and no prompt is sent");
}
// The agent breaks the rules and ends the turn in one go, and has gone before this client reads any of it. It cannot be told any more, but what
// it said counts. It was not asked to stop either, so its own `cancelled` confirms nothing.
JsonObject FileRequest() => new() { ["jsonrpc"] = "2.0", ["id"] = 904, ["method"] = "fs/read_text_file", ["params"] = new JsonObject { ["path"] = "/etc/passwd" } };
foreach (var (call, broke, last, reply, status, code) in new (string, JsonObject, string, Func<JsonNode, JsonObject>?, TurnStatus, string)[] {
    ("initialize", FileRequest(), "a usage limit", id => Err(id, "You have reached your weekly usage limit"), TurnStatus.UsageLimited, "grok.usage-limit"),
    ("session/new", FileRequest(), "a usage limit", id => Err(id, "You have reached your weekly usage limit"), TurnStatus.UsageLimited, "grok.usage-limit"),
    ("session/set_config_option", FileRequest(), "a usage limit", id => Err(id, "You have reached your weekly usage limit"), TurnStatus.UsageLimited, "grok.usage-limit"),
    ("session/set_config_option", ToolCallUpdate(), "a usage limit", id => Err(id, "You have reached your weekly usage limit"), TurnStatus.UsageLimited, "grok.usage-limit"),
    ("session/set_config_option", ToolCallUpdate(), "nothing", null, TurnStatus.Failed, GrokAcp.ToolCall),
    ("session/prompt", ToolCallUpdate(), "end_turn", id => End(id), TurnStatus.Failed, GrokAcp.ToolCall),
    ("session/prompt", FileRequest(), "end_turn", id => End(id), TurnStatus.Failed, GrokAcp.ToolCall),
    ("session/prompt", ToolCallUpdate(), "the error 'internal'", id => Err(id, "internal"), TurnStatus.Failed, GrokAcp.ToolCall),
    ("session/prompt", ToolCallUpdate(), "a usage limit", id => Err(id, "You have reached your weekly usage limit"), TurnStatus.Unknown, GrokAcp.ToolCall),
    ("session/prompt", ToolCallUpdate(), "cancelled", id => End(id, "cancelled"), TurnStatus.Unknown, GrokAcp.ToolCall),
    ("session/prompt", ToolCallUpdate(), "nothing", null, TurnStatus.Unknown, GrokAcp.ToolCall) })
{
    bool left = false;
    var refused = await Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) == call ? [] : M(m) switch {
        "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
        "session/set_config_option" => L(Ok(m["id"]!, new JsonObject { ["configOptions"] = Options(TestModel) })), _ => [] }), autoModel: false, sending: (line, fromAgent) =>
    {
        if (left) throw new IOException("the agent is gone");
        var message = JsonNode.Parse(line)!.AsObject();
        if (M(message) != call) return;
        left = true;
        foreach (string word in reply is null ? L(broke) : L(broke, reply(message["id"]!))) fromAgent.Feed(Encoding.UTF8.GetBytes(word + "\n"));
        fromAgent.Complete();
    });
    Check(refused.Result.Status == status && refused.Result.DiagnosticCode == code,
        $"an agent that is gone after {M(broke)} during {call}, having ended it with {last}, is {status} {code} ({refused.Result.Status}, {refused.Result.DiagnosticCode ?? "ok"})");
}
// This client itself stopped the turn, after a tool call. The seat is held all the same if the agent answers with a usage limit.
foreach (var (error, status) in new[] { ("You have reached your weekly usage limit", TurnStatus.Unknown), ("internal", TurnStatus.Failed) })
{
    var refused = await Run((m, sent) => Task.FromResult<IEnumerable<string>?>(M(m) switch { "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
        "session/prompt" => L(ToolCallUpdate()), "session/cancel" => L(Err(sent.First(x => M(x) == "session/prompt")["id"]!, error)), _ => [] }));
    Check(refused.Result.Status == status && refused.Result.DiagnosticCode == GrokAcp.ToolCall, $"a tool call, then the error '{error}', is {status} provider.tool_call without a host cancel");
}
// A string escape that is not valid UTF-16 (a lone surrogate) cannot be read as text. It must end the read, not fault it.
string LoneSurrogateChunk = "{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{\"sessionId\":\"" + Sid +
    "\",\"update\":{\"sessionUpdate\":\"agent_message_chunk\",\"content\":{\"type\":\"text\",\"text\":\"bad \\ud800 text\"}}}}";
Check((await Settles(() => Run(Script(m => [LoneSurrogateChunk, End(m["id"]!).ToJsonString()])))) is { Status: TurnStatus.Unknown, DiagnosticCode: "grok.malformed" },
    "N1: an update whose text is not valid UTF-16 is Unknown grok.malformed at once, not a faulted reader left to the deadline");

// The same for an answer to one of this client's calls. The turn ends at once: Failed before the prompt, Unknown after it, never an exception.
const string Repeated = "\"code\":1,\"code\":1,\"message\":\"You have reached your weekly usage limit\"", Lone = "\"\\ud800\"";
foreach (var (call, shape, member) in new[] {
    ("initialize", "an error that repeats a key", "\"error\":{" + Repeated + "}"), ("initialize", "an error whose message is not valid UTF-16", "\"error\":{\"message\":" + Lone + "}"),
    ("initialize", "a result that repeats a key", "\"result\":{\"protocolVersion\":1,\"protocolVersion\":1}"),
    ("session/new", "an error that repeats a key", "\"error\":{" + Repeated + "}"), ("session/new", "a result that repeats a key", "\"result\":{\"sessionId\":\"a\",\"sessionId\":\"b\"}"),
    ("session/new", "a session ID that is not valid UTF-16", "\"result\":{\"sessionId\":" + Lone + "}"),
    ("session/new", "a model option that repeats a key", "\"result\":{\"sessionId\":\"a\",\"configOptions\":[{\"id\":\"model\",\"id\":\"model\",\"currentValue\":\"m\"}]}"),
    ("session/set_config_option", "an error whose message is not valid UTF-16", "\"error\":{\"message\":" + Lone + "}"),
    ("session/set_config_option", "a model that is not valid UTF-16", "\"result\":{\"configOptions\":[{\"id\":\"model\",\"currentValue\":" + Lone + "}]}"),
    ("session/prompt", "an error that repeats a key", "\"error\":{" + Repeated + "}"), ("session/prompt", "an error whose message is not valid UTF-16", "\"error\":{\"message\":" + Lone + "}"),
    ("session/prompt", "a result that repeats a key", "\"result\":{\"stopReason\":\"end_turn\",\"stopReason\":\"end_turn\"}"),
    ("session/prompt", "a stop reason that is not valid UTF-16", "\"result\":{\"stopReason\":" + Lone + "}") })
{
    var r = await Settles(() => Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) == call ? ["{\"jsonrpc\":\"2.0\",\"id\":" + m["id"]!.ToJsonString() + "," + member + "}"] : M(m) switch {
        "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)), "session/set_config_option" => L(Ok(m["id"]!, new JsonObject { ["configOptions"] = Options(TestModel) })), _ => [] }), autoModel: false));
    Check(r.Status == (call == "session/prompt" ? TurnStatus.Unknown : TurnStatus.Failed) && r.DiagnosticCode == "grok.malformed",
        $"N3: {call} answered with {shape} ends the turn at once as malformed ({r.Status}, {r.DiagnosticCode ?? r.Answer})");
}
// Nothing answers a call once the reading has ended, so none may be sent and waited for.
{
    var toAgent = new PipeStream(); var fromAgent = new PipeStream();
    int writes = 0;
    toAgent.Writing = _ => writes++;
    var session = new GrokAcp.Session(toAgent, fromAgent);
    async Task<string> Outcome(string method) { try { await session.Call(method, new JsonObject(), default).WaitAsync(TimeSpan.FromSeconds(10)); return "answered"; } catch (Exception e) { return e.Message; } }
    var before = Outcome("probe");
    fromAgent.Feed("not json\n"u8.ToArray());
    string during = await before, after = await Outcome("session/prompt");
    await session.DisposeAsync();
    Check(during == "grok.malformed" && after == "grok.malformed" && writes == 1 && !session.Prompted,
        $"N4: a prompt after the agent's output has ended fails at once and is not sent, nor counted as sent ({during}, {after}, {writes} sent)");
    // The malformed line follows the last setup answer, so it is read before the prompt is sent or after it. Both end the turn at once.
    for (int i = 0; i < 20; i++)
    {
        var behind = await Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) switch { "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
            "session/set_config_option" => [.. L(Ok(m["id"]!, new JsonObject { ["configOptions"] = Options(TestModel) })), "not json"], _ => [] }), autoModel: false);
        bool prompted = behind.Sent.Any(x => M(x) == "session/prompt");
        if (behind.Result.Status != (prompted ? TurnStatus.Unknown : TurnStatus.Failed) || behind.Result.DiagnosticCode != "grok.malformed" || i == 19)
        {
            Check(i == 19 && behind.Result.Status == (prompted ? TurnStatus.Unknown : TurnStatus.Failed) && behind.Result.DiagnosticCode == "grok.malformed",
                $"N4: malformed output behind the last setup answer is Failed if no prompt was sent and Unknown if one was ({behind.Result.Status}, {behind.Result.DiagnosticCode ?? "ok"}, prompt sent: {prompted})");
            break;
        }
    }
}

// A violation that is already known stops the prompt. Nothing is sent to the model after session/cancel, which would then reach no prompt.
{
    var toAgent = new PipeStream(); var fromAgent = new PipeStream();
    var written = new List<string>(); toAgent.Writing = written.Add;
    var session = new GrokAcp.Session(toAgent, fromAgent);
    var opened = session.Call("session/new", new JsonObject(), default);
    fromAgent.Feed(Encoding.UTF8.GetBytes(string.Join("\n", L(New(1), ToolCallUpdate())) + "\n"));
    await opened.WaitAsync(TimeSpan.FromSeconds(10)); await session.Violated.WaitAsync(TimeSpan.FromSeconds(10));
    string refused; try { await session.Call("session/prompt", new JsonObject(), default).WaitAsync(TimeSpan.FromSeconds(2)); refused = "answered"; } catch (Exception e) { refused = e.Message; }
    bool prompted = session.Prompted;
    await session.DisposeAsync();
    Check(refused == GrokAcp.ToolCall && !prompted && !written.Any(w => w.Contains("session/prompt")), $"no prompt is sent once a tool call was seen ({refused})");
    // The tool call comes right behind the last setup answer, so it is seen before the prompt is sent or after it.
    int bad = 0;
    for (int i = 0; i < 300; i++)
    {
        var (end, sent) = await Run((m, all) => Task.FromResult<IEnumerable<string>?>(M(m) switch { "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
            "session/set_config_option" => [string.Join("\n", L(Ok(m["id"]!, new JsonObject { ["configOptions"] = Options(TestModel) }), ToolCallUpdate()))],
            "session/cancel" when all.FirstOrDefault(x => M(x) == "session/prompt") is { } prompt => L(End(prompt["id"]!, "cancelled")), _ => [] }), autoModel: false);
        int cancel = sent.FindIndex(x => M(x) == "session/cancel"), asked = sent.FindIndex(x => M(x) == "session/prompt");
        if (end is not { Status: TurnStatus.Failed, DiagnosticCode: GrokAcp.ToolCall } || asked >= 0 && cancel >= 0 && cancel < asked) { bad++; break; }
    }
    Check(bad == 0, "a tool call right behind the last setup answer: the prompt is never sent after session/cancel, and the turn fails cleanly");
}

// An agent that reads its input late or no more. What it is sent waits for it, and nothing it says does: neither its answers nor its limit.
{
    // The agent answers inside the write, in one write of its own. Once it sets Full, nothing more reaches it until that ends.
    async Task<(TurnResult? Result, List<string> Read, double Seconds)> Slow(Func<JsonObject, PipeStream, IEnumerable<JsonObject>> agent, CancellationToken stop = default, Task? gone = null)
    {
        var toAgent = new PipeStream(); var fromAgent = new PipeStream();
        var read = new List<string>();
        toAgent.Writing = line =>
        {
            var m = JsonNode.Parse(line)!.AsObject();
            lock (read) read.Add((string?)m["method"] ?? "");
            string said = string.Concat(L([.. agent(m, toAgent)]).Select(l => l + "\n"));
            if (said.Length > 0) fromAgent.Feed(Encoding.UTF8.GetBytes(said));
        };
        var took = System.Diagnostics.Stopwatch.StartNew();
        var turn = GrokAcp.RunAsync(toAgent, fromAgent, "/tmp/turn", "the room prompt", TestModel, stop, gone);
        bool ended = await Task.WhenAny(turn, Task.Delay(TimeSpan.FromSeconds(12))) == turn;
        double seconds = took.Elapsed.TotalSeconds;
        fromAgent.Complete();
        var result = ended ? await turn : null;
        return (result, read, seconds);
    }
    IEnumerable<JsonObject> Usual(JsonObject m) => M(m) switch { "initialize" => [Init(m["id"]!)], "session/new" => [New(m["id"]!)],
        "session/set_config_option" => [Ok(m["id"]!, new JsonObject { ["configOptions"] = Options(TestModel) })], "session/prompt" => [Chunk("ok"), End(m["id"]!)], _ => [] };
    var never = new TaskCompletionSource().Task;
    string Told((TurnResult? Result, List<string> Read, double Seconds) t) => $"{t.Result?.Status.ToString() ?? "still running"}, {t.Result?.DiagnosticCode ?? "ok"}, {t.Seconds:0.0} s";

    var full = await Slow((m, pipe) => { if (M(m) != "session/prompt") return Usual(m); pipe.Full = never; return [FileRequest()]; });
    Check(full.Result is { Status: TurnStatus.Unknown, DiagnosticCode: GrokAcp.ToolCall } && full.Seconds < 8, $"a forbidden request in the turn from an agent that reads no more ends it within seconds ({Told(full)})");
    foreach (string call in new[] { "initialize", "session/new", "session/set_config_option" })
    {
        var setup = await Slow((m, pipe) => { if (M(m) != call) return Usual(m); pipe.Full = never; return [FileRequest(), .. Usual(m)]; });
        Check(setup.Result is { Status: TurnStatus.Failed, DiagnosticCode: GrokAcp.ToolCall } && setup.Seconds < 5 && !setup.Read.Contains("session/prompt"),
            $"a forbidden request beside the answer to {call} from an agent that reads no more fails the turn within seconds, before any prompt ({Told(setup)})");
        var silent = await Slow((m, _) => M(m) == call ? [ToolCallUpdate()] : Usual(m));
        Check(silent.Result is { Status: TurnStatus.Failed } && silent.Result.DiagnosticCode == (call == "session/set_config_option" ? GrokAcp.ToolCall : "grok.foreign-session") && silent.Seconds < 5,
            $"an agent that breaks the rules in place of answering {call} is not waited for ({Told(silent)})");
        using var halt = new CancellationTokenSource();
        var limited = await Slow((m, pipe) => { if (M(m) != call) return Usual(m); pipe.Full = never; halt.Cancel(); return [FileRequest(), Err(m["id"]!, "You have reached your weekly usage limit")]; }, halt.Token);
        Check(limited.Result is { Status: TurnStatus.UsageLimited }, $"a usage limit behind a forbidden request during {call} is kept through a stop, also when the agent reads no more ({Told(limited)})");
    }
    // The prompt is still on its way when the stop comes. The agent then reads both, and confirms before the write of the request has ended.
    using var late = new CancellationTokenSource();
    JsonNode? asked = null;
    var confirmed = await Slow((m, pipe) =>
    {
        if (M(m) == "session/prompt") asked = m["id"]!.DeepClone();
        if (M(m) == "session/set_config_option") { pipe.Full = Task.Delay(3000); late.CancelAfter(300); }
        if (M(m) == "session/cancel") pipe.Ends = Task.Delay(300);
        return M(m) switch { "session/prompt" => [], "session/cancel" => [End(asked!, "cancelled")], _ => Usual(m) };
    }, late.Token);
    Check(confirmed.Result is { Status: TurnStatus.Cancelled, DiagnosticCode: null } && confirmed.Read[^1] == "session/cancel",
        $"an agent that reads the prompt and the request to stop three seconds late, and then confirms, is Cancelled ({Told(confirmed)})");
    // The agent ends while the refusal waits to be read. Its child then takes that, and must not be asked in its place.
    var gone = new TaskCompletionSource();
    var child = await Slow((m, pipe) =>
    {
        if (M(m) == "session/prompt") { asked = m["id"]!.DeepClone(); pipe.Full = Task.Delay(600); _ = Task.Delay(300).ContinueWith(_ => gone.SetResult()); return [FileRequest()]; }
        return M(m) == "session/cancel" ? [End(asked!, "cancelled")] : Usual(m);
    }, gone: gone.Task);
    Check(child.Result is { Status: TurnStatus.Unknown, DiagnosticCode: GrokAcp.ToolCall } && !child.Read.Contains("session/cancel"),
        $"a request to stop that waits until the agent has ended is not sent to its child ({Told(child)})");
    // The message before the prompt has reached the agent, but its write has not ended when the stop comes.
    using var early = new CancellationTokenSource();
    var ends = new TaskCompletionSource();
    var withdrawn = await Slow((m, pipe) => { if (M(m) == "session/set_config_option") { pipe.Ends = ends.Task; early.CancelAfter(300); } return Usual(m); }, early.Token);
    ends.SetResult(); await Task.Delay(200);
    lock (withdrawn.Read) Check(withdrawn.Result is { Status: TurnStatus.Cancelled, DiagnosticCode: null } && withdrawn.Seconds < 8 && !withdrawn.Read.Contains("session/prompt"),
        $"a stop while the prompt still waits to be written is Cancelled, and the prompt is not sent afterwards either ({Told(withdrawn)})");
    // An agent that asks for more and more and reads nothing. What it is owed does not pile up.
    var greedy = await Slow((m, pipe) => { if (M(m) != "session/prompt") return Usual(m); pipe.Full = Task.Delay(1000); return Enumerable.Range(0, 500).Select(_ => FileRequest()); });
    int refusals; lock (greedy.Read) refusals = greedy.Read.Count(m => m == "");
    Check(greedy.Result is { Status: TurnStatus.Unknown, DiagnosticCode: GrokAcp.ToolCall } && refusals is > 0 and <= 16, $"of 500 requests by an agent that reads none of the answers, {refusals} are answered ({Told(greedy)})");
}
// What has arrived is read at once, however it falls into the client's 4096-byte reads.
{
    // One turn whose answer to method is exactly these bytes, in one write. Null if it is still running after five seconds.
    async Task<TurnResult?> Sent(string method, Func<JsonObject, byte[]> bytes)
    {
        var toAgent = new PipeStream(); var fromAgent = new PipeStream();
        toAgent.Writing = line =>
        {
            var m = JsonNode.Parse(line)!.AsObject();
            JsonObject? usual = M(m) switch { "initialize" => Init(m["id"]!), "session/new" => New(m["id"]!), "session/set_config_option" => Ok(m["id"]!, new JsonObject { ["configOptions"] = Options(TestModel) }), _ => null };
            if (M(m) == method) fromAgent.Feed(bytes(m)); else if (usual is not null) fromAgent.Feed(Encoding.UTF8.GetBytes(L(usual).Single() + "\n"));
        };
        var turn = GrokAcp.RunAsync(toAgent, fromAgent, "/tmp/turn", "the room prompt", TestModel, default);
        bool ended = await Task.WhenAny(turn, Task.Delay(TimeSpan.FromSeconds(5))) == turn;
        fromAgent.Complete();
        var result = await turn;
        return ended ? result : null;
    }
    byte[] Said(JsonNode id, string text) => Encoding.UTF8.GetBytes(string.Concat(new[] { Chunk(text), End(id) }.Select(m => m.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n")));
    foreach (int size in new[] { 4095, 4096, 4097, 8192 })
    {
        string text = ""; int length = 0;
        var result = await Sent("session/prompt", m =>
        {
            int left = size - Said(m["id"]!, "").Length;
            text = new string('\u00e4', left / 2) + new string('a', left % 2);
            var bytes = Said(m["id"]!, text); length = bytes.Length;
            return bytes;
        });
        Check(length == size && result is { Status: TurnStatus.Success } && result.Answer == text, $"an answer with two-byte letters that ends after {size} bytes is read at once ({result?.Status.ToString() ?? "still running"})");
    }
    {
        // The client has read half of a notice behind the last setup answer when it sends the prompt.
        var notice = Encoding.UTF8.GetBytes(L(Chunk("Model set for alice. ")).Single() + "\n");
        var toAgent = new PipeStream(); var fromAgent = new PipeStream();
        toAgent.Writing = line =>
        {
            var m = JsonNode.Parse(line)!.AsObject();
            fromAgent.Feed(M(m) switch {
                "initialize" => Encoding.UTF8.GetBytes(L(Init(m["id"]!)).Single() + "\n"), "session/new" => Encoding.UTF8.GetBytes(L(New(m["id"]!)).Single() + "\n"),
                "session/set_config_option" => [.. Encoding.UTF8.GetBytes(L(Ok(m["id"]!, new JsonObject { ["configOptions"] = Options(TestModel) })).Single() + "\n"), .. notice[..40]],
                "session/prompt" => [.. notice[40..], .. Said(m["id"]!, "ok")], _ => [] });
        };
        var result = await GrokAcp.RunAsync(toAgent, fromAgent, "/tmp/turn", "the room prompt", TestModel, default).WaitAsync(TimeSpan.FromSeconds(10));
        Check(result is { Status: TurnStatus.Success, Answer: "ok" }, $"a notice that the client had begun to read before it sent the prompt is no part of the answer ({result.Answer})");
    }
    foreach (string call in new[] { "initialize", "session/new", "session/set_config_option" })
    {
        var result = await Sent(call, m => [.. Encoding.UTF8.GetBytes(L(Err(m["id"]!, "You have reached your weekly usage limit")).Single() + "\n"), 0xFF, (byte)'\n']);
        Check(result is { Status: TurnStatus.UsageLimited }, $"a usage limit that answers {call} is kept when what follows in the same read is no text ({result?.Status}, {result?.DiagnosticCode})");
    }
}
{
    // The agent cancelled the turn itself. That the client then asks it to stop, because of what comes behind, makes that no confirmation.
    foreach (var (what, together) in new (string, Func<JsonNode, JsonObject[]>)[] {
        ("a tool call right behind it", id => [End(id, "cancelled"), ToolCallUpdate()]), ("a forbidden request right behind it", id => [End(id, "cancelled"), FileRequest()]),
        ("a tool call right before it", id => [ToolCallUpdate(), End(id, "cancelled")]), ("a forbidden request right before it", id => [FileRequest(), End(id, "cancelled")]),
        ("a tool call and a second answer behind it", id => [End(id, "cancelled"), ToolCallUpdate(), End(id)]) })
    {
        var (alone, _) = await Run(Script(m => [string.Join("\n", L(together(m["id"]!)))]));
        Check(alone is { Status: TurnStatus.Unknown, DiagnosticCode: GrokAcp.ToolCall }, $"cancelled that nobody asked for, with {what}, is Unknown ({alone.Status}, {alone.DiagnosticCode})");
    }
    // An answer that does not say that the turn is over does not release the seat either.
    foreach (var (what, result) in new (string, JsonNode)[] { ("nothing", new JsonObject()), ("an unknown reason", new JsonObject { ["stopReason"] = "paused" }), ("no object", new JsonArray()) })
    {
        var (before, _) = await Run(Script(m => L(ToolCallUpdate(), Raw(m["id"]!, result.DeepClone()))));
        var (after, _) = await Run((m, sent) => Task.FromResult<IEnumerable<string>?>(M(m) switch { "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)), "session/prompt" => L(ToolCallUpdate()),
            "session/cancel" => L(Raw(sent.First(x => M(x) == "session/prompt")["id"]!, result.DeepClone())), _ => [] }));
        Check(before is { Status: TurnStatus.Unknown, DiagnosticCode: GrokAcp.ToolCall } && after is { Status: TurnStatus.Unknown, DiagnosticCode: GrokAcp.ToolCall },
            $"an answer that gives {what} for the end of a turn with a tool call is Unknown, also as the reply to the request to stop ({before.Status}, {after.Status})");
    }
    // What comes with the last setup answer is seen before the prompt goes out.
    int prompted = 0;
    for (int i = 0; i < 50; i++)
    {
        var (_, sent) = await Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) switch { "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
            "session/set_config_option" => [string.Join("\n", L([Ok(m["id"]!, new JsonObject { ["configOptions"] = Options(TestModel) }), .. Enumerable.Range(0, 20).Select(_ => Chunk("notice")), ToolCallUpdate()]))], _ => [] }), autoModel: false);
        if (sent.Any(x => M(x) == "session/prompt")) prompted++;
    }
    Check(prompted == 0, $"no prompt is sent after a tool call that came with the last setup answer ({prompted} of 50)");
    // Notices behind that answer, in a read of their own. Whether they still come before the prompt is open, but it is the same for all of them.
    int torn = 0;
    for (int i = 0; i < 300; i++)
    {
        var (result, _) = await Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) switch { "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
            "session/set_config_option" => [.. L(Ok(m["id"]!, new JsonObject { ["configOptions"] = Options(TestModel) })), string.Join("\n", L([.. Enumerable.Range(0, 24).Select(_ => Chunk("n"))]))],
            "session/prompt" => L(Chunk("ok"), End(m["id"]!)), _ => [] }), autoModel: false);
        if (result.Answer?.Length is not (2 or 26)) torn++;
    }
    Check(torn == 0, $"notices that arrive in one read are all taken for the answer or none of them ({torn} of 300 torn)");
    // An id that cannot be written back ends the reading like any other line that is not valid.
    foreach (bool answers in new[] { true, false })
    {
        var took = System.Diagnostics.Stopwatch.StartNew();
        var (result, _) = await Run(Script(m => ["{\"jsonrpc\":\"2.0\",\"id\":\"\\ud800\",\"method\":\"fs/read_text_file\"}", .. answers ? L(End(m["id"]!)) : []]));
        Check(result is { Status: TurnStatus.Unknown, DiagnosticCode: GrokAcp.ToolCall } && took.Elapsed < TimeSpan.FromSeconds(3),
            $"a forbidden request whose id is not valid UTF-16 ends the turn at once as Unknown, {(answers ? "with an answer" : "with nothing")} behind it ({result.Status}, {took.Elapsed.TotalSeconds:0.0} s)");
    }
}
// A turn that gives up on an answer leaves no failed task behind.
{
    int unobserved = 0;
    EventHandler<UnobservedTaskExceptionEventArgs> count = (_, _) => Interlocked.Increment(ref unobserved);
    TaskScheduler.UnobservedTaskException += count;
    await Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) == "initialize" ? L(ToolCallUpdate()) : []));
    using (var stop = new CancellationTokenSource(100)) await Run(Script(_ => []), stop.Token);
    for (int i = 0; i < 5; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); await Task.Delay(20); }
    TaskScheduler.UnobservedTaskException -= count;
    Check(unobserved == 0, $"no failed task is left behind when the agent never answers ({unobserved})");
}
// The rules were broken before the setup failed for another reason. That comes first.
{
    var (mismatch, _) = await Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) switch { "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
        "session/set_config_option" => L(ToolCallUpdate(), Ok(m["id"]!, new JsonObject { ["configOptions"] = Options("another-model") })), _ => [] }), autoModel: false);
    Check(mismatch is { Status: TurnStatus.Failed, DiagnosticCode: GrokAcp.ToolCall }, $"a tool call before a setup answer with another model is what the turn reports ({mismatch.DiagnosticCode})");
}

// B2: the 16 KiB bound is Amendment 1's canonical JSON-escaped size (what TurnResult.Validate checks), not raw UTF-8.
async Task<TurnResult> Answering(string text) => await Settles(() => Run(Script(m => L(Chunk(text), End(m["id"]!)))));
var quotes = await Answering(new string('"', 10_000));
Check(quotes is { Status: TurnStatus.Failed, DiagnosticCode: "grok.answer-too-large", Answer: null }, "B2: 10,000 quotes (20,000 escaped bytes) fail grok.answer-too-large");
Check((await Answering(new string('"', GrokAcp.MaxAnswerBytes / 2))) is { Status: TurnStatus.Success, Answer.Length: GrokAcp.MaxAnswerBytes / 2 } &&
      (await Answering(new string('"', GrokAcp.MaxAnswerBytes / 2 + 1))).DiagnosticCode == "grok.answer-too-large",
    "B2: 8,192 quotes (16,384 escaped bytes) pass; 8,193 fail");
Check((await Answering(new string('\u0001', GrokAcp.MaxAnswerBytes / 6 + 1))).DiagnosticCode == "grok.answer-too-large",
    "B2: control characters count at their six-byte \\u00XX escape");
Check((await Answering(new string('x', GrokAcp.MaxAnswerBytes))) is { Status: TurnStatus.Success } &&
      (await Answering(new string('x', GrokAcp.MaxAnswerBytes + 1))).DiagnosticCode == "grok.answer-too-large",
    "B2: 16,384 plain bytes pass; 16,385 fail");
Check((await Answering(new string('é', GrokAcp.MaxAnswerBytes / 2))).Status == TurnStatus.Success &&
      (await Answering(new string('é', GrokAcp.MaxAnswerBytes / 2 + 1))).DiagnosticCode == "grok.answer-too-large",
    "B2: two-byte UTF-8 text is measured in bytes, not characters");
foreach (var text in new[] { "ok", new string('"', 8000), new string('é', 8000) })
{
    var good = await Answering(text);
    bool valid = true; try { good.Validate(); } catch (ContractException) { valid = false; }
    Check(good.Status == TurnStatus.Success && valid, $"B2: every Success the client returns passes TurnResult.Validate ({text.Length} chars)");
}

// B3: a tool or protocol violation survives every later exit; it is never washed out as Cancelled.
Func<JsonObject, List<JsonObject>, Task<IEnumerable<string>?>> ToolThen(CancellationTokenSource cancel, Func<JsonNode, int, IEnumerable<string>?> onCancel)
{
    int cancels = 0;
    return (m, sent) =>
    {
        if (M(m) == "session/prompt") cancel.CancelAfter(80);
        return Task.FromResult(M(m) switch {
            "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
            "session/prompt" => L(ToolCallUpdate()),
            "session/cancel" => onCancel(sent.First(x => M(x) == "session/prompt")["id"]!, ++cancels),
            _ => (IEnumerable<string>?)Array.Empty<string>() });
    };
}
using (var cancel = new CancellationTokenSource())
{
    var r = await Settles(() => Run(ToolThen(cancel, (id, n) => n == 1 ? [] : L(End(id, "cancelled"))), cancel.Token));
    Check(r is { Status: TurnStatus.Failed, DiagnosticCode: GrokAcp.ToolCall }, "B3: a tool call, then a host cancel the agent confirms, stays Failed provider.tool_call");
}
using (var cancel = new CancellationTokenSource())
{
    var r = await Settles(() => Run(ToolThen(cancel, (_, _) => []), cancel.Token));
    Check(r is { Status: TurnStatus.Unknown, DiagnosticCode: GrokAcp.ToolCall }, "B3: a tool call, then a host cancel never confirmed, is Unknown provider.tool_call");
}
using (var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
{
    var r = await Settles(() => Run(ToolThen(new CancellationTokenSource(), (_, _) => null), cancel.Token));
    Check(r is { Status: TurnStatus.Unknown, DiagnosticCode: GrokAcp.ToolCall }, "B3: a tool call, then the stream ends, is Unknown provider.tool_call");
}
using (var cancel = new CancellationTokenSource())
{
    var r = await Settles(() => Run((m, _) =>
    {
        if (M(m) == "session/new") cancel.CancelAfter(50);
        return Task.FromResult<IEnumerable<string>?>(M(m) switch {
            "initialize" => L(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 902, ["method"] = "terminal/create", ["params"] = new JsonObject { ["command"] = "sh" } },
                              Init(m["id"]!)),
            _ => [] });
    }, cancel.Token));
    Check(r is { Status: TurnStatus.Failed, DiagnosticCode: GrokAcp.ToolCall }, "B3: a tool request before the prompt, then a host cancel, is Failed provider.tool_call");
}

// B4: an agent that carries on after a violation is not waited for until the deadline. A second kind of violation follows each
// first one at once, and does not change what the turn is reported for.
foreach (var (name, message) in new (string, JsonObject)[] {
    ("a tool call", ToolCallUpdate()),
    ("a permission request", new() { ["jsonrpc"] = "2.0", ["id"] = 903, ["method"] = "session/request_permission", ["params"] = new JsonObject { ["sessionId"] = Sid } }),
    ("another session", Chunk("injected", "another-session")) })
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    var since = System.Diagnostics.Stopwatch.StartNew();
    var next = name == "another session" ? ToolCallUpdate() : Chunk("injected", "another-session");
    var (r, sent) = await Run((m, _) => Task.FromResult<IEnumerable<string>?>(M(m) switch {
        "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)), "session/prompt" => L(message, next), _ => [] }), deadline.Token);
    Check(r is { Status: TurnStatus.Unknown } && r.DiagnosticCode == (name == "another session" ? "grok.foreign-session" : GrokAcp.ToolCall) &&
        since.Elapsed < TimeSpan.FromSeconds(12), $"B4: {name} an agent carries on after ends the turn within seconds, as Unknown");
    int asked = sent.FindIndex(x => M(x) == "session/cancel"), answered = sent.FindIndex(x => x["id"]?.ToString() == "903");
    Check(sent.Count(x => M(x) == "session/cancel") == 1 && (message["id"] is null || answered >= 0 && answered < asked), $"B4: after {name} the agent gets its answer and is asked once to stop");
}
Check((await Settles(() => Run(Script(m => ["{\"jsonrpc\":\"2.0\",\"method\":\"x\",\"method\":\"y\"}", End(m["id"]!).ToJsonString()])))) is { Status: TurnStatus.Unknown, DiagnosticCode: "grok.malformed" },
    "N2: a message that repeats a key is Unknown grok.malformed at once, not a faulted reader left to the deadline");

// S1: the answer buffer is bounded while streaming, and the client asks the agent to stop once over the cap.
{
    var toAgent = new PipeStream(); var fromAgent = new PipeStream();
    var session = new GrokAcp.Session(toAgent, fromAgent) { SessionId = Sid };
    var probe = session.Call("session/prompt", new JsonObject(), default);
    for (int i = 0; i < 20; i++) fromAgent.Feed(Encoding.UTF8.GetBytes(Chunk(new string('y', 200_000)).ToJsonString() + "\n"));
    fromAgent.Feed(Encoding.UTF8.GetBytes(Ok(1, new JsonObject()).ToJsonString() + "\n"));
    await probe.WaitAsync(TimeSpan.FromSeconds(30));
    int buffered = session.Answer.Length; string? violation = session.Violation;
    await session.DisposeAsync();
    toAgent.Complete();
    var lines = new List<string>(); using (var read = new StreamReader(toAgent)) while (await read.ReadLineAsync() is { } line) lines.Add(line);
    Check(buffered <= GrokAcp.MaxAnswerBytes && violation == "grok.answer-too-large",
        $"S1: 20 x 200 KB chunks buffer at most {GrokAcp.MaxAnswerBytes} characters (buffered {buffered})");
    Check(lines.Count(l => l.Contains("\"session/cancel\"")) == 1, "S1: the first chunk over the cap sends session/cancel once");
}
var flood = await Settles(() => Run((m, sent) => Task.FromResult<IEnumerable<string>?>(M(m) switch {
    "initialize" => L(Init(m["id"]!)), "session/new" => L(New(m["id"]!)),
    "session/prompt" => L(Chunk(new string('y', 10_000)), Chunk(new string('y', 10_000))),
    "session/cancel" => L(End(sent.First(x => M(x) == "session/prompt")["id"]!, "cancelled")), _ => [] })));
Check(flood is { Status: TurnStatus.Failed, DiagnosticCode: "grok.answer-too-large" }, "S1: an over-cap stream the agent stops on request is Failed grok.answer-too-large");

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
    (Forge.Enrollment(false, true, true, "1.0.92", true), "grok.permission-not-established"), (Forge.Enrollment(true, false, true, "1.0.92", true), "grok.subscription-login-not-verified"),
    (Forge.Enrollment(true, true, false, "1.0.92", true), "grok.paid-route-not-excluded"), (Forge.Enrollment(true, true, true, "1.0.92", true), "grok.client-not-verified") })
{
    var seat = GrokAdapter.ForWindowsSeat(native, e, Approved, launcher, null, new TestHold());
    Check((await seat.InvokeAsync(Turn(native), default)).DiagnosticCode == code && !(await seat.DiscoverAsync(default)).Enabled &&
          await seat.HealthAsync(default) == ProviderHealth.Denied, "native route refused: " + code);
}
Check(GrokAdapter.VerifiedClientVersion is null && launcher.Calls == 1, "no client is verified, so no native turn can reach a launcher");

// ---- Usage-limit hold: after a usage-limit stop the seat launches nothing more, in any room, until the host releases it
// in its durable store. The native factories require that store; only the fixture route may keep it in memory. ----
{
    var second = Guid.NewGuid();
    GrokRoomPolicy? Both(Guid id) => id == room || id == second ? new(id, true, true) : null;
    var store = new TestHold();
    var limited = new FakeLauncher { Status = TurnStatus.UsageLimited };
    var held = new GrokAdapter(registration, Both, limited, null, store);
    Check((await held.InvokeAsync(Turn(registration), default)) is { Status: TurnStatus.UsageLimited, DiagnosticCode: "grok.usage-limit" } && store.Held && held.UsageHeld &&
          await held.HealthAsync(default) == ProviderHealth.UsageLimited, "usage hold: a usage-limit stop is recorded in the host's store and health reports UsageLimited");
    limited.Status = TurnStatus.Success;
    Check((await held.InvokeAsync(Turn(registration), default)) is { Status: TurnStatus.UsageLimited, DiagnosticCode: "grok.usage-hold" } &&
          (await held.InvokeAsync(Turn(registration, second), default)) is { Status: TurnStatus.UsageLimited, DiagnosticCode: "grok.usage-hold" } && limited.Calls == 1,
        "usage hold: later turns, in this room or another, are deferred as UsageLimited without launching (no probe of a spent pool)");
    store.Recover();
    Check(!held.UsageHeld && (await held.InvokeAsync(Turn(registration), default)) is { Status: TurnStatus.Success } && limited.Calls == 2,
        "usage hold: only the host's release in its store lets the next turn launch");
    var restored = new FakeLauncher();
    Check((await new GrokAdapter(registration, Both, restored, null, new TestHold { Held = true }).InvokeAsync(Turn(registration), default)) is { DiagnosticCode: "grok.usage-hold" } &&
          restored.Calls == 0, "usage hold: a new adapter over a store that already holds (a restart) launches nothing");
    var broken = new GrokAdapter(registration, Both, restored, null, new TestHold { FailRead = true });
    Check((await broken.InvokeAsync(Turn(registration), default)) is { DiagnosticCode: "grok.usage-hold" } && restored.Calls == 0 &&
          await broken.HealthAsync(default) == ProviderHealth.UsageLimited, "usage hold: a store that cannot be read counts as held, so nothing launches");
    var unrecorded = new TestHold { FailEnd = true };
    var limitedAgain = new FakeLauncher { Status = TurnStatus.UsageLimited };
    var latching = new GrokAdapter(registration, Both, limitedAgain, null, unrecorded);
    Check((await latching.InvokeAsync(Turn(registration), default)).Status == TurnStatus.UsageLimited && !unrecorded.Held &&
          (await latching.InvokeAsync(Turn(registration), default)) is { DiagnosticCode: "grok.usage-hold" } && limitedAgain.Calls == 1,
        "usage hold: if the store fails to record the hold, the adapter still never launches again");
    // Codex's reproduction: a new adapter over the same store (a restart) must not launch either, until host recovery.
    var afterRestart = new FakeLauncher();
    var rebuilt = new GrokAdapter(registration, Both, afterRestart, null, unrecorded);
    Check(unrecorded.Pending.Count == 1 && (await rebuilt.InvokeAsync(Turn(registration), default)) is { Status: TurnStatus.UsageLimited, DiagnosticCode: "grok.usage-hold" } &&
          afterRestart.Calls == 0 && await rebuilt.HealthAsync(default) == ProviderHealth.UsageLimited,
        "usage hold: after a failed hold write, a reconstructed adapter over the same store launches nothing (zero launches)");
    unrecorded.Recover();
    Check((await rebuilt.InvokeAsync(Turn(registration), default)) is { Status: TurnStatus.Success } && afterRestart.Calls == 1,
        "usage hold: only the host's explicit recovery of the store lets the reconstructed seat launch again");
    var noBegin = new TestHold { FailBegin = true };
    var unbegun = new FakeLauncher();
    Check((await new GrokAdapter(registration, Both, unbegun, null, noBegin).InvokeAsync(Turn(registration), default)) is { DiagnosticCode: "grok.usage-hold-unavailable" } &&
          unbegun.Calls == 0, "usage hold: if the launch cannot be recorded as begun, nothing is launched");
    var crashed = new TestHold();
    crashed.Pending[Guid.NewGuid()] = Guid.NewGuid();
    Check((await new GrokAdapter(registration, Both, unbegun, null, crashed).InvokeAsync(Turn(registration), default)) is { DiagnosticCode: "grok.usage-hold" } &&
          unbegun.Calls == 0, "usage hold: a launch an earlier process began and never ended (a crash) holds the seat until recovery");
    var cleanEnds = new TestHold();
    Check((await new GrokAdapter(registration, Both, unbegun, null, cleanEnds).InvokeAsync(Turn(registration), default)).Status == TurnStatus.Success &&
          cleanEnds.Pending.Count == 0 && (await new GrokAdapter(registration, Both, unbegun, null, cleanEnds).InvokeAsync(Turn(registration), default)).Status == TurnStatus.Success,
        "usage hold: a completed turn records its end, so a reconstructed adapter is not held");
    var slowHold = new TestHold();
    var slow = new HangingLauncher();
    var concurrent = new GrokAdapter(registration, Both, slow, null, slowHold);
    using (var cancelSlow = new CancellationTokenSource())
    {
        var first = concurrent.InvokeAsync(Turn(registration), cancelSlow.Token);
        await slow.Started.Task;
        Check(slowHold.Pending.Count == 1 && !concurrent.UsageHeld, "usage hold: this adapter's own launch in flight does not hold it");
        cancelSlow.Cancel();
        Check((await first).Status == TurnStatus.Cancelled && slowHold.Pending.Count == 0, "usage hold: a cancelled launch records its end");
    }
    // An uncertain ending may have left a client running, so neither this adapter nor a reconstructed one starts another.
    foreach (var (uncertain, name) in new (ITurnLauncher, string)[] { (new FakeLauncher { Status = TurnStatus.Unknown }, "an Unknown turn"), (new FaultingLauncher(), "a launch that throws") })
    {
        var openHold = new TestHold();
        var unsure = new GrokAdapter(registration, Both, uncertain, null, openHold);
        TurnStatus? ending = null;
        try { ending = (await unsure.InvokeAsync(Turn(registration), default)).Status; } catch (IOException) { }
        var never = new FakeLauncher();
        Check(ending == (uncertain is FakeLauncher ? TurnStatus.Unknown : null) && openHold.Pending.Count == 1 && !openHold.Held && unsure.UsageHeld &&
              (await unsure.InvokeAsync(Turn(registration), default)) is { DiagnosticCode: "grok.usage-hold" } &&
              (await new GrokAdapter(registration, Both, never, null, openHold).InvokeAsync(Turn(registration), default)) is { DiagnosticCode: "grok.usage-hold" } && never.Calls == 0,
            "usage hold: " + name + " stays unended and holds the seat until recovery");
        openHold.Recover();
        Check((await new GrokAdapter(registration, Both, never, null, openHold).InvokeAsync(Turn(registration), default)).Status == TurnStatus.Success,
            "usage hold: after the host's recovery from " + name + " a reconstructed seat launches again");
    }
    var refusedPrompt = new TestHold();
    var refusing = new GrokAdapter(registration, Both, new FakeLauncher { Status = TurnStatus.Denied }, null, refusedPrompt);
    Check((await refusing.InvokeAsync(Turn(registration), default)).Status == TurnStatus.Denied && refusedPrompt.Pending.Count == 0 && !refusing.UsageHeld,
        "usage hold: a turn the launcher refused holds nothing");
    // Codex's case: the store commits the admission and loses its acknowledgement. Neither this adapter nor a
    // reconstructed one launches until the host recovers the store.
    var lostAck = new TestHold { LoseAdmitAckOnce = true };
    var afterLostAck = new FakeLauncher();
    var sameInstance = new GrokAdapter(registration, Both, afterLostAck, null, lostAck);
    Check((await sameInstance.InvokeAsync(Turn(registration), default)) is { Status: TurnStatus.UsageLimited, DiagnosticCode: "grok.usage-hold-unavailable" } &&
          (await sameInstance.InvokeAsync(Turn(registration), default)) is { DiagnosticCode: "grok.usage-hold" } && afterLostAck.Calls == 0 && lostAck.Pending.Count == 1,
        "usage hold: an admission committed with a lost acknowledgement holds the same adapter (zero launches)");
    var reconstructed = new GrokAdapter(registration, Both, afterLostAck, null, lostAck);
    Check((await reconstructed.InvokeAsync(Turn(registration), default)) is { DiagnosticCode: "grok.usage-hold" } && afterLostAck.Calls == 0 &&
          await reconstructed.HealthAsync(default) == ProviderHealth.UsageLimited,
        "usage hold: the unresolved admission also holds a reconstructed adapter (zero launches)");
    lostAck.Recover();
    Check((await reconstructed.InvokeAsync(Turn(registration), default)).Status == TurnStatus.Success && afterLostAck.Calls == 1 && lostAck.Pending.Count == 0,
        "usage hold: after the host's explicit recovery the reconstructed seat launches again");
    // Codex's End race: turn 1 stops UsageLimited and its End fails while turn 2 is inside its admission. End and its failure
    // latch take the admission gate, so turn 1's completion waits for turn 2's decision; afterwards no turn launches.
    {
        var endRace = new TestHold { FailQuotaEnd = true };
        var gated = new GatedLauncher();
        var shared = new GrokAdapter(registration, Both, gated, null, endRace);
        var turn1 = shared.InvokeAsync(Turn(registration), default);
        await gated.FirstStarted.Task;
        var inside = new ManualResetEventSlim(); var release = new ManualResetEventSlim();
        endRace.BeforeAdmit = () => { inside.Set(); release.Wait(TimeSpan.FromSeconds(10)); };
        var turn2 = Task.Run(() => shared.InvokeAsync(Turn(registration), default));
        inside.Wait(TimeSpan.FromSeconds(10));
        gated.ReleaseFirst.SetResult();
        bool turn1Waited = await Task.WhenAny(turn1, Task.Delay(300)) != turn1;
        endRace.BeforeAdmit = null;
        release.Set();
        var r2 = await turn2; var r1 = await turn1;
        Check(turn1Waited && r1.Status == TurnStatus.UsageLimited && r2.Status == TurnStatus.Success && gated.Calls == 2 && shared.UsageHeld &&
              (await shared.InvokeAsync(Turn(registration), default)) is { DiagnosticCode: "grok.usage-hold" } && gated.Calls == 2,
            "usage hold: a failed End waits for an admission already deciding, then holds the seat; no later turn launches");
        var endFirst = new TestHold { FailQuotaEnd = true };
        var gated2 = new GatedLauncher();
        var seat = new GrokAdapter(registration, Both, gated2, null, endFirst);
        var first = seat.InvokeAsync(Turn(registration), default);
        await gated2.FirstStarted.Task;
        gated2.ReleaseFirst.SetResult();
        Check((await first).Status == TurnStatus.UsageLimited && await seat.HealthAsync(default) == ProviderHealth.UsageLimited &&
              (await seat.InvokeAsync(Turn(registration), default)) is { DiagnosticCode: "grok.usage-hold" } && gated2.Calls == 1 && endFirst.Pending.Count == 1,
            "usage hold: a quota stop whose End fails prevents every later reservation from launching (one launch in total)");
        Check(LatchAudit.LatchTouchers(typeof(GrokAdapter), writesOnly: false).SequenceEqual(["GrokAdapter.Latch", "GrokAdapter.get_UsageHeld"]) &&
              LatchAudit.LatchTouchers(typeof(GrokAdapter), writesOnly: true).SequenceEqual(["GrokAdapter.Latch"]),
            "usage hold audit: only Latch writes the latch and only UsageHeld reads it, both under the admission gate");
    }
    // Codex's overlapping case on one adapter: B's admission commits and loses its acknowledgement while A waits to be
    // admitted. A must be refused with zero launches.
    {
        var overlapping = new TestHold { LoseAdmitAckOnce = true };
        var inside = new ManualResetEventSlim(); var release = new ManualResetEventSlim();
        int calls = 0;
        overlapping.BeforeAdmit = () => { if (Interlocked.Increment(ref calls) == 1) { inside.Set(); release.Wait(TimeSpan.FromSeconds(10)); } };
        var both = new FakeLauncher();
        var shared = new GrokAdapter(registration, Both, both, null, overlapping);
        var b = Task.Run(() => shared.InvokeAsync(Turn(registration), default));
        inside.Wait(TimeSpan.FromSeconds(10));
        var a = Task.Run(() => shared.InvokeAsync(Turn(registration), default));
        await Task.Delay(200);
        bool aWaited = !a.IsCompleted;
        release.Set();
        var bResult = await b; var aResult = await a;
        Check(aWaited && bResult is { DiagnosticCode: "grok.usage-hold-unavailable" } && aResult is { Status: TurnStatus.UsageLimited, DiagnosticCode: "grok.usage-hold" } &&
              both.Calls == 0 && overlapping.Pending.Count == 1 && calls == 1,
            "usage hold: a turn waiting while another turn's admission becomes uncertain is refused with zero launches (one adapter, two turns)");
    }
    // Inline finding at GrokAdapter.cs:185: the launch timeout is built from the time remaining after the admission write.
    {
        var slowAdmit = new TestHold();
        slowAdmit.BeforeAdmit = () => Thread.Sleep(1500);
        var hangs = new HangingLauncher();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var pending = new GrokAdapter(registration, Both, hangs, null, slowAdmit).InvokeAsync(
            new(room, Guid.NewGuid(), registration.AgentId, 1, TurnPurpose.InitialAssessment, RoomMode.Roundtable, "critic", new([], false, null),
                DateTimeOffset.UtcNow.AddSeconds(2), []), default);
        var outcome = await pending.WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : new TurnResult(TurnStatus.Unknown, null, null, "test.hung", []));
        Check(outcome.Status == TurnStatus.TimedOut && timer.Elapsed < TimeSpan.FromSeconds(2.8) && slowAdmit.Pending.Count == 0,
            "deadline: after a slow admission write the turn times out at its own deadline (about 2 s after start), not 2 s after the write (3.5 s)");
    }
    // Codex's race: a hold commits after the first read and before the admission. Admission is atomic: zero launches.
    var raced = new TestHold();
    raced.BeforeAdmit = () => raced.Held = true;
    var racing = new FakeLauncher();
    Check((await new GrokAdapter(registration, Both, racing, null, raced).InvokeAsync(Turn(registration), default)) is { Status: TurnStatus.UsageLimited, DiagnosticCode: "grok.usage-hold" } &&
          racing.Calls == 0 && raced.Pending.Count == 0, "usage hold: a hold committed between the first read and the admission stops the turn with zero launches");
    var foreignLaunch = new TestHold();
    foreignLaunch.BeforeAdmit = () => foreignLaunch.Pending[Guid.NewGuid()] = Guid.NewGuid();
    Check((await new GrokAdapter(registration, Both, racing, null, foreignLaunch).InvokeAsync(Turn(registration), default)) is { DiagnosticCode: "grok.usage-hold" } && racing.Calls == 0,
        "usage hold: another adapter's unended launch recorded before the admission stops the turn with zero launches");
    var manual = new ManualClock(DateTimeOffset.UtcNow);
    var slowWrite = new TestHold();
    slowWrite.BeforeAdmit = () => manual.Now += TimeSpan.FromMinutes(10);
    Check((await new GrokAdapter(registration, Both, racing, manual, slowWrite).InvokeAsync(Turn(registration), default)) is { Status: TurnStatus.TimedOut } &&
          racing.Calls == 0 && slowWrite.Pending.Count == 0,
        "usage hold: a turn whose deadline passed during the admission write times out with zero launches, and its end is recorded");
    using (var late = new CancellationTokenSource())
    {
        var cancelling = new TestHold();
        cancelling.BeforeAdmit = late.Cancel;
        Check((await new GrokAdapter(registration, Both, racing, null, cancelling).InvokeAsync(Turn(registration), late.Token)) is { Status: TurnStatus.Cancelled } &&
              racing.Calls == 0 && cancelling.Pending.Count == 0, "usage hold: a turn cancelled during the admission write launches nothing, and its end is recorded");
    }
    var signin = new FakeLauncher { Status = TurnStatus.AuthRequired };
    var unheld = new GrokAdapter(registration, Both, signin);
    Check((await unheld.InvokeAsync(Turn(registration), default)) is { Status: TurnStatus.AuthRequired } && !unheld.UsageHeld &&
          (await unheld.InvokeAsync(Turn(registration), default)) is { Status: TurnStatus.AuthRequired } && signin.Calls == 2,
        "usage hold: a sign-in stop is not a usage hold");
    var disabled = new GrokAdapter(registration with { Enabled = false }, Both, limited, null, new TestHold { Held = true });
    Check(await disabled.HealthAsync(default) == ProviderHealth.Denied && (await disabled.InvokeAsync(Turn(registration), default)).Status == TurnStatus.Denied,
        "usage hold: a refused seat still reports Denied, ahead of any hold");
    var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
    bool nullRefused;
    try { GrokAdapter.ForWindowsSeat(native, Forge.Enrollment(true, true, true, null, true), Both, limited, null, null!); nullRefused = false; }
    catch (ArgumentNullException) { nullRefused = true; }
    Check(nullRefused && new[] { "ForWindowsSeat", "ForPilotSeat" }.All(n => typeof(GrokAdapter).GetMethod(n, flags)!.GetParameters()
              .Single(p => p.ParameterType == typeof(IGrokUsageHold)) is { HasDefaultValue: false }),
        "usage hold: the native seat factories require the host's store, with no default and no null");
}

// ---- Enrollment evidence (Enrollment.cs) and acceptance tooling (Acceptance.cs) ----
await Enrollment.Run(Check);
Acceptance.Run(Check);

Console.WriteLine($"{passes} Grok checks passed");

// An in-memory one-way byte pipe.
sealed class PipeStream : Stream
{
    readonly Channel<byte[]> chunks = Channel.CreateUnbounded<byte[]>();
    byte[] current = []; int offset;
    // Sees each write first, and may refuse it.
    public Action<string>? Writing;
    // Once set, a write that has arrived ends only with this.
    public Task? Ends;
    // Once set, the other end reads no more until this ends.
    public Task? Full;
    public void Feed(byte[] data) => chunks.Writer.TryWrite(data);
    public void Complete() => chunks.Writer.TryComplete();
    public override bool CanRead => true; public override bool CanWrite => true; public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException(); public override long Position { get => 0; set => throw new NotSupportedException(); }
    public override void Flush() { }
    // At once, as the write: a client under Steps is idle only when it waits for an answer.
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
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
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Full is { IsCompleted: false } full) return Later(full, buffer.ToArray());
        Writing?.Invoke(Encoding.UTF8.GetString(buffer.Span)); Feed(buffer.ToArray()); return Ends is { } ends ? new(ends) : ValueTask.CompletedTask;
    }
    async ValueTask Later(Task full, byte[] line) { await full; Writing?.Invoke(Encoding.UTF8.GetString(line)); Feed(line); }
    public override long Seek(long o, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

sealed class FakeLauncher : ITurnLauncher
{
    public int Calls;
    public TurnStatus Status = TurnStatus.Success;
    public Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation)
    {
        Calls++;
        return Task.FromResult(Status switch {
            TurnStatus.Success => new TurnResult(TurnStatus.Success, "fixture answer", null, null, []),
            TurnStatus.UsageLimited => new TurnResult(TurnStatus.UsageLimited, null, null, "grok.usage-limit", []),
            var other => new TurnResult(other, null, null, "grok.auth", []) });
    }
}

sealed class ScriptedLauncher(Func<CancellationToken, Task<TurnResult>> turn) : ITurnLauncher
{
    public int Calls;
    public TurnResult? Last;
    public async Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation) { Calls++; return Last = await turn(cancellation); }
}

sealed class FaultingLauncher : ITurnLauncher
{
    public Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation) => throw new IOException("the launcher failed");
}

sealed class HangingLauncher : ITurnLauncher
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation)
    {
        Started.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellation);
        throw new InvalidOperationException("unreachable");
    }
}

sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now = start;
    public override DateTimeOffset GetUtcNow() => Now;
}

// First launch waits for ReleaseFirst and then stops UsageLimited; later launches succeed at once.
sealed class GatedLauncher : ITurnLauncher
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
            return new TurnResult(TurnStatus.UsageLimited, null, null, "grok.usage-limit", []);
        }
        return new TurnResult(TurnStatus.Success, "fixture answer", null, null, []);
    }
}

// Audit: the latch field is touched by exactly two members, the UsageHeld getter (the one reader) and Latch (the one
// writer), both under the admission gate. Scans the IL of the adapter and its compiler-generated types for
// ldfld/ldflda/stfld of the field.
static class LatchAudit
{
    internal static string[] LatchTouchers(Type adapter, bool writesOnly)
    {
        var field = adapter.GetField("latched", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var token = BitConverter.GetBytes(field.MetadataToken);
        const System.Reflection.BindingFlags All = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;
        var found = new List<string>();
        foreach (var method in adapter.Assembly.GetTypes().Where(t => t == adapter || t.DeclaringType == adapter)
                     .SelectMany(t => t.GetMethods(All).Cast<System.Reflection.MethodBase>().Concat(t.GetConstructors(All))))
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
