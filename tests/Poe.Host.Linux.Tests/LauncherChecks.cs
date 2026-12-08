using System.Buffers.Binary;
using System.Net.Sockets;
using Poe.Contracts;
using Poe.Host.Linux;
using Poe.Runtime.Linux;

internal static partial class HostChecks
{
    const uint HostUid = 991;

    sealed class LauncherFixture : IAsyncDisposable
    {
        internal readonly string Directory = TempDirectory();
        internal string Path => System.IO.Path.Combine(Directory, "launcher.sock");
        internal PeerCredentials Peer = new(4242, HostUid, HostUid);
        internal int Dispatched;
        internal Func<TurnRequest, CancellationToken, Task<TurnResult>> Run;
        readonly Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        readonly CancellationTokenSource stop = new();
        readonly Task serving;
        internal LauncherServer Server { get; }

        internal LauncherFixture(Func<TurnRequest, CancellationToken, Task<TurnResult>>? run = null, TimeSpan? readTimeout = null)
        {
            Run = run ?? ((r, _) => Task.FromResult(Answer(r)));
            listener.Bind(new UnixDomainSocketEndPoint(Path));
            listener.Listen(8);
            Server = new LauncherServer(HostUid, (r, ct) => { Interlocked.Increment(ref Dispatched); return Run(r, ct); }, _ => Peer,
                readTimeout: readTimeout ?? TimeSpan.FromSeconds(2));
            serving = Server.ServeAsync(listener, stop.Token);
        }

        internal async Task<Socket> ConnectAsync()
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path));
            return socket;
        }

        internal void Stop() => stop.Cancel();
        internal Task Serving => serving;

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            try { await serving.WaitAsync(TimeSpan.FromSeconds(25)); } catch (OperationCanceledException) { }
            listener.Dispose();
            System.IO.Directory.Delete(Directory, true);
        }
    }

    // What the installed worker answers for each purpose; the native drills run the real one.
    internal static TurnResult Answer(TurnRequest r) => new(TurnStatus.Success, r.Purpose switch {
        TurnPurpose.InitialAssessment => "Synthetic Linux assessment.",
        TurnPurpose.PeerReply => "Synthetic Linux peer reply.",
        _ => "Synthetic Linux synthesis." }, null, null, []);

    static async Task<byte[]> ReadAll(Socket socket)
    {
        using var buffer = new MemoryStream();
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var chunk = new byte[4096];
        try
        {
            int read;
            while ((read = await socket.ReceiveAsync(chunk, SocketFlags.None, bound.Token)) > 0) buffer.Write(chunk, 0, read);
        }
        catch (SocketException) { } // a reset after unread input is also a close without a reply
        return buffer.ToArray();
    }

    static async Task<byte[]> Exchange(LauncherFixture fixture, byte[] send, bool halfClose = false)
    {
        using var socket = await fixture.ConnectAsync();
        try
        {
            await socket.SendAsync(send);
            if (halfClose) socket.Shutdown(SocketShutdown.Send);
        }
        catch (SocketException) { return []; } // the launcher already closed: a refusal
        return await ReadAll(socket);
    }

    static byte[] Frame(TurnRequest request)
    {
        using var stream = new MemoryStream();
        TurnFrame.WriteAsync(stream, request, default).GetAwaiter().GetResult();
        return stream.ToArray();
    }

    static TurnResult Decode(byte[] reply)
    {
        int size = BinaryPrimitives.ReadInt32LittleEndian(reply);
        if (reply.Length != size + 4) throw new InvalidDataException("Trailing launcher output.");
        return Wire.Decode<TurnResult>(reply.AsSpan(4));
    }

    static async Task LauncherServerChecks()
    {
        Refuses<ArgumentException>(() => new LauncherServer(0, (_, _) => Task.FromResult(Answer(Request()))), "launcher cannot be configured to serve root");
        var probe = new LauncherServer(HostUid, (_, _) => Task.FromResult(Answer(Request())));
        Check(probe.Authorized(new(10, HostUid, HostUid)), "host account peer authorized");
        Check(!probe.Authorized(new(10, 0, 0)), "root peer refused");
        Check(!probe.Authorized(new(10, HostUid + 1, HostUid)), "other account refused even with the host group");
        Check(!probe.Authorized(new(0, HostUid, HostUid)), "peer without a process refused");

        // The kernel reports the real connecting process.
        string dir = TempDirectory();
        try
        {
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(Path.Combine(dir, "s")));
            listener.Listen(1);
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await client.ConnectAsync(new UnixDomainSocketEndPoint(Path.Combine(dir, "s")));
            using var accepted = await listener.AcceptAsync();
            var who = LauncherServer.ReadPeer(accepted);
            Check(who.Pid == Environment.ProcessId && who.Uid == Posix.geteuid(), "SO_PEERCRED reports the connecting process and its effective UID");
        }
        finally { Directory.Delete(dir, true); }

        await using (var fixture = new LauncherFixture())
        {
            var request = Request();
            var reply = Decode(await Exchange(fixture, Frame(request)));
            Check(reply.Status == TurnStatus.Success && reply.Answer == "Synthetic Linux assessment." && fixture.Dispatched == 1,
                "host account gets exactly one result for one turn");
            foreach (var (peer, label) in new (PeerCredentials, string)[] {
                (new(4242, 0, 0), "root"), (new(4242, 1000, HostUid), "another account in the host group"), (new(4242, 65534, 65534), "nobody") })
            {
                fixture.Peer = peer;
                Check((await Exchange(fixture, Frame(request))).Length == 0 && fixture.Dispatched == 1, "launcher closes without a turn for " + label);
            }
            fixture.Peer = new(4242, HostUid, HostUid);
            foreach (var (bytes, label) in new (byte[], string)[] {
                ([0, 0, 0, 0], "a zero-length frame"), ([255, 255, 255, 127], "an oversized frame"), ([255, 255, 255, 255], "a negative length"),
                ([5, 0, 0, 0, (byte)'{', (byte)'}', 0, 0, 0], "a malformed envelope"), ([10, 0, 0], "a truncated header"),
                (Frame(Request()) [..^3], "a truncated body") })
                Check((await Exchange(fixture, bytes, halfClose: true)).Length == 0 && fixture.Dispatched == 1, "launcher refuses " + label + " without dispatch");
            var invalid = Wire.Encode(new TurnResult(TurnStatus.Success, "x", null, null, []));
            var wrongType = new byte[invalid.Length + 4];
            BinaryPrimitives.WriteInt32LittleEndian(wrongType, invalid.Length); invalid.CopyTo(wrongType, 4);
            Check((await Exchange(fixture, wrongType, halfClose: true)).Length == 0 && fixture.Dispatched == 1, "launcher refuses a frame that is not a turn request");
            using (var idle = await fixture.ConnectAsync())
                Check((await ReadAll(idle)).Length == 0 && fixture.Dispatched == 1, "silent connection times out without dispatch");
        }

        // Hang-up, an extra byte and launcher stop each cancel the running turn.
        foreach (var how in new[] { "hang-up", "extra byte", "launcher stop" })
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var fixture = new LauncherFixture(async (_, ct) => {
                entered.SetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { cancelled.SetResult(); throw; }
                return Answer(Request());
            });
            using var socket = await fixture.ConnectAsync();
            await socket.SendAsync(Frame(Request()));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (how == "hang-up") socket.Shutdown(SocketShutdown.Send);
            else if (how == "extra byte") await socket.SendAsync(new byte[] { 0 });
            else fixture.Stop();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(true, how + " cancels the running turn");
            if (how == "launcher stop") await fixture.Serving.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // At most two turns run at once; a third is told the launcher is busy.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int running = 0;
        var two = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var fixture = new LauncherFixture(async (r, _) => {
            if (Interlocked.Increment(ref running) == 2) two.SetResult();
            await release.Task; return Answer(r); }))
        {
            var first = Exchange(fixture, Frame(Request()));
            var second = Exchange(fixture, Frame(Request()));
            await two.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var third = Decode(await Exchange(fixture, Frame(Request())));
            Check(third.Status == TurnStatus.Denied && third.DiagnosticCode == "runtime.busy" && fixture.Dispatched == 2, "third concurrent turn refused as busy");
            release.SetResult();
            Check(Decode(await first).Status == TurnStatus.Success && Decode(await second).Status == TurnStatus.Success, "admitted turns complete");
        }
    }

    static async Task LauncherClientChecks()
    {
        await using var fixture = new LauncherFixture();
        var client = new LauncherClient(fixture.Path);
        var request = Request();
        var result = await client.LaunchAsync(LauncherProtocol.Registration, request, default);
        Check(result.Status == TurnStatus.Success && result.Answer == "Synthetic Linux assessment.", "host client receives the launcher's result");
        foreach (var (registration, label) in new (AgentRegistration, string)[] {
            (LauncherProtocol.Registration with { ExecutionProfile = "native.claude" }, "another profile"),
            (LauncherProtocol.Registration with { AgentId = Guid.NewGuid() }, "another agent"),
            (LauncherProtocol.Registration with { ModelId = "other-model" }, "another model"),
            (LauncherProtocol.Registration with { Capabilities = [Capability.StructuredResponse, Capability.Streaming] }, "an extra capability") })
        {
            int before = fixture.Dispatched;
            var denied = await client.LaunchAsync(registration, request, default);
            Check(denied.Status == TurnStatus.Denied && fixture.Dispatched == before, "host client refuses " + label + " before connecting");
        }
        var adapter = new LinuxFixtureAdapter(client);
        try { await adapter.InvokeAsync(Request() with { AgentId = Guid.NewGuid() }, default); Check(false, "adapter accepted another agent"); }
        catch (ContractException e) { Check(e.Code == ErrorCode.Denied, "adapter refuses a turn for another agent"); }
        var missing = await new LauncherClient(Path.Combine(fixture.Directory, "absent.sock")).LaunchAsync(LauncherProtocol.Registration, request, default);
        Check(missing.Status == TurnStatus.Denied && missing.DiagnosticCode == "runtime.launcher_unavailable", "missing launcher is a denial, not a fallback");
        fixture.Peer = new(1, 0, 0);
        int dispatched = fixture.Dispatched;
        var refused = await client.LaunchAsync(LauncherProtocol.Registration, request, default);
        Check(refused is { Status: TurnStatus.Unknown, DiagnosticCode: "runtime.launcher_lost", Answer: null } && fixture.Dispatched == dispatched,
            "launcher refusing the peer after the request is written gives Unknown/runtime.launcher_lost and no dispatch");
        fixture.Peer = new(4242, HostUid, HostUid);
        // A request write that fails after part or all of the frame has left is Unknown, never a denial.
        foreach (bool whole in new[] { false, true })
        {
            int before = fixture.Dispatched;
            var failing = new LauncherClient(fixture.Path, writeRequest: async (stream, r, ct) =>
            {
                using var frame = new MemoryStream();
                await TurnFrame.WriteAsync(frame, r, ct);
                var bytes = frame.ToArray();
                await stream.WriteAsync(whole ? bytes : bytes[..(bytes.Length / 2)], ct);
                await stream.FlushAsync(ct);
                throw new IOException("write failed after " + (whole ? "the whole frame" : "part of the frame"));
            });
            var written = await failing.LaunchAsync(LauncherProtocol.Registration, request, default);
            Check(written is { Status: TurnStatus.Unknown, DiagnosticCode: "runtime.launcher_lost", Answer: null },
                "failed request write after " + (whole ? "the whole frame" : "part of the frame") + " is Unknown/runtime.launcher_lost, never Denied");
            if (whole)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (fixture.Dispatched == before && timer.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
                Check(fixture.Dispatched == before + 1, "the launcher did dispatch the whole frame the host saw fail");
            }
            else Check(fixture.Dispatched == before, "a partial frame is never dispatched");
        }
        fixture.Run = (_, _) => throw new IOException("unit lost");
        var lost = await client.LaunchAsync(LauncherProtocol.Registration, request, default);
        Check(lost.Status == TurnStatus.Unknown && lost.DiagnosticCode == "runtime.launcher_lost", "launcher that drops a dispatched turn yields Unknown");
        fixture.Run = (_, _) => Task.FromResult(new TurnResult(TurnStatus.Success, null, null, null, []));
        var malformed = await client.LaunchAsync(LauncherProtocol.Registration, request, default);
        Check(malformed.Status == TurnStatus.Unknown, "malformed launcher result is never released");
        var hung = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Run = async (_, ct) => { hung.SetResult(); try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { stopped.SetResult(); throw; } return Answer(request); };
        using var cancel = new CancellationTokenSource();
        var pending = client.LaunchAsync(LauncherProtocol.Registration, request, cancel.Token);
        await hung.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Check(true, "host cancellation reaches the launcher's running turn");
        var aborted = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Check(aborted.Status == TurnStatus.Unknown && aborted.Answer == null, "a run that fails during cancellation leaves the turn Unknown");
    }

    static async Task EntryPoint()
    {
        Check(await Poe.Host.Linux.Program.Main(["--self-check"]) == 0, "self-check entry point succeeds without touching state");
        Check(await Poe.Host.Linux.Program.Main([]) == 2 && await Poe.Host.Linux.Program.Main(["--serve"]) == 2, "unknown host invocations refused");
        string root = TempDirectory();
        try
        {
            // This test process is not the hardened unit (root, capabilities or no no_new_privs), so serving refuses
            // before reading configuration or creating the Rooms store.
            var error = Console.Error;
            var captured = new StringWriter();
            Console.SetError(captured);
            int status;
            try { status = await Poe.Host.Linux.Program.Main(["--serve", root]); }
            finally { Console.SetError(error); }
            string message = captured.ToString();
            Check(status == 3 && !Directory.Exists(Path.Combine(root, "rooms")) &&
                (message.Contains("never runs as root") || message.Contains("requires no_new_privs") || message.Contains("holds capabilities")),
                "host refuses to serve outside its unprivileged no_new_privs unit, by its identity check, before touching state");
        }
        finally { Directory.Delete(root, true); }
    }
}
