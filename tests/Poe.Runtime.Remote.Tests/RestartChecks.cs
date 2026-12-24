using Microsoft.Data.Sqlite;
using Poe.Contracts;

namespace Poe.Runtime.Remote.Tests;

// A crash is simulated by copying the database at the chosen moment and opening the copy in a new instance: every commit so
// far survives and nothing held in memory does.
internal static class RestartChecks
{
    // What must hold for a host that restarts with one attempt already recorded.
    static async Task HostComesBackAsync(Rig rig, string copy, TurnRequest turn, TurnStatus status, string? code, bool recovered, string what)
    {
        for (int restart = 0; restart < 2; restart++)
        {
            await using var host = rig.OpenHost(copy);
            // Settled once, by the first start only.
            Expect.Same(recovered && restart == 0 ? 1 : 0, host.Recovered.Length, $"{what}: recovered at start {restart + 1}");
            var attempt = host.Attempts().Single(a => a.TurnId == turn.TurnId);
            Expect.That(attempt.Status == status && attempt.Code == code, $"{what}: recorded as {attempt.Status} {attempt.Code}");

            var duplex = new Duplex();
            var link = host.RunLinkAsync(duplex.Host, default);
            using var rogue = await Rogue.JoinAsync(rig, duplex);
            await Expect.Until(() => host.Link(Rig.A, Rig.AgentId) is not null, "joined after restart");
            var seat = host.Seat(Rig.A, Rig.Agent);
            var claim = rig.Authority.Claims[turn.TurnId];
            Expect.Stopped(await seat.InvokeAsync(turn, default), TurnStatus.Denied, RemoteCodes.ClaimUsed, what + ": the same claim again");
            rig.Authority.Claims[turn.TurnId] = Guid.NewGuid();
            Expect.Stopped(await seat.InvokeAsync(turn, default), TurnStatus.Denied, RemoteCodes.TurnUsed, what + ": the same turn again");
            rig.Authority.Claims[turn.TurnId] = claim;
            // The worker still holds the answer from before the crash.
            await rogue.SendAsync(FrameKind.Result, new ResultFrame(attempt.AttemptId, new string('a', 64), Provider.Text("from before")));
            Expect.Same(RemoteCodes.ResultRefused, await Expect.Soon(link, what), what + ": an answer from before the restart");
            Expect.Same(attempt, host.Attempts().Single(a => a.TurnId == turn.TurnId), what + ": the record afterwards");
        }
    }

    internal static async Task HostRestartAtEveryStep()
    {
        // Recorded, and not one byte sent. The next start cannot know that, so it is Unknown like the rest.
        await using (var rig = new Rig())
        {
            var session = await rig.ConnectAsync();
            session.Duplex.ToWorker.Hold();
            var turn = rig.Turn();
            var pending = rig.Seat().InvokeAsync(turn, default);
            await Expect.Until(() => rig.Host.Attempts().Length == 1, "recorded");
            string copy = Folder.Crash(rig.Folder.File("host.sqlite"), rig.Folder.File("recorded.sqlite"));
            Expect.Same(0, rig.Provider.Runs, "runs before the grant was sent");
            await HostComesBackAsync(rig, copy, turn, TurnStatus.Unknown, RemoteCodes.RecoveredUnknown, true, "recorded, not sent");
            session.Duplex.Cut();
            await Expect.Soon(pending, "cut");
        }

        // Sent and running; cancel asked for but not answered; answered and settled.
        await using (var rig = new Rig())
        {
            var session = await rig.ConnectAsync();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Provider.Answer = async (_, _) => { await release.Task; return Provider.Text("answered"); };
            var turn = rig.Turn();
            using var cancel = new CancellationTokenSource();
            var pending = rig.Seat().InvokeAsync(turn, cancel.Token);
            await Expect.Until(() => rig.Provider.Runs == 1, "running");
            await HostComesBackAsync(rig, Folder.Crash(rig.Folder.File("host.sqlite"), rig.Folder.File("running.sqlite")), turn, TurnStatus.Unknown, RemoteCodes.RecoveredUnknown, true, "running");
            cancel.Cancel();
            await rig.Clock.Armed((Rig.Limits.StopGrace + Rig.Limits.Write).TotalSeconds, "host grace");
            await HostComesBackAsync(rig, Folder.Crash(rig.Folder.File("host.sqlite"), rig.Folder.File("cancelling.sqlite")), turn, TurnStatus.Unknown, RemoteCodes.RecoveredUnknown, true, "cancelling");
            release.SetResult();
            await Expect.Soon(pending, "finished late");

            var second = rig.Turn();
            Expect.Same("answered", (await Expect.Soon(rig.Seat().InvokeAsync(second, default), "second")).Answer, "second turn");
            await HostComesBackAsync(rig, Folder.Crash(rig.Folder.File("host.sqlite"), rig.Folder.File("settled.sqlite")), second, TurnStatus.Success, null, false, "settled");
            await HostComesBackAsync(rig, Folder.Crash(rig.Folder.File("host.sqlite"), rig.Folder.File("late.sqlite")), turn, TurnStatus.Failed, RemoteCodes.FinishedLate, false, "finished late");
        }

        // Revoked during the run: the revocation and the settlement are one commit, so there is nothing left to recover.
        await using (var rig = new Rig())
        {
            await rig.ConnectAsync();
            rig.Provider.Answer = Provider.UntilStopped;
            var turn = rig.Turn();
            var pending = rig.Seat().InvokeAsync(turn, default);
            await Expect.Until(() => rig.Provider.Runs == 1, "running");
            rig.Host.Store.Revoke(Rig.A);
            string copy = Folder.Crash(rig.Folder.File("host.sqlite"), rig.Folder.File("revoked.sqlite"));
            await using var host = rig.OpenHost(copy);
            Expect.That(host.Recovered.IsEmpty && host.Attempts() is [{ Status: TurnStatus.Unknown, Code: RemoteCodes.WorkerRevoked }], "a revocation survived without its settlement");
            var duplex = new Duplex();
            await using var worker = rig.OpenWorker(rig.Folder.File("after.sqlite"));
            _ = worker.RunAsync(duplex.Worker, default);
            Expect.Same(RemoteCodes.PeerUnverified, await Expect.Soon(host.RunLinkAsync(duplex.Host, default), "revoked"), "a revoked worker after a restart");
            rig.Host.Revoke(Rig.A);
            await Expect.Soon(pending, "revoked");
        }

        // An orderly stop with work in flight tells the caller and the record the same thing.
        await using (var rig = new Rig())
        {
            await rig.ConnectAsync();
            rig.Provider.Answer = Provider.UntilStopped;
            var turn = rig.Turn();
            var pending = rig.Seat().InvokeAsync(turn, default);
            await Expect.Until(() => rig.Provider.Runs == 1, "running");
            var seat = rig.Seat();
            await Expect.Soon(rig.Host.DisposeAsync().AsTask(), "host stop");
            Expect.Stopped(await Expect.Soon(pending, "host stop"), TurnStatus.Unknown, RemoteCodes.HostStopped, "work open at a host stop");
            Expect.Stopped(await seat.InvokeAsync(rig.Turn(), default), TurnStatus.Denied, RemoteCodes.HostStopped, "work after a host stop");
            rig.Host = rig.OpenHost(rig.Folder.File("host.sqlite"));
            Expect.That(rig.Host.Recovered.IsEmpty && rig.Attempt(turn) is { Status: TurnStatus.Unknown, Code: RemoteCodes.HostStopped }, "the record of a host stop");
        }

        // If the answer cannot be recorded it is not published, and the next start settles it.
        await using (var rig = new Rig())
        {
            await rig.ConnectAsync();
            rig.Provider.Answer = (_, _) => { rig.Host.Store.Dispose(); return Task.FromResult(Provider.Text("unrecorded")); };
            var turn = rig.Turn();
            Expect.Stopped(await Expect.Soon(rig.Seat().InvokeAsync(turn, default), "unrecorded"), TurnStatus.Unknown, RemoteCodes.StoreUnavailable, "an answer that cannot be recorded");
            await Expect.Soon(rig.Host.DisposeAsync().AsTask(), "host stop");
            rig.Host = rig.OpenHost(rig.Folder.File("host.sqlite"));
            Expect.That(rig.Host.Recovered is [{ Status: TurnStatus.Unknown }] && rig.Host.Recovered[0].TurnId == turn.TurnId, "the unrecorded attempt");
        }
    }

    internal static async Task WorkerRestartAtEveryStep()
    {
        await using var rig = new Rig();
        var session = await rig.ConnectAsync();
        string live = rig.Folder.File("worker.sqlite");
        int copies = 0;
        string Crash() => Folder.Crash(live, rig.Folder.File($"worker-{++copies}.sqlite"));

        // Opens the copy, offers it the same grant again and expects a refusal and no run.
        async Task ComesBackAsync(string copy, DispatchFrame frame, TurnStatus status, string? code, bool recovered, string what)
        {
            for (int restart = 0; restart < 2; restart++)
            {
                var provider = new Provider(Rig.Agent);
                await using var worker = rig.OpenWorker(copy, provider: provider);
                Expect.Same(recovered && restart == 0 ? 1 : 0, worker.Recovered.Length, $"{what}: recovered at start {restart + 1}");
                Expect.That(worker.Runs()[^1] is var run && run.Status == status && run.Code == code, $"{what}: recorded as {run.Status} {run.Code}");
                var (host, _) = await GrantChecks.PlayHostAsync(worker);
                await host.SendAsync(FrameKind.Dispatch, frame);
                Expect.Same(RemoteCodes.GrantReplayed, (await host.ReadAsync<RefusalFrame>(FrameKind.Refusal)).Code, what + ": the same grant again");
                Expect.Same(0, provider.Runs, what + ": runs after a restart");
                host.Dispose();
            }
        }
        // The worker only needs the attempt, claim and turn to match, so the test rebuilds the grant from the host's record.
        DispatchFrame Frame(TurnRequest turn)
        {
            var attempt = rig.Attempt(turn);
            return new(new(attempt.AttemptId, Rig.A, 1, turn.RoomId, turn.TurnId, turn.AgentId, attempt.ClaimToken, attempt.RequestSha256, Rig.Budget, attempt.IssuedUtc, attempt.ExpiresUtc), Wire.Encode(turn));
        }

        // Recorded, provider started, nothing finished.
        string? copy = null;
        rig.Provider.Answer = (_, _) => { copy = Crash(); return Task.FromResult(Provider.Text("first")); };
        var first = rig.Turn();
        await Expect.Soon(rig.Seat().InvokeAsync(first, default), "first");
        await ComesBackAsync(copy!, Frame(first), TurnStatus.Unknown, RemoteCodes.RecoveredUnknown, true, "running");
        await ComesBackAsync(Crash(), Frame(first), TurnStatus.Success, null, false, "reported");

        // Cancelled and confirmed.
        rig.Provider.Answer = Provider.UntilStopped;
        var cancelled = rig.Turn();
        using (var cancel = new CancellationTokenSource())
        {
            var pending = rig.Seat().InvokeAsync(cancelled, cancel.Token);
            await Expect.Until(() => rig.Provider.Runs == 2, "second run");
            cancel.Cancel();
            await Expect.Soon(pending, "cancelled");
        }
        await ComesBackAsync(Crash(), Frame(cancelled), TurnStatus.Cancelled, null, false, "cancelled");

        // Finished and recorded, but the crash comes before the result leaves. The host never hears it, and it is never sent again.
        rig.Provider.Answer = (_, _) => { session.Duplex.ToHost.Hold(); return Task.FromResult(Provider.Text("unsent")); };
        var unsent = rig.Turn();
        var waiting = rig.Seat().InvokeAsync(unsent, default);
        await Expect.Until(() => rig.Worker.Runs() is [.., { Status: TurnStatus.Success }] && rig.Worker.Runs().Length == 3, "recorded, unsent");
        copy = Crash();
        session.Duplex.Cut();
        Expect.Stopped(await Expect.Soon(waiting, "unsent"), TurnStatus.Unknown, RemoteCodes.LinkClosed, "a result that never left");
        await ComesBackAsync(copy, Frame(unsent), TurnStatus.Success, null, false, "finished, not reported");
        await Expect.Soon(session.Worker, "worker end");

        // An orderly worker stop with work in flight: the provider is stopped, and the host, which cannot know that, says Unknown.
        await rig.ConnectAsync();
        rig.Provider.Answer = Provider.UntilStopped;
        var open = rig.Turn();
        waiting = rig.Seat().InvokeAsync(open, default);
        await Expect.Until(() => rig.Provider.Runs == 4, "fourth run");
        await Expect.Soon(rig.Worker.DisposeAsync().AsTask(), "worker stop");
        Expect.Stopped(await Expect.Soon(waiting, "worker stop"), TurnStatus.Unknown, RemoteCodes.LinkClosed, "work open at a worker stop");
        rig.Worker = rig.OpenWorker(live);
        Expect.That(rig.Worker.Recovered.IsEmpty && rig.Worker.Runs()[^1].Status == TurnStatus.Cancelled, "the worker's record of its own stop");

        // A run that cannot be recorded as ended is reported as Unknown, without its text, and settled by the next start. While
        // the records are unavailable nothing new starts.
        await rig.ConnectAsync();
        rig.Provider.Answer = (_, _) => { rig.Worker.Store.Dispose(); return Task.FromResult(Provider.Text("unrecorded")); };
        var unrecorded = rig.Turn();
        Expect.Stopped(await Expect.Soon(rig.Seat().InvokeAsync(unrecorded, default), "unrecorded"), TurnStatus.Unknown, RemoteCodes.StoreUnavailable, "a run that cannot be recorded");
        Expect.Stopped(await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(), default), "no records"), TurnStatus.Denied, RemoteCodes.StoreUnavailable, "work without records");
        Expect.Same(5, rig.Provider.Runs, "runs without records");
        await Expect.Soon(rig.Worker.DisposeAsync().AsTask(), "worker stop");
        rig.Worker = rig.OpenWorker(live);
        Expect.That(rig.Worker.Recovered is [{ Status: TurnStatus.Unknown }] && rig.Worker.Recovered[0].TurnId == unrecorded.TurnId, "the unrecorded run");
    }

    internal static async Task DatabaseProtection()
    {
        await using var rig = new Rig();
        string path = rig.Folder.File("host.sqlite");
        Expect.Refused(ErrorCode.Unavailable, () => rig.OpenHost(path), "a second host on the same records");
        Expect.Refused(ErrorCode.Unavailable, () => rig.OpenWorker(rig.Folder.File("worker.sqlite")), "a second worker on the same records");
        if (!OperatingSystem.IsWindows())
            Expect.Same(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path), "file mode");

        // The settle-once and revoke-forever rules are in the database itself.
        await rig.ConnectAsync();
        await Expect.Soon(rig.Seat().InvokeAsync(rig.Turn(), default), "turn");
        rig.Host.Revoke(Rig.A);
        string copy = Folder.Crash(path, rig.Folder.File("copy.sqlite")), ran = Folder.Crash(rig.Folder.File("worker.sqlite"), rig.Folder.File("ran.sqlite"));
        static void Sql(string file, string sql)
        {
            using var db = new SqliteConnection($"Data Source={file};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        void Aborts(string file, string sql)
        {
            try { Sql(file, sql); }
            catch (SqliteException) { return; }
            throw new InvalidOperationException("allowed: " + sql);
        }
        Aborts(copy, "UPDATE attempts SET status=0");
        Aborts(copy, "UPDATE workers SET revoked=0");
        Aborts(copy, "UPDATE workers SET pin=pin");
        Aborts(copy, "DELETE FROM workers");
        Aborts(ran, "UPDATE runs SET status=0");
        await using (var host = rig.OpenHost(copy)) Expect.Same(1, host.Attempts().Length, "a sound copy");

        // A build from a Windows checkout writes the same rules with other line endings.
        string windows = Folder.Crash(copy, rig.Folder.File("windows.sqlite"));
        Sql(windows, "PRAGMA writable_schema=ON; UPDATE sqlite_schema SET sql=replace(sql,char(10),char(13,10)) WHERE sql NOT LIKE '%'||char(13)||'%'");
        await using (var host = rig.OpenHost(windows)) Expect.Same(1, host.Attempts().Length, "records made by a Windows build");

        // Anything that is not exactly one of these files is refused, including one whose rules were removed.
        Sql(copy, "DROP TRIGGER attempts_final");
        Expect.Refused(ErrorCode.UnsupportedVersion, () => rig.OpenHost(copy), "records without their rules");
        Expect.Refused(ErrorCode.UnsupportedVersion, () => rig.OpenHost(ran), "worker records opened as a host's");
        File.WriteAllText(rig.Folder.File("text"), new string('x', 5000));
        Expect.Refused(ErrorCode.UnsupportedVersion, () => rig.OpenHost(rig.Folder.File("text")), "a file that is not a database");

        void Throws<T>(Action action, string what) where T : Exception
        {
            try { action(); }
            catch (T) { return; }
            throw new InvalidOperationException("allowed: " + what);
        }
        Throws<ArgumentException>(() => rig.OpenHost("relative.sqlite"), "a relative path");
        Throws<UnauthorizedAccessException>(() => rig.OpenHost(rig.Folder.File("missing/host.sqlite")), "a directory that does not exist");
        if (!OperatingSystem.IsWindows())
        {
            string shared = rig.Folder.File("shared"), linked = rig.Folder.File("linked"), file = rig.Folder.File("linked.sqlite");
            // Set after creation: a umask such as 0077 would take the group's right away and leave a private directory.
            const UnixFileMode groupReads = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead;
            Directory.CreateDirectory(shared);
            File.SetUnixFileMode(shared, groupReads);
            Expect.Same(groupReads, File.GetUnixFileMode(shared), "the mode of the shared directory");
            Throws<UnauthorizedAccessException>(() => rig.OpenHost(Path.Combine(shared, "host.sqlite")), "a directory others can read");
            Directory.CreateSymbolicLink(linked, rig.Folder.Root);
            Throws<UnauthorizedAccessException>(() => rig.OpenHost(Path.Combine(linked, "new.sqlite")), "a linked directory");
            File.CreateSymbolicLink(file, copy);
            Throws<UnauthorizedAccessException>(() => rig.OpenHost(file), "a linked file");
            foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
            {
                string beside = rig.Folder.File("beside" + suffix + ".sqlite");
                File.CreateSymbolicLink(beside + suffix, copy);
                Throws<UnauthorizedAccessException>(() => rig.OpenHost(beside), "a linked " + suffix);
            }
        }

        // Settings that would loosen a bound are refused before anything opens.
        var good = rig.HostOptions(rig.Folder.File("never.sqlite"));
        Throws<ArgumentException>(() => RemoteHost.Open(good with { Budget = Rig.Budget with { MaxToolCalls = 1 } }), "a budget with tools");
        Throws<ArgumentException>(() => RemoteHost.Open(good with { Certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(Certificates.Host.RawData) }), "a certificate without its key");
        foreach (var limits in new[] { Rig.Limits with { MaxConnections = 0 }, Rig.Limits with { MaxInFlight = 33 }, Rig.Limits with { MaxInFlightPerWorker = 5 }, Rig.Limits with { MaxHistory = 0 },
            Rig.Limits with { MaxResultBytes = 1 << 20 }, Rig.Limits with { Idle = TimeSpan.FromSeconds(29) }, Rig.Limits with { StopGrace = TimeSpan.FromHours(1) } })
            Throws<ArgumentException>(() => RemoteHost.Open(good with { Limits = limits }), limits.ToString());
        var goodWorker = rig.WorkerOptions(rig.Folder.File("never.sqlite"));
        Throws<ArgumentException>(() => RemoteWorker.Open(goodWorker with { HostCertificateSha256 = "" }, rig.Provider), "a worker that pins no host");
        Throws<ArgumentException>(() => RemoteWorker.Open(goodWorker with { Certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(Certificates.WorkerA.RawData) }, rig.Provider), "a worker certificate without its key");
        Throws<ArgumentException>(() => RemoteWorker.Open(goodWorker with { EnrollmentRevision = 0 }, rig.Provider), "a worker with no revision");
        Expect.That(!File.Exists(rig.Folder.File("never.sqlite")), "refused settings created a file");
    }
}
