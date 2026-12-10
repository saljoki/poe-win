using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Poe.Tools.Mcp;

namespace ToolScenarios;

// C16 protocol compatibility: the recorded-shape handshakes of the official clients, version negotiation per the
// initialize-era lifecycle, the legacy answer to the 2026-07-28 probe, and capability mismatches that fail closed.
internal static class Negotiation
{
    internal sealed record ClientShape(string Name, JsonObject Probe, JsonArray Capabilities, JsonObject Initialize, string Expected);

    internal static IReadOnlyList<ClientShape> Clients()
    {
        var assembly = typeof(Negotiation).Assembly;
        var shapes = new List<ClientShape>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("Clients/", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            var node = JsonNode.Parse(stream)!.AsObject();
            if (node["provenance"]?.GetValue<string>() is not { Length: > 0 } || node["sources"]?.AsArray().Count is not > 0)
                throw new InvalidDataException("Client fixture without provenance or sources: " + name);
            shapes.Add(new(node["fixture"]!.GetValue<string>(), node["probe"] as JsonObject ?? new JsonObject(),
                node["capabilities"]!.AsArray(), node["initialize"]!.AsObject(), node["expectedVersion"]!.GetValue<string>()));
        }
        return shapes;
    }

    static JsonObject Initialize(string version, JsonNode? capabilities, object? clientInfo = null) => JsonSerializer.SerializeToNode(new {
        jsonrpc = "2.0", id = 1, method = "initialize",
        @params = new { protocolVersion = version, capabilities, clientInfo = clientInfo ?? new { name = "offline", version = "1" } } })!.AsObject();

    internal static async Task Run(Action<bool, string> check)
    {
        static async Task<JsonElement?> Send(Fixture f, JsonNode frame) => await f.Peer.ExchangeAsync(Encoding.UTF8.GetBytes(frame.ToJsonString()));
        static Task<JsonElement?> Rpc(Fixture f, string method, object args, int id = 40) =>
            f.Peer.ExchangeAsync(JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, method, @params = args }));
        static int Code(JsonElement? r) => r!.Value.GetProperty("error").GetProperty("code").GetInt32();
        static bool Modern(int code) => code is >= -32022 and <= -32020;

        var clients = Clients();
        check(clients.Count >= 4 && clients.Any(c => c.Name.StartsWith("claude-code-", StringComparison.Ordinal)) &&
              clients.Any(c => c.Name.StartsWith("codex-", StringComparison.Ordinal)) && clients.Any(c => c.Name.StartsWith("grok-build-", StringComparison.Ordinal)),
            "recorded-shape fixtures exist for Claude Code, Codex and Grok Build, each with provenance and sources");
        foreach (var client in clients)
            for (int variant = 0; variant < client.Capabilities.Count; variant++)
            {
                string label = $"{client.Name} capabilities {variant}";
                var f = new Fixture();
                if (client.Probe.Count > 0)
                {
                    var probed = await Send(f, client.Probe.DeepClone());
                    check(probed?.TryGetProperty("result", out _) == false && Code(probed) == -32601 && !Modern(Code(probed)),
                        label + ": the server/discover probe gets a plain legacy error, so the client falls back to initialize");
                    check(Code(await Rpc(f, "tools/list", new { })) == -32002 && f.Peer.NegotiatedVersion == null, label + ": the probe negotiates nothing");
                }
                var frame = client.Initialize.DeepClone().AsObject();
                frame["params"]!["capabilities"] = client.Capabilities[variant]!.DeepClone();
                check(Encoding.UTF8.GetByteCount(frame.ToJsonString()) <= 8192, label + ": the initialize frame fits the 8 KiB frame limit");
                var init = (await Send(f, frame))!.Value.GetProperty("result");
                check(init.GetProperty("protocolVersion").GetString() == client.Expected && f.Peer.NegotiatedVersion == client.Expected,
                    label + ": negotiates " + client.Expected);
                var info = frame["params"]!["clientInfo"]!;
                string evidence = $"mcp.client {info["name"]} {info["version"]} {client.Expected} caps={string.Join(',', client.Capabilities[variant]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal))}";
                check(f.Audit.Any(a => a.Code == evidence),
                    label + ": the audit records the client, its version, the negotiated revision and its capability names: " + evidence);
                var caps = init.GetProperty("capabilities");
                check(caps.EnumerateObject().Select(p => p.Name).SequenceEqual(["tools"]) &&
                      caps.GetProperty("tools").GetProperty("listChanged").GetBoolean() == false,
                    label + ": the server advertises only tools, without list changes, extensions or tasks");
                check(await f.Peer.ExchangeAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""u8.ToArray()) == null, label + ": initialized");
                var tools = (await Rpc(f, "tools/list", new { }))!.Value.GetProperty("result").GetProperty("tools");
                check(tools.GetArrayLength() == 4 && tools.EnumerateArray().All(t => t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean() &&
                      !t.GetProperty("annotations").GetProperty("destructiveHint").GetBoolean() && !t.GetProperty("annotations").GetProperty("openWorldHint").GetBoolean()),
                    label + ": tools are listed as read-only, non-destructive and closed-world");
                var ok = (await Rpc(f, "tools/call", new { name = "fixture_read", arguments = new { path = "notes/readme.txt" } }))!.Value.GetProperty("result");
                check(!ok.GetProperty("isError").GetBoolean() && ok.GetProperty("content")[0].GetProperty("text").GetString() == "read notes/readme.txt", label + ": a call succeeds");
                int calls = f.Calls;
                var bad = await Rpc(f, "tools/call", new { name = "fixture_read", arguments = new { path = 7 } });
                check(client.Expected == "2025-11-25"
                        ? bad!.Value.GetProperty("result").GetProperty("isError").GetBoolean() && bad.Value.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() == "read.invalid"
                        : Code(bad) == -32602,
                    label + ": an argument error is " + (client.Expected == "2025-11-25" ? "a tool execution error (SEP-1303)" : "a protocol error"));
                check(f.Calls == calls && Code(await Rpc(f, "tools/call", new { name = "shell", arguments = new { } })) == -32602, label + ": an unknown tool is a protocol error and nothing runs");
                var omitted = await Rpc(f, "tools/call", new { name = "fixture_read" });
                check(client.Expected == "2025-11-25"
                        ? omitted!.Value.GetProperty("result").GetProperty("isError").GetBoolean() && omitted.Value.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() == "read.invalid"
                        : Code(omitted) == -32602,
                    label + ": omitted arguments are " + (client.Expected == "2025-11-25" ? "a tool execution error" : "a protocol error"));
                var notObject = await Rpc(f, "tools/call", new { name = "fixture_read", arguments = "notes/readme.txt" });
                check(client.Expected == "2025-11-25"
                        ? notObject!.Value.GetProperty("result").GetProperty("isError").GetBoolean()
                        : Code(notObject) == -32602, label + ": a non-object arguments member is " + (client.Expected == "2025-11-25" ? "a tool execution error" : "a protocol error"));
                check(f.Calls == calls && Code(await Rpc(f, "tools/call", new { arguments = new { path = "x" } })) == -32602, label + ": a call without a tool name is a protocol error and nothing runs");
            }

        {
            var f = new Fixture();
            check(await f.Peer.ExchangeAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""u8.ToArray()) == null &&
                  Code(await Rpc(f, "tools/list", new { })) == -32002, "notifications/initialized before initialize readies nothing");
            await Send(f, Initialize("2025-11-25", new JsonObject()));
            check(Code(await Rpc(f, "tools/list", new { })) == -32002 && Code(await Rpc(f, "tools/call", new { name = "fixture_read", arguments = new { path = "notes/readme.txt" } })) == -32002 &&
                  f.Calls == 0, "after initialize, an earlier initialized does not count: discovery and calls still wait");
            await f.Peer.ExchangeAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""u8.ToArray());
            check((await Rpc(f, "tools/list", new { }))!.Value.TryGetProperty("result", out _), "initialized after initialize readies the session");
        }

        // ---- Version negotiation: supported versions echo, others are answered with the latest supported ----
        foreach (var (requested, answered) in new[] { ("2025-11-25", "2025-11-25"), ("2025-06-18", "2025-06-18"), ("2025-03-26", "2025-11-25"),
            ("2024-11-05", "2025-11-25"), ("2026-07-28", "2025-11-25"), ("2099-01-01", "2025-11-25") })
        {
            var f = new Fixture();
            var result = (await Send(f, Initialize(requested, new JsonObject())))!.Value.GetProperty("result");
            check(result.GetProperty("protocolVersion").GetString() == answered && f.Peer.NegotiatedVersion == answered &&
                  f.Audit.Any(a => a.Code == (requested == answered ? "mcp.version-accepted" : "mcp.version-offered")),
                $"initialize {requested} is answered with {answered}");
        }
        {
            var f = new Fixture();
            await Send(f, Initialize("2025-11-25", new JsonObject { ["roots\n{x}"] = new JsonObject() }, new { name = "evil\nclient {\"code\":1}", version = new string('9', 200) }));
            var code = f.Audit.Single(a => a.Code.StartsWith("mcp.client ", StringComparison.Ordinal)).Code;
            check(code == "mcp.client evil_client___code__1_ " + new string('9', 64) + " 2025-11-25 caps=roots__x_",
                "client-supplied names reach the audit only sanitised and bounded");
        }
        check(McpPeer.SupportedVersions.SequenceEqual(["2025-11-25", "2025-06-18"]) && McpPeer.Protocol == McpPeer.SupportedVersions[0],
            "the peer supports exactly 2025-11-25 and 2025-06-18, latest first");
        foreach (var malformed in new[] { "latest", "2025-6-18", "2025-11-25 ", "２０２５-11-25", "", "2025/11/25" })
        {
            var f = new Fixture();
            var refused = await Send(f, Initialize(malformed, new JsonObject()));
            var error = refused!.Value.GetProperty("error");
            check(error.GetProperty("code").GetInt32() == -32602 && error.GetProperty("data").GetProperty("supported").EnumerateArray().Select(v => v.GetString()).SequenceEqual(McpPeer.SupportedVersions) &&
                  f.Peer.NegotiatedVersion == null && Code(await Rpc(f, "tools/list", new { })) == -32002,
                "a malformed protocol version is refused with the supported list and negotiates nothing: " + JsonSerializer.Serialize(malformed));
            check((await Send(f, Initialize("2025-06-18", new JsonObject())))!.Value.GetProperty("result").GetProperty("protocolVersion").GetString() == "2025-06-18",
                "a refused initialize can be retried with a valid version");
        }

        // ---- Capability mismatches fail closed ----
        foreach (var (name, caps) in new (string, JsonNode?)[] {
            ("not an object", JsonValue.Create("all")), ("an array", new JsonArray()), ("null", null),
            ("roots not an object", new JsonObject { ["roots"] = true }), ("sampling not an object", new JsonObject { ["sampling"] = 1 }),
            ("elicitation not an object", new JsonObject { ["elicitation"] = "form" }), ("tasks not an object", new JsonObject { ["tasks"] = new JsonArray() }),
            ("extension settings not an object", new JsonObject { ["extensions"] = new JsonObject { ["io.modelcontextprotocol/ui"] = true } }),
            ("experimental settings not an object", new JsonObject { ["experimental"] = new JsonObject { ["x"] = 1 } }),
            ("roots.listChanged not a boolean", new JsonObject { ["roots"] = new JsonObject { ["listChanged"] = "yes" } }) })
        {
            var f = new Fixture();
            check(Code(await Send(f, Initialize("2025-11-25", caps))) == -32602 && f.Peer.NegotiatedVersion == null,
                "malformed client capabilities are refused: " + name);
        }
        {
            var f = new Fixture();
            var future = new JsonObject { ["futureCapability"] = new JsonObject { ["x"] = 1 }, ["extensions"] = new JsonObject { ["io.modelcontextprotocol/tasks"] = new JsonObject() } };
            var result = (await Send(f, Initialize("2025-11-25", future)))!.Value.GetProperty("result");
            check(result.GetProperty("capabilities").EnumerateObject().Select(p => p.Name).SequenceEqual(["tools"]),
                "an unknown capability or an extension the server lacks is ignored: core behaviour, nothing echoed");
            await f.Peer.ExchangeAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""u8.ToArray());
            int calls = f.Calls;
            foreach (var method in new[] { "resources/list", "resources/read", "resources/subscribe", "prompts/list", "prompts/get", "logging/setLevel",
                "completion/complete", "tasks/get", "tasks/list", "tasks/result", "tasks/cancel", "sampling/createMessage", "elicitation/create", "roots/list" })
                check(Code(await Rpc(f, method, new { })) == -32601, "a feature the server did not advertise is refused: " + method);
            check(Code(await Rpc(f, "tools/call", new { name = "fixture_read", arguments = new { path = "notes/readme.txt" }, task = new { ttl = 60000 } })) == -32602 && f.Calls == calls,
                "a task-augmented tools/call is refused (tasks were not negotiated) and nothing runs");
            check(Code(await Rpc(f, "server/discover", new { })) == -32601, "server/discover after initialize is still a plain Method not found");
            check(Code(await Send(f, Initialize("2025-11-25", new JsonObject()))) == -32602 && f.Peer.NegotiatedVersion == "2025-11-25",
                "a second initialize is refused and the negotiated version stands");
        }
        {
            var f = new Fixture();
            var modern = new { _meta = new Dictionary<string, object> { ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientCapabilities"] = new { } } };
            check(Code(await Rpc(f, "tools/list", modern)) == -32002 && Code(await Rpc(f, "tools/call", new { name = "fixture_read", arguments = new { path = "notes/readme.txt" },
                    _meta = modern._meta })) == -32002 && f.Calls == 0,
                "a stateless 2026-07-28 request without initialize is refused with a non-modern error, and nothing runs");
        }
    }
}
