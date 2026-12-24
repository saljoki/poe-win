using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Web;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Sessions;
using Poe.Sessions.Conformance;
using PoeWin;

// The host's saved provider conversations (#120, #126), with a fixture client: no real client, account or network.
internal static class SavedSessionChecks
{
    static readonly Guid Provider = Guid.NewGuid();
    static readonly NativeResumeEnablement Enabled = new(Provider, "fixture.synthetic", SyntheticSessionAdapter.Mechanism,
        "https://github.com/saljoki/poe-win/issues/126", NativeResumeEnablement.EarliestDecision);
    static readonly SessionPolicy Policy = new(TimeSpan.FromHours(1), 8, FreshFallbackAllowed: false);

    static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("FAIL sessions: " + name);
        Console.WriteLine("PASS sessions: " + name);
    }

    static bool Refuses<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer)
    {
        await Conformance();
        await Seats();
        await Erasure();
        await Exercise(server, peer);
    }

    // The fixture client as the kit scripts it.
    sealed class Scripted : INativeConformanceSubject, ISyntheticConversations
    {
        NativeScript script = new(true, "unset", NativeScriptEnd.Success);
        public INativeSessionAdapter Adapter { get; }
        public NativeObservation Observed { get; private set; } = new(0, NativeAddress.None, null, false, false);
        internal Scripted() => Adapter = new SyntheticSessionAdapter(Provider, this);
        public void Next(NativeScript next) => script = next;
        public bool Knows(string conversation)
        {
            // The kit counts a client that was asked and refused as launched without a prompt.
            if (!script.RuntimeSupportsResume) Observed = new(Observed.Launches + 1, NativeAddress.ById, conversation, true, false);
            return script.RuntimeSupportsResume;
        }
        public Task<(TurnResult Result, string? Conversation)> SendAsync(string? resume, bool save, TurnRequest request, CancellationToken cancellation)
        {
            Observed = new(Observed.Launches + 1, resume is null ? NativeAddress.New : NativeAddress.ById, resume, save, true);
            TurnResult result = script.End switch
            {
                NativeScriptEnd.Success => new(TurnStatus.Success, "answer", null, null, []),
                NativeScriptEnd.Failed => new(TurnStatus.Failed, null, null, "fixture.failed", []),
                NativeScriptEnd.Cancelled => new(TurnStatus.Cancelled, null, null, null, []),
                _ => new(TurnStatus.Unknown, null, null, "fixture.unknown", [])
            };
            return Task.FromResult<(TurnResult, string?)>((result, script.ReportedHandle));
        }
    }

    static async Task Conformance()
    {
        string scratch = Integration.PrivateDirectory();
        try
        {
            var results = await NativeResumeConformance.RunAsync(() => new Scripted(), scratch);
            var failed = results.Where(r => !r.Passed).Select(r => r.Id + " " + r.Name).ToArray();
            Check(failed.Length == 0 && results.Count == 37, $"the fixture adapter passes the conformance kit ({results.Count} results) {string.Join("; ", failed)}");
        }
        finally { Directory.Delete(scratch, true); }
    }

    // Records what the host asked of the client and keeps conversations as a real one would.
    sealed class Client : ISyntheticConversations
    {
        internal readonly List<(string? Resume, bool Save)> Asked = [];
        internal Action? OnSend;
        internal string Last = "";
        public bool Knows(string conversation) => true;
        public Task<(TurnResult Result, string? Conversation)> SendAsync(string? resume, bool save, TurnRequest request, CancellationToken cancellation)
        {
            Asked.Add((resume, save));
            OnSend?.Invoke();
            Last = resume ?? Guid.NewGuid().ToString("D");
            return Task.FromResult<(TurnResult, string?)>((new(TurnStatus.Success, "answer", null, null, []), Last));
        }
    }

    static List<(int State, int Turns, bool Handle)> Rows(string folder)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(folder, RoomSessions.DatabaseFile), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT state, turns, native_handle IS NOT NULL FROM sessions ORDER BY created_utc";
        using var row = query.ExecuteReader();
        var rows = new List<(int, int, bool)>();
        while (row.Read()) rows.Add((row.GetInt32(0), row.GetInt32(1), row.GetBoolean(2)));
        return rows;
    }

    // Another program in the middle of reading the file, until it is disposed. It may not write, so closing it erases nothing.
    sealed class Reading : IDisposable
    {
        readonly SqliteConnection db;
        readonly SqliteCommand query;
        readonly SqliteDataReader row;
        internal string Conversation { get; }
        internal Reading(string folder)
        {
            db = new(new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, RoomSessions.DatabaseFile), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            db.Open();
            query = db.CreateCommand();
            query.CommandText = "SELECT native_handle FROM sessions WHERE native_handle IS NOT NULL";
            row = query.ExecuteReader();
            if (!row.Read()) throw new InvalidOperationException("No conversation is saved.");
            Conversation = row.GetString(0);
        }
        public void Dispose() { row.Dispose(); query.Dispose(); db.Dispose(); }
    }

    static bool OnDisk(string folder, string conversation) => new[] { "", "-wal" }.Select(suffix => Path.Combine(folder, RoomSessions.DatabaseFile + suffix)).Where(File.Exists).Any(path =>
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(conversation)) >= 0;
    });

    // While another program reads the file, an ended conversation's ID stays in it. The host says so and tries again.
    static async Task Erasure()
    {
        Guid room = Guid.NewGuid(), agent = Guid.NewGuid();
        var binding = new SessionBinding(Provider, "account-a", agent, room, "fixture.synthetic");
        foreach (var (name, end) in new (string, Func<RoomSessions, bool>)[]
            { ("ending the room", s => s.EndRoom(room)), ("removing the seat", s => s.RemoveSeat(room, agent)), ("signing out", s => s.SignedOut("account-a")) })
        {
            string folder = Integration.PrivateDirectory();
            try
            {
                RoomSessions Open() => RoomSessions.Open(folder, [Enabled], _ => true, TimeProvider.System);
                async Task<string> Saved(RoomSessions sessions)
                {
                    sessions.OpenSeat(binding, Policy);
                    var client = new Client();
                    await sessions.RunAsync(new SyntheticSessionAdapter(Provider, client), binding, new TurnRequest(room, Guid.NewGuid(), agent, 1, TurnPurpose.InitialAssessment,
                        RoomMode.Roundtable, "Seat", new([], false, null), DateTimeOffset.UtcNow.AddMinutes(1), [Capability.StructuredResponse]), default);
                    return client.Last;
                }
                string conversation;
                using (var sessions = Open())
                {
                    conversation = await Saved(sessions);
                    using (new Reading(folder))
                        Check(!end(sessions) && sessions.Find(room, agent) is null && !end(sessions) && OnDisk(folder, conversation),
                            name + " while the file is being read ends the session and says its ID is still there, each time");
                    Check(end(sessions) && !OnDisk(folder, conversation), name + " again erases the ID once nothing reads the file");

                    conversation = await Saved(sessions);
                    using var reading = new Reading(folder);
                    end(sessions);
                    sessions.Dispose();
                    string said = "";
                    try { Open().Dispose(); }
                    catch (IOException error) { said = error.Message; }
                    Check(Says(said) && OnDisk(folder, conversation), "after " + name + ", the host does not start over an ID it cannot erase, and says which start does erase it");
                }
                Check(OnDisk(folder, conversation), "after " + name + ", the ID waits for the next start");
                using (var sessions = Open()) Check(!OnDisk(folder, conversation) && Rows(folder).All(r => !r.Handle), "after " + name + ", the next start erases it");
            }
            finally { Directory.Delete(folder, true); }
        }
    }

    static async Task Seats()
    {
        string folder = Integration.PrivateDirectory();
        try
        {
            Guid room = Guid.NewGuid(), other = Guid.NewGuid(), planner = Guid.NewGuid(), reviewer = Guid.NewGuid();
            SessionBinding Bind(Guid r, Guid a, string account = "account-a") => new(Provider, account, a, r, "fixture.synthetic");
            var client = new Client();
            var adapter = new SyntheticSessionAdapter(Provider, client);
            bool allow = true;
            var asked = new List<ResumeAuthorization>();
            RoomSessions Open(params NativeResumeEnablement[] enabled) =>
                RoomSessions.Open(folder, enabled, question => { asked.Add(question); return allow; }, TimeProvider.System);
            async Task<(TurnResult Result, (string? Resume, bool Save)? Asked)> Turn(RoomSessions sessions, Guid r, Guid a, string account = "account-a")
            {
                int before = client.Asked.Count;
                var request = new TurnRequest(r, Guid.NewGuid(), a, 1, TurnPurpose.InitialAssessment, RoomMode.Roundtable, "Seat",
                    new([], false, null), DateTimeOffset.UtcNow.AddMinutes(1), [Capability.StructuredResponse]);
                var result = await sessions.RunAsync(adapter, Bind(r, a, account), request, default);
                return (result, client.Asked.Count == before ? null : client.Asked[^1]);
            }
            var fresh = ((string?)null, false);

            using (var sessions = Open())
            {
                sessions.OpenSeat(Bind(room, planner), Policy);
                Check((await Turn(sessions, room, planner)).Asked == fresh && (await Turn(sessions, room, planner)).Asked == fresh && asked.Count == 0,
                    "without an enablement every turn is fresh and unsaved, even for an opened seat");
            }
            using (var sessions = Open(Enabled))
            {
                Check(sessions.Find(room, planner) is null && Rows(folder).Single() is (6, 0, false), "a restart names no earlier session and closes it");
                sessions.OpenSeat(Bind(room, planner), Policy);
                sessions.OpenSeat(Bind(other, planner), Policy);
                sessions.OpenSeat(Bind(room, reviewer, "account-b"), Policy);
                Check(Refuses<ContractException>(() => sessions.OpenSeat(Bind(room, planner), Policy)), "a seat has one session in a room");
                Check((await Turn(sessions, room, planner)).Asked == (null, true), "an opened seat's first turn starts a saved conversation");
                string first = client.Last;
                Check((await Turn(sessions, room, planner)).Asked == (first, true) && asked is [{ Handle.Revision: 1 }, { Handle.Revision: 1 }] &&
                    asked[0].TurnId != asked[1].TurnId, "its next turn continues that conversation, and policy is asked before each");
                Check((await Turn(sessions, other, planner)).Asked == (null, true) && (await Turn(sessions, room, reviewer, "account-b")).Asked == (null, true),
                    "the same agent in another room, and another agent in this room, have their own conversations");
                Check((await Turn(sessions, other, reviewer)).Asked == fresh, "a seat nobody opened gets a fresh turn, not the latest conversation");
                Check(await Turn(sessions, room, planner, "account-b") is ({ Status: TurnStatus.Denied, DiagnosticCode: "session.binding-mismatch" }, null),
                    "a seat whose account changed is refused before the client starts");
                allow = false;
                Check((await Turn(sessions, room, planner)).Asked == fresh && sessions.Find(room, planner)!.Turns == 2, "a policy refusal gives a fresh turn and spends none");
                allow = true;

                sessions.RemoveSeat(room, planner);
                Check(sessions.Find(room, planner) is null && (await Turn(sessions, room, planner)).Asked == fresh, "a removed seat's conversation is gone");
                Check(sessions.Find(other, planner) is { State: SessionState.Active } && sessions.Find(room, reviewer) is { State: SessionState.Active },
                    "removing a seat leaves the other rooms and seats");
                client.OnSend = () => sessions.SignedOut("account-b");
                await Turn(sessions, room, reviewer, "account-b");
                client.OnSend = null;
                Check(sessions.Find(room, reviewer) is null && (await Turn(sessions, room, reviewer, "account-b")).Asked == fresh && sessions.Find(other, planner) is not null,
                    "a sign-out during a turn ends every session of that account and no other");
                sessions.OpenSeat(Bind(room, reviewer), Policy);
                await Turn(sessions, room, reviewer);
                sessions.EndRoom(room);
                Check(sessions.Find(room, reviewer) is null && sessions.Find(other, planner) is not null, "ending a room closes only its own sessions");
                // Closed on restart, and once each: revoked, open in the other room, signed out, closed with its room.
                Check(Rows(folder).Select(r => (r.State, r.Handle)).SequenceEqual([(6, false), (5, false), (1, true), (5, false), (6, false)]),
                    "an ended session keeps no conversation ID on disk");
            }
            using (var sessions = Open(Enabled))
                Check(Rows(folder).All(r => !r.Handle) && Rows(folder).Count(r => r.State == 5) == 2 && (await Turn(sessions, other, planner)).Asked == fresh,
                    "after another restart no conversation ID is left, and a revoked session stays revoked");
            if (!OperatingSystem.IsWindows())
            {
                string file = Path.Combine(folder, RoomSessions.DatabaseFile);
                File.SetUnixFileMode(file, File.GetUnixFileMode(file) | UnixFileMode.GroupRead);
                Check(Refuses<UnauthorizedAccessException>(() => Open(Enabled).Dispose()), "a session file other accounts can read is refused");
            }
        }
        finally { Directory.Delete(folder, true); }
    }

    // Once, with the only way to erase the ID.
    static bool Says(string text) => text.Split("cannot be erased").Length == 2 && text.Contains("start again with SavedSessions on");

    // What an action throws, and what it writes beside that.
    static async Task<(Exception? Error, string Written)> Said(Func<Task> action)
    {
        var console = Console.Error;
        using var written = new StringWriter();
        Console.SetError(written);
        try { await action(); return (null, written.ToString()); }
        catch (Exception error) { return (error, written.ToString()); }
        finally { Console.SetError(console); }
    }

    // Without its table every use of the session file fails at once, as a disk that refuses would make it fail.
    static void Rename(string folder, string from, string to)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, RoomSessions.DatabaseFile), Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = $"ALTER TABLE {from} RENAME TO {to}";
        command.ExecuteNonQuery();
    }

    sealed class Watched(IProviderAdapter inner, Func<TurnRequest, TurnResult?> before) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => inner.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => inner.HealthAsync(ct);
        public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct) => before(request) ?? await inner.InvokeAsync(request, ct);
    }

    static async Task Exercise(X509Certificate2 server, X509Certificate2 peer)
    {
        string root = Integration.PrivateDirectory(), data = Path.Combine(root, "data"), file = Path.Combine(data, RoomSessions.DatabaseFile);
        var peerPin = peer.GetCertHashString(HashAlgorithmName.SHA256);
        var owner = new Caller(new Guid(Convert.FromHexString(peerPin).AsSpan(0, 16)));
        var options = new RoomsPilot.Options(true, 18741, server.GetCertHashString(HashAlgorithmName.SHA256), peerPin, ConfigVersion: 2,
            Features: new(SyntheticRoom: true, SavedSessions: true));
        try
        {
            SyntheticDispatchContext? synthesis = null;
            string Text(IServiceProvider services) => ((SyntheticWorkspace)services.GetRequiredService<IWorkspaceProvider>()).ReadSynthesis(owner);
            string plain;
            await using (var off = await RoomsPilot.BuildAsync(options with { Features = new(SyntheticRoom: true) }, server, data))
            {
                plain = Text(off.Services);
                Check(!File.Exists(file) && !plain.Contains(SyntheticSavedSessions.Continued), "without the feature no session file is created");
            }
            await using (var host = await RoomsPilot.BuildAsync(options, server, data,
                syntheticHooks: new(BeforeDispatch: context => { if (context.Purpose == TurnPurpose.Synthesis) synthesis = context; })))
                Check(Text(host.Services).Contains(SyntheticSavedSessions.Continued) && Text(host.Services).Replace(SyntheticSavedSessions.Continued, "") == plain,
                    "the Planner's synthesis continues its own assessment and is otherwise unchanged");
            Check(Rows(data).Single() is (6, 2, false), "the room saved one conversation of two turns, now closed and forgotten");

            // Every way the room can fail leaves nothing to resume.
            foreach (var (purpose, turns) in new[] { (TurnPurpose.InitialAssessment, 1), (TurnPurpose.Synthesis, 2) })
            {
                bool refused = false;
                try
                {
                    await using var broken = await RoomsPilot.BuildAsync(options, server, data, syntheticHooks: new(Decorate: inner => new Watched(inner,
                        request => request.Role == "Planner" && request.Purpose == purpose ? new(TurnStatus.Unknown, null, null, "fixture.lost", []) : null)));
                }
                catch (InvalidOperationException) { refused = true; }
                Check(refused && Rows(data)[^1] == (6, turns, false), $"a lost Planner {purpose} stops the exercise with its session closed");
            }

            Task<(Exception? Error, string Written)> Start(bool on = true, SyntheticWorkspaceHooks? hooks = null, CancellationToken stop = default) => Said(async () =>
            {
                await using var host = await RoomsPilot.BuildAsync(on ? options : options with { Features = new(SyntheticRoom: true) }, server, data,
                    syntheticHooks: hooks, syntheticCancellation: stop);
            });
            Reading? reading = null;
            try
            {
                var held = await Start(hooks: new(BeforeDispatch: context => { if (context.Purpose == TurnPurpose.Synthesis) reading = new(data); }));
                Check(held.Error is IOException error && Says(error.Message) && held.Written == "" && Rows(data)[^1] == (6, 2, false) && OnDisk(data, reading!.Conversation),
                    "a room that cannot erase its conversation ID says so once instead of completing");
            }
            finally { reading?.Dispose(); }
            Check(await Start(on: false) is (null, "") && OnDisk(data, reading!.Conversation), "a start without the feature leaves it");
            Check(await Start() is (null, "") && !OnDisk(data, reading!.Conversation), "the next start with the feature erases it and completes");

            // A room that is already failing keeps its own error. That the ID is still there is written beside it.
            foreach (var (name, purpose, stops) in new[] { ("a lost synthesis", TurnPurpose.Synthesis, false), ("a failed reviewer", TurnPurpose.InitialAssessment, false),
                ("a stopped host", TurnPurpose.Synthesis, true) })
                foreach (bool read in new[] { true, false })
                {
                    using var stop = new CancellationTokenSource();
                    reading = null;
                    try
                    {
                        bool Last(string role, TurnPurpose now) => now == purpose && (purpose == TurnPurpose.Synthesis || role == "Reviewer");
                        var (error, written) = await Start(stop: stop.Token, hooks: new(
                            Decorate: inner => new Watched(inner, request => Last(request.Role, request.Purpose) ? new(TurnStatus.Unknown, null, null, "fixture.lost", []) : null),
                            BeforeDispatch: context =>
                            {
                                if (!Last(context.Spec.Seats.Single(s => s.AgentId == context.Work.Item.To).Role, context.Purpose)) return;
                                if (read) reading = new(data);
                                if (stops) stop.Cancel();
                            }));
                        Check((stops ? error is OperationCanceledException : error is InvalidOperationException { Message: "The synthetic room did not complete." }) &&
                            Rows(data)[^1] is (6, _, false) && (read ? Says(written) && OnDisk(data, reading!.Conversation) : written == ""),
                            $"{name} is reported as such{(read ? ", and that the conversation ID is not erased is said beside it" : ", and nothing else is said when the ID is erased")}");
                    }
                    finally { reading?.Dispose(); }
                }
            var unusable = await Start(hooks: new(Decorate: inner => new Watched(inner, request =>
            {
                if (request.Role != "Reviewer") return null;
                Rename(data, "sessions", "elsewhere");
                return new(TurnStatus.Unknown, null, null, "fixture.lost", []);
            })));
            Rename(data, "elsewhere", "sessions");
            Check(unusable.Error is InvalidOperationException && Says(unusable.Written), "a session file that can no longer be used does not hide why the room failed");

            string conversation = "";
            var refusing = await Start(hooks: new(AfterSettlement: (state, _, _) =>
            {
                if (state.Items.Count(i => i.State == PeerItemState.Settled) != 4) return;
                using (var open = new Reading(data)) conversation = open.Conversation;
                Rename(data, "sessions", "elsewhere");
            }));
            Rename(data, "elsewhere", "sessions");
            Check(refusing is { Error: IOException { InnerException: SqliteException }, Written: "" } && Says(refusing.Error.Message) && OnDisk(data, conversation),
                "a completed room whose session cannot be closed says once that the ID is not erased, and keeps the cause");
            Check(await Start(on: false) is (null, "") && OnDisk(data, conversation), "a start without the feature leaves that ID too");
            Check(await Start() is (null, "") && !OnDisk(data, conversation), "and the next start with it erases the ID");

            await Endings(owner, synthesis!);
            Policies(owner, synthesis!, Path.Combine(root, "policy"));
            byte[] kept = File.ReadAllBytes(file);
            await using (await RoomsPilot.BuildAsync(options with { Features = new(SyntheticRoom: true) }, server, data))
                Check(kept.SequenceEqual(File.ReadAllBytes(file)), "turning the feature off leaves the session file untouched");
        }
        finally { Directory.Delete(root, true); }
    }

    // The room completed and its session could not be closed. Dispose tries again, whether or not that helps.
    static async Task Endings(Caller owner, SyntheticDispatchContext room)
    {
        var seat = room.Spec.Seats[0];
        using var decisions = new PolicyDecisionChecks.Fixture();
        foreach (bool recovers in new[] { true, false })
        {
            string folder = Integration.PrivateDirectory();
            try
            {
                var saved = new SyntheticSavedSessions(folder, owner, room.Spec, room.Enrollments[seat.AgentId].Approved, seat.ExpectedEnrollmentRevision,
                    decisions.Log, DateTimeOffset.UtcNow.AddMinutes(5), TimeProvider.System);
                await saved.Seat(new Watched(null!, _ => new(TurnStatus.Success, "answer", null, null, []))).InvokeAsync(new(room.Spec.RoomId, Guid.NewGuid(), seat.AgentId, 1,
                    TurnPurpose.InitialAssessment, RoomMode.Roundtable, "Planner", new([], false, null), DateTimeOffset.UtcNow.AddMinutes(1), [Capability.StructuredResponse]), default);
                string conversation;
                using (var reading = new Reading(folder)) conversation = reading.Conversation;
                Rename(folder, "sessions", "elsewhere");
                var end = await Said(() => { saved.End(); return Task.CompletedTask; });
                if (recovers) Rename(folder, "elsewhere", "sessions");
                var dispose = await Said(() => { saved.Dispose(); return Task.CompletedTask; });
                if (!recovers) Rename(folder, "elsewhere", "sessions");
                Check(end.Error is IOException && Says(end.Error.Message) && end.Written == "" && dispose is (null, "") &&
                    Rows(folder).Single() == (recovers ? 6 : 1, 1, !recovers) && OnDisk(folder, conversation) == !recovers,
                    recovers ? "closing the session is tried again when the exercise is disposed, and erases the ID" : "a second refusal is not said twice");
            }
            finally { Directory.Delete(folder, true); }
        }
    }

    // The question must be about this very seat, session revision and time.
    static void Policies(Caller owner, SyntheticDispatchContext room, string folder)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var seat = room.Spec.Seats[0];
        var registration = room.Enrollments[seat.AgentId].Approved;
        var now = DateTimeOffset.UtcNow;
        using var decisions = new PolicyDecisionChecks.Fixture();
        SyntheticSavedSessions Open(Caller caller, AgentRegistration agent, TimeSpan life) =>
            new(folder, caller, room.Spec, agent, seat.ExpectedEnrollmentRevision, decisions.Log, now + life, TimeProvider.System);
        var binding = new SessionBinding(registration.ProviderId, SyntheticSavedSessions.Account, seat.AgentId, room.Spec.RoomId, "fixture.synthetic");
        var good = new ResumeAuthorization(binding, Guid.NewGuid(), new(Guid.NewGuid(), room.Spec.RoomId, seat.AgentId, 1, now.AddMinutes(5)));
        using (var saved = Open(owner, registration, TimeSpan.FromMinutes(5)))
        {
            Check(saved.Authorize(good), "policy allows the Planner's own session");
            foreach (var (name, asked) in new (string, ResumeAuthorization)[]
            {
                ("another room's binding", good with { Binding = binding with { RoomId = Guid.NewGuid() } }),
                ("another account", good with { Binding = binding with { ProviderAccountRef = "other" } }),
                ("a session of another room", good with { Handle = good.Handle with { RoomId = Guid.NewGuid() } }),
                ("a session of another agent", good with { Handle = good.Handle with { AgentId = room.Spec.Seats[1].AgentId } }),
                ("a later session revision", good with { Handle = good.Handle with { Revision = 2 } }),
                ("an expired session", good with { Handle = good.Handle with { ExpiresUtc = now.AddSeconds(-1) } }),
                ("a turn without an ID", good with { TurnId = Guid.Empty })
            }) Check(!saved.Authorize(asked), "policy refuses " + name);
        }
        using (var over = Open(owner, registration, TimeSpan.FromMilliseconds(1)))
        {
            Thread.Sleep(20);
            Check(!over.Authorize(good), "policy refuses once the room's grant has ended");
        }
        Check(Refuses<ContractException>(() => Open(owner, registration with { ExecutionProfile = "native.claude" }, TimeSpan.FromMinutes(5)).Dispose()),
            "a real client's profile is never mounted by the exercise");
    }
}
