using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Policy;

namespace Poe.Runtime.Remote.Tests;

internal static class Expect
{
    internal static void That([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static void Same<T>(T expected, T actual, string message) =>
        That(EqualityComparer<T>.Default.Equals(expected, actual), $"{message}: expected {expected}, got {actual}");

    internal static void Stopped(TurnResult result, TurnStatus status, string? code, string message)
    {
        Same(status, result.Status, message + " status");
        Same(code, result.DiagnosticCode, message + " code");
        That(result.Answer is null && result.Disagreements.IsEmpty && result.Reply is null, message + " kept text");
        result.Validate();
    }

    internal static void Refused(ErrorCode code, Action action, string message)
    {
        try { action(); }
        catch (ContractException e) { Same(code, e.Code, message); return; }
        throw new InvalidOperationException(message + ": was allowed");
    }

    // Real time only bounds a hang; it never decides an outcome.
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    internal static async Task<T> Soon<T>(Task<T> task, string what)
    {
        try { return await task.WaitAsync(Patience); }
        catch (TimeoutException) { throw new InvalidOperationException("never finished: " + what); }
    }
    internal static async Task Soon(Task task, string what)
    {
        try { await task.WaitAsync(Patience); }
        catch (TimeoutException) { throw new InvalidOperationException("never finished: " + what); }
    }
    internal static async Task Until(Func<bool> condition, string what)
    {
        long end = Environment.TickCount64 + (long)Patience.TotalMilliseconds;
        for (int tries = 0; !condition(); tries++)
        {
            if (Environment.TickCount64 > end) throw new InvalidOperationException("never happened: " + what);
            // Most waits are over at once, and Windows would round even the shortest delay up to its 15 ms tick.
            if (tries < 100) await Task.Yield(); else await Task.Delay(1);
        }
    }
}

// Time moves only when a test moves it.
internal sealed class ManualClock : TimeProvider
{
    DateTimeOffset now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    readonly List<Alarm> alarms = [];
    int reads;
    Action<int>? reading;
    // Called before each read of the time from now on, with its number, so a test can act between two steps of the code it checks.
    internal Action<int>? Reading { set { reads = 0; reading = value; } }
    public override DateTimeOffset GetUtcNow() { reading?.Invoke(Interlocked.Increment(ref reads)); lock (alarms) return now; }
    // Moves the time without firing the timers that fall due, as when a machine is slow or its clock is set.
    internal void Step(double seconds) { lock (alarms) now += TimeSpan.FromSeconds(seconds); }
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var alarm = new Alarm(this, callback, state);
        alarm.Change(dueTime, period);
        return alarm;
    }
    internal void Advance(TimeSpan by)
    {
        List<Alarm> due;
        lock (alarms) { now += by; due = [.. alarms.Where(a => a.Due <= now).OrderBy(a => a.Due)]; foreach (var a in due) alarms.Remove(a); }
        foreach (var a in due) a.Fire();
    }
    internal void Advance(double seconds) => Advance(TimeSpan.FromSeconds(seconds));
    // Waits until this many timers are due in exactly this long, so an advance cannot run ahead of the wait it is meant to end.
    internal Task Armed(double seconds, string what, int count = 1) =>
        Expect.Until(() => { lock (alarms) return alarms.Count(a => a.Due == now + TimeSpan.FromSeconds(seconds)) >= count; }, "timer: " + what);
    // Keeps time moving until the task ends. For checks of what must hold however the timing falls.
    internal async Task Drive(Task task, double step, string what)
    {
        for (int i = 0; !task.IsCompleted; i++)
        {
            if (i == 2000) throw new InvalidOperationException("never finished: " + what);
            await Task.WhenAny(task, Task.Delay(i < 20 ? 1 : 10));
            if (!task.IsCompleted && i >= 20) Advance(step);
        }
    }

    sealed class Alarm(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        internal DateTimeOffset Due;
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            bool fire = false;
            lock (clock.alarms)
            {
                clock.alarms.Remove(this);
                if (dueTime == TimeSpan.Zero) fire = true;
                else if (dueTime != Timeout.InfiniteTimeSpan) { Due = clock.now + dueTime; clock.alarms.Add(this); }
            }
            if (fire) ThreadPool.QueueUserWorkItem(_ => Fire());
            return true;
        }
        internal void Fire() => callback(state);
        public void Dispose() { lock (clock.alarms) clock.alarms.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}

// Certificates made for this run and kept in memory. No key is ever written to the repository.
internal static class Certificates
{
    internal static readonly X509Certificate2 Host = Create("host"), WorkerA = Create("worker a"), WorkerB = Create("worker b"),
        Stranger = Create("stranger"), Expired = Create("expired", until: 2025), Future = Create("future", from: 2098);

    // In date by the machine's clock as well as the injected one, in case a platform's own TLS looks.
    static X509Certificate2 Create(string name, int from = 2024, int until = 2099)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Poe remote fixture " + name, key, HashAlgorithmName.SHA256);
        using var made = request.CreateSelfSigned(new(from, 1, 1, 0, 0, 0, TimeSpan.Zero), new(until, 12, 31, 0, 0, 0, TimeSpan.Zero));
        // Through PKCS#12 because Windows TLS cannot use an ephemeral key.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
    }
}

internal sealed class Folder : IDisposable
{
    internal readonly string Root = Directory.CreateTempSubdirectory("poe-remote-").FullName;
    internal string File(string name) => Path.Combine(Root, name);
    // The room store accepts only a private folder, which on Windows means an access list of its own.
    DirectoryInfo? rooms;
    internal string Rooms() => (rooms ??= FixtureDirectory.Create()).FullName;
    // What a crash at this moment would leave on the disk: every commit so far, and nothing else.
    internal static string Crash(string database, string copy)
    {
        System.IO.File.Copy(database, copy);
        if (System.IO.File.Exists(database + "-wal")) System.IO.File.Copy(database + "-wal", copy + "-wal");
        return copy;
    }
    public void Dispose() { rooms?.Delete(true); Directory.Delete(Root, recursive: true); }
}

internal sealed class Authority : IRemoteTurnAuthority
{
    internal readonly ConcurrentDictionary<Guid, Guid> Claims = [];
    internal readonly ConcurrentQueue<RemoteTurnScope> Asked = [];
    internal volatile bool Permit = true;
    internal long Revision = 7;
    internal ImmutableArray<string> Effective = [PolicyCapabilities.TurnStructured];
    internal PolicyOutcome Outcome = PolicyOutcome.Permitted;
    internal Exception? Fault;
    internal Func<TurnRequest, Guid?>? Lookup;
    public Guid? ClaimToken(TurnRequest request) => Lookup is not null ? Lookup(request) : Claims.TryGetValue(request.TurnId, out var token) ? token : null;
    public PolicyEvaluation Authorize(RemoteTurnScope scope)
    {
        Asked.Enqueue(scope);
        if (Fault is not null) throw Fault;
        return Permit ? PolicyEvaluation.Allow("fixture.permitted", Effective, [], Revision) with { Outcome = Outcome } : PolicyEvaluation.Deny(PolicyOutcome.Denied, "fixture.denied");
    }
}

internal sealed class Provider(AgentRegistration registration) : IProviderAdapter
{
    int runs;
    internal int Runs => Volatile.Read(ref runs);
    internal AgentRegistration Registration = registration;
    internal ProviderHealth Health = ProviderHealth.Ready;
    internal Func<TurnRequest, CancellationToken, Task<TurnResult>> Answer = (_, _) => Task.FromResult(Text("synthetic answer"));
    public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation) => Task.FromResult(Registration);
    public Task<ProviderHealth> HealthAsync(CancellationToken cancellation) => Task.FromResult(Health);
    public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken cancellation) { Interlocked.Increment(ref runs); return Answer(request, cancellation); }

    internal static TurnResult Text(string answer) => new(TurnStatus.Success, answer, new(10, 20), null, []);
    // Runs until it is stopped, then confirms the stop.
    internal static async Task<TurnResult> UntilStopped(TurnRequest request, CancellationToken token) { await Task.Delay(Timeout.Infinite, token); return Text("unreachable"); }
}

// One host, one worker and the wire between them, all in this process.
internal sealed class Rig : IAsyncDisposable
{
    internal static readonly Guid AgentId = new("77777777-7777-7777-7777-777777777777"), ProviderId = new("88888888-8888-8888-8888-888888888888");
    internal static readonly Guid A = new("aaaaaaaa-0000-0000-0000-000000000001"), B = new("bbbbbbbb-0000-0000-0000-000000000002");
    internal static readonly WorkBudget Budget = new(1000, 0, 120);
    internal static readonly AgentRegistration Agent = new(AgentId, ProviderId, "fixture-model-1", [Capability.StructuredResponse], "fixture.remote", true, Entitlement.Permitted);
    internal static readonly RemoteAgent Enrolled = new(AgentId, ProviderId, "fixture-model-1");
    // Idle is long enough that no test's clock jump trips it by accident; tests of the limit itself set their own. The rest
    // differ from one another and from the beat, so a test can wait for the one timer it means.
    internal static readonly RemoteLimits Limits = new() { Idle = TimeSpan.FromSeconds(300), Handshake = TimeSpan.FromSeconds(9), Write = TimeSpan.FromSeconds(7) };
    internal const string Secret = "SECRET-FIXTURE";

    internal readonly Folder Folder = new();
    internal readonly ManualClock Clock = new();
    internal readonly Authority Authority = new();
    internal readonly Provider Provider = new(Agent), ProviderB = new(Agent);
    internal readonly RemoteLimits HostLimits, WorkerLimits;
    internal RemoteHost Host;
    internal RemoteWorker Worker;

    internal Rig(RemoteLimits? host = null, RemoteLimits? worker = null, bool enroll = true)
    {
        HostLimits = host ?? Limits;
        WorkerLimits = worker ?? Limits;
        Host = OpenHost(Folder.File("host.sqlite"));
        if (enroll)
        {
            Host.Enroll(A, RemoteIdentity.Pin(Certificates.WorkerA), [Enrolled], [Capability.StructuredResponse]);
            Host.SetEnabled(A, true);
        }
        Worker = OpenWorker(Folder.File("worker.sqlite"));
    }

    internal static bool Screen(string text) => text.Contains(Secret, StringComparison.Ordinal);

    internal RemoteHostOptions HostOptions(string path) => new(path, Certificates.Host, Authority, Screen, Budget) { Enabled = true, Limits = HostLimits, Clock = Clock };
    internal RemoteHost OpenHost(string path) => RemoteHost.Open(HostOptions(path));
    internal RemoteWorkerOptions WorkerOptions(string path) =>
        new(path, Certificates.WorkerA, RemoteIdentity.Pin(Certificates.Host), A, 1, Screen, Budget) { Enabled = true, Limits = WorkerLimits, Clock = Clock };
    internal RemoteWorker OpenWorker(string path, Func<RemoteWorkerOptions, RemoteWorkerOptions>? change = null, Provider? provider = null) =>
        RemoteWorker.Open((change ?? (o => o))(WorkerOptions(path)), provider ?? Provider);

    internal IProviderAdapter Seat(Guid? worker = null) => Host.Seat(worker ?? A, Agent);
    internal bool Connected(Guid? worker = null) => Host.Link(worker ?? A, AgentId) is not null;

    // Waits for a connection newer than the given one. An older one may still be there, about to be replaced or not yet cleared
    // away, and would be sent the test's next turn.
    internal Task Joined(HostLink? before, Guid? worker = null, Task? orEnded = null) =>
        Expect.Until(() => (Host.Link(worker ?? A, AgentId) is { } now && now != before) || orEnded is { IsCompleted: true }, "a worker joining");

    // Both ends running and past their greetings.
    internal async Task<Session> ConnectAsync(RemoteWorker? worker = null, Guid? id = null)
    {
        var before = Host.Link(id ?? A, AgentId);
        var session = Start(worker ?? Worker);
        await Joined(before, id, session.Host);
        Expect.That(Connected(id), "the worker was refused: " + (session.Host.IsCompleted ? session.Host.Result : ""));
        return session;
    }
    internal Session Start(RemoteWorker worker, Action<Duplex>? prepare = null)
    {
        var duplex = new Duplex();
        prepare?.Invoke(duplex);
        return new(duplex, Host.RunLinkAsync(duplex.Host, CancellationToken.None), worker.RunAsync(duplex.Worker, CancellationToken.None));
    }

    // Connects the usual worker, waits for both ends to finish and returns what the host said. A worker still busy with its last
    // connection would refuse the next one itself.
    internal async Task<string> TurnedAwayAsync(string what)
    {
        var session = Start(Worker);
        string code = await Expect.Soon(session.Host, what);
        await Expect.Soon(session.Worker, what);
        return code;
    }

    // A request whose claim the host holds.
    internal TurnRequest Turn(Guid? room = null, double seconds = 60, string text = "synthetic question", Guid? turn = null, ImmutableArray<Capability>? capabilities = null)
    {
        var roomId = room ?? Guid.NewGuid();
        var now = Clock.GetUtcNow();
        var message = new Message(Guid.NewGuid(), roomId, 1, SenderKind.Operator, Guid.NewGuid(), [], MessageKind.Question, null, null, now, text, [], "fixture.1", Visibility.Room);
        var request = new TurnRequest(roomId, turn ?? Guid.NewGuid(), AgentId, 1, TurnPurpose.InitialAssessment, RoomMode.Roundtable, "reviewer",
            new([message], false, null), now.AddSeconds(seconds), capabilities ?? [Capability.StructuredResponse]);
        Authority.Claims[request.TurnId] = Guid.NewGuid();
        return request;
    }

    // The grant the host would issue for this request, for tests that play the host themselves.
    internal RemoteGrant Grant(TurnRequest request, byte[]? encoded = null) => new(Guid.NewGuid(), A, 1, request.RoomId, request.TurnId, request.AgentId,
        Authority.Claims[request.TurnId], RemoteFrames.Sha256(encoded ?? Wire.Encode(request)), Budget, Clock.GetUtcNow(), request.DeadlineUtc);

    internal RemoteAttempt Attempt(TurnRequest request) => Host.Attempts().Single(a => a.RoomId == request.RoomId && a.TurnId == request.TurnId);

    public async ValueTask DisposeAsync()
    {
        await Expect.Soon(Host.DisposeAsync().AsTask(), "host shutdown");
        await Expect.Soon(Worker.DisposeAsync().AsTask(), "worker shutdown");
        Folder.Dispose();
    }
}

internal sealed record Session(Duplex Duplex, Task<string> Host, Task<string> Worker);

// A peer that completes a genuine TLS handshake and then says whatever the test wants. It stands in for a compromised worker,
// a compromised host or another version of either.
internal sealed class Rogue(SslStream tls) : IDisposable
{
    internal static async Task<Rogue> AsWorkerAsync(Stream stream, X509Certificate2? certificate, SslProtocols protocols = SslProtocols.Tls13)
    {
        var tls = new SslStream(stream);
        var options = new SslClientAuthenticationOptions { EnabledSslProtocols = protocols, RemoteCertificateValidationCallback = (_, _, _, _) => true };
        if (certificate is not null) options.ClientCertificateContext = SslStreamCertificateContext.Create(certificate, null, offline: true);
        await Expect.Soon(tls.AuthenticateAsClientAsync(options), "rogue worker handshake");
        return new(tls);
    }
    internal static async Task<Rogue> AsHostAsync(Stream stream, X509Certificate2 certificate)
    {
        var tls = new SslStream(stream);
        await Expect.Soon(tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificateContext = SslStreamCertificateContext.Create(certificate, null, offline: true), EnabledSslProtocols = SslProtocols.Tls13,
            ClientCertificateRequired = true, RemoteCertificateValidationCallback = (_, _, _, _) => true
        }), "rogue host handshake");
        return new(tls);
    }

    internal async Task RawAsync(byte version, byte kind, uint length, byte[] body)
    {
        var frame = new byte[RemoteLink.HeaderBytes + body.Length];
        frame[0] = version; frame[1] = kind;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(2), length);
        body.CopyTo(frame, RemoteLink.HeaderBytes);
        await tls.WriteAsync(frame);
    }
    // The first few bytes of a frame header, one per call.
    internal async Task TrickleAsync(int index) => await tls.WriteAsync(new[] { new byte[] { RemoteLink.ProtocolVersion, (byte)FrameKind.Result, 0, 0 }[index] });
    internal Task SendAsync(FrameKind kind, byte[] body) => RawAsync(RemoteLink.ProtocolVersion, (byte)kind, (uint)body.Length, body);
    internal Task SendAsync<T>(FrameKind kind, T value) where T : IContract => SendAsync(kind, Wire.Encode(value));

    internal async Task<(FrameKind Kind, byte[] Body)> ReadAsync()
    {
        while (true)
        {
            var header = new byte[RemoteLink.HeaderBytes];
            await Expect.Soon(tls.ReadExactlyAsync(header).AsTask(), "a frame for the rogue peer");
            var body = new byte[BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(2))];
            await Expect.Soon(tls.ReadExactlyAsync(body).AsTask(), "a body for the rogue peer");
            if ((FrameKind)header[1] != FrameKind.Beat) return ((FrameKind)header[1], body);
        }
    }
    internal async Task<T> ReadAsync<T>(FrameKind kind) where T : IContract
    {
        var (got, body) = await ReadAsync();
        Expect.Same(kind, got, "frame kind");
        return Wire.Decode<T>(body);
    }
    // True once the other side has closed the connection.
    internal async Task<bool> ClosedAsync()
    {
        try { while (true) await ReadAsync(); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or AuthenticationException) { return true; }
    }

    // Greets as the enrolled worker, so the host accepts it and dispatches to it.
    internal static async Task<Rogue> JoinAsync(Rig rig, Duplex duplex, X509Certificate2? certificate = null, Guid? id = null, AgentRegistration? agent = null)
    {
        var rogue = await AsWorkerAsync(duplex.Worker, certificate ?? Certificates.WorkerA);
        await rogue.SendAsync(FrameKind.WorkerHello, new WorkerHello(id ?? Rig.A, 1, agent ?? Rig.Agent, ProviderHealth.Ready));
        await rogue.ReadAsync<HostHello>(FrameKind.HostHello);
        return rogue;
    }
    public void Dispose() => tls.Dispose();
}
