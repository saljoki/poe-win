using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Poe.Contracts;
using Poe.Host.Linux;
using Poe.Runtime.Linux;

// Regressions for Antigravity's review of #149 at 4c911b8 (B1, S1, S2).
internal static partial class HostChecks
{
    static readonly List<string> regressionFailures = [];

    static async Task Regression(string description, Func<Task<bool>> check)
    {
        bool ok;
        try { ok = await check(); }
        catch (Exception e) { ok = false; description += " (" + e.GetType().Name + ": " + e.Message + ")"; }
        if (ok) Check(true, description);
        else { regressionFailures.Add(description); Console.WriteLine("FAIL " + description); }
    }

    // A run that behaves like LinuxTurnLauncher on cancellation: it keeps cleaning up for a while, then reports.
    static Func<TurnRequest, CancellationToken, Task<TurnResult>> SettlesAfterCancel(TurnResult outcome, TimeSpan cleanup,
        TaskCompletionSource entered, TaskCompletionSource settled) => async (_, ct) =>
    {
        entered.TrySetResult();
        try { await Task.Delay(Timeout.Infinite, ct); }
        catch (OperationCanceledException) { }
        await Task.Delay(cleanup);
        settled.TrySetResult();
        return outcome;
    };

    static async Task<(TurnResult Result, bool LauncherDone, TimeSpan Elapsed)> CancelDuringRun(LauncherFixture fixture, TurnResult outcome,
        TimeSpan cleanup)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Run = SettlesAfterCancel(outcome, cleanup, entered, settled);
        using var cancel = new CancellationTokenSource();
        var pending = new LauncherClient(fixture.Path).LaunchAsync(LauncherProtocol.Registration, Request(), cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var timer = Stopwatch.StartNew();
        cancel.Cancel();
        TurnResult result;
        try { result = await pending; }
        catch (OperationCanceledException) { result = new(TurnStatus.Cancelled, null, null, "client.threw", []); }
        return (result, settled.Task.IsCompleted, timer.Elapsed);
    }

    static async Task Regressions()
    {
        var unverified = new TurnResult(TurnStatus.Unknown, null, null, "runtime.cleanup_unverified", []);
        var verified = new TurnResult(TurnStatus.Cancelled, null, null, "runtime.cancelled", []);

        // B1: a cancelled turn whose cleanup the launcher cannot verify must reach the host as Unknown.
        await using (var fixture = new LauncherFixture())
        {
            var (result, done, _) = await CancelDuringRun(fixture, unverified, TimeSpan.FromMilliseconds(150));
            await Regression("B1 host cancellation keeps the launcher's Unknown/runtime.cleanup_unverified",
                () => Task.FromResult(result.Status == TurnStatus.Unknown && result.DiagnosticCode == "runtime.cleanup_unverified" && done));
            var (clean, cleanDone, _) = await CancelDuringRun(fixture, verified, TimeSpan.FromMilliseconds(150));
            await Regression("B1 host cancellation returns the launcher's verified Cancelled after cleanup",
                () => Task.FromResult(clean.Status == TurnStatus.Cancelled && clean.DiagnosticCode == "runtime.cancelled" && cleanDone));
        }

        // B1: the launcher still replies after the host half-closes (hang-up), so the outcome is not lost.
        await using (var fixture = new LauncherFixture())
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Run = SettlesAfterCancel(unverified, TimeSpan.FromMilliseconds(100), entered, settled);
            using var socket = await fixture.ConnectAsync();
            await socket.SendAsync(Frame(Request()));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            socket.Shutdown(SocketShutdown.Send);
            var reply = await ReadAll(socket);
            await Regression("B1 launcher replies with its settled outcome after the host hangs up",
                () => Task.FromResult(reply.Length > 4 && Decode(reply) is { Status: TurnStatus.Unknown, DiagnosticCode: "runtime.cleanup_unverified" }));
        }

        // B1: a launcher that closes after cancellation without any outcome leaves the turn Unknown, never Cancelled.
        await using (var fixture = new LauncherFixture())
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Run = async (_, ct) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); throw new IOException("lost"); };
            using var cancel = new CancellationTokenSource();
            var pending = new LauncherClient(fixture.Path).LaunchAsync(LauncherProtocol.Registration, Request(), cancel.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancel.Cancel();
            TurnResult? result = null;
            try { result = await pending; } catch (OperationCanceledException) { }
            await Regression("B1 cancellation with no launcher outcome is Unknown/runtime.cleanup_unverified",
                () => Task.FromResult(result is { Status: TurnStatus.Unknown, DiagnosticCode: "runtime.cleanup_unverified" }));
        }

        // Bounded wait: a launcher whose cleanup does not settle within the bound leaves the turn Unknown, promptly.
        await using (var fixture = new LauncherFixture())
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Run = SettlesAfterCancel(verified, TimeSpan.FromSeconds(4), entered, settled);
            using var cancel = new CancellationTokenSource();
            var pending = new LauncherClient(fixture.Path, TimeSpan.FromSeconds(1)).LaunchAsync(LauncherProtocol.Registration, Request(), cancel.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var timer = Stopwatch.StartNew();
            cancel.Cancel();
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(10));
            await Regression("bounded settle: unsettled cleanup returns Unknown/runtime.cleanup_unverified within its bound",
                () => Task.FromResult(result is { Status: TurnStatus.Unknown, DiagnosticCode: "runtime.cleanup_unverified" } &&
                    timer.Elapsed < TimeSpan.FromSeconds(3) && !settled.Task.IsCompleted));
            Check(LauncherProtocol.CancelSettleBound > TimeSpan.FromSeconds(19) && LauncherProtocol.CancelSettleBound <= TimeSpan.FromSeconds(30),
                "production settle bound covers LinuxTurnLauncher's cleanup and stays within the host's stop budget");
        }

        // Launcher stop during a turn still delivers the settled outcome.
        await using (var fixture = new LauncherFixture())
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Run = SettlesAfterCancel(unverified, TimeSpan.FromMilliseconds(100), entered, settled);
            var pending = new LauncherClient(fixture.Path).LaunchAsync(LauncherProtocol.Registration, Request(), default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            fixture.Stop();
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(10));
            await Regression("launcher stop delivers Unknown/runtime.cleanup_unverified to the host",
                () => Task.FromResult(result is { Status: TurnStatus.Unknown, DiagnosticCode: "runtime.cleanup_unverified" }));
        }

        // S1: a malformed server.pem stops the host with a message and exit code 3, before the store opens.
        string pemRoot = TempDirectory();
        try
        {
            var store = new ProtectedStore(pemRoot, Posix.geteuid());
            using var serverCert = Certificate(ServerAuth);
            File.WriteAllText(store.Config, $"{{\"ConfigVersion\":1,\"Enabled\":true,\"Port\":{FreeLoopbackPort()},\"ServerCertificateSha256\":\"{Pin(serverCert)}\",\"OperatorCertificateSha256\":\"{new string('b', 64)}\"}}");
            File.WriteAllText(store.ServerKey, "-----BEGIN CERTIFICATE-----\n!!!!\n-----END CERTIFICATE-----\n");
            File.SetUnixFileMode(store.Config, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(store.ServerKey, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var error = Console.Error;
            var captured = new StringWriter();
            Console.SetError(captured);
            int status;
            try { status = await Poe.Host.Linux.Program.Guarded(() => Poe.Host.Linux.Program.ServeStoreAsync(store, "/nonexistent/launcher.sock")); }
            finally { Console.SetError(error); }
            await Regression("S1 malformed server.pem refuses with exit 3 before the store opens",
                () => Task.FromResult(status == 3 && captured.ToString().Contains("server.pem") && !Directory.Exists(store.Data)));
        }
        finally { Directory.Delete(pemRoot, true); }

        // A launcher outcome followed by anything else is not released.
        string rawDir = TempDirectory();
        try
        {
            using var raw = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            string rawPath = Path.Combine(rawDir, "raw.sock");
            raw.Bind(new UnixDomainSocketEndPoint(rawPath));
            raw.Listen(1);
            var serve = Task.Run(async () =>
            {
                using var peer = await raw.AcceptAsync();
                await using var stream = new NetworkStream(peer, ownsSocket: false);
                _ = await TurnFrame.ReadAsync<TurnRequest>(stream, default);
                await TurnFrame.WriteAsync(stream, Answer(Request()), default);
                await stream.WriteAsync(new byte[] { 0 });
                peer.Shutdown(SocketShutdown.Send);
            });
            var trailing = await new LauncherClient(rawPath).LaunchAsync(LauncherProtocol.Registration, Request(), default);
            await serve.WaitAsync(TimeSpan.FromSeconds(10));
            Check(trailing is { Status: TurnStatus.Unknown, Answer: null }, "launcher outcome with trailing bytes is never released");
        }
        finally { Directory.Delete(rawDir, true); }

        // S2: the no-network self-check must probe IPv6 as well as IPv4, and refuse open IPv6 egress.
        var targets = new List<IPEndPoint>();
        try { Egress.Require(t => { targets.Add(t); return SocketError.AccessDenied; }); } catch (UnauthorizedAccessException) { }
        await Regression("S2 egress self-check probes an IPv6 documentation address",
            () => Task.FromResult(targets.Any(t => t.AddressFamily == AddressFamily.InterNetworkV6 && t.Address.Equals(IPAddress.Parse("2001:db8::1")))));
        bool refusedOpenV6;
        try
        {
            Egress.Require(t => t.AddressFamily == AddressFamily.InterNetworkV6 ? SocketError.Success : SocketError.NetworkUnreachable);
            refusedOpenV6 = false;
        }
        catch (UnauthorizedAccessException) { refusedOpenV6 = true; }
        await Regression("S2 host stops when IPv6 egress is open although IPv4 has no route", () => Task.FromResult(refusedOpenV6));

        if (regressionFailures.Count != 0)
            throw new InvalidOperationException("FAIL " + regressionFailures.Count + " review regression(s): " + string.Join("; ", regressionFailures));
    }
}
