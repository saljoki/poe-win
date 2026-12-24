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
    // A stop during the setup does not wait for the agent's answer, only for one that is on its way to be read.
    static readonly TimeSpan LateAnswer = TimeSpan.FromSeconds(2);
    // How long an agent may take to read a refusal or a request to stop.
    static readonly TimeSpan Heard = TimeSpan.FromSeconds(2);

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
    /// gone, if given, completes once the agent's process has ended.
    /// </summary>
    public static async Task<TurnResult> RunAsync(Stream toAgent, Stream fromAgent, string cwd, string prompt, string model, CancellationToken cancellation,
        Task? gone = null)
    {
        if (model is not { Length: > 0 and <= 64 }) return Stop(TurnStatus.Failed, "grok.setup.model-unverifiable");
        var session = new Session(toAgent, fromAgent, gone);
        try
        {
            var init = await session.Call("initialize", new JsonObject {
                ["protocolVersion"] = ProtocolVersion,
                ["clientCapabilities"] = new JsonObject { ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false }, ["terminal"] = false }
            }, cancellation);
            if (init.Error is { } initError) return Classify(initError, false);
            if (init.Version != ProtocolVersion) return Stop(TurnStatus.Failed, "grok.setup.protocol-version");

            var created = await session.Call("session/new", new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }, cancellation);
            if (created.Error is { } newError) return Classify(newError, false);
            if (session.SessionId is not { } sessionId) return Stop(TurnStatus.Failed, "grok.setup.session");

            // The turn is bound to the reviewed model before any prompt: the model is selected explicitly through the
            // session's standard ACP config option, and the complete option list returned must report it as current.
            // A session that offers no model option, reports another model or cannot be read sends no prompt. Docs:
            // https://github.com/xai-org/grok-build/blob/main/crates/codegen/xai-grok-pager/docs/user-guide/15-agent-mode.md#session-config-options
            if (created.Model is null) return Stop(TurnStatus.Failed, "grok.setup.model-unverifiable");
            var selected = await session.Call("session/set_config_option", new JsonObject {
                ["sessionId"] = sessionId, ["configId"] = "model", ["value"] = new JsonObject { ["value"] = model } }, cancellation);
            if (selected.Error is { } selectError) return Classify(selectError, false);
            if (selected.Model != model) return Stop(TurnStatus.Failed, selected.Model is null ? "grok.setup.model-unverifiable" : "grok.setup.model-mismatch");
            if (session.Violation is { } early) return Stop(TurnStatus.Failed, early);
            // The stop may have come after the last answer. Nothing goes to the model then.
            cancellation.ThrowIfCancellationRequested();

            var pending = session.Call("session/prompt", new JsonObject {
                ["sessionId"] = sessionId, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prompt })
            }, CancellationToken.None);
            Reply? answer = null;
            bool stopped = false;
            try
            {
                await Task.WhenAny(pending, session.Violated).WaitAsync(cancellation);
                // A turn that is already lost waits only as long for the agent to stop as a cancelled one does.
                answer = await pending.WaitAsync(session.Violation is null ? Timeout.InfiniteTimeSpan : CancelGrace, cancellation);
            }
            catch (TimeoutException) { }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // An answer that is already in ended the turn before the stop did. Otherwise ask the agent to stop and wait briefly for it to
                // confirm. What one that has already gone had said is still read.
                stopped = session.Waiting;
                if (stopped) await session.AskToStop();
                try { answer = await pending.WaitAsync(CancelGrace); } catch (TimeoutException) { }
            }
            return Ending(session, answer, stopped);
        }
        catch (AcpStreamException e) { return Stop(session.Prompted ? TurnStatus.Unknown : TurnStatus.Failed, session.Violation ?? e.Code); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { return session.Violation is { } breach ? Stop(TurnStatus.Failed, breach) : Stop(TurnStatus.Cancelled, null); }
        finally { await session.DisposeAsync(); }
    }

    // How a prompted turn ends, decided once: from the agent's answer to the prompt, or null if none came in time, from what the session saw,
    // and from whether the host stopped the turn before it was answered.
    static TurnResult Ending(Session session, Reply? answer, bool stopped)
    {
        string? reason = answer?.StopReason;
        var error = answer?.Error is { } message ? Classify(message, true) : null;
        // Only an agent that was asked to stop can confirm it. If this client never asked, whether the agent acted is unknown.
        bool confirmed = reason == "cancelled" && session.Asked, unrequested = reason == "cancelled" && !session.Asked,
            limited = error?.Status == TurnStatus.UsageLimited;
        // A tool or protocol violation outlives everything else. A usage limit must still hold the seat, so it leaves the turn Unknown like an
        // agent that does not confirm the stop.
        if (session.Violation is { } violation)
            return Stop(confirmed || answer is not null && !stopped && !limited && !unrequested ? TurnStatus.Failed : TurnStatus.Unknown, violation);
        if (limited) return error!;
        if (unrequested) return Stop(TurnStatus.Unknown, "grok.cancelled-unrequested");
        // A turn that ended by itself while the request to stop was on its way is over just as well. Nothing else says that the agent has stopped.
        if (stopped) return confirmed || reason is "end_turn" or "max_tokens" or "max_turn_requests" or "refusal"
            ? Stop(TurnStatus.Cancelled, null) : Stop(TurnStatus.Unknown, "grok.cancel-unconfirmed");
        if (error is not null) return error;
        string text = session.Answer.ToString();
        return reason switch {
            "end_turn" when text.Trim().Length == 0 => Stop(TurnStatus.Failed, "grok.empty-answer"),
            "end_turn" => Answered(text),
            "max_tokens" or "max_turn_requests" => Stop(TurnStatus.Failed, "grok.turn-limit"),
            "refusal" => Stop(TurnStatus.Failed, "grok.refusal"),
            _ => Stop(TurnStatus.Unknown, "grok.unknown-stop") };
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

    // The answer must pass the same check the room applies (Amendment 1: at most 16 KiB of canonical JSON-escaped UTF-8,
    // valid UTF-16). A Success that TurnResult.Validate would reject is settled here as a clean failure instead.
    static TurnResult Answered(string answer)
    {
        var result = new TurnResult(TurnStatus.Success, answer, null, null, []);
        try { result.Validate(); return result; }
        catch (ContractException e) { return Stop(TurnStatus.Failed, e.Code == ErrorCode.TooLarge ? "grok.answer-too-large" : "grok.answer-invalid"); }
    }

    sealed class AcpStreamException(string code) : Exception(code) { public string Code { get; } = code; }

    // What a turn needs from an answer to one of its calls. Every answer is untrusted: a member of another type or shape is missing here, and
    // one that cannot be decoded at all throws, for the reader to refuse as malformed.
    internal readonly record struct Reply(string? Error, int? Version = null, string? SessionId = null, string? Model = null, string? StopReason = null)
    {
        internal static Reply Decode(JsonObject message)
        {
            if (message["error"] is JsonObject error) return new(error["message"]?.ToString() ?? "error");
            var result = message["result"] as JsonObject;
            static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
            // Exactly this integer: 1.0 is not one.
            int? version = result?["protocolVersion"] is JsonValue number && number.GetValueKind() == JsonValueKind.Number && number.TryGetValue(out int exact) ? exact : null;
            return new(null, version, Text(result?["sessionId"]), CurrentModel(result is null ? message["result"] : result["configOptions"]), Text(result?["stopReason"]));
        }
    }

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
        readonly Task? gone;
        int nextId;
        // Why the reading ended, once it has. Nothing is answered after that.
        string? ended;
        // The call that opens the session, whose answer alone names it, and the call that sends the prompt. 0 before either.
        int opening, prompting;
        // The agent no longer reads what it is sent.
        bool deaf;
        internal string? SessionId;
        internal readonly StringBuilder Answer = new();
        internal string? Violation;
        // Set once the agent has been sent session/cancel.
        internal bool Asked;
        // Set just before the prompt is sent. From then on the model may have it.
        internal bool Prompted;
        // Whether a call has no answer yet, among all that was read so far.
        internal bool Waiting { get { lock (waiting) return waiting.Count > 0; } }
        bool Answering { get { lock (waiting) return waiting.ContainsKey(prompting); } }
        readonly TaskCompletionSource violated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Violated => violated.Task;

        internal Session(Stream toAgent, Stream fromAgent, Task? gone = null)
        {
            this.gone = gone;
            output = toAgent;
            input = new StreamReader(fromAgent, new UTF8Encoding(false, true), false, 4096, leaveOpen: true);
            reader = Task.Run(ReadLoop);
        }

        // admit runs once it is this message's turn, and may refuse it.
        async Task Write(JsonObject message, Action? admit = null)
        {
            byte[] line = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
            await writeGate.WaitAsync();
            try { admit?.Invoke(); await output.WriteAsync(line); await output.FlushAsync(); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { throw new AcpStreamException("grok.stream-closed"); }
            finally { writeGate.Release(); }
        }

        internal async Task<Reply> Call(string method, JsonObject parameters, CancellationToken cancellation)
        {
            var done = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
            int id = ++nextId;
            await Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, () =>
            {
                lock (waiting)
                {
                    if (ended is { } code) throw new AcpStreamException(code);
                    // Decided in the same turn to write, so a prompt never follows the session/cancel of an earlier violation.
                    if (method == "session/prompt")
                    {
                        if (Violation is { } violation) throw new AcpStreamException(violation);
                        prompting = id; Prompted = true;
                    }
                    if (method == "session/new") opening = id;
                    waiting[id] = done;
                }
            });
            try { return await done.Task.WaitAsync(cancellation); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // The reader does not stop with the turn. A usage limit that the agent had already reported holds the account, so it is still
                // returned. Any other answer changes nothing any more.
                try { if (await done.Task.WaitAsync(LateAnswer) is { Error: { } error } late && Classify(error, false).Status == TurnStatus.UsageLimited) return late; }
                catch (Exception e) when (e is TimeoutException or AcpStreamException) { }
                throw;
            }
        }

        // An agent that has gone, or that reads no more, cannot be told anything, but what it said still counts. So this ends nothing.
        async Task<bool> Tell(JsonObject message)
        {
            if (deaf) return false;
            try { await Write(message).WaitAsync(Heard); return true; }
            catch (AcpStreamException) { return false; }
            catch (TimeoutException) { deaf = true; return false; }
        }

        // A child of an agent that has gone may still take the request. That asks nobody.
        internal async Task AskToStop()
        {
            if (gone is not { IsCompleted: true } && await Tell(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "session/cancel",
                ["params"] = new JsonObject { ["sessionId"] = SessionId } })) Asked = true;
        }

        void FailAll(string code)
        {
            lock (waiting) { ended ??= code; foreach (var w in waiting.Values) w.TrySetException(new AcpStreamException(code)); waiting.Clear(); }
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
            bool first;
            lock (waiting) { first = Violation is null; Violation ??= code; }
            violated.TrySetResult();
            if (answer is not null) await Tell(answer);
            if (first && SessionId is not null) await AskToStop();
        }

        async Task Handle(JsonObject message)
        {
            bool hasId = message.TryGetPropertyValue("id", out var idNode) && idNode is not null;
            string? method = message["method"] is JsonValue m && m.GetValueKind() == JsonValueKind.String ? m.GetValue<string>() : null;
            if (method is null && hasId)
            {
                // A response to one of this client's calls.
                if (idNode!.GetValueKind() != JsonValueKind.Number || !idNode.AsValue().TryGetValue(out int id)) throw new AcpStreamException("grok.malformed");
                // Decoded while the call still waits, so that an answer that cannot be decoded ends the turn like any other malformed line.
                var reply = Reply.Decode(message);
                TaskCompletionSource<Reply>? done;
                lock (waiting)
                {
                    waiting.Remove(id, out done);
                    // Known before the next line is read: an update for the new session can be right behind.
                    if (done is not null && id == opening && reply.SessionId is { Length: > 0 and <= 256 } sessionId) SessionId = sessionId;
                }
                if (done is null) throw new AcpStreamException("grok.malformed");
                done.TrySetResult(reply);
                return;
            }
            if (method is null) throw new AcpStreamException("grok.malformed");
            var parameters = message["params"] as JsonObject;
            if (method == "session/update")
            {
                if (SessionId is null || parameters?["sessionId"]?.ToString() != SessionId) { await Violate("grok.foreign-session"); return; }
                var update = parameters?["update"] as JsonObject;
                switch (update?["sessionUpdate"]?.ToString())
                {
                    // Only text between the prompt and its answer is said to the room.
                    case "agent_message_chunk" when Answering:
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
