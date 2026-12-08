using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Poe.Contracts;

namespace Poe.Runtime.Linux;

// Fixed facts shared by the unprivileged host and the privileged launcher. Neither side reads them from a request.
public static class LauncherProtocol
{
    public const string SocketPath = "/run/poe-rooms/launcher.sock";
    public const string HostUser = "poe-rooms";
    public const int MaxConcurrentTurns = 2;
    public static readonly TimeSpan RequestReadTimeout = TimeSpan.FromSeconds(5);
    // How long the host waits for the launcher's outcome after cancelling a sent turn. It exceeds the worst case
    // of LinuxTurnLauncher's cleanup (unit stop 10 s, creator exit 3 s, cgroup removal 5 s).
    public static readonly TimeSpan CancelSettleBound = TimeSpan.FromSeconds(30);
    // How long the launcher keeps trying to deliver one outcome frame.
    public static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);
    public static AgentRegistration Registration { get; } = new(Guid.Parse("5b7f3c1e-2a64-4d0f-9e2b-7c1d4a8e6f30"),
        Guid.Parse("c3e8a9d2-71f4-4b6a-8d05-2f9e1b7c4a63"), "synthetic-v1", [Capability.StructuredResponse], "fixture.linux", true, Entitlement.Permitted);
}

internal readonly record struct PeerCredentials(int Pid, uint Uid, uint Gid);

// The only privileged component. It accepts one frozen v1 turn per connection from the host account,
// runs the installed fixture in the fixed C10 sandbox and returns one result. It never takes a command,
// path, profile or registration from the caller, never serves root and refuses every other account.
internal sealed class LauncherServer
{
    readonly uint hostUid;
    readonly Func<TurnRequest, CancellationToken, Task<TurnResult>> run;
    readonly Func<Socket, PeerCredentials> peer;
    readonly SemaphoreSlim slots;
    readonly TimeSpan readTimeout;

    internal LauncherServer(uint hostUid, Func<TurnRequest, CancellationToken, Task<TurnResult>> run,
        Func<Socket, PeerCredentials>? peer = null, int maxTurns = LauncherProtocol.MaxConcurrentTurns, TimeSpan? readTimeout = null)
    {
        if (hostUid == 0) throw new ArgumentException("The launcher never serves root.", nameof(hostUid));
        if (maxTurns is < 1 or > LauncherProtocol.MaxConcurrentTurns) throw new ArgumentOutOfRangeException(nameof(maxTurns));
        this.hostUid = hostUid;
        this.run = run ?? throw new ArgumentNullException(nameof(run));
        this.peer = peer ?? ReadPeer;
        slots = new SemaphoreSlim(maxTurns, maxTurns);
        this.readTimeout = readTimeout ?? LauncherProtocol.RequestReadTimeout;
    }

    internal static Task<TurnResult> RunInstalledFixture(TurnRequest request, CancellationToken ct) =>
        new LinuxTurnLauncher(request.RoomId, LauncherProtocol.Registration).LaunchAsync(LauncherProtocol.Registration, request, ct);

    // hostUid is never 0 (constructor), so a root peer never matches.
    internal bool Authorized(PeerCredentials who) => who.Pid > 0 && who.Uid == hostUid;

    internal static PeerCredentials ReadPeer(Socket socket)
    {
        Span<byte> value = stackalloc byte[12];
        // SOL_SOCKET / SO_PEERCRED: the kernel's record of the connecting process, not a claim it makes.
        if (socket.GetRawSocketOption(1, 17, value) != 12) throw new SocketException((int)SocketError.ProtocolNotSupported);
        return new(BinaryPrimitives.ReadInt32LittleEndian(value), BinaryPrimitives.ReadUInt32LittleEndian(value[4..]),
            BinaryPrimitives.ReadUInt32LittleEndian(value[8..]));
    }

    internal async Task ServeAsync(Socket listener, CancellationToken stop)
    {
        var running = new List<Task>();
        try
        {
            while (true)
            {
                Socket client;
                try { client = await listener.AcceptAsync(stop); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                running.RemoveAll(t => t.IsCompleted);
                running.Add(HandleAsync(client, stop));
            }
        }
        finally
        {
            // Stopping cancels every turn; each turn's own cleanup kills and verifies its unit.
            try { await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(25)); }
            catch (TimeoutException) { Console.Error.WriteLine("Launcher stopped with turn cleanup still pending."); }
        }
    }

    // Returns whether a turn was dispatched. Every refusal closes the connection without dispatching.
    internal async Task<bool> HandleAsync(Socket client, CancellationToken stop)
    {
        using (client)
        {
            PeerCredentials who;
            try { who = peer(client); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { return false; }
            if (!Authorized(who)) return false;
            await using var stream = new NetworkStream(client, ownsSocket: false);
            TurnRequest request;
            try
            {
                using var first = CancellationTokenSource.CreateLinkedTokenSource(stop);
                first.CancelAfter(readTimeout);
                request = await TurnFrame.ReadAsync<TurnRequest>(stream, first.Token);
                request.Validate();
            }
            catch (Exception e) when (e is IOException or ContractException or OperationCanceledException or SocketException or System.Text.Json.JsonException)
            { return false; }
            if (!slots.Wait(0))
            {
                await TryReplyAsync(client, new TurnResult(TurnStatus.Denied, null, null, "runtime.busy", []));
                return false;
            }
            try
            {
                using var turn = CancellationTokenSource.CreateLinkedTokenSource(stop);
                using var watching = new CancellationTokenSource();
                // The host sends nothing after its request. Hang-up or any further byte cancels the turn.
                var hangup = WatchAsync(stream, turn, watching.Token);
                TurnResult? result = null;
                try
                {
                    result = await run(request, turn.Token);
                    result.Validate();
                }
                // A failed or malformed run gets no reply: the host records Unknown and pauses the room.
                catch (Exception e) when (e is not OutOfMemoryException) { result = null; }
                finally { watching.Cancel(); }
                try { await hangup; } catch (OperationCanceledException) { }
                // Reply even after cancellation: the settled outcome (Cancelled, TimedOut or Unknown with
                // runtime.cleanup_unverified) is what the host must record. A host that has gone simply misses it.
                if (result != null) await TryReplyAsync(client, result);
                return true;
            }
            finally { slots.Release(); }
        }
    }

    static async Task WatchAsync(Stream stream, CancellationTokenSource turn, CancellationToken watching)
    {
        try
        {
            _ = await stream.ReadAsync(new byte[1], watching);
            turn.Cancel();
        }
        catch (OperationCanceledException) when (watching.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { turn.Cancel(); }
    }

    // Bounded independently of the launcher's stop, so an outcome settled during shutdown is still delivered.
    static async Task TryReplyAsync(Socket client, TurnResult result)
    {
        try
        {
            using var bound = new CancellationTokenSource(LauncherProtocol.ReplyTimeout);
            await using var stream = new NetworkStream(client, ownsSocket: false);
            await TurnFrame.WriteAsync(stream, result, bound.Token);
            client.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException or ContractException) { }
    }
}

// Entry point for the socket-activated launcher unit.
internal static class LauncherService
{
    [DllImport("libc", SetLastError = true)] static extern uint geteuid();

    internal static async Task<int> RunAsync()
    {
        if (!OperatingSystem.IsLinux() || geteuid() != 0)
        {
            Console.Error.WriteLine("The launcher runs only as the root-owned socket-activated unit.");
            return 2;
        }
        uint host;
        Socket listener;
        try
        {
            host = HostAccount(File.ReadAllLines("/etc/passwd"), LauncherProtocol.HostUser);
            listener = Activated(Environment.GetEnvironmentVariable("LISTEN_PID"), Environment.GetEnvironmentVariable("LISTEN_FDS"),
                Environment.ProcessId);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or SocketException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Launcher refused to start: " + e.Message);
            return 2;
        }
        Environment.SetEnvironmentVariable("LISTEN_PID", null);
        Environment.SetEnvironmentVariable("LISTEN_FDS", null);
        Environment.SetEnvironmentVariable("LISTEN_FDNAMES", null);
        using var stop = new CancellationTokenSource();
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Cancel(); });
        using (listener)
            await new LauncherServer(host, LauncherServer.RunInstalledFixture).ServeAsync(listener, stop.Token);
        return 0;
    }

    // Exactly one passwd entry with this name and a non-root UID. Anything else refuses.
    internal static uint HostAccount(string[] passwd, string name)
    {
        var entries = passwd.Select(line => line.Split(':')).Where(fields => fields.Length == 7 && fields[0] == name).ToArray();
        if (entries.Length != 1 || passwd.Count(line => line.StartsWith(name + ":", StringComparison.Ordinal)) != 1 ||
            !uint.TryParse(entries[0][2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uint uid) ||
            uid == 0)
            throw new InvalidDataException("The host account is missing, duplicated or privileged.");
        return uid;
    }

    // systemd passes the listening socket as descriptor 3. Require exactly one, meant for this process,
    // and require it to be a listening AF_UNIX stream socket.
    internal static Socket Activated(string? listenPid, string? listenFds, int self)
    {
        if (listenPid != self.ToString(System.Globalization.CultureInfo.InvariantCulture) || listenFds != "1")
            throw new InvalidDataException("The launcher requires exactly one socket from systemd.");
        var socket = new Socket(new SafeSocketHandle(3, ownsHandle: true));
        if (socket.AddressFamily != AddressFamily.Unix || socket.SocketType != SocketType.Stream ||
            !(socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.AcceptConnection) is int listening && listening != 0))
        {
            socket.Dispose();
            throw new InvalidDataException("The launcher socket is not a listening Unix stream socket.");
        }
        return socket;
    }
}
