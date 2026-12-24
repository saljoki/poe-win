using System.Buffers;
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
    // A stop or a violation during the setup does not wait for the agent's answer, only for one that is on its way to be read.
    static readonly TimeSpan LateAnswer = TimeSpan.FromSeconds(2);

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

    static readonly string[] LimitWords = ["usage limit", "rate limit", "quota", "weekly", "credits"];
    static bool NamesLimit(string text) => LimitWords.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));

    // Classifies an error's text into a fixed code, never echoing it (it may hold account details). A limit comes first: its message can name the
    // login as the way to buy more, and a hold too many costs less than one too few.
    internal static TurnResult Classify(string? message, bool afterPrompt)
    {
        string text = (message ?? "").ToLowerInvariant();
        if (NamesLimit(text)) return Stop(TurnStatus.UsageLimited, "grok.usage-limit");
        if (text.Contains("auth") || text.Contains("sign in") || text.Contains("login") || text.Contains("unauthorized"))
            return Stop(TurnStatus.AuthRequired, "grok.auth");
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
        TurnResult Refused(string code) => Stop(TurnStatus.Failed, session.Violation ?? code);
        try
        {
            var init = await session.Call("initialize", new JsonObject {
                ["protocolVersion"] = ProtocolVersion,
                ["clientCapabilities"] = new JsonObject { ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false }, ["terminal"] = false }
            }, cancellation);
            if (init.Error is { } initError) return Classify(initError, false);
            if (init.Version != ProtocolVersion) return Refused("grok.setup.protocol-version");

            var created = await session.Call("session/new", new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }, cancellation);
            if (created.Error is { } newError) return Classify(newError, false);
            if (session.SessionId is not { } sessionId) return Refused("grok.setup.session");

            // The turn is bound to the reviewed model before any prompt: the model is selected explicitly through the
            // session's standard ACP config option, and the complete option list returned must report it as current.
            // A session that offers no model option, reports another model or cannot be read sends no prompt. Docs:
            // https://github.com/xai-org/grok-build/blob/main/crates/codegen/xai-grok-pager/docs/user-guide/15-agent-mode.md#session-config-options
            if (created.Model is null) return Refused("grok.setup.model-unverifiable");
            var selected = await session.Call("session/set_config_option", new JsonObject {
                ["sessionId"] = sessionId, ["configId"] = "model", ["value"] = new JsonObject { ["value"] = model } }, cancellation);
            if (selected.Error is { } selectError) return Classify(selectError, false);
            if (selected.Model != model) return Refused(selected.Model is null ? "grok.setup.model-unverifiable" : "grok.setup.model-mismatch");

            var pending = session.Call("session/prompt", new JsonObject {
                ["sessionId"] = sessionId, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prompt })
            }, cancellation);
            Observe(pending);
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
                if (stopped) session.AskToStop();
                try { answer = await pending.WaitAsync(CancelGrace); } catch (TimeoutException) { }
            }
            // The prompt still waits to be written, behind something the agent has not read. After a stop or a violation it never is (Call).
            if (!session.Prompted)
            {
                cancellation.ThrowIfCancellationRequested();
                return Refused("grok.stream-closed");
            }
            // Only an agent that was asked to stop can confirm it.
            return Ending(session, answer, stopped, answer is { StopReason: "cancelled" } own && await session.Asked(own.Requests));
        }
        catch (AcpStreamException e) { return Stop(session.Prompted ? TurnStatus.Unknown : TurnStatus.Failed, session.Violation ?? e.Code); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { return session.Violation is { } breach ? Stop(TurnStatus.Failed, breach) : Stop(TurnStatus.Cancelled, null); }
        finally { await session.DisposeAsync(); }
    }

    // How a prompted turn ends, decided once: from the agent's answer to the prompt, or null if none came in time, from what the session saw,
    // from whether the host stopped the turn before it was answered, and from whether the agent confirmed that it was asked to stop.
    static TurnResult Ending(Session session, Reply? answer, bool stopped, bool confirmed)
    {
        string? reason = answer?.StopReason;
        var error = answer?.Error is { } message ? Classify(message, true) : null;
        // over: the turn ended by itself.
        bool limited = error?.Status == TurnStatus.UsageLimited, over = reason is "end_turn" or "max_tokens" or "max_turn_requests" or "refusal";
        // A tool or protocol violation outlives everything else. A usage limit must still hold the seat, so it leaves the turn Unknown like an
        // answer that does not say that the agent has stopped.
        if (session.Violation is { } violation)
            return Stop(confirmed || !stopped && !limited && (over || error is not null) ? TurnStatus.Failed : TurnStatus.Unknown, violation);
        if (limited) return error!;
        // If this client never asked, whether the agent acted is unknown.
        if (reason == "cancelled" && !confirmed) return Stop(TurnStatus.Unknown, "grok.cancelled-unrequested");
        // A turn that ended by itself while the request to stop was on its way is over just as well. Nothing else says that the agent has stopped.
        if (stopped) return confirmed || over ? Stop(TurnStatus.Cancelled, null) : Stop(TurnStatus.Unknown, "grok.cancel-unconfirmed");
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

    // For a task that the turn may give up on: its failure has been seen.
    static void Observe(Task task) => task.ContinueWith(static t => t.Exception, CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    sealed class AcpStreamException(string code) : Exception(code) { public string Code { get; } = code; }

    // What a turn needs from an answer to one of its calls. Every answer is untrusted: a member of another type or shape is missing here, and
    // one that cannot be decoded at all throws, for the reader to refuse as malformed. Requests: those to stop that came before it.
    internal readonly record struct Reply(string? Error, int? Version = null, string? SessionId = null, string? Model = null, string? StopReason = null, Task? Requests = null)
    {
        internal static Reply Decode(JsonObject message)
        {
            // Exactly this integer: 1.0 is not one.
            static int? Whole(JsonNode? node) => node is JsonValue number && number.GetValueKind() == JsonValueKind.Number && number.TryGetValue(out int exact) ? exact : null;
            if (message["error"] is JsonObject error)
            {
                // The ACP crate for Rust calls every internal error the same and puts its text in data. It has one code for a used-up quota:
                // https://docs.rs/agent-client-protocol/latest/agent_client_protocol/struct.Error.html
                // Only a limit counts there. "auth" can be part of any address.
                string said = error["message"]?.ToString() ?? "error";
                return new(Whole(error["code"]) == -32003 || !NamesLimit(said) && NamesLimit(error["data"]?.ToJsonString() ?? "") ? "quota" : said);
            }
            var result = message["result"] as JsonObject;
            static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
            return new(null, Whole(result?["protocolVersion"]), Text(result?["sessionId"]), CurrentModel(result is null ? message["result"] : result["configOptions"]), Text(result?["stopReason"]));
        }
    }

    // One JSON-RPC connection. Reads every agent message; answers the agent's own requests (permission: reject once;
    // anything else: method not found) and records a tool attempt as a violation that fails the turn. The reading never waits for the agent to
    // read, so whatever it said is read.
    internal sealed class Session : IAsyncDisposable
    {
        static readonly UTF8Encoding Utf8 = new(false, true);
        readonly Stream output, input;
        readonly byte[] buffer = new byte[4096];
        int next, filled;
        readonly SemaphoreSlim writeGate = new(1, 1);
        readonly Dictionary<int, TaskCompletionSource<Reply>> waiting = [];
        readonly CancellationTokenSource stopReading = new();
        readonly Task reader;
        readonly Task? gone;
        // Ends once every session/cancel so far has been written or could not be: null before the first.
        Task? requests;
        // Whether the prompt had been sent, and requests, as the last read returned, and as the read did that began the current line. What the
        // agent wrote before the client did something is no reply to that.
        (bool Prompted, Task? Requests) atRead, atLine;
        // Set by the first that was written.
        readonly TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Refusals that the agent has not taken yet.
        int unread;
        int nextId;
        // Why the reading ended, once it has. Nothing is answered after that.
        string? ended;
        // The call that opens the session, whose answer alone names it, and the call that sends the prompt. 0 before either.
        int opening, prompting;
        // Passes on the answer that was read last.
        Action? answered;
        internal string? SessionId;
        internal readonly StringBuilder Answer = new();
        internal string? Violation;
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
            input = fromAgent;
            reader = Task.Run(ReadLoop);
        }

        static byte[] Line(JsonObject message) => Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");

        // One message at a time, in order. admit runs once it is this message's turn, and may refuse it.
        async Task Write(byte[] message, Action admit)
        {
            await writeGate.WaitAsync();
            try { admit(); await output.WriteAsync(message); await output.FlushAsync(); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { throw new AcpStreamException("grok.stream-closed"); }
            finally { writeGate.Release(); }
        }

        // After a stop, a violation or the end of the agent's output no call is sent any more.
        internal async Task<Reply> Call(string method, JsonObject parameters, CancellationToken stop)
        {
            var done = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
            Observe(done.Task);
            int id = ++nextId;
            bool prompt = method == "session/prompt";
            void Allowed() { stop.ThrowIfCancellationRequested(); if ((ended ?? Violation) is { } code) throw new AcpStreamException(code); }
            void Admit()
            {
                lock (waiting)
                {
                    Allowed();
                    if (prompt) { prompting = id; Prompted = true; }
                    if (method == "session/new") opening = id;
                    waiting[id] = done;
                }
            }
            byte[] call = Line(new() { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
            async Task Send()
            {
                try { await Write(call, Admit); }
                catch (Exception e) when (e is AcpStreamException or OperationCanceledException) { lock (waiting) waiting.Remove(id); done.TrySetException(e); }
            }
            // Known already, so it does not queue behind what the agent has not read yet.
            lock (waiting) Allowed();
            _ = Send();
            // The turn itself decides how long it waits for the answer to its prompt.
            if (prompt) return await done.Task;
            try { await Task.WhenAny(done.Task, violated.Task).WaitAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // The reader does not stop with the turn. A usage limit that the agent had already reported holds the account, so it is still
                // returned. Any other answer changes nothing any more.
                try { if (await done.Task.WaitAsync(LateAnswer) is { Error: { } error } late && Classify(error, false).Status == TurnStatus.UsageLimited) return late; }
                catch (Exception e) when (e is TimeoutException or AcpStreamException) { }
                throw;
            }
            try { return await done.Task.WaitAsync(Violation is null ? Timeout.InfiniteTimeSpan : LateAnswer); }
            catch (TimeoutException) { throw new AcpStreamException(Violation!); }
        }

        // An agent that has gone cannot be told anything, but what it had said still counts. So a failed write ends nothing here. A child of it may
        // still take the line, and that tells nobody.
        async Task<bool> Tell(byte[] message)
        {
            void Here() { if (gone is { IsCompleted: true }) throw new AcpStreamException("grok.stream-closed"); }
            try { await Write(message, Here); return true; } catch (AcpStreamException) { return false; }
        }

        internal void AskToStop()
        {
            var request = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Before it is written, so that the answer to it finds it here.
            lock (waiting) requests = Task.WhenAll(requests ?? Task.CompletedTask, request.Task);
            async Task Ask()
            {
                if (await Tell(Line(new() { ["jsonrpc"] = "2.0", ["method"] = "session/cancel", ["params"] = new JsonObject { ["sessionId"] = SessionId } }))) asked.TrySetResult();
                request.SetResult();
            }
            _ = Ask();
        }

        // Whether the agent, which answered the prompt with cancelled, had been asked to stop. A request that it has read has been written, or is
        // about to be.
        internal async Task<bool> Asked(Task? before)
        {
            if (before is null) return false;
            await Task.WhenAny(asked.Task, before, Task.Delay(LateAnswer));
            return asked.Task.IsCompleted;
        }

        // One that sends requests without reading the answers gets no more of them.
        async Task Refuse(byte[] answer)
        {
            if (Interlocked.Increment(ref unread) <= 16) await Tell(answer);
            Interlocked.Decrement(ref unread);
        }

        void FailAll(string code)
        {
            Deliver();
            lock (waiting) { ended ??= code; foreach (var w in waiting.Values) w.TrySetException(new AcpStreamException(code)); waiting.Clear(); }
        }

        void Deliver() { answered?.Invoke(); answered = null; }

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
                    Handle(message);
                }
            }
            catch (AcpStreamException e) { FailAll(e.Code); }
            // System.Text.Json throws InvalidOperationException (which includes ObjectDisposedException) for a string escape that
            // is not valid UTF-16, and ArgumentException for a repeated key. Either ends the read like any other malformed line.
            catch (Exception e) when (e is IOException or DecoderFallbackException or InvalidOperationException or ArgumentException or OperationCanceledException) { FailAll("grok.malformed"); }
        }

        // Splits the bytes, not the text: a StreamReader can wait for more with a complete line in hand, and bytes that are no text would take the
        // lines before them along.
        async Task<string?> ReadLine()
        {
            var bytes = new ArrayBufferWriter<byte>();
            while (true)
            {
                if (next == filled)
                {
                    // An answer is passed on once all that came with it has been read. So a notice or a tool call right behind the last answer of
                    // the setup is seen before the prompt is sent.
                    Deliver();
                    next = filled = 0;
                    filled = await input.ReadAsync(buffer, stopReading.Token);
                    lock (waiting) atRead = (Prompted, requests);
                    if (filled == 0) return bytes.WrittenCount == 0 ? null : throw new AcpStreamException("grok.malformed");
                }
                if (bytes.WrittenCount == 0) atLine = atRead;
                var part = buffer.AsMemory(next, filled - next);
                int end = part.Span.IndexOf((byte)'\n');
                if (end >= 0) part = part[..end];
                if (bytes.WrittenCount + part.Length > MaxLineBytes) throw new AcpStreamException("grok.line-too-long");
                bytes.Write(part.Span);
                next += part.Length;
                if (end < 0) continue;
                next++;
                return Utf8.GetString(bytes.WrittenSpan).TrimEnd('\r');
            }
        }

        // The first violation decides the turn. The agent gets its answer, if it asked for one, and is asked once to stop.
        void Violate(string code, JsonObject? answer = null)
        {
            bool first;
            lock (waiting) { first = Violation is null; Violation ??= code; }
            violated.TrySetResult();
            // Written down here: an id that cannot be ends the reading, like any other line that is not valid.
            if (answer is not null) _ = Refuse(Line(answer));
            if (first && SessionId is not null) AskToStop();
        }

        void Handle(JsonObject message)
        {
            bool hasId = message.TryGetPropertyValue("id", out var idNode) && idNode is not null;
            string? method = message["method"] is JsonValue m && m.GetValueKind() == JsonValueKind.String ? m.GetValue<string>() : null;
            if (method is null && hasId)
            {
                // A response to one of this client's calls.
                if (idNode!.GetValueKind() != JsonValueKind.Number || !idNode.AsValue().TryGetValue(out int id)) throw new AcpStreamException("grok.malformed");
                // Decoded while the call still waits, so that an answer that cannot be decoded ends the turn like any other malformed line.
                var reply = Reply.Decode(message) with { Requests = atLine.Requests };
                TaskCompletionSource<Reply>? done;
                lock (waiting)
                {
                    waiting.Remove(id, out done);
                    // Known before the next line is read: an update for the new session can be right behind.
                    if (done is not null && id == opening && reply.SessionId is { Length: > 0 and <= 256 } sessionId) SessionId = sessionId;
                }
                if (done is null) throw new AcpStreamException("grok.malformed");
                answered = () => done.TrySetResult(reply);
                return;
            }
            if (method is null) throw new AcpStreamException("grok.malformed");
            var parameters = message["params"] as JsonObject;
            if (method == "session/update")
            {
                if (SessionId is null || parameters?["sessionId"]?.ToString() != SessionId) { Violate("grok.foreign-session"); return; }
                var update = parameters?["update"] as JsonObject;
                switch (update?["sessionUpdate"]?.ToString())
                {
                    // Only text between the prompt and its answer is said to the room. A chunk does not name its prompt, so a notice that the
                    // client had not read when it sent the prompt passes for it.
                    case "agent_message_chunk" when Answering && atLine.Prompted:
                        if (update["content"] is JsonObject { } content && content["type"]?.ToString() == "text")
                        {
                            // Every UTF-16 unit costs at least one canonical byte, so more than MaxAnswerBytes units can never
                            // pass. Past that the buffer stops growing and the agent is asked once to stop.
                            string text = content["text"]?.ToString() ?? "";
                            if (Answer.Length + text.Length <= MaxAnswerBytes) Answer.Append(text);
                            else Violate("grok.answer-too-large");
                        }
                        break;
                    case "tool_call": case "tool_call_update":
                        Violate(ToolCall);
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
                Violate(ToolCall, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = idNode!.DeepClone(), ["result"] = new JsonObject { ["outcome"] = outcome } });
                return;
            }
            // fs/*, terminal/* and anything else this client did not offer.
            Violate(ToolCall, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = idNode!.DeepClone(),
                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" } });
        }

        public async ValueTask DisposeAsync()
        {
            await stopReading.CancelAsync();
            try { await reader; } catch (Exception e) when (e is not OutOfMemoryException) { }
            FailAll("grok.stream-closed");
        }
    }
}
