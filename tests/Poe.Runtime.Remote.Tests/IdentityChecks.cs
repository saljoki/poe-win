using System.Collections.Immutable;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Runtime.Remote.Tests;

// Who may connect, what they may say, and that nothing happens while the feature is off.
internal static class IdentityChecks
{
    internal static async Task OffByDefault()
    {
        using var folder = new Folder();
        var authority = new Authority();
        var provider = new Provider(Rig.Agent);
        var host = RemoteHost.Open(new(folder.File("host.sqlite"), Certificates.Host, authority, Rig.Screen, Rig.Budget));
        var worker = RemoteWorker.Open(new(folder.File("worker.sqlite"), Certificates.WorkerA, RemoteIdentity.Pin(Certificates.Host), Rig.A, 1, Rig.Screen, Rig.Budget), provider);
        var duplex = new Duplex();
        Expect.Same(RemoteCodes.Disabled, await host.RunLinkAsync(duplex.Host, default), "host off");
        Expect.Same(RemoteCodes.Disabled, await worker.RunAsync(duplex.Worker, default), "worker off");
        Expect.That(duplex.ToHost.Written == 0 && duplex.ToWorker.Written == 0, "a disabled side sent bytes");
        Expect.Refused(ErrorCode.Denied, () => host.Enroll(Rig.A, RemoteIdentity.Pin(Certificates.WorkerA), [Rig.Enrolled], []), "enrol while off");
        Expect.Refused(ErrorCode.Denied, () => host.Revoke(Rig.A), "revoke while off");

        await using var rig = new Rig();
        var seat = host.Seat(Rig.A, Rig.Agent);
        Expect.Stopped(await seat.InvokeAsync(rig.Turn(), default), TurnStatus.Denied, RemoteCodes.Disabled, "turn while off");
        Expect.That(!(await seat.DiscoverAsync(default)).Enabled && await seat.HealthAsync(default) == ProviderHealth.Denied, "a disabled seat looked ready");
        Expect.That(!Directory.EnumerateFileSystemEntries(folder.Root).Any(), "a disabled side created a file");
        Expect.That(authority.Asked.IsEmpty && provider.Runs == 0, "a disabled side did work");
        await host.DisposeAsync();
        await worker.DisposeAsync();
    }

    internal static async Task RoundTrip()
    {
        await using var rig = new Rig();
        var seat = rig.Seat();
        Expect.Same(ProviderHealth.Unavailable, await seat.HealthAsync(default), "health before connecting");
        Expect.Stopped(await seat.InvokeAsync(rig.Turn(), default), TurnStatus.Denied, RemoteCodes.WorkerOffline, "turn with no worker");
        Expect.That(rig.Host.Attempts().IsEmpty, "an offline refusal was recorded as an attempt");

        TurnRequest? seen = null;
        var reply = new PeerReply(MessageKind.Challenge, [], null);
        rig.Provider.Answer = (request, _) => { seen = request; return Task.FromResult(new TurnResult(TurnStatus.Success, "réponse ✓", new(10, 20), "provider.note", ["one doubt"], reply)); };
        var session = await rig.ConnectAsync();
        Expect.Same(ProviderHealth.Ready, await seat.HealthAsync(default), "health once connected");
        var discovered = await seat.DiscoverAsync(default);
        Expect.That(discovered.Enabled && discovered.AgentId == Rig.AgentId, "the enrolled seat was not offered");

        var sent = rig.Turn(text: "synthetic question ✓");
        var result = await Expect.Soon(seat.InvokeAsync(sent, default), "round trip");
        Expect.That(result is { Status: TurnStatus.Success, Answer: "réponse ✓", DiagnosticCode: "provider.note", Usage: { InputTokens: 10, OutputTokens: 20 } } &&
            result.Disagreements.SequenceEqual(["one doubt"]) && result.Reply!.Kind == MessageKind.Challenge, "the result changed on the way");
        Expect.That(Wire.Encode(sent).AsSpan().SequenceEqual(Wire.Encode(seen!)), "the request changed on the way");
        var attempt = rig.Attempt(sent);
        Expect.That(attempt is { Status: TurnStatus.Success, Code: "provider.note", EnrollmentRevision: 1, GrantRevision: 7 } && attempt.WorkerId == Rig.A &&
            attempt.ClaimToken == rig.Authority.Claims[sent.TurnId] && attempt.RequestSha256 == RemoteFrames.Sha256(Wire.Encode(sent)), "the host record is wrong");
        Expect.That(rig.Worker.Runs() is [{ Status: TurnStatus.Success } run] && run.AttemptId == attempt.AttemptId, "the worker record is wrong");

        // The connection stays up and serves the next turn, also after the worker is switched on a second time.
        rig.Host.SetEnabled(Rig.A, true);
        Expect.Same(TurnStatus.Success, (await Expect.Soon(seat.InvokeAsync(rig.Turn(), default), "second turn")).Status, "second turn");
        Expect.Same(2, rig.Provider.Runs, "provider runs");
        await rig.Worker.DisposeAsync();
        Expect.Same(RemoteCodes.WorkerStopped, await Expect.Soon(session.Worker, "worker end"), "worker end");
        Expect.Same(RemoteCodes.LinkClosed, await Expect.Soon(session.Host, "host end"), "host end");
        Expect.Same(ProviderHealth.Unavailable, await seat.HealthAsync(default), "health after the worker left");
    }

    internal static async Task EachSidePinsTheOther()
    {
        await using var rig = new Rig();
        async Task Refused(Func<RemoteWorkerOptions, RemoteWorkerOptions> change, string? host, string? worker, string what)
        {
            var other = rig.OpenWorker(rig.Folder.File(Guid.NewGuid() + ".sqlite"), change);
            var session = rig.Start(other);
            await Expect.Until(() => rig.Connected() || (session.Host.IsCompleted && session.Worker.IsCompleted), what);
            Expect.That(!rig.Connected(), what + ": joined");
            string hostEnd = await Expect.Soon(session.Host, what + ": host"), workerEnd = await Expect.Soon(session.Worker, what + ": worker");
            if (host is not null) Expect.Same(host, hostEnd, what + " (host)");
            if (worker is not null) Expect.Same(worker, workerEnd, what + " (worker)");
            await other.DisposeAsync();
        }
        await Refused(o => o with { Certificate = Certificates.Stranger }, RemoteCodes.PeerUnverified, null, "an unknown worker certificate");
        await Refused(o => o with { Certificate = Certificates.WorkerB }, RemoteCodes.PeerUnverified, null, "another worker's certificate");
        await Refused(o => o with { Certificate = Certificates.Host }, RemoteCodes.PeerUnverified, null, "the host's own certificate");
        await Refused(o => o with { HostCertificateSha256 = RemoteIdentity.Pin(Certificates.Stranger) }, null, RemoteCodes.PeerUnverified, "an unpinned host");
        // The certificate is right, but the two sides disagree about the enrolment it stands for.
        await Refused(o => o with { WorkerId = Rig.B }, RemoteCodes.EnrollmentMismatch, null, "the wrong worker id");
        await Refused(o => o with { EnrollmentRevision = 2 }, RemoteCodes.EnrollmentMismatch, null, "the wrong revision");

        // A certificate outside its dates is refused although it is the pinned one.
        rig.Host.Enroll(Rig.B, RemoteIdentity.Pin(Certificates.Expired), [Rig.Enrolled], [Capability.StructuredResponse]);
        rig.Host.SetEnabled(Rig.B, true);
        await Refused(o => o with { Certificate = Certificates.Expired, WorkerId = Rig.B }, RemoteCodes.PeerUnverified, null, "an expired worker certificate");

        rig.Host.Enroll(Rig.B, RemoteIdentity.Pin(Certificates.Future), [Rig.Enrolled], [Capability.StructuredResponse]);
        rig.Host.SetEnabled(Rig.B, true);
        await Refused(o => o with { Certificate = Certificates.Future, WorkerId = Rig.B, EnrollmentRevision = 2 }, RemoteCodes.PeerUnverified, null, "a worker certificate that is not valid yet");

        async Task RoguePeer(X509Certificate2? certificate, SslProtocols protocols, string code, string what)
        {
            var duplex = new Duplex();
            var host = rig.Host.RunLinkAsync(duplex.Host, default);
            try { using var rogue = await Rogue.AsWorkerAsync(duplex.Worker, certificate, protocols); await rogue.ClosedAsync(); }
            catch (Exception e) when (e is AuthenticationException or IOException) { }
            Expect.Same(code, await Expect.Soon(host, what), what);
        }
        await RoguePeer(null, SslProtocols.Tls13, RemoteCodes.PeerUnverified, "no worker certificate");
        await RoguePeer(Certificates.WorkerA, SslProtocols.Tls12, RemoteCodes.HandshakeFailed, "TLS 1.2");

        // A worker that holds the right key but claims to be someone else, or offers an agent it is not enrolled for.
        async Task Hello(WorkerHello hello, string code, string what)
        {
            var duplex = new Duplex();
            var host = rig.Host.RunLinkAsync(duplex.Host, default);
            using var rogue = await Rogue.AsWorkerAsync(duplex.Worker, Certificates.WorkerA);
            await rogue.SendAsync(FrameKind.WorkerHello, hello);
            Expect.Same(code, await Expect.Soon(host, what), what);
        }
        var genuine = new WorkerHello(Rig.A, 1, Rig.Agent, ProviderHealth.Ready);
        await Hello(genuine with { WorkerId = Rig.B }, RemoteCodes.EnrollmentMismatch, "another worker's id");
        await Hello(genuine with { EnrollmentRevision = 9 }, RemoteCodes.EnrollmentMismatch, "an invented revision");
        await Hello(genuine with { Agent = Rig.Agent with { AgentId = Guid.NewGuid() } }, RemoteCodes.AgentRefused, "an agent it is not enrolled for");
        await Hello(genuine with { Agent = Rig.Agent with { ModelId = "another-model" } }, RemoteCodes.AgentRefused, "another model");
        await Hello(genuine with { Agent = Rig.Agent with { ProviderId = Guid.NewGuid() } }, RemoteCodes.AgentRefused, "another provider");
        await Hello(genuine with { Agent = Rig.Agent with { Enabled = false } }, RemoteCodes.AgentRefused, "a disabled agent");
        await Hello(genuine with { Agent = Rig.Agent with { PolicyStatus = Entitlement.Unknown } }, RemoteCodes.AgentRefused, "an unpermitted agent");

        // The worker checks the host's greeting too.
        var toRogueHost = new Duplex();
        var running = rig.Worker.RunAsync(toRogueHost.Worker, default);
        using (var rogue = await Rogue.AsHostAsync(toRogueHost.Host, Certificates.Host))
        {
            await rogue.SendAsync(FrameKind.HostHello, new HostHello(Rig.A, 2));
            Expect.Same(RemoteCodes.EnrollmentMismatch, await Expect.Soon(running, "worker checks the greeting"), "a greeting for another revision");
        }
        // Positive control: the genuine pair still connects.
        await rig.ConnectAsync();
        Expect.Same(0, rig.Provider.Runs, "provider runs");
    }

    // Each side ends a connection when the other's certificate runs out, however long it has been up.
    internal static async Task CertificateRunsOut()
    {
        foreach (bool atHost in new[] { true, false })
        {
            await using var rig = new Rig();
            var ends = Certificates.WorkerA.NotAfter.ToUniversalTime();
            Expect.Same(ends, Certificates.Host.NotAfter.ToUniversalTime(), "the certificates' last moment");
            rig.Clock.Step((ends - rig.Clock.GetUtcNow().UtcDateTime).TotalSeconds - 5);
            var duplex = new Duplex();
            Task<string> running;
            Rogue peer;
            if (atHost)
            {
                running = rig.Host.RunLinkAsync(duplex.Host, default);
                peer = await Rogue.JoinAsync(rig, duplex);
                await rig.Joined(null);
            }
            else (peer, running) = await GrantChecks.PlayHostAsync(rig.Worker);
            using var _ = peer;
            await rig.Clock.Armed(5, "certificate end");
            rig.Clock.Advance(4);
            Expect.That(!running.IsCompleted, "ended before the certificate did");
            rig.Clock.Advance(1);
            Expect.Same(RemoteCodes.PeerUnverified, await Expect.Soon(running, "certificate end"), "a connection whose peer's certificate ran out");
            if (atHost) Expect.Stopped(await rig.Seat().InvokeAsync(rig.Turn(), default), TurnStatus.Denied, RemoteCodes.WorkerOffline, "a turn after the certificate ran out");
        }
    }

    // A worker offers nothing unless its own provider is there, switched on and permitted. It decides before it says anything.
    internal static async Task WorkerNeedsItsProvider()
    {
        foreach (var (agent, what) in new[] { (Rig.Agent with { Enabled = false }, "a provider switched off"), (Rig.Agent with { PolicyStatus = Entitlement.Unknown }, "a provider not permitted"), (null, "no registration") })
        {
            await using var rig = new Rig();
            rig.Provider.Registration = agent!;
            var duplex = new Duplex();
            Expect.Same(RemoteCodes.ProviderUnavailable, await Expect.Soon(rig.Worker.RunAsync(duplex.Worker, default), what), what);
            Expect.Same(0L, duplex.ToHost.Written, what + ": bytes sent");
        }
        // One that blocks where it should wait cannot hold up the worker, whether it is timed out or stopped.
        foreach (bool stop in new[] { true, false })
        {
            await using var rig = new Rig();
            using var gate = new ManualResetEventSlim();
            var worker = RemoteWorker.Open(rig.WorkerOptions(rig.Folder.File("blocked.sqlite")), new Blocking(gate));
            var running = worker.RunAsync(new Duplex().Worker, default);
            try
            {
                if (stop) await Expect.Soon(worker.DisposeAsync().AsTask(), "a worker whose provider blocks");
                else { await rig.Clock.Armed(Rig.Limits.Handshake.TotalSeconds, "handshake"); rig.Clock.Advance(Rig.Limits.Handshake); }
                Expect.Same(stop ? RemoteCodes.WorkerStopped : RemoteCodes.ProviderUnavailable, await Expect.Soon(running, "a provider that blocks"), "a provider that blocks");
            }
            finally { gate.Set(); }
            await worker.DisposeAsync();
        }
    }

    sealed class Blocking(ManualResetEventSlim gate) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation) { gate.Wait(CancellationToken.None); return Task.FromResult(Rig.Agent); }
        public Task<ProviderHealth> HealthAsync(CancellationToken cancellation) => Task.FromResult(ProviderHealth.Ready);
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken cancellation) => throw new InvalidOperationException();
    }

    internal static async Task EnrollmentRules()
    {
        await using var rig = new Rig(enroll: false);
        string pinA = RemoteIdentity.Pin(Certificates.WorkerA), pinB = RemoteIdentity.Pin(Certificates.WorkerB), pinC = RemoteIdentity.Pin(Certificates.Stranger);
        ImmutableArray<Capability> text = [Capability.StructuredResponse];
        void Invalid(Guid id, string pin, ImmutableArray<RemoteAgent> agents, ImmutableArray<Capability> capabilities, string what) =>
            Expect.Refused(ErrorCode.InvalidInput, () => rig.Host.Enroll(id, pin, agents, capabilities), what);
        Invalid(Guid.Empty, pinA, [Rig.Enrolled], text, "no worker id");
        Invalid(Rig.A, pinA.ToUpperInvariant(), [Rig.Enrolled], text, "a pin in another form");
        Invalid(Rig.A, pinA, [], text, "no agent");
        Invalid(Rig.A, pinA, [Rig.Enrolled, Rig.Enrolled with { ModelId = "other" }], text, "one agent twice");
        Invalid(Rig.A, pinA, [.. Enumerable.Range(0, 9).Select(_ => Rig.Enrolled with { AgentId = Guid.NewGuid() })], text, "too many agents");
        Invalid(Rig.A, pinA, [Rig.Enrolled], [Capability.ReadOnlyTools], "a tool capability");
        Invalid(Rig.A, pinA, [Rig.Enrolled], [Capability.Streaming], "a streaming capability");
        Expect.Refused(ErrorCode.NotFound, () => rig.Host.SetEnabled(Rig.A, true), "enabling a stranger");
        Expect.Refused(ErrorCode.InvalidInput, () => rig.Host.Seat(Rig.A, Rig.Agent with { Capabilities = [Capability.ReadOnlyTools] }), "a seat with tools");
        Expect.That(rig.Host.Workers().IsEmpty, "a refused enrolment was kept");

        // Enrolled is not enabled.
        Expect.Same(1L, rig.Host.Enroll(Rig.A, pinA, [Rig.Enrolled], text).Revision, "first revision");
        Expect.Same(RemoteCodes.PeerUnverified, await rig.TurnedAwayAsync("disabled worker"), "a worker not yet enabled");
        Expect.That(!(await rig.Seat().DiscoverAsync(default)).Enabled, "a seat on a disabled worker looked ready");
        Expect.Stopped(await rig.Seat().InvokeAsync(rig.Turn(), default), TurnStatus.Denied, RemoteCodes.WorkerDisabled, "a turn on a disabled worker");
        Expect.Refused(ErrorCode.Conflict, () => rig.Host.Enroll(Rig.B, pinA, [Rig.Enrolled], text), "one certificate for two workers");
        rig.Host.SetEnabled(Rig.A, true);
        var first = await rig.ConnectAsync();

        // A new revision replaces the old at once, and the old one's connection with it.
        Expect.Same(2L, rig.Host.Enroll(Rig.A, pinA, [Rig.Enrolled], text).Revision, "second revision");
        Expect.Same(RemoteCodes.WorkerChanged, await Expect.Soon(first.Host, "superseded connection"), "superseded connection");
        await Expect.Soon(first.Worker, "superseded worker");
        rig.Host.SetEnabled(Rig.A, true);
        Expect.Same(RemoteCodes.EnrollmentMismatch, await rig.TurnedAwayAsync("old revision"), "a worker still on the old revision");

        // Revocation is final for the revision and for the certificate, and it survives a restart.
        rig.Host.Revoke(Rig.A);
        for (int restart = 0; restart < 2; restart++)
        {
            Expect.Refused(ErrorCode.InvalidState, () => rig.Host.SetEnabled(Rig.A, true), "enabling a revoked worker");
            Expect.Refused(ErrorCode.Conflict, () => rig.Host.Enroll(Rig.A, pinA, [Rig.Enrolled], text), "enrolling a revoked certificate");
            Expect.Same(RemoteCodes.PeerUnverified, await rig.TurnedAwayAsync("revoked worker"), "a revoked worker connecting");
            Expect.Stopped(await rig.Seat().InvokeAsync(rig.Turn(), default), TurnStatus.Denied, RemoteCodes.WorkerRevoked, "a turn on a revoked worker");
            await rig.Host.DisposeAsync();
            rig.Host = rig.OpenHost(rig.Folder.File("host.sqlite"));
        }
        rig.Host.Revoke(Rig.A);
        Expect.Same(3L, rig.Host.Enroll(Rig.A, pinB, [Rig.Enrolled], text).Revision, "a new certificate after revocation");
        Expect.That(rig.Host.Workers() is [{ Revision: 1, Revoked: false }, { Revision: 2, Revoked: true, Enabled: false }, { Revision: 3, Enabled: false }], "the enrolment history is wrong");
        Expect.Same(1L, rig.Host.Enroll(Rig.B, pinC, [Rig.Enrolled], text).Revision, "another worker starts at one");
        Expect.That(rig.Host.Attempts().IsEmpty && rig.Provider.Runs == 0, "a refused worker did work");
        for (int left = 256 - rig.Host.Workers().Length; left > 0; left--) rig.Host.Enroll(Rig.B, pinC, [Rig.Enrolled], text);
        Expect.Refused(ErrorCode.TooLarge, () => rig.Host.Enroll(Rig.B, pinC, [Rig.Enrolled], text), "one enrolment too many");
    }

    internal static async Task ProtocolVersion()
    {
        await using var rig = new Rig();
        foreach (byte version in new byte[] { 0, 2, 255 })
        {
            var duplex = new Duplex();
            var host = rig.Host.RunLinkAsync(duplex.Host, default);
            using var worker = await Rogue.AsWorkerAsync(duplex.Worker, Certificates.WorkerA);
            var hello = Wire.Encode(new WorkerHello(Rig.A, 1, Rig.Agent, ProviderHealth.Ready));
            await worker.RawAsync(version, (byte)FrameKind.WorkerHello, (uint)hello.Length, hello);
            Expect.Same(RemoteCodes.VersionUnsupported, await Expect.Soon(host, "host"), $"version {version} at the host");

            var other = new Duplex();
            var running = rig.Worker.RunAsync(other.Worker, default);
            using var rogueHost = await Rogue.AsHostAsync(other.Host, Certificates.Host);
            var greeting = Wire.Encode(new HostHello(Rig.A, 1));
            await rogueHost.RawAsync(version, (byte)FrameKind.HostHello, (uint)greeting.Length, greeting);
            Expect.Same(RemoteCodes.VersionUnsupported, await Expect.Soon(running, "worker"), $"version {version} at the worker");
        }
        // The version is on every frame, not only the first.
        var late = new Duplex();
        var link = rig.Host.RunLinkAsync(late.Host, default);
        using var rogue = await Rogue.JoinAsync(rig, late);
        await rogue.RawAsync(2, (byte)FrameKind.Beat, 0, []);
        Expect.Same(RemoteCodes.VersionUnsupported, await Expect.Soon(link, "later frame"), "a later frame of another version");
    }

    internal static async Task MalformedFrames()
    {
        await using var rig = new Rig();
        static byte[] Json(string text) => Encoding.UTF8.GetBytes(text);
        string refusal = Encoding.UTF8.GetString(Wire.Encode(new RefusalFrame(Guid.NewGuid(), new string('a', 64), RemoteCodes.Busy)));
        async Task AtHost(Func<Rogue, Task> say, string code, string what)
        {
            var duplex = new Duplex();
            var host = rig.Host.RunLinkAsync(duplex.Host, default);
            using var rogue = await Rogue.JoinAsync(rig, duplex);
            await Expect.Until(() => rig.Connected(), "rogue joined");
            var turn = rig.Seat().InvokeAsync(rig.Turn(), default);
            await rogue.ReadAsync<DispatchFrame>(FrameKind.Dispatch);
            await say(rogue);
            Expect.Same(code, await Expect.Soon(host, what), what);
            // The attempt this worker held ends as Unknown, and the reason is the frame it sent.
            Expect.Stopped(await Expect.Soon(turn, what), TurnStatus.Unknown, code, what);
        }
        // A length is judged on its own: no body follows, so a host that waited for one would hang here.
        await AtHost(r => r.RawAsync(1, (byte)FrameKind.Result, uint.MaxValue, []), RemoteCodes.FrameTooLarge, "a four-gigabyte result");
        await AtHost(r => r.RawAsync(1, (byte)FrameKind.Result, (uint)Rig.Limits.MaxResultBytes + 1, []), RemoteCodes.FrameTooLarge, "one byte too many");
        await AtHost(r => r.RawAsync(1, (byte)FrameKind.Refusal, RemoteFrames.MaxControl + 1, []), RemoteCodes.FrameTooLarge, "a long refusal");
        await AtHost(r => r.RawAsync(1, (byte)FrameKind.Beat, 1, [0]), RemoteCodes.FrameTooLarge, "a beat with a body");
        foreach (var kind in new[] { (FrameKind)0, FrameKind.WorkerHello, FrameKind.HostHello, FrameKind.Dispatch, FrameKind.Cancel, (FrameKind)8, (FrameKind)255 })
            await AtHost(r => r.RawAsync(1, (byte)kind, 0, []), RemoteCodes.FrameInvalid, $"frame kind {kind}");
        foreach (var (body, what) in new (byte[], string)[]
        {
            ([], "an empty body"), (Json("null"), "null"), (Json("{}"), "no envelope"), ([0xff, 0xfe], "not text"), (Json(refusal + " x"), "text after the frame"),
            (Json(refusal.Replace("\"schemaVersion\":1", "\"schemaVersion\":2")), "another schema"),
            (Json(refusal.Replace("\"code\":", "\"token\":\"x\",\"code\":")), "an unknown member"),
            (Json(refusal.Replace("\"code\":", "\"code\":\"remote.busy\",\"code\":")), "a repeated member"),
            (Json(refusal.Replace("\"attemptId\":", "\"AttemptId\":")), "a member in another case"),
            (Json(refusal.Replace(RemoteCodes.Busy, "provider.started")), "a refusal code of its own"),
            (Json(refusal.Replace(new string('a', 64), new string('A', 64))), "a digest in another form"),
        }) await AtHost(r => r.SendAsync(FrameKind.Refusal, body), RemoteCodes.FrameInvalid, what);

        async Task AtWorker(byte kind, uint length, byte[] body, string code, string what)
        {
            var duplex = new Duplex();
            var running = rig.Worker.RunAsync(duplex.Worker, default);
            using var rogue = await Rogue.AsHostAsync(duplex.Host, Certificates.Host);
            await rogue.SendAsync(FrameKind.HostHello, new HostHello(Rig.A, 1));
            await rogue.RawAsync(1, kind, length, body);
            Expect.Same(code, await Expect.Soon(running, what), what);
        }
        await AtWorker((byte)FrameKind.Dispatch, RemoteFrames.MaxDispatch + 1, [], RemoteCodes.FrameTooLarge, "a grant too long for the worker");
        await AtWorker((byte)FrameKind.Result, 0, [], RemoteCodes.FrameInvalid, "a result sent to the worker");
        await AtWorker((byte)FrameKind.HostHello, 0, [], RemoteCodes.FrameInvalid, "a second greeting");
        await AtWorker((byte)FrameKind.Dispatch, 2, Json("{}"), RemoteCodes.FrameInvalid, "an empty grant");
        Expect.Same(0, rig.Provider.Runs, "provider runs");
    }

    // The list below is the whole of what can cross. Adding a member to any frame fails here until someone decides again that
    // it cannot carry a provider credential, a command, a path or an address.
    internal static Task NoFrameCanCarryACredential()
    {
        var allowed = new Dictionary<Type, string>
        {
            [typeof(WorkerHello)] = "WorkerId EnrollmentRevision Agent Health",
            [typeof(HostHello)] = "WorkerId EnrollmentRevision",
            [typeof(DispatchFrame)] = "Grant Request",
            [typeof(RemoteGrant)] = "AttemptId WorkerId EnrollmentRevision RoomId TurnId AgentId ClaimToken RequestSha256 Budget IssuedUtc ExpiresUtc",
            [typeof(CancelFrame)] = "AttemptId GrantSha256",
            [typeof(ResultFrame)] = "AttemptId GrantSha256 Outcome",
            [typeof(RefusalFrame)] = "AttemptId GrantSha256 Code",
            // The frozen contract types the frames above embed.
            [typeof(AgentRegistration)] = "AgentId ProviderId ModelId Capabilities ExecutionProfile Enabled PolicyStatus",
            [typeof(TurnRequest)] = "RoomId TurnId AgentId Round Purpose Mode Role Context DeadlineUtc AllowedCapabilities",
            [typeof(TurnResult)] = "Status Answer Usage DiagnosticCode Disagreements Reply",
            [typeof(WorkBudget)] = "MaxOutputTokens MaxToolCalls MaxWallSeconds",
        };
        foreach (var (type, members) in allowed)
            Expect.Same(members, string.Join(' ', type.GetProperties().Where(p => p.GetIndexParameters().Length == 0).Select(p => p.Name)), type.Name + " members");
        var frames = typeof(RemoteGrant).Assembly.GetTypes().Where(t => typeof(IContract).IsAssignableFrom(t)).ToHashSet();
        Expect.That(frames.SetEquals(allowed.Keys.Where(t => t.Assembly == typeof(RemoteGrant).Assembly)), "a frame type is missing from this list");
        return Task.CompletedTask;
    }
}
