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
    public static async Task<TurnResult> RunAsync(Stream toAgent, Stream fromAgent, string cwd, string prompt, CancellationToken cancellation)
    {
        var session = new Session(toAgent, fromAgent);
        bool prompted = false;
        try
        {
            var init = await session.Call("initialize", new JsonObject {
                ["protocolVersion"] = ProtocolVersion,
                ["clientCapabilities"] = new JsonObject { ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false }, ["terminal"] = false }
            }, cancellation);
            if (init.Error is { } initError) return Classify(initError, false);
            if (init.Result?["protocolVersion"]?.GetValueKind() != JsonValueKind.Number || init.Result["protocolVersion"]!.GetValue<int>() != ProtocolVersion)
                return Stop(TurnStatus.Failed, "grok.setup.protocol-version");

            var created = await session.Call("session/new", new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }, cancellation);
            if (created.Error is { } newError) return Classify(newError, false);
            if (created.Result?["sessionId"] is not JsonValue id || id.GetValueKind() != JsonValueKind.String || id.GetValue<string>() is not { Length: > 0 and <= 256 } sessionId)
                return Stop(TurnStatus.Failed, "grok.setup.session");
            session.SessionId = sessionId;

            prompted = true;
            var pending = session.Call("session/prompt", new JsonObject {
                ["sessionId"] = sessionId, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prompt })
            }, CancellationToken.None);
            Reply reply;
            try { reply = await pending.WaitAsync(cancellation); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // Ask the agent to stop and wait briefly for it to confirm; only a confirmed stop is Cancelled.
                await session.Notify("session/cancel", new JsonObject { ["sessionId"] = sessionId });
                try { reply = await pending.WaitAsync(CancelGrace); }
                catch (TimeoutException) { return Stop(TurnStatus.Unknown, "grok.cancel-unconfirmed"); }
                return reply.Result?["stopReason"]?.ToString() == "cancelled" ? Stop(TurnStatus.Cancelled, null) : Stop(TurnStatus.Unknown, "grok.cancel-unconfirmed");
            }
            if (session.Violation is { } violation) return Stop(TurnStatus.Failed, violation);
            if (reply.Error is { } promptError) return Classify(promptError, true);
            string? stop = reply.Result?["stopReason"]?.ToString();
            string answer = session.Answer.ToString();
            return stop switch {
                "end_turn" when answer.Trim().Length == 0 => Stop(TurnStatus.Failed, "grok.empty-answer"),
                "end_turn" when Encoding.UTF8.GetByteCount(answer) > MaxAnswerBytes => Stop(TurnStatus.Failed, "grok.answer-too-large"),
                "end_turn" => new(TurnStatus.Success, answer, null, null, []),
                "max_tokens" or "max_turn_requests" => Stop(TurnStatus.Failed, "grok.turn-limit"),
                "refusal" => Stop(TurnStatus.Failed, "grok.refusal"),
                // The agent says it was cancelled, but this client never asked: whether it acted is unknown.
                "cancelled" => Stop(TurnStatus.Unknown, "grok.cancelled-unrequested"),
                _ => Stop(TurnStatus.Unknown, "grok.unknown-stop") };
        }
        catch (AcpStreamException e) { return Stop(prompted ? TurnStatus.Unknown : TurnStatus.Failed, e.Code); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return Stop(TurnStatus.Cancelled, null); }
        finally { await session.DisposeAsync(); }
    }

    sealed class AcpStreamException(string code) : Exception(code) { public string Code { get; } = code; }
    readonly record struct Reply(JsonNode? Result, string? Error);

    // One JSON-RPC connection. Reads every agent message; answers the agent's own requests (permission: reject once;
    // anything else: method not found) and records a tool attempt as a violation that fails the turn.
    sealed class Session : IAsyncDisposable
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
            catch (Exception e) when (e is IOException or DecoderFallbackException or ObjectDisposedException or OperationCanceledException) { FailAll("grok.malformed"); }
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
                if (parameters?["sessionId"]?.ToString() != SessionId) { Violation ??= "grok.foreign-session"; return; }
                var update = parameters?["update"] as JsonObject;
                switch (update?["sessionUpdate"]?.ToString())
                {
                    case "agent_message_chunk":
                        if (update["content"] is JsonObject { } content && content["type"]?.ToString() == "text")
                        {
                            Answer.Append(content["text"]?.ToString());
                            if (Answer.Length > MaxAnswerBytes * 2) Violation ??= "grok.answer-too-large";
                        }
                        break;
                    case "tool_call": case "tool_call_update":
                        // The first tool activity fails the turn and asks the agent to stop at once.
                        if (Violation is null) { Violation = ToolCall; await Notify("session/cancel", new JsonObject { ["sessionId"] = SessionId }); }
                        break;
                }
                return;
            }
            if (!hasId) return;  // Other notifications carry no authority.
            if (method == "session/request_permission")
            {
                // Never allow: pick a reject_once option if offered, otherwise answer cancelled. The turn fails either way.
                Violation ??= ToolCall;
                string? reject = (parameters?["options"] as JsonArray)?.OfType<JsonObject>()
                    .FirstOrDefault(o => o["kind"]?.ToString() == "reject_once")?["optionId"]?.ToString();
                var outcome = reject is null ? new JsonObject { ["outcome"] = "cancelled" } : new JsonObject { ["outcome"] = "selected", ["optionId"] = reject };
                await Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = idNode!.DeepClone(), ["result"] = new JsonObject { ["outcome"] = outcome } });
                return;
            }
            // fs/*, terminal/* and anything else this client did not offer.
            Violation ??= ToolCall;
            await Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = idNode!.DeepClone(),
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
