using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;
using Poe.Tools.Host;
using Poe.Tools.Mcp;
using PoeWin;

// Raw sockets on purpose: an HTTP client would tidy the requests the listener has to refuse.
internal static class ToolListenerChecks
{
    const string File = "tool-listener-checks.sqlite";
    static readonly Caller owner = new(Guid.NewGuid());
    static readonly Guid project = Guid.NewGuid();

    internal static async Task Run()
    {
        await Folder();
        await using (var none = await Host()) await Transport(none);
        await Bodies();
        await Allowances();
        await Connections();
        await Turns();
        await Seats();
        await SeatReadsEndWithTheTurn();
        await StopSignal();
        await ClosingWithATurnOpen();
    }

    static async Task Folder()
    {
        string directory = Integration.PrivateDirectory();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var folder = new DirectoryInfo(directory);
                var acl = folder.GetAccessControl();
                acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, AccessControlType.Allow));
                folder.SetAccessControl(acl);
            }
            else System.IO.File.SetUnixFileMode(directory, System.IO.File.GetUnixFileMode(directory) | UnixFileMode.GroupRead);
            bool refused = false;
            try { await (await RoomTools.StartAsync(directory, File, TimeProvider.System, default)).DisposeAsync(); }
            catch (UnauthorizedAccessException) { refused = true; }
            Check(refused && !Directory.EnumerateFileSystemEntries(directory).Any(), "a shared folder is refused before a receipt store is created");
        }
        finally { Directory.Delete(directory, true); }
    }

    static async Task Transport(Fixture f)
    {
        var url = new Uri(f.Tools.Url);
        Check(url is { Scheme: "http", Host: "127.0.0.1", AbsolutePath: "/mcp", Port: >= 1024 }, "tools listen on a loopback port the system chose");
        Check(!await Reachable(IPAddress.IPv6Loopback, url.Port) && !await Reachable(IPAddress.Parse("127.0.0.2"), url.Port),
            "tools listen on no other address");
        string? urls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", "http://0.0.0.0:0;http://[::1]:0");
        try
        {
            await using var second = await Host();
            Check(new Uri(second.Tools.Url) is { Host: "127.0.0.1" } other && other.Port != url.Port, "the environment cannot move the listener");
        }
        finally { Environment.SetEnvironmentVariable("ASPNETCORE_URLS", urls); }

        var binding = Binding();
        await f.Tools.TurnAsync(binding, () => Grant(binding), new Source(), async turn =>
        {
            string auth = "Authorization: Bearer " + turn.Token.Value;
            foreach (string target in new[] { "/", "/mcp/", "/MCP", "/mcp?token=1", "/%6dcp", "//mcp", "/mcp/../mcp", "/.well-known/oauth-protected-resource",
                "/.well-known/oauth-authorization-server", f.Tools.Url })
                Check((await f.Send(Request(f, auth, Initialize, target: target))).Status == 404, $"{(target == f.Tools.Url ? "an absolute target" : target)} is not served");
            foreach (var (name, value) in new[] { ("Host", f.Authority), ("Origin", "https://example.invalid"), ("Authorization", "Bearer " + turn.Token.Value),
                ("Content-Type", "application/json"), ("Accept", "application/json"), ("Mcp-Session-Id", "a"), ("MCP-Protocol-Version", McpPeer.Protocol) })
            {
                string twice = $"{name}: {value}\r\n" + (name is "Origin" or "Mcp-Session-Id" or "MCP-Protocol-Version" ? $"{name}: {value}\r\n" : "");
                Check((await f.Send(Request(f, auth, Initialize, extra: twice))).Status == 400, "a repeated " + name + " is refused");
            }
            Check((await f.Send(Request(f, auth, Initialize, host: "localhost:" + url.Port))).Status == 403 &&
                (await f.Send(Request(f, auth, Initialize, extra: "Origin: http://" + f.Authority + "\r\n"))).Status == 403, "another host name or a browser origin is refused");
            var get = await f.Send(Request(f, auth, "", method: "GET"));
            Check(get.Status == 405 && get.Header("Allow") == "POST, DELETE" && get.Header("Server") is null, "only POST and DELETE are served and the server is not named");
            Check((await f.Send(Request(f, "X-None: 1", Initialize))).Status == 401 &&
                (await f.Send(Request(f, "Authorization: Bearer ${POE_TOOLS_TOKEN}", Initialize))).Status == 401, "no token, or one the client did not expand, is refused");
            var h2 = await f.Send("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n");
            Check(h2.Status is 0 or 400 or 505, "HTTP/2 is not served");

            string[] opened = new string[4];
            for (int i = 0; i < 4; i++) opened[i] = (await f.Send(Request(f, auth, Initialize))).Header("Mcp-Session-Id")!;
            Check(opened.All(id => id is { Length: > 20 }) && (await f.Send(Request(f, auth, Initialize))).Status == 400, "a turn holds four sessions");
            Check((await f.Send(Request(f, auth, "", method: "DELETE", extra: Session(opened[0])))).Status == 204 &&
                (await f.Send(Request(f, auth, Initialize))) is { Status: 200 } again && again.Header("Mcp-Session-Id") is not null &&
                (await f.Send(Request(f, auth, List, extra: Session(opened[0])))).Status == 404, "DELETE ends one session and frees its place");
            return true;
        });
    }

    static async Task Bodies()
    {
        await using var f = await Host(new(BodySeconds: 1));
        var binding = Binding();
        await f.Tools.TurnAsync(binding, () => Grant(binding), new Source(), async turn =>
        {
            string auth = "Authorization: Bearer " + turn.Token.Value;
            string large = Initialize + new string(' ', McpHttpEndpoint.MaxBody);
            string exact = Initialize + new string(' ', McpHttpEndpoint.MaxBody - Initialize.Length);
            Check((await f.Send(Request(f, auth, exact))).Status == 200, "a body of exactly the limit is read");
            Check((await f.Send(Request(f, auth, large))).Status == 413, "a larger declared body is refused");
            Check((await f.Send(Request(f, auth, large, chunked: true))).Status == 413, "a larger chunked body is refused");
            Check((await f.Send(Request(f, auth, Initialize, chunked: true))).Status == 200, "a small chunked body is read");
            Check((await f.Send(Request(f, auth, Initialize, declared: Initialize.Length + 40))).Status == 408, "a body shorter than declared times out");
            Check((await f.Send(Request(f, auth, Initialize, declared: Initialize.Length - 1))).Status is 200 or 400,
                "a body longer than declared is cut at its declared length");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var slow = await f.Send("POST /mcp HTTP/1.1\r\nHost: " + f.Authority + "\r\nX-Slow: ");
            Check(slow.Status is 0 or 408 && watch.Elapsed < TimeSpan.FromSeconds(8), "unfinished headers are dropped");
            using (var trickle = await f.Connect())
            {
                watch.Restart();
                var stream = trickle.GetStream();
                await stream.WriteAsync(Encoding.ASCII.GetBytes(Request(f, auth, "", declared: 4000)));
                using var stop = new CancellationTokenSource();
                var feed = Task.Run(async () =>
                {
                    // Well above Kestrel's minimum data rate, so only the total deadline can end it.
                    try { while (!stop.IsCancellationRequested) { await stream.WriteAsync(new byte[100].Select(_ => (byte)' ').ToArray()); await Task.Delay(100); } }
                    catch (IOException) { }
                });
                var reply = await Read(stream);
                await stop.CancelAsync();
                await feed;
                Check(reply.Status == 408 && watch.Elapsed < TimeSpan.FromSeconds(3), "a body sent a little at a time still has one deadline");
            }
            Check((await f.Send(Request(f, auth, Initialize))).Status == 200, "the listener serves the turn after every refusal");
            return true;
        });
    }

    static async Task Allowances()
    {
        var clock = new Clock();
        await using var f = await Host(new(RequestsPerTurn: 6, UnknownRequests: 3), clock);
        Guid first = Guid.NewGuid();
        var a = Binding(turn: first);
        var b = Binding();
        await f.Tools.TurnAsync(a, () => Grant(a), new Source(), turnA => f.Tools.TurnAsync(b, () => Grant(b), new Source(), async turnB =>
        {
            string authA = "Authorization: Bearer " + turnA.Token.Value, authB = "Authorization: Bearer " + turnB.Token.Value;
            var unknown = new List<int>();
            for (int i = 0; i < 6; i++) unknown.Add((await f.Send(Request(f, i % 2 == 0 ? "X-None: 1" : "Authorization: Bearer nobody", Initialize))).Status);
            Check(unknown.SequenceEqual([401, 401, 401, 429, 429, 429]) && f.Audit().Count(code => code == "session.denied") == 3,
                "callers without a live token share a small allowance, so they cannot fill the audit");
            var own = new List<int>();
            for (int i = 0; i < 8; i++) own.Add((await f.Send(Request(f, authA, "", method: "GET"))).Status);
            Check(own.SequenceEqual([405, 405, 405, 405, 405, 405, 429, 429]), "a live turn has its own allowance");
            Check((await f.Send(Request(f, authB, Initialize))).Status == 200, "one turn cannot use up another's");
            clock.Advance(ToolListenerLimits.Window);
            Check((await f.Send(Request(f, authA, "", method: "GET"))).Status == 405 && (await f.Send(Request(f, "X-None: 1", Initialize))).Status == 401,
                "allowances return after a minute");
            return true;
        }));
    }

    static async Task Connections()
    {
        await using var f = await Host(new(Connections: 2));
        using (var one = await f.Connect())
        using (var two = await f.Connect())
        {
            // Kestrel counts a connection once it is accepted, so prove both are held before trying a third.
            foreach (var held in new[] { one, two })
            {
                await held.GetStream().WriteAsync(Encoding.ASCII.GetBytes(Request(f, "X-None: 1", Initialize, target: "/", close: false)));
                Check((await Read(held.GetStream(), toEnd: false)).Status == 404, "a held connection is served");
            }
            Check((await f.Send(Request(f, "X-None: 1", Initialize))).Status == 0, "a connection over the limit is dropped");
        }
        for (int i = 0; ; i++)
        {
            if ((await f.Send(Request(f, "X-None: 1", Initialize))).Status == 401) break;
            if (i == 40) throw new InvalidOperationException("The listener did not recover its connections.");
            await Task.Delay(50);
        }
        Check(true, "closing one lets the next connect");
    }

    static async Task Turns()
    {
        await using var f = await Host();
        var a = Binding();
        var b = Binding();
        Message Said(TurnBinding t, string text) => new(Guid.NewGuid(), t.RoomId, 1, SenderKind.Operator, owner.ActorId, [], MessageKind.Question,
            null, null, DateTimeOffset.UtcNow, text, [], "fixture", Visibility.Room);
        var inA = Said(a, "Only room A.");
        var inB = Said(b, "Only room B.");
        TurnToken? kept = null;
        string session = "";
        bool revoked = false;
        string reply = await f.Tools.TurnAsync(a, () => revoked ? null : Grant(a), new Source(inA), turnA =>
            f.Tools.TurnAsync(b, () => Grant(b), new Source(inB), async turnB =>
            {
                kept = turnA.Token;
                string authA = "Authorization: Bearer " + turnA.Token.Value, authB = "Authorization: Bearer " + turnB.Token.Value;
                session = await Open(f, authA);
                string other = await Open(f, authB);
                Check((await f.Send(Request(f, authA, Call(inA.MessageId), extra: Session(session)))).Body.Contains("Only room A.") &&
                    (await f.Send(Request(f, authB, Call(inB.MessageId), extra: Session(other)))).Body.Contains("Only room B."), "two rooms read their own message at once");
                var crossed = await f.Send(Request(f, authA, Call(inB.MessageId), extra: Session(session)));
                Check(!crossed.Body.Contains("Only room") && crossed.Body.Contains("\"isError\":true"), "one room's turn cannot read the other's message");
                Check((await f.Send(Request(f, authA, List, extra: Session(other)))).Status == 404, "one turn cannot use the other's session");
                Check(!(await f.Send(Request(f, authA, List, extra: Session(session)))).Body.Contains("fixture_"), "only pilot tools are listed");
                revoked = true;
                var after = await f.Send(Request(f, authA, Call(inA.MessageId), extra: Session(session)));
                Check(!after.Body.Contains("Only room") && (await f.Send(Request(f, authB, Call(inB.MessageId), extra: Session(other)))).Body.Contains("Only room B."),
                    "withdrawing one turn's grant stops its reads at once and no other turn's");
                await Refused(ErrorCode.Conflict, () => f.Tools.TurnAsync(b, () => Grant(b), new Source(inB), _ => Task.FromResult(true)), "a turn has one session at a time");
                return "The token was " + turnA.Token.Value;
            }));
        Check(reply.EndsWith(kept!.Value, StringComparison.Ordinal) &&
            (await f.Send(Request(f, "Authorization: Bearer " + kept.Value, List, extra: Session(session)))).Status == 401,
            "a token repeated in a reply is dead before the reply can be published");
        foreach (var error in new Exception[] { new InvalidOperationException("The client failed."), new OperationCanceledException() })
        {
            var turn = Binding();
            try { await f.Tools.TurnAsync<bool>(turn, () => Grant(turn), new Source(), open => { kept = open.Token; throw error; }); }
            catch (Exception caught) when (ReferenceEquals(caught, error)) { }
            Check((await f.Send(Request(f, "Authorization: Bearer " + kept.Value, Initialize))).Status == 401, $"a turn that ends with {error.GetType().Name} is closed");
        }
        var failing = Binding();
        await f.Tools.TurnAsync(failing, () => Grant(failing), new Source { Fail = true }, async turn =>
        {
            string auth = "Authorization: Bearer " + turn.Token.Value;
            string id = await Open(f, auth);
            var failed = await f.Send(Request(f, auth, Call(Guid.NewGuid()), extra: Session(id)));
            Check(failed.Status == 200 && failed.Body.Contains("\"isError\":true") && !failed.Body.Contains("private path"), "a failing source is reported without its details");
            return true;
        });
        Check(f.Audit().Count(code => code == "session.opened") == f.Audit().Count(code => code == "session.closed"), "every opened turn is closed in the audit");
        string bytes = string.Concat(Directory.GetFiles(f.Directory).Select(path => ReadShared(path)));
        Check(!bytes.Contains(kept.Value) && !bytes.Contains(session), "no token or session id is stored");
    }

    // What a seat's launcher gets from the host: one turn's tools, for that turn only.
    static async Task Seats()
    {
        await using var f = await Host();
        TurnRequest Turn() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, TurnPurpose.InitialAssessment, RoomMode.Roundtable, "reviewer",
            new([], false, null), DateTimeOffset.UtcNow.AddMinutes(1), [Capability.StructuredResponse, Capability.ReadOnlyTools]);
        TurnBinding For(TurnRequest turn) => new(owner, turn.RoomId, project, turn.AgentId, Guid.NewGuid(), turn.TurnId, "check.v1");
        SeatToolGrant Allow(TurnBinding binding, params string[] tools) => new(binding, () => new(binding, Classification.NonSensitive, [Capability.ReadOnlyTools], [.. tools]), new Source());
        var answer = new TurnResult(TurnStatus.Success, "answer", null, null, []);

        foreach (var family in Enum.GetValues<NativeFamily>())
        {
            string? auth = null;
            var result = await WindowsTurnLauncher.WithToolsAsync(f.Tools.ForSeats(t => Allow(For(t), "room_message")), Turn(), async tools =>
            {
                auth = "Authorization: Bearer " + tools.Token;
                var launch = tools.Launch(family, SeatEnvironment.Build(family, "win", "account", "roaming", "local", "scratch"));
                Check(tools.Url == f.Tools.Url && launch.Arguments.Any(a => a.Contains(f.Tools.Url)) && launch.Environment[ToolMount.TokenVariable] == tools.Token,
                    $"a {family} seat's launch points at this host's listener with its own turn's token");
                Check((await f.Send(Request(f, auth, Initialize))).Status == 200, $"the {family} seat's token opens a session during its turn");
                return answer;
            }, default);
            Check(result == answer && (await f.Send(Request(f, auth!, Initialize))).Status == 401, $"the {family} seat's token is dead before its result is returned");
        }

        int runs = 0;
        async Task<bool> Refused(Func<TurnRequest, SeatToolGrant?> grant) => await WindowsTurnLauncher.WithToolsAsync(f.Tools.ForSeats(grant), Turn(), _ =>
        {
            runs++;
            return Task.FromResult(answer);
        }, default) is { Status: TurnStatus.Denied, DiagnosticCode: "runtime.tools_unavailable" };
        Check(await Refused(_ => null) && await Refused(t => Allow(For(t))) && await Refused(t => Allow(For(t), "room_message", "fixture_read")) && runs == 0,
            "a seat turn without a grant, or with a tool outside the pilot, is refused before the seat is asked");
        Check(await Refused(t => Allow(For(t) with { TurnId = Guid.NewGuid() }, "room_message")) && await Refused(t => Allow(For(t) with { RoomId = Guid.NewGuid() }, "room_message")) &&
            await Refused(t => Allow(For(t) with { AgentId = Guid.NewGuid() }, "room_message")) && runs == 0, "a grant for another turn, room or agent gives a seat no tools");
        Check(await Refused(t => new(For(t), () => null, new Source())) && await Refused(t => new(For(t), () => Grant(For(t) with { RoomId = Guid.NewGuid() }), new Source())) && runs == 0,
            "a grant that is withdrawn, or not the binding's own, gives a seat no tools");
        foreach (string[] granted in new string[][] { ["room_message"], ["room_evidence"], ["room_message", "room_evidence"] })
        {
            string[]? mounted = null;
            await WindowsTurnLauncher.WithToolsAsync(f.Tools.ForSeats(t => Allow(For(t), granted)), Turn(), tools => { mounted = [.. tools.Tools]; return Task.FromResult(answer); }, default);
            Check(mounted!.SequenceEqual(granted.Order(StringComparer.Ordinal)), "a seat is given exactly the tools its grant names: " + string.Join(" and ", granted));
        }
        Check(f.Audit().Count(code => code == "session.opened") == f.Audit().Count(code => code == "session.closed"), "every seat turn that opened is closed in the audit");
        Check(!new ToolTurn(f.Tools.Url, new("secret")).ToString().Contains("secret"), "printing a turn does not show its token");
    }

    // The broker waits for proof that a seat has stopped. Until then its client may still run and still holds the token.
    static async Task SeatReadsEndWithTheTurn()
    {
        var clock = new Clock();
        await using var f = await Host(clock: clock);
        foreach (string how in new[] { "is cancelled", "is out of time" })
        {
            var turn = new TurnRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, TurnPurpose.InitialAssessment, RoomMode.Roundtable, "reviewer",
                new([], false, null), clock.GetUtcNow().AddMinutes(1), [Capability.StructuredResponse, Capability.ReadOnlyTools]);
            var binding = new TurnBinding(owner, turn.RoomId, project, turn.AgentId, Guid.NewGuid(), turn.TurnId, "check.v1");
            Message Said() => new(Guid.NewGuid(), turn.RoomId, 1, SenderKind.Operator, owner.ActorId, [], MessageKind.Question, null, null, DateTimeOffset.UtcNow, "Said in the room.", [], "fixture", Visibility.Room);
            Message early = Said(), late = Said();
            using var stop = new CancellationTokenSource();
            await WindowsTurnLauncher.WithToolsAsync(f.Tools.ForSeats(_ => new(binding, () => Grant(binding), new Source(early, late))), turn, async tools =>
            {
                string auth = "Authorization: Bearer " + tools.Token, session = await Open(f, auth);
                async Task<bool> Reads(Message message) => (await f.Send(Request(f, auth, Call(message.MessageId), extra: Session(session)))).Body.Contains("Said in the room.");
                bool before = await Reads(early);
                clock.Advance(TimeSpan.FromSeconds(59));
                if (how == "is cancelled") stop.Cancel(); else clock.Advance(TimeSpan.FromSeconds(1));
                Check(before && !await Reads(late), "a seat's reads end when its turn " + how + ", before the seat has gone");
                return new(TurnStatus.Cancelled, null, null, "runtime.cancelled", []);
            }, stop.Token);
        }
    }

    // The process's stop signals are the host's. This one is registered first, so it is asked last and sees what the others said.
    static async Task StopSignal()
    {
        if (OperatingSystem.IsWindows()) { Console.WriteLine("SKIP tools: the stop signal check needs a signal a process can send itself"); return; }
        var taken = new TaskCompletionSource<bool>();
        using var last = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, context =>
        {
            taken.TrySetResult(context.Cancel);
            context.Cancel = true;
        });
        await using var f = await Host();
        using (var kill = System.Diagnostics.Process.Start("kill", ["-TERM", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)])) await kill.WaitForExitAsync();
        Check(!await taken.Task.WaitAsync(TimeSpan.FromSeconds(10)), "an open listener does not take the host's stop signal");
    }

    static async Task ClosingWithATurnOpen()
    {
        string directory = Integration.PrivateDirectory();
        try
        {
            var tools = await RoomTools.StartAsync(directory, File, TimeProvider.System, default);
            var binding = Binding();
            string result = await tools.TurnAsync(binding, () => Grant(binding), new Source(), async _ => { await tools.DisposeAsync(); return "the turn's own result"; });
            using var receipts = SqliteReceiptStore.Open(Path.Combine(directory, File));
            Check(result == "the turn's own result" && receipts.ReadAudit().Select(row => row.Code).SequenceEqual(["session.opened", "session.closed"]),
                "closing the tools under an open turn records its end and keeps its result");
        }
        finally { Directory.Delete(directory, true); }
    }

    static readonly string Initialize = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "initialize",
        @params = new { protocolVersion = McpPeer.Protocol, capabilities = new { }, clientInfo = new { name = "check", version = "1" } } });
    const string List = """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""";
    static string Call(Guid id) => JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new { name = "room_message", arguments = new { id = id.ToString("D") } } });
    static async Task<string> Open(Fixture f, string authorization)
    {
        string id = (await f.Send(Request(f, authorization, Initialize))).Header("Mcp-Session-Id")!;
        var ready = await f.Send(Request(f, authorization, """{"jsonrpc":"2.0","method":"notifications/initialized"}""", extra: Session(id)));
        return ready.Status == 202 ? id : throw new InvalidOperationException("The session did not open.");
    }

    static string Session(string id) => $"Mcp-Session-Id: {id}\r\nMCP-Protocol-Version: {McpPeer.Protocol}\r\n";

    static string Request(Fixture f, string authorization, string body, string method = "POST", string target = "/mcp", string? host = null,
        string extra = "", bool chunked = false, int? declared = null, bool close = true) =>
        $"{method} {target} HTTP/1.1\r\nHost: {host ?? f.Authority}\r\n{authorization}\r\nContent-Type: application/json\r\nAccept: application/json\r\n{extra}" +
        (close ? "Connection: close\r\n" : "") + (chunked ? $"Transfer-Encoding: chunked\r\n\r\n{body.Length:x}\r\n{body}\r\n0\r\n\r\n" : $"Content-Length: {declared ?? body.Length}\r\n\r\n{body}");

    static TurnBinding Binding(Guid? turn = null) => new(owner, Guid.NewGuid(), project, Guid.NewGuid(), Guid.NewGuid(), turn ?? Guid.NewGuid(), "check.v1");
    static ReadGrant? Grant(TurnBinding binding) => PilotTools.Grant(binding, Classification.NonSensitive, [Capability.ReadOnlyTools], ["room_message"]);

    static async Task<Fixture> Host(ToolListenerLimits? limits = null, TimeProvider? clock = null)
    {
        string directory = Integration.PrivateDirectory();
        try { return new(directory, await RoomTools.StartAsync(directory, File, clock ?? TimeProvider.System, default, limits)); }
        catch { Directory.Delete(directory, true); throw; }
    }

    static string ReadShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file, Encoding.Latin1);
        return reader.ReadToEnd();
    }

    static async Task<bool> Reachable(IPAddress address, int port)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6) return false;
        using var client = new TcpClient(address.AddressFamily);
        try { await client.ConnectAsync(address, port).WaitAsync(TimeSpan.FromSeconds(3)); return true; }
        catch (Exception e) when (e is SocketException or TimeoutException) { return false; }
    }

    static async Task Refused(ErrorCode code, Func<Task> action, string name)
    {
        try { await action(); } catch (ContractException e) when (e.Code == code) { Check(true, name); return; }
        throw new InvalidOperationException(name);
    }

    sealed record Response(int Status, string Head, string Body)
    {
        internal string? Header(string name) => Head.Split("\r\n").Skip(1).Select(line => line.Split(": ", 2))
            .SingleOrDefault(pair => pair[0].Equals(name, StringComparison.OrdinalIgnoreCase))?[1];
    }

    // Status 0 means the connection ended without a reply.
    static async Task<Response> Read(NetworkStream stream, bool toEnd = true)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var received = new MemoryStream();
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer, limit.Token);
                if (read == 0) break;
                received.Write(buffer, 0, read);
                if (!toEnd && Encoding.ASCII.GetString(received.ToArray()).Contains("\r\n\r\n")) break;
            }
        }
        catch (IOException) { }
        string text = Encoding.UTF8.GetString(received.ToArray());
        int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return end < 0 ? new(0, "", "") : new(int.Parse(text.AsSpan(9, 3), System.Globalization.CultureInfo.InvariantCulture), text[..end], text[(end + 4)..]);
    }

    sealed class Fixture(string directory, RoomTools tools) : IAsyncDisposable
    {
        internal RoomTools Tools => tools;
        internal string Directory => directory;
        internal string Authority => new Uri(tools.Url).Authority;

        internal async Task<TcpClient> Connect()
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, new Uri(tools.Url).Port);
            return client;
        }

        internal async Task<Response> Send(string request)
        {
            using var client = await Connect();
            try { await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(request)); } catch (IOException) { }
            return await Read(client.GetStream());
        }

        internal string[] Audit()
        {
            using var receipts = SqliteReceiptStore.Open(Path.Combine(directory, File));
            return [.. receipts.ReadAudit().Select(row => row.Code)];
        }

        public async ValueTask DisposeAsync()
        {
            int port = new Uri(tools.Url).Port;
            await tools.DisposeAsync();
            Check(!await Reachable(IPAddress.Loopback, port), "the port closes with the host");
            System.IO.Directory.Delete(directory, true);
        }
    }

    sealed class Source(params Message[] messages) : IRoomReadSource
    {
        internal bool Fail { get; init; }
        public Task<Message?> MessageAsync(Guid roomId, Guid messageId, CancellationToken cancellation) =>
            Fail ? throw new IOException("private path") : Task.FromResult(messages.SingleOrDefault(m => m.MessageId == messageId));
        public Task<RoomEvidence?> EvidenceAsync(Guid roomId, Guid agentId, Guid evidenceId, CancellationToken cancellation) => Task.FromResult<RoomEvidence?>(null);
    }

    sealed class Clock : TimeProvider
    {
        long ticks = DateTimeOffset.UtcNow.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance(TimeSpan time) => Interlocked.Add(ref ticks, time.Ticks);
    }

    static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine("PASS tools: " + name);
    }
}
