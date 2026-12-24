using Poe.Contracts;
using Poe.Providers;

namespace Poe.Rooms.ProviderFixtures;

// Decision 23 with the room tools mounted (tools.md, "C27 mounting interface"). The shapes are those the pinned clients
// document: Codex rust-v0.173.0 exec_events.rs, and the Agent SDK reference for Claude Code. No client was run.
internal static class MountedToolChecks
{
    static readonly MountedTools Both = new(["room_evidence", "room_message"]);
    static readonly MountedTools One = new(["room_message"]);

    static string Lines(params string[] lines) => string.Join("\n", lines);
    static bool Is(TurnResult r, string code) => r.Status == TurnStatus.Failed && r.Answer == null && r.DiagnosticCode == code;
    static bool Answered(TurnResult r) => r is { Status: TurnStatus.Success, Answer: "answer", DiagnosticCode: null };

    internal static async Task Run(Action<bool, string> check)
    {
        Claude(check);
        Codex(check);

        foreach (var tools in new string[][] { [], ["Room_message"], ["mcp__poe__room_message"], ["room message"], ["room_message", ""] })
        {
            bool refused = false;
            try { _ = new MountedTools(tools); } catch (ArgumentException) { refused = true; }
            check(refused, "room tools: refuses to mount [" + string.Join(", ", tools) + "]");
        }

        // The capture a seat uses passes the mount to the census and to the reader.
        string text = Lines(Init, Call("a"), Reply("a"), Result);
        async Task<TurnResult> Capture(MountedTools? mounted) => await NativeTranscript.CaptureAsync(NativeFamily.Claude,
            new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)), Stream.Null, Task.FromResult(0), CancellationToken.None, null, mounted);
        check(Answered(await Capture(Both)), "room tools: a captured turn that was given them is read");
        check(Is(await Capture(null), NativeTranscript.ToolCall), "room tools: the same captured turn without them is provider.tool_call");
    }

    const string Init =
        """{"type":"system","subtype":"init","claude_code_version":"2.1.335","tools":["EndConversation","mcp__poe__room_evidence","mcp__poe__room_message"],"mcp_servers":[{"name":"poe","status":"connected"}],"apiKeySource":"none","model":"m","session_id":"s"}""";
    const string Result = """{"type":"result","subtype":"success","is_error":false,"result":"answer","usage":{"output_tokens":2}}""";
    const string Text = """{"type":"assistant","parent_tool_use_id":null,"message":{"content":[{"type":"text","text":"x"}]}}""";
    static string Call(string id, string name = "mcp__poe__room_message") =>
        $$$"""{"type":"assistant","parent_tool_use_id":null,"message":{"content":[{"type":"text","text":"x"},{"type":"tool_use","id":"{{{id}}}","name":"{{{name}}}","input":{"message_id":"m"}}]}}""";
    static string Reply(string id) =>
        $$$"""{"type":"user","parent_tool_use_id":null,"message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"{{{id}}}","content":[{"type":"text","text":"y"}]}]},"tool_use_result":[{"type":"text","text":"y"}]}""";
    static string Progress(string id, string name = "mcp__poe__room_message") =>
        $$$"""{"type":"tool_progress","tool_use_id":"{{{id}}}","tool_name":"{{{name}}}","parent_tool_use_id":null,"elapsed_time_seconds":30,"heartbeat":true}""";

    static void Claude(Action<bool, string> check)
    {
        TurnResult Read(MountedTools? mounted, params string[] lines) => NativeTranscript.Read(NativeFamily.Claude, Lines(lines), 0, mounted);

        check(Answered(Read(Both, Init, Call("a"), Reply("a"), Text, Result)), "room tools: a Claude turn that calls one and gets its reply is read");
        check(Answered(Read(Both, Init, Text, Result)), "room tools: a Claude turn that has them and calls none is read");
        check(Answered(Read(Both, Init, Call("a"), Call("b", "mcp__poe__room_evidence"), Reply("b"), Reply("a"), Result)),
            "room tools: two Claude calls may be answered in either order");
        check(Answered(Read(Both, Init, Call("a"), Progress("a"), Reply("a"), Result)), "room tools: progress of a running Claude call is read");
        const string Evidence = "mcp__poe__room_evidence";
        check(Answered(Read(Both, Init, Call("a"), Call("b", Evidence), Progress("b", Evidence), Progress("a"), Progress("b", Evidence), Reply("b"), Progress("a"), Reply("a"), Result)),
            "room tools: progress of two running Claude calls is read, each under its own name until its own reply");
        // Progress belongs to one running call: the same id, the same tool, and not answered yet.
        foreach (var (name, lines) in new (string, string[])[] {
            ("under the other room tool's name", [Init, Call("a"), Progress("a", Evidence), Reply("a"), Result]),
            ("after its reply", [Init, Call("a"), Reply("a"), Progress("a"), Result]),
            ("after the result", [Init, Call("a"), Reply("a"), Result, Progress("a")]),
            ("before its call", [Init, Progress("a"), Call("a"), Reply("a"), Result]),
            ("with the names of two running calls crossed", [Init, Call("a"), Call("b", Evidence), Progress("a", Evidence), Reply("b"), Reply("a"), Result]),
            ("of a finished call while another runs", [Init, Call("a"), Call("b", Evidence), Reply("a"), Progress("a"), Reply("b"), Result]),
            ("without a name", [Init, Call("a"), Progress("a").Replace("\"tool_name\":\"mcp__poe__room_message\",", "", StringComparison.Ordinal), Reply("a"), Result]),
            ("without a name after its reply", [Init, Call("a"), Reply("a"), Progress("a").Replace("\"tool_name\":\"mcp__poe__room_message\",", "", StringComparison.Ordinal), Result]) })
            check(Is(Read(Both, lines), NativeTranscript.ToolCall), "room tools: Claude progress " + name + " is provider.tool_call");
        string failed = Reply("a").Replace("\"tool_use_id\"", "\"is_error\":true,\"tool_use_id\"", StringComparison.Ordinal);
        check(Answered(Read(Both, Init, Call("a"), failed, Result)), "room tools: a read the broker refused does not fail the Claude turn");

        // Decision 22 stays for everything else.
        check(Is(Read(null, Init, Call("a"), Reply("a"), Result), NativeTranscript.ToolCall), "room tools: a Claude call without them is provider.tool_call");
        check(Is(Read(null, Init, Text, Result), NativeTranscript.ClientUnverified), "room tools: a Claude session that lists them without a mount is refused");
        foreach (var name in new[] { "Bash", "EndConversation", "room_message", "mcp__poe__", "mcp__poe__fixture_read", "mcp__other__room_message", "mcp__poe__room_messages", "MCP__poe__room_message" })
            check(Is(Read(Both, Init, Call("a", name), Reply("a"), Result), NativeTranscript.ToolCall), "room tools: a Claude call to " + name + " is provider.tool_call");
        check(Is(Read(One, Init.Replace("\"mcp__poe__room_evidence\",", "", StringComparison.Ordinal), Call("a", "mcp__poe__room_evidence"), Reply("a"), Result),
            NativeTranscript.ToolCall), "room tools: a Claude call to a room tool this turn was not granted is provider.tool_call");
        foreach (var type in new[] { "server_tool_use", "mcp_tool_use" })
            check(Is(Read(Both, Init, Call("a").Replace("\"tool_use\"", "\"" + type + "\"", StringComparison.Ordinal), Result), NativeTranscript.ToolCall),
                "room tools: a Claude " + type + " block is still provider.tool_call");
        check(Is(Read(Both, Init, Call("a"), Reply("a"), Call("b", "Bash"), Result), NativeTranscript.ToolCall), "room tools: one other call refuses the Claude turn");
        check(Is(Read(Both, Init, Call("a").Replace("\"parent_tool_use_id\":null", "\"parent_tool_use_id\":\"t\"", StringComparison.Ordinal), Reply("a"), Result),
            NativeTranscript.ToolCall), "room tools: a call by a Claude subagent is provider.tool_call");
        check(Is(Read(Both, Init, Reply("a"), Result), NativeTranscript.ToolCall), "room tools: a Claude reply to no call is provider.tool_call");
        check(Is(Read(Both, Init, Reply("a"), Call("a"), Result), NativeTranscript.ToolCall), "room tools: a Claude reply before its call is provider.tool_call");
        check(Is(Read(Both, Init, Call("a"), Call("a"), Reply("a"), Result), NativeTranscript.ToolCall) &&
            Is(Read(Both, Init, Call("a"), Reply("a"), Call("a"), Reply("a"), Result), NativeTranscript.ToolCall), "room tools: a repeated Claude call id is provider.tool_call, answered or not");
        check(Is(Read(Both, Init, Call("a"), Progress("b"), Reply("a"), Result), NativeTranscript.ToolCall) &&
            Is(Read(Both, Init, Call("a"), Progress("a", "Bash"), Reply("a"), Result), NativeTranscript.ToolCall), "room tools: progress of any other call is provider.tool_call");
        check(Is(Read(Both, Init, Call("a"), Progress("a").Replace("\"parent_tool_use_id\":null", "\"parent_tool_use_id\":\"t\"", StringComparison.Ordinal), Reply("a"), Result),
            NativeTranscript.ToolCall), "room tools: progress inside a Claude subagent is provider.tool_call");
        foreach (var summary in new[] { """{"type":"tool_use_summary","summary":"s","preceding_tool_use_ids":["a"]}""", Progress("a").Replace("tool_progress", "tool_use_summary", StringComparison.Ordinal) })
            check(Is(Read(Both, Init, Call("a"), Reply("a"), summary, Result), NativeTranscript.ToolCall) &&
                Is(Read(Both, Init, Call("a"), summary, Reply("a"), Result), NativeTranscript.ToolCall), "room tools: a tool_use_summary is still provider.tool_call, its call running or not");
        // A repeated member cannot hide another tool: the census wants the name, the type and the id exactly once.
        foreach (var (member, repeated) in new[] { ("\"name\":\"mcp__poe__room_message\"", "\"name\":\"Bash\",\"name\":\"mcp__poe__room_message\""),
            ("\"type\":\"tool_use\"", "\"type\":\"server_tool_use\",\"type\":\"tool_use\""), ("\"id\":\"a\"", "\"id\":\"b\",\"id\":\"a\"") })
            check(Is(Read(Both, Init, Call("a").Replace(member, repeated, StringComparison.Ordinal), Reply("a"), Result), NativeTranscript.ToolCall),
                "room tools: a Claude call with " + repeated + " is provider.tool_call");

        // The reader's own checks, on calls the census accepts.
        check(Is(Read(Both, Init, Call("a"), Result), NativeTranscript.ClientUnverified), "room tools: a Claude result with a call unanswered is refused");
        check(Is(Read(Both, Init, Call("a"), Reply("a"), Reply("a"), Result), NativeTranscript.ClientUnverified), "room tools: a second reply to one Claude call is refused");
        check(Is(Read(Both, Call("a"), Init, Reply("a"), Result), NativeTranscript.ClientUnverified), "room tools: a Claude call before the init is refused");
        check(Is(Read(Both, Init, Call("a"), Reply("a"), Result, Call("b")), NativeTranscript.ClientUnverified), "room tools: a Claude call after the result is refused");
        check(Is(Read(Both, Init, Call("a"), Text, Result, Reply("a")), NativeTranscript.ClientUnverified), "room tools: a Claude reply after the result is refused");
        foreach (var (name, user) in new[] {
            ("text", """{"type":"user","message":{"content":[{"type":"text","text":"x"}]}}"""), ("no block", """{"type":"user","message":{"content":[]}}"""),
            ("plain content", """{"type":"user","message":{"content":"x"}}"""),
            ("text beside the reply", Reply("a").Replace("\"content\":[{\"type\":\"tool_result\"", "\"content\":[{\"type\":\"text\",\"text\":\"x\"},{\"type\":\"tool_result\"", StringComparison.Ordinal)) })
            check(Is(user.Contains("tool_result", StringComparison.Ordinal) ? Read(Both, Init, Call("a"), user, Result) : Read(Both, Init, Call("a"), user, Reply("a"), Result),
                NativeTranscript.ClientUnverified), "room tools: a Claude user event with " + name + " is refused");

        const string Server = """[{"name":"poe","status":"connected"}]""";
        foreach (var (name, servers) in new[] { ("no server", "[]"), ("another server", """[{"name":"other","status":"connected"}]"""),
            ("a second server", """[{"name":"poe","status":"connected"},{"name":"other","status":"connected"}]"""),
            ("the server twice", """[{"name":"poe","status":"connected"},{"name":"poe","status":"connected"}]"""),
            ("a failed server", """[{"name":"poe","status":"failed"}]"""), ("a pending server", """[{"name":"poe","status":"pending"}]"""),
            ("a server without a status", """[{"name":"poe"}]""") })
            check(Is(Read(Both, Init.Replace(Server, servers, StringComparison.Ordinal), Text, Result), NativeTranscript.ClientUnverified),
                "room tools: a Claude init with " + name + " is refused");
        check(Is(Read(One, Init, Text, Result), NativeTranscript.ClientUnverified), "room tools: a Claude init that lists a room tool this turn was not granted is refused");
        check(Is(Read(Both, Init.Replace("\"EndConversation\"", "\"Bash\"", StringComparison.Ordinal), Text, Result), NativeTranscript.ClientUnverified),
            "room tools: a Claude init that lists another tool is refused");
        var census = NativeCensus.Of(NativeFamily.Claude, Lines(Init, Call("a"), Progress("a"), Reply("a"), Call("b", "Bash"), Result), Both);
        check(census.ToolCalls == 4 && census.MountedCalls == 3, "room tools: the Claude census still counts every tool event, and the accepted ones apart");
    }

    static string Item(string phase, string id = "item_1", string status = "in_progress", string server = "poe", string tool = "room_message", string type = "mcp_tool_call") =>
        $$$"""{"type":"item.{{{phase}}}","item":{"id":"{{{id}}}","type":"{{{type}}}","server":"{{{server}}}","tool":"{{{tool}}}","arguments":{"message_id":"m"},"result":null,"error":null,"status":"{{{status}}}"}}""";

    static void Codex(Action<bool, string> check)
    {
        const string Head = "{\"type\":\"thread.started\",\"thread_id\":\"p\"}\n{\"type\":\"turn.started\"}";
        const string Message = """{"type":"item.completed","item":{"id":"m","type":"agent_message","text":"answer"}}""";
        const string End = """{"type":"turn.completed"}""";
        TurnResult Read(MountedTools? mounted, params string[] lines) => NativeTranscript.Read(NativeFamily.Codex, Lines([Head, .. lines, Message, End]), 0, mounted);

        check(Answered(Read(Both, Item("started"), Item("completed", status: "completed"))), "room tools: a Codex turn that calls one is read");
        check(Answered(Read(Both, Item("started"), Item("completed", status: "failed"))), "room tools: a read the broker refused does not fail the Codex turn");
        check(Answered(Read(Both)), "room tools: a Codex turn that has them and calls none is read");
        check(Answered(Read(Both, Item("started"), Item("started", "item_2", tool: "room_evidence"), Item("completed", "item_2", "completed", tool: "room_evidence"),
            Item("completed", status: "completed"))), "room tools: two Codex calls may overlap");

        check(Is(Read(null, Item("started"), Item("completed", status: "completed")), NativeTranscript.ToolCall), "room tools: a Codex call without them is provider.tool_call");
        foreach (var (server, tool) in new[] { ("other", "room_message"), ("POE", "room_message"), ("poe", "fixture_read"), ("poe", "list_mcp_resources"), ("codex", "read_mcp_resource"), ("poe", "") })
            check(Is(Read(Both, Item("started", server: server, tool: tool), Item("completed", status: "completed", server: server, tool: tool)), NativeTranscript.ToolCall),
                "room tools: a Codex call to " + server + "/" + tool + " is provider.tool_call");
        check(Is(Read(One, Item("started", tool: "room_evidence"), Item("completed", status: "completed", tool: "room_evidence")), NativeTranscript.ToolCall),
            "room tools: a Codex call to a room tool this turn was not granted is provider.tool_call");
        foreach (var type in NativeCensus.CodexToolItems.Where(t => t != "mcp_tool_call"))
            check(Is(Read(Both, Item("started", type: type)), NativeTranscript.ToolCall), "room tools: a Codex " + type + " item is still provider.tool_call");
        foreach (var (member, repeated) in new[] { ("\"server\":\"poe\"", "\"server\":\"other\",\"server\":\"poe\""), ("\"tool\":\"room_message\"", "\"tool\":\"shell\",\"tool\":\"room_message\""),
            ("\"type\":\"mcp_tool_call\"", "\"type\":\"command_execution\",\"type\":\"mcp_tool_call\"") })
            check(Is(Read(Both, Item("started").Replace(member, repeated, StringComparison.Ordinal), Item("completed", status: "completed")), NativeTranscript.ToolCall),
                "room tools: a Codex item with " + repeated + " is provider.tool_call");

        foreach (var (name, lines) in new (string, string[])[] {
            ("never finishes", [Item("started")]), ("is closed as still in progress", [Item("started"), Item("completed")]),
            ("finishes twice", [Item("started"), Item("completed", status: "completed"), Item("completed", status: "completed")]),
            ("starts twice", [Item("started"), Item("started"), Item("completed", status: "completed")]),
            ("never started", [Item("completed", status: "completed")]), ("is updated", [Item("started"), Item("updated"), Item("completed", status: "completed")]),
            ("finishes in an update", [Item("started"), Item("updated", status: "completed")]),
            ("starts already finished", [Item("started", status: "completed"), Item("completed", status: "completed")]),
            ("finishes as another tool", [Item("started"), Item("completed", status: "completed", tool: "room_evidence")]),
            ("has no id", [Item("started", ""), Item("completed", "", "completed")]) })
            check(Is(Read(Both, lines), NativeTranscript.Failure), "room tools: a Codex call that " + name + " fails the turn");
        check(Is(NativeTranscript.Read(NativeFamily.Codex, Lines("""{"type":"thread.started"}""", Item("started"), Item("completed", status: "completed"), """{"type":"turn.started"}""", Message, End), 0, Both),
            NativeTranscript.Failure), "room tools: a Codex call before the turn starts fails the turn");
        var census = NativeCensus.Of(NativeFamily.Codex, Lines(Head, Item("started"), Item("completed", status: "completed"), Item("started", tool: "shell"), Message, End), Both);
        check(census.ToolCalls == 3 && census.MountedCalls == 2, "room tools: the Codex census still counts every tool item, and the accepted ones apart");
    }
}
