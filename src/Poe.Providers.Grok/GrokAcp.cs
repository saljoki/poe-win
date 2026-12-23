using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Poe.Contracts;

namespace Poe.Providers.Grok;

// The fixed launch and the client side of one Rooms turn over the Agent Client Protocol (ACP, protocolVersion 1) that
// `grok agent stdio` speaks: JSON-RPC 2.0, one message per line, on the child's stdin and stdout. Docs:
// https://docs.grok.com/build/cli/headless-scripting (ACP section) and https://agentclientprotocol.com.
public static class GrokAcp
{
    public const int ProtocolVersion = 1;
    public const int MaxLineBytes = 1024 * 1024, MaxAnswerBytes = 16 * 1024;
    public const string ToolCall = "provider.tool_call";
    static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(5);

    // No --always-approve: every permission request reaches this client, which rejects it. --no-auto-update keeps the
    // pinned client from replacing itself during automated use, as the docs advise for ACP in scripts.
    public static IReadOnlyList<string> Arguments() => ["--no-auto-update", "agent", "stdio"];

    // Only the native login profile, OS paths and locale reach the CLI. XAI_API_KEY (and any other xAI or proxy setting)
    // is dropped: a key would switch the CLI from the subscription to pay-per-token API billing.
    public static readonly ImmutableArray<string> KeptEnvironment = ["APPDATA","LOCALAPPDATA","USERPROFILE","HOME","USERNAME","USERDOMAIN",
        "SystemRoot","SystemDrive","WINDIR","ComSpec","TEMP","TMP","TMPDIR","PATH","PATHEXT","LANG","LC_ALL","PROGRAMDATA","ProgramFiles"];

    public static void FilterEnvironment(IDictionary<string, string?> environment)
    {
        foreach (string name in environment.Keys.ToArray())
            if (!KeptEnvironment.Contains(name, StringComparer.OrdinalIgnoreCase)) environment.Remove(name);
    }

    static TurnResult Stop(TurnStatus status, string? code) => new(status, null, null, code, []);

    // Classifies an error's message text into a fixed code, never echoing the text (it may hold account details).
    internal static TurnResult Classify(string? message, bool afterPrompt)
    {
        string text = (message ?? "").ToLowerInvariant();
        if (text.Contains("auth") || text.Contains("sign in") || text.Contains("login") || text.Contains("unauthorized"))
            return Stop(TurnStatus.AuthRequired, "grok.auth");
        if (text.Contains("usage limit") || text.Contains("rate limit") || text.Contains("quota") || text.Contains("weekly") || text.Contains("credits"))
            return Stop(TurnStatus.UsageLimited, "grok.usage-limit");
        return Stop(TurnStatus.Failed, afterPrompt ? "grok.turn-error" : "grok.setup-error");
    }

    /// <summary>
    /// Drives one fresh session for one prompt. toAgent is the child's stdin; fromAgent its stdout. Before the prompt is
    /// sent a failure is a clean refusal; after it, anything unverified is Unknown. The session ID never leaves.
    /// </summary>
    public static async Task<TurnResult> RunAsync(Stream toAgent, Stream fromAgent, string cwd, string prompt, string model, CancellationToken cancellation)
    {
        if (model is not { Length: > 0 and <= 64 }) return Stop(TurnStatus.Failed, "grok.setup.model-unverifiable");
        var session = new Session(toAgent, fromAgent);
        bool prompted = false;
        try
        {
            var init = await session.Call("initialize", new JsonObject {
                ["protocolVersion"] = ProtocolVersion,
                ["clientCapabilities"] = new JsonObject { ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false }, ["terminal"] = false }
            }, cancellation);
            if (init.Error is { } initError) return Classify(initError, false);
            // Every result is untrusted: anything but an object holding the exact integer is refused, never indexed or converted.
            if (init.Result is not JsonObject initResult || initResult["protocolVersion"] is not JsonValue version ||
                version.GetValueKind() != JsonValueKind.Number || !version.TryGetValue(out int agreed) || agreed != ProtocolVersion)
                return Stop(TurnStatus.Failed, "grok.setup.protocol-version");

            var created = await session.Call("session/new", new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }, cancellation);
            if (created.Error is { } newError) return Classify(newError, false);
            if (created.Result is not JsonObject createdResult || createdResult["sessionId"] is not JsonValue id ||
                id.GetValueKind() != JsonValueKind.String || id.GetValue<string>() is not { Length: > 0 and <= 256 } sessionId)
                return Stop(TurnStatus.Failed, "grok.setup.session");
            session.SessionId = sessionId;

            // The turn is bound to the reviewed model before any prompt: the model is selected explicitly through the
            // session's standard ACP config option, and the complete option list returned must report it as current.
            // A session that offers no model option, reports another model or cannot be read sends no prompt. Docs:
            // https://github.com/xai-org/grok-build/blob/main/crates/codegen/xai-grok-pager/docs/user-guide/15-agent-mode.md#session-config-options
            if (CurrentModel(createdResult["configOptions"]) is null) return Stop(TurnStatus.Failed, "grok.setup.model-unverifiable");
            var selected = await session.Call("session/set_config_option", new JsonObject {
                ["sessionId"] = sessionId, ["configId"] = "model", ["value"] = new JsonObject { ["value"] = model } }, cancellation);
            if (selected.Error is { } selectError) return Classify(selectError, false);
            string? current = CurrentModel(selected.Result is JsonObject options ? options["configOptions"] : selected.Result);
            if (current != model) return Stop(TurnStatus.Failed, current is null ? "grok.setup.model-unverifiable" : "grok.setup.model-mismatch");
            if (session.Violation is { } early) return Stop(TurnStatus.Failed, early);

            prompted = true;
            var pending = session.Call("session/prompt", new JsonObject {
                ["sessionId"] = sessionId, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prompt })
            }, CancellationToken.None);
            Reply reply;
            try
            {
                await Task.WhenAny(pending, session.Violated).WaitAsync(cancellation);
                // A turn that is already lost waits only as long for the agent to stop as a cancelled one does.
                reply = await pending.WaitAsync(session.Violation is null ? Timeout.InfiniteTimeSpan : CancelGrace, cancellation);
            }
            catch (TimeoutException) { return Stop(TurnStatus.Unknown, session.Violation); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // Ask the agent to stop and wait briefly for it to confirm; only a confirmed stop is Cancelled.
                // An agent that has already gone cannot be asked, but what it said before is still read.
                try { await session.Notify("session/cancel", new JsonObject { ["sessionId"] = sessionId }); }
                catch (AcpStreamException) { }
                // A tool or protocol violation outlives the cancel: a confirmed stop is Failed with it, an unconfirmed one Unknown with it.
                try { reply = await pending.WaitAsync(CancelGrace); }
                catch (TimeoutException) { return Stop(TurnStatus.Unknown, session.Violation ?? "grok.cancel-unconfirmed"); }
                bool confirmed = reply.Error is null && StopReason(reply.Result) == "cancelled";
                if (session.Violation is { } breach) return Stop(confirmed ? TurnStatus.Failed : TurnStatus.Unknown, breach);
                if (confirmed) return Stop(TurnStatus.Cancelled, null);
                // A usage limit answers the prompt and holds the account, so the adapter must hear of it. The launcher still ends the
                // process, or reports Unknown itself. No other error confirms the stop.
                return reply.Error is { } late && Classify(late, true) is { Status: TurnStatus.UsageLimited } limit ? limit : Stop(TurnStatus.Unknown, "grok.cancel-unconfirmed");
            }
            if (session.Violation is { } violation) return Stop(TurnStatus.Failed, violation);
            if (reply.Error is { } promptError) return Classify(promptError, true);
            string answer = session.Answer.ToString();
            return StopReason(reply.Result) switch {
                "end_turn" when answer.Trim().Length == 0 => Stop(TurnStatus.Failed, "grok.empty-answer"),
                "end_turn" => Answered(answer),
                "max_tokens" or "max_turn_requests" => Stop(TurnStatus.Failed, "grok.turn-limit"),
                "refusal" => Stop(TurnStatus.Failed, "grok.refusal"),
                // The agent says it was cancelled, but this client never asked: whether it acted is unknown.
                "cancelled" => Stop(TurnStatus.Unknown, "grok.cancelled-unrequested"),
                _ => Stop(TurnStatus.Unknown, "grok.unknown-stop") };
        }
        catch (AcpStreamException e) { return Stop(prompted ? TurnStatus.Unknown : TurnStatus.Failed, session.Violation ?? e.Code); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { return session.Violation is { } breach ? Stop(TurnStatus.Failed, breach) : Stop(TurnStatus.Cancelled, null); }
        finally { await session.DisposeAsync(); }
    }

    // The current value of the one config option whose id is "model", from an ACP configOptions array; null when the list
    // is not an array, holds no such option or more than one, or its current value is not a non-empty string.
    internal static string? CurrentModel(JsonNode? configOptions)
    {
        if (configOptions is not JsonArray list || list.Count > 64) return null;
        var models = list.OfType<JsonObject>().Where(o => o["id"] is JsonValue id && id.GetValueKind() == JsonValueKind.String && id.GetValue<string>() == "model").ToArray();
        if (models.Length != 1 || models[0]["currentValue"] is not JsonValue value || value.GetValueKind() != JsonValueKind.String) return null;
        return value.GetValue<string>() is { Length: > 0 and <= 64 } model ? model : null;
    }

    // The stop reason when the result is an object holding a string; anything else is no stop reason (so Unknown).
    static string? StopReason(JsonNode? result) =>
        result is JsonObject reply && reply["stopReason"] is JsonValue reason && reason.GetValueKind() == JsonValueKind.String ? reason.GetValue<string>() : null;

    // The answer must pass the same check the room applies (Amendment 1: at most 16 KiB of canonical JSON-escaped UTF-8,
    // valid UTF-16). A Success that TurnResult.Validate would reject is settled here as a clean failure instead.
    static TurnResult Answered(string answer)
    {
        var result = new TurnResult(TurnStatus.Success, answer, null, null, []);
        try { result.Validate(); return result; }
        catch (ContractException e) { return Stop(TurnStatus.Failed, e.Code == ErrorCode.TooLarge ? "grok.answer-too-large" : "grok.answer-invalid"); }
    }

    sealed class AcpStreamException(string code) : Exception(code) { public string Code { get; } = code; }
    internal readonly record struct Reply(JsonNode? Result, string? Error);

    // One JSON-RPC connection. Reads every agent message; answers the agent's own requests (permission: reject once;
    // anything else: method not found) and records a tool attempt as a violation that fails the turn.
    internal sealed class Session : IAsyncDisposable
    {
        readonly Stream output;
        readonly StreamReader input;
        readonly SemaphoreSlim writeGate = new(1, 1);
        readonly Dictionary<int, TaskCompletionSource<Reply>> waiting = [];
        readonly CancellationTokenSource stopReading = new();
        readonly Task reader;
        int nextId;
        internal string? SessionId;
        internal readonly StringBuilder Answer = new();
        internal string? Violation;
        readonly TaskCompletionSource violated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Violated => violated.Task;

        internal Session(Stream toAgent, Stream fromAgent)
        {
            output = toAgent;
            input = new StreamReader(fromAgent, new UTF8Encoding(false, true), false, 4096, leaveOpen: true);
            reader = Task.Run(ReadLoop);
        }

        async Task Write(JsonObject message)
        {
            byte[] line = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
            await writeGate.WaitAsync();
            try { await output.WriteAsync(line); await output.FlushAsync(); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { throw new AcpStreamException("grok.stream-closed"); }
            finally { writeGate.Release(); }
        }

        internal async Task<Reply> Call(string method, JsonObject parameters, CancellationToken cancellation)
        {
            var done = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
            int id;
            lock (waiting) { id = ++nextId; waiting[id] = done; }
            await Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
            return await done.Task.WaitAsync(cancellation);
        }

        internal Task Notify(string method, JsonObject parameters) =>
            Write(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters });

        void FailAll(string code)
        {
            lock (waiting) { foreach (var w in waiting.Values) w.TrySetException(new AcpStreamException(code)); waiting.Clear(); }
        }

        async Task ReadLoop()
        {
            try
            {
                while (true)
                {
                    string? line = await ReadLine();
                    if (line is null) { FailAll("grok.no-result"); return; }
                    if (line.Length == 0) continue;
                    JsonObject message;
                    try { message = JsonNode.Parse(line) as JsonObject ?? throw new JsonException(); }
                    catch (JsonException) { FailAll("grok.malformed"); return; }
                    await Handle(message);
                }
            }
            catch (AcpStreamException e) { FailAll(e.Code); }
            // System.Text.Json throws InvalidOperationException (which includes ObjectDisposedException) for a string escape that
            // is not valid UTF-16, and ArgumentException for a repeated key. Either ends the read like any other malformed line.
            catch (Exception e) when (e is IOException or DecoderFallbackException or InvalidOperationException or ArgumentException or OperationCanceledException) { FailAll("grok.malformed"); }
        }

        async Task<string?> ReadLine()
        {
            var line = new StringBuilder();
            var one = new char[1];
            while (true)
            {
                int read = await input.ReadAsync(one.AsMemory(), stopReading.Token);
                if (read == 0) return line.Length == 0 ? null : throw new AcpStreamException("grok.malformed");
                if (one[0] == '\n') return line.ToString().TrimEnd('\r');
                line.Append(one[0]);
                if (line.Length > MaxLineBytes) throw new AcpStreamException("grok.line-too-long");
            }
        }

        // The first violation decides the turn. The agent gets its answer, if it asked for one, and is asked once to stop.
        async Task Violate(string code, JsonObject? answer = null)
        {
            bool first = Violation is null;
            Violation ??= code;
            violated.TrySetResult();
            if (answer is not null) await Write(answer);
            if (first && SessionId is not null) await Notify("session/cancel", new JsonObject { ["sessionId"] = SessionId });
        }

        async Task Handle(JsonObject message)
        {
            bool hasId = message.TryGetPropertyValue("id", out var idNode) && idNode is not null;
            string? method = message["method"] is JsonValue m && m.GetValueKind() == JsonValueKind.String ? m.GetValue<string>() : null;
            if (method is null && hasId)
            {
                // A response to one of this client's calls.
                if (idNode!.GetValueKind() != JsonValueKind.Number || !idNode.AsValue().TryGetValue(out int id)) throw new AcpStreamException("grok.malformed");
                TaskCompletionSource<Reply>? done;
                lock (waiting) { waiting.Remove(id, out done); }
                if (done is null) throw new AcpStreamException("grok.malformed");
                string? error = message["error"] is JsonObject err ? (err["message"]?.ToString() ?? "error") : null;
                done.TrySetResult(new(message["result"], error));
                return;
            }
            if (method is null) throw new AcpStreamException("grok.malformed");
            var parameters = message["params"] as JsonObject;
            if (method == "session/update")
            {
                if (parameters?["sessionId"]?.ToString() != SessionId) { await Violate("grok.foreign-session"); return; }
                var update = parameters?["update"] as JsonObject;
                switch (update?["sessionUpdate"]?.ToString())
                {
                    case "agent_message_chunk":
                        if (update["content"] is JsonObject { } content && content["type"]?.ToString() == "text")
                        {
                            // Every UTF-16 unit costs at least one canonical byte, so more than MaxAnswerBytes units can never
                            // pass. Past that the buffer stops growing and the agent is asked once to stop.
                            string text = content["text"]?.ToString() ?? "";
                            if (Answer.Length + text.Length <= MaxAnswerBytes) Answer.Append(text);
                            else await Violate("grok.answer-too-large");
                        }
                        break;
                    case "tool_call": case "tool_call_update":
                        await Violate(ToolCall);
                        break;
                }
                return;
            }
            if (!hasId) return;  // Other notifications carry no authority.
            if (method == "session/request_permission")
            {
                // Never allow: pick a reject_once option if offered, otherwise answer cancelled. The turn fails either way.
                string? reject = (parameters?["options"] as JsonArray)?.OfType<JsonObject>()
                    .FirstOrDefault(o => o["kind"]?.ToString() == "reject_once")?["optionId"]?.ToString();
                var outcome = reject is null ? new JsonObject { ["outcome"] = "cancelled" } : new JsonObject { ["outcome"] = "selected", ["optionId"] = reject };
                await Violate(ToolCall, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = idNode!.DeepClone(), ["result"] = new JsonObject { ["outcome"] = outcome } });
                return;
            }
            // fs/*, terminal/* and anything else this client did not offer.
            await Violate(ToolCall, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = idNode!.DeepClone(),
                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" } });
        }

        public async ValueTask DisposeAsync()
        {
            await stopReading.CancelAsync();
            try { await reader; } catch (Exception e) when (e is not OutOfMemoryException) { }
            FailAll("grok.stream-closed");
            input.Dispose();
        }
    }
}
