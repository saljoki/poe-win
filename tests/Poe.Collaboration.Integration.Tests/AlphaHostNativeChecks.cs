using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Engine;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;
using Poe.Usage;
using PoeWin;

internal static partial class AlphaHostNativeChecks
{
    const string HostSid = "S-1-5-21-100-200-300-1000";
    const string Install = @"C:\Fixture\PoeWin";
    const string Prefix = AlphaRoomsEndpoints.Prefix;
    static readonly string Image = Install + @"\" + new string('b', 64) + @"\PoeWin.exe";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly TimeSpan TestBound = TimeSpan.FromSeconds(10);

    internal static async Task RunAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        string data = Integration.PrivateDirectory(), directory = Integration.PrivateDirectory();
        try { await RunAsync(server, peer, data, directory); }
        finally { Directory.Delete(data, true); Directory.Delete(directory, true); }
        await RunThreeProvidersAsync(server, peer);
    }

    static async Task RunAsync(X509Certificate2 server, X509Certificate2 peer, string data, string directory)
    {
        var options = new RoomsPilot.Options(true, 8741, server.GetCertHashString(HashAlgorithmName.SHA256),
            peer.GetCertHashString(HashAlgorithmName.SHA256),
            [Seat("codex", "1001"), Seat("claude", "1002")], 2, new(AlphaRoom: true));
        var activations = Plan(options);
        await CheckEnrolledHoldsAsync(server, options, activations);
        CheckMovedHolds();
        var keys = activations.Select(SeatHoldKey.For).ToArray();
        var participants = Participants(options);
        var requests = new List<TurnRequest>();
        UsageLedger? usage = null;
        var holds = keys.Select(k => SeatUsageHoldFile.Open(directory, k)).ToArray();
        SeatUsageHoldFile.Initialize(directory, keys[0]);
        var fixture = ForBroker(directory, async (activation, request, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var record = SeatUsageHoldFile.Open(directory, SeatHoldKey.For(activation)).Read();
            Check(record is { Held: false, Pending.Count: 1 }, "A02 records the native attempt before the broker");
            requests.Add(request);
            await Task.Yield();
            return new(TurnStatus.Success, $"Fixture response from {request.Role}.", new(9_000, 700), null,
                request.Purpose == TurnPurpose.Synthesis ? ["Fixture dissent."] : []);
        });

        var listener = new AlphaHostChecks.InMemoryServer();
        await using (var app = await RoomsPilot.BuildAsync(options, server, data, activations,
            listenerOverride: listener, alphaHooks: new(NativeFixture: fixture with { Qualified = false })))
        {
            var (host, owner) = Services(app.Services);
            await app.StartAsync();
            var available = await Get(listener, peer, Prefix + "/availability");
            var catalog = await Get(listener, peer, Prefix + "/agents");
            var accounts = await Get(listener, peer, Prefix + "/account-holds");
            Check(available.GetProperty("mode").GetString() == "native" &&
                available.GetProperty("native").GetProperty("state").GetString() == "disabled" &&
                available.GetProperty("native").GetProperty("reason").GetString() == "qualificationRequired",
                "Alpha reports native composition without reporting production readiness");
            Check(catalog.GetArrayLength() == 2 && catalog.EnumerateArray().All(a =>
                    a.GetProperty("mode").GetString() == "native" && !a.GetProperty("selectable").GetBoolean()) &&
                catalog.EnumerateArray().Single(a => a.GetProperty("id").GetGuid() == participants[0].AgentId)
                    .GetProperty("reason").GetString() == "qualificationRequired" &&
                accounts.GetProperty("accounts").EnumerateArray().Select(a => a.GetProperty("accountKey").GetString()).ToHashSet()
                    .SetEquals(keys.Select(k => k.Id)), "Alpha lists only its two nonselectable native seats and binds recovery by HoldKey.Id");
            var legacy = await app.Services.GetRequiredService<RoomService>().ListAgentsAsync(owner, null, 10, default);
            Check(legacy.Items.All(a => a.ExecutionProfile == "fixture.synthetic"), "Alpha keeps native adapters outside the legacy engine");
            await Denied(() => Create(host, owner, participants));
            Check(requests.Count == 0, "qualification denial precedes native contact");
            await app.StopAsync();
        }

        Guid draft;
        await using (var app = await RoomsPilot.BuildAsync(options, server, data, activations, alphaHooks: new(NativeFixture: fixture)))
        {
            var (host, owner) = Services(app.Services);
            var agents = await host.AgentsAsync(owner, default);
            Check(agents.Single(a => a.Id == participants[0].AgentId).Selectable &&
                agents.Single(a => a.Id == participants[1].AgentId) is { Selectable: false, Reason: "usageHeld", Quota: "held" },
                "native catalog uses StatusAsync and fails closed on a missing hold file");
            await Denied(() => Create(host, owner, participants));
            SeatUsageHoldFile.Initialize(directory, keys[1]);
            Check(!(await host.AgentsAsync(owner, default)).Single(a => a.Id == participants[1].AgentId).Selectable,
                "native seat unavailable at enrollment needs a restart before selection");
        }
        await using (var app = await RoomsPilot.BuildAsync(options, server, data, activations, alphaHooks: new(
            BeforeDispatch: (dispatch, _) => { usage = dispatch.Usage; return Task.CompletedTask; }, NativeFixture: fixture)))
        {
            var (host, owner) = Services(app.Services);
            var created = await Create(host, owner, participants);
            Check(created.Room.AccountIds.SequenceEqual(keys.Select(key => AlphaAccounts.FromHoldKey(key.Id))) &&
                AlphaRooms.Execution(created.Room) == "native", "the native room persists stable seat accounts and reports native execution");
            var run = await Command(host, owner, created, AlphaRoomCommand.Start);
            for (int i = 0; i < 6; i++) await host.Rooms.StepAsync(owner, run.Room.RoomId, default);
            var completed = await host.Rooms.GetAsync(owner, run.Room.RoomId, default);
            Check(completed.State.State == PeerRoomState.Completed && requests.Count == 5 &&
                requests.Take(2).Select(r => r.AgentId).SequenceEqual(participants.Select(p => p.AgentId)) &&
                requests.Take(2).All(r => r.Purpose == TurnPurpose.InitialAssessment && r.Context.Messages.All(m => m.SenderKind != SenderKind.Agent)) &&
                requests.Skip(2).Take(2).All(r => r.Purpose == TurnPurpose.PeerReply) && requests[^1].Purpose == TurnPurpose.Synthesis &&
                requests.All(r => r.AllowedCapabilities.SequenceEqual([Capability.StructuredResponse]) && r.DeadlineUtc == run.Room.Budget.DeadlineUtc) &&
                completed.State.Items.Single(i => i.Item.Kind == PeerWorkKind.Synthesis).Disagreements.SequenceEqual(["Fixture dissent."]) &&
                holds.All(hold => hold.Read() is { Held: false, Pending.Count: 0 }),
                "native stand-ins complete five structured turns at 9,700 tokens each within the shorter room deadline");
            var totals = usage!.Totals(run.Room.RoomId, BudgetDimension.Room, run.Room.RoomId);
            Check(totals is { OpenReservations: 0, UnavailableTurns: 0 } && totals.ReportedTokens == 48_500 && totals.BudgetConsumed == 48_500,
                "native quota settles all five 9,700-token receipts at reported usage");

            created = await Create(host, owner, participants);
            draft = created.Room.RoomId;
            var corrupted = Path.Combine(directory, keys[1].Id + ".hold.json");
            var bytes = File.ReadAllBytes(corrupted);
            File.WriteAllText(corrupted, "{}");
            Check(!((await host.AgentsAsync(owner, default)).Single(a => a.Id == participants[1].AgentId).Selectable) &&
                !(await host.AllowedActionsAsync(created, default, false)).Contains("start"), "corrupt native hold blocks selection and start controls");
            await Denied(() => Command(host, owner, created, AlphaRoomCommand.Start));
            File.WriteAllBytes(corrupted, bytes);
        }

        var differentAccount = options with { Seats = [options.Seats![0] with { AccountSid = "S-1-5-21-100-200-300-1003" }, options.Seats[1]] };
        var replacement = Plan(differentAccount);
        SeatUsageHoldFile.Initialize(directory, SeatHoldKey.For(replacement[0]));
        await using (var app = await RoomsPilot.BuildAsync(differentAccount, server, data, replacement,
            alphaHooks: new(NativeFixture: fixture)))
        {
            var (host, owner) = Services(app.Services);
            var created = await host.Rooms.GetAsync(owner, draft, default);
            Check((await host.AgentsAsync(owner, default)).All(a => a.Selectable) &&
                !(await host.AllowedActionsAsync(created, default, false)).Contains("start"),
                "changing a seat account keeps earlier native drafts pinned to their original account");
            await Denied(() => Command(host, owner, created, AlphaRoomCommand.Start));
        }

        var foreignLaunch = Guid.NewGuid();
        var before = new AlphaHostHooks(BeforeDispatch: (_, _) =>
        {
            Check(holds[1].TryBegin(Guid.NewGuid(), foreignLaunch) == SeatUsageAdmission.Admitted,
                "fixture adds another seat's unended launch immediately before dispatch");
            return Task.CompletedTask;
        }, NativeFixture: fixture);
        await using (var app = await RoomsPilot.BuildAsync(options, server, data, activations, alphaHooks: before))
        {
            var (host, owner) = Services(app.Services);
            var created = await host.Rooms.GetAsync(owner, draft, default);
            await Command(host, owner, created, AlphaRoomCommand.Start);
            await host.Rooms.StepAsync(owner, draft, default);
            var stopped = await host.Rooms.GetAsync(owner, draft, default);
            Check(requests.Count == 5 && stopped.Events.Single(e => e.Kind == PeerEventKind.Settled) is
                { Status: TurnStatus.Denied, Reason: "host.admission_refused" } && holds[1].Read().Pending.Count == 1,
                "pre-dispatch StatusAsync denies a newly unready partner without broker contact or hold clearance");
            await Command(host, owner, stopped, AlphaRoomCommand.Cancel);
        }
        holds[1].End(foreignLaunch, false);

        // The partner can also become unready after the roster was checked, while the turn's quota is reserved. The last check of the
        // admission must see that, withhold the turn and close the reservation.
        foreignLaunch = Guid.NewGuid();
        Func<UsageTotals>? quota = null;
        bool begun = false;
        var during = new AlphaHostHooks(BeforeDispatch: (dispatch, _) =>
        {
            quota = () => dispatch.Usage.Totals(dispatch.Work.RoomId, BudgetDimension.Room, dispatch.Work.RoomId);
            return Task.CompletedTask;
        }, NativeFixture: fixture with { CreateSeat = (activation, hold, clock) => new WatchedSeat(fixture.CreateSeat(activation, hold, clock), () =>
        {
            if (begun || activation.Seat.AgentId != participants[1].AgentId || quota?.Invoke().OpenReservations != 1) return;
            begun = holds[1].TryBegin(Guid.NewGuid(), foreignLaunch) == SeatUsageAdmission.Admitted;
        }) });
        await using (var app = await RoomsPilot.BuildAsync(options, server, data, activations, alphaHooks: during))
        {
            var (host, owner) = Services(app.Services);
            var created = await Create(host, owner, participants);
            await Command(host, owner, created, AlphaRoomCommand.Start);
            await host.Rooms.StepAsync(owner, created.Room.RoomId, default);
            var stopped = await host.Rooms.GetAsync(owner, created.Room.RoomId, default);
            var end = stopped.Events.Single(e => e.Kind == PeerEventKind.Settled);
            Check(begun && requests.Count == 5 && end is { Status: TurnStatus.Denied, Reason: "host.admission_refused" } &&
                quota!().OpenReservations == 0 && holds[1].Read().Pending.Count == 1,
                $"a partner that becomes unready while the quota is reserved withholds the turn and closes the reservation ({begun}, {requests.Count}, {end.Status}, {end.Reason})");
            await Command(host, owner, stopped, AlphaRoomCommand.Cancel);
        }
        holds[1].End(foreignLaunch, false);

        foreach (AlphaRoomCommand? interrupt in new AlphaRoomCommand?[] { null, AlphaRoomCommand.Pause, AlphaRoomCommand.Cancel })
        {
            await CheckCleanStopAsync(server, options, activations, interrupt);
            await CheckCleanStopAsync(server, options, activations, interrupt, limited: true);
        }
        await CheckEarlyTimerAsync(server, options, activations, roomEnds: false);
        await CheckEarlyTimerAsync(server, options, activations, roomEnds: true);

        int uncertainCalls = 0;
        var unknownEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unknown = ForBroker(directory, async (_, _, ct) =>
        {
            uncertainCalls++;
            unknownEntered.TrySetResult();
            await WaitForCancellationAsync(ct);
            return new(TurnStatus.Unknown, null, null, "runtime.cleanup_unverified", []);
        });
        await using (var app = await RoomsPilot.BuildAsync(options, server, data, activations,
            alphaHooks: new(NativeFixture: unknown)))
        {
            var (host, owner) = Services(app.Services);
            var run = await Command(host, owner, await Create(host, owner, participants), AlphaRoomCommand.Start);
            var step = host.Rooms.StepAsync(owner, run.Room.RoomId, default);
            await unknownEntered.Task.WaitAsync(TestBound);
            var running = await host.Rooms.GetAsync(owner, run.Room.RoomId, default);
            await Command(host, owner, running, AlphaRoomCommand.Cancel);
            await step.WaitAsync(TestBound);
            var stopped = await host.Rooms.GetAsync(owner, run.Room.RoomId, default);
            var store = (AlphaRoomService)host.Rooms;
            Check(uncertainCalls == 1 && stopped.State.State == PeerRoomState.Cancelled && stopped.Events.Single(e => e.Kind == PeerEventKind.Settled) is
                { Status: TurnStatus.Unknown, Reason: "runtime.cleanup_unverified" } &&
                await store.GetHoldAsync(AlphaAccounts.FromHoldKey(keys[0].Id), default) == TurnStatus.Unknown &&
                await store.GetHoldAsync(options.Seats![0].ProviderId, default) is null && holds[0].Read().Pending.Count == 1,
                "unverified native cleanup after Cancel remains Unknown and holds both the A02 attempt and the stable Alpha account");
        }

        // Remove the stand-in's launch record to isolate the Alpha quarantine on restart.
        holds[0].End(holds[0].Read().Pending.Single().Launch, false);
        var reenrolled = options with { Seats = [options.Seats![0] with { AgentId = Guid.NewGuid(), ProviderId = Guid.NewGuid() }, options.Seats[1]] };
        await using (var app = await RoomsPilot.BuildAsync(reenrolled, server, data, Plan(reenrolled),
            alphaHooks: new(NativeFixture: unknown)))
        {
            var (host, owner) = Services(app.Services);
            var sameAccount = (await host.AgentsAsync(owner, default)).Single(a => a.Id == reenrolled.Seats![0].AgentId);
            Check(sameAccount is { Selectable: false, Quota: "held", Reason: PeerReasons.TurnUnknown } &&
                holds[0].Read() is { Held: false, Pending.Count: 0 }, "native Alpha quarantine survives restart and new enrollment GUIDs");
            await Denied(() => Create(host, owner, Participants(reenrolled)));
            Check(uncertainCalls == 1, "re-enrolled Unknown account cannot contact the broker again");
        }
    }

    // #174: the host opens the records that enrolment created, and no later enrolment clears, replaces or re-creates one.
    static async Task CheckEnrolledHoldsAsync(X509Certificate2 server, RoomsPilot.Options options, IReadOnlyList<SeatActivation> activations)
    {
        string data = Integration.PrivateDirectory(), folder = Integration.PrivateDirectory(), state = Integration.PrivateDirectory();
        var keys = activations.Select(SeatHoldKey.For).ToArray();
        string Record(SeatHoldKey key) => Path.Combine(folder, key.Id + ".hold.json");
        SeatHoldEnrollment.Outcome[] Enroll() => [.. keys.Select(key => SeatHoldEnrollment.Enroll(folder, state, key))];
        byte[][] Records() => [.. keys.Select(key => File.ReadAllBytes(Record(key)))];
        void LoseFolder() { Directory.Delete(folder, true); Directory.CreateDirectory(folder); }
        bool Unchanged(byte[][] before) => Records().Zip(before).All(pair => pair.First.SequenceEqual(pair.Second));
        async Task<string?[]> CatalogAsync()
        {
            await using var app = await RoomsPilot.BuildAsync(options, server, data, activations,
                alphaHooks: new(NativeFixture: ForBroker(folder, (_, _, _) => throw new InvalidOperationException("No turn is expected."))));
            var (host, owner) = Services(app.Services);
            var agents = await host.AgentsAsync(owner, default);
            return [.. options.Seats!.Select(seat => agents.Single(a => a.Id == seat.AgentId)).Select(a => a.Selectable ? "ready" : a.Reason)];
        }
        try
        {
            Check(Enroll().All(o => o == SeatHoldEnrollment.Outcome.Created) &&
                keys.All(key => SeatUsageHoldFile.Open(folder, key).Read() is { Held: false, Pending.Count: 0 }) &&
                (await CatalogAsync()).SequenceEqual(["ready", "ready"]), "the host opens the hold records that a first enrolment created");
            var before = Records();
            Check(Enroll().All(o => o == SeatHoldEnrollment.Outcome.Kept) && Unchanged(before), "enrolling again keeps a clear hold record");

            var launch = Guid.NewGuid();
            var limited = SeatUsageHoldFile.Open(folder, keys[0]);
            limited.TryBegin(Guid.NewGuid(), launch);
            limited.End(launch, usageLimited: true);
            SeatUsageHoldFile.Open(folder, keys[1]).TryBegin(Guid.NewGuid(), Guid.NewGuid());
            before = Records();
            Check(Enroll().All(o => o == SeatHoldEnrollment.Outcome.Kept) && Unchanged(before) && limited.Read().Held &&
                SeatUsageHoldFile.Open(folder, keys[1]).Read().Pending.Count == 1 &&
                (await CatalogAsync()).SequenceEqual(["usageHeld", PeerReasons.TurnUnknown]), "enrolling again keeps a usage hold and an unended launch");
            foreach (var key in keys) File.Delete(Path.Combine(state, "seat-hold-" + key.Id));
            Check(Enroll().All(o => o == SeatHoldEnrollment.Outcome.Kept) && Unchanged(before) &&
                keys.All(key => File.Exists(Path.Combine(state, "seat-hold-" + key.Id))),
                "a record without its marker is kept and marked");
            byte[] other = File.ReadAllBytes(Record(keys[1]));
            foreach (byte[] damaged in new[] { [], "{}"u8.ToArray(), other })
            {
                File.WriteAllBytes(Record(keys[0]), damaged);
                before = Records();
                Check(Enroll().SequenceEqual([SeatHoldEnrollment.Outcome.Unreadable, SeatHoldEnrollment.Outcome.Kept]) && Unchanged(before) &&
                    (await CatalogAsync())[0] == "usageHeld", $"a damaged record ({damaged.Length} bytes) is reported, not changed, and the seat stays held");
            }

            File.Delete(Record(keys[0]));
            Check(Enroll().SequenceEqual([SeatHoldEnrollment.Outcome.Missing, SeatHoldEnrollment.Outcome.Kept]) && !File.Exists(Record(keys[0])) &&
                (await CatalogAsync())[0] == "usageHeld", "a record lost after enrolment is reported, not created again, and the seat stays held");
            LoseFolder();
            Check(Enroll().All(o => o == SeatHoldEnrollment.Outcome.Missing) && !Directory.EnumerateFileSystemEntries(folder).Any(),
                "losing the whole hold folder is noticed for every seat enrolled before");

            // A host that opened the seat's hold leaves a lock file even when it found no record. A key for each trace, and
            // the folder lost afterwards, so that only the marker of this run can answer the second time.
            foreach (var (trace, sid) in new[] { (".lock", "S-1-5-21-100-200-300-1004"), (".tmp", "S-1-5-21-100-200-300-1006") })
            {
                var used = SeatHoldKey.Create(NativeSeatProvider.Claude, sid);
                File.WriteAllText(Record(used) + trace, "");
                Throws<DirectoryNotFoundException>(() => SeatHoldEnrollment.Enroll(folder, Path.Combine(state, "absent"), used));
                Check(!File.Exists(Record(used)), $"a {trace} file whose seat cannot be marked stops enrolment without a record");
                Check(SeatHoldEnrollment.Enroll(folder, state, used) == SeatHoldEnrollment.Outcome.Missing && !File.Exists(Record(used)),
                    $"a {trace} file without a record is a sign of a lost record");
                // The operator guide tells a first warning from a lost record by the marker's time, so a later run keeps it.
                string marker = Path.Combine(state, "seat-hold-" + used.Id);
                var marked = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(marker, marked);
                LoseFolder();
                Check(SeatHoldEnrollment.Enroll(folder, state, used) == SeatHoldEnrollment.Outcome.Missing && File.GetLastWriteTimeUtc(marker) == marked && !File.Exists(Record(used)) && Refused(folder, used),
                    $"a seat known only by a {trace} file stays held after the hold folder is lost");
            }
            var unused = SeatHoldKey.Create(NativeSeatProvider.Claude, "S-1-5-21-100-200-300-1007");
            Check(SeatHoldEnrollment.Enroll(folder, state, unused) == SeatHoldEnrollment.Outcome.Created && !Refused(folder, unused),
                "a seat without any trace still gets a clear record");

            var stopped = SeatHoldKey.Create(NativeSeatProvider.Codex, "S-1-5-21-100-200-300-1005");
            Throws<DirectoryNotFoundException>(() => SeatHoldEnrollment.Enroll(folder, Path.Combine(state, "absent"), stopped));
            Check(!File.Exists(Record(stopped)), "no record is created that could not be marked first");
            // The record's own check of its folder refuses this spelling, after the marker is on disk.
            Throws<ArgumentException>(() => SeatHoldEnrollment.Enroll(Path.Combine(folder, "."), state, stopped));
            Check(SeatHoldEnrollment.Enroll(folder, state, stopped) == SeatHoldEnrollment.Outcome.Missing,
                "an enrolment interrupted between the marker and the record leaves the seat held");
        }
        finally { foreach (string directory in new[] { data, folder, state }) Directory.Delete(directory, true); }
    }

    // The host never launches: neither its reading of the hold nor its admission succeeds.
    static bool Refused(string folder, SeatHoldKey key)
    {
        try { return SeatUsageHoldFile.Open(folder, key).TryBegin(Guid.NewGuid(), Guid.NewGuid()) != SeatUsageAdmission.Admitted; }
        catch (IOException) { return true; }
    }

    // #174: records of an older installation, which has no markers, move to a folder for another Rooms host account.
    static void CheckMovedHolds()
    {
        string root = Integration.PrivateDirectory(), folder = Path.Combine(root, "seat-holds"), aside = folder + ".old", retired = folder + ".moved-1", state = Integration.PrivateDirectory();
        SeatHoldKey Key(int number) => SeatHoldKey.Create(number % 2 == 0 ? NativeSeatProvider.Codex : NativeSeatProvider.Claude, "S-1-5-21-100-200-300-" + number);
        SeatHoldKey held = Key(1001), clear = Key(1002), locked = Key(1003), unfinished = Key(1004), damaged = Key(1005);
        SeatHoldKey[] all = [held, clear, locked, unfinished, damaged];
        const string NewHost = "S-1-5-21-100-200-300-1100";
        string Name(SeatHoldKey key) => key.Id + ".hold.json";
        string Stage() => Directory.CreateDirectory(Path.Combine(root, "seat-holds.new-" + Guid.NewGuid().ToString("N"))).FullName;
        bool Marked(SeatHoldKey key) => File.Exists(Path.Combine(state, "seat-hold-" + key.Id));
        Dictionary<string, string> Files(string directory) => Directory.GetFiles(directory).Where(f => !f.EndsWith(".lock"))
            .ToDictionary(f => Path.GetFileName(f), f => Convert.ToHexString(File.ReadAllBytes(f)));
        // The installer's last steps (Move-PoeSeatHolds). tests/RoomSeatsEnrollment.ps1 interrupts each of them.
        SeatHoldKey[] Finish()
        {
            string stage = Stage();
            var left = SeatHoldEnrollment.Move(folder, stage, state, NewHost);
            Check(!Directory.Exists(folder) && Directory.Exists(aside), "PoeWin.exe leaves the names of a finished move to the installer");
            Directory.Move(aside, retired);
            Directory.Move(stage, folder);
            return left;
        }
        try
        {
            Directory.CreateDirectory(folder);
            var launch = Guid.NewGuid();
            foreach (var key in new[] { held, clear }) SeatUsageHoldFile.Initialize(folder, key);
            SeatUsageHoldFile.Open(folder, held).TryBegin(Guid.NewGuid(), launch);
            SeatUsageHoldFile.Open(folder, held).End(launch, usageLimited: true);
            File.WriteAllText(Path.Combine(folder, Name(locked) + ".lock"), "");
            File.WriteAllText(Path.Combine(folder, Name(unfinished) + ".tmp"), "");
            File.WriteAllText(Path.Combine(folder, Name(damaged)), "{}");
            var before = Files(folder);

            Throws<DirectoryNotFoundException>(() => SeatHoldEnrollment.Move(folder, Stage(), Path.Combine(state, "absent"), NewHost));
            Check(Directory.Exists(folder) && !Directory.Exists(aside), "a move that cannot mark a seat leaves the hold folder in place");
            foreach (string name in new[] { "notes.txt", "claude-S-1-5-18.hold.json", "0-S-1-5-21-100-200-300-1001.hold.json" })
            {
                File.WriteAllText(Path.Combine(folder, name), "");
                Throws<InvalidDataException>(() => SeatHoldEnrollment.Move(folder, Stage(), state, NewHost));
                Check(Directory.Exists(folder) && !Directory.Exists(aside), $"a move stops at {name}, which names no seat");
                File.Delete(Path.Combine(folder, name));
            }
            foreach (var key in new[] { held, locked, unfinished })
            {
                Throws<UnauthorizedAccessException>(() => SeatHoldEnrollment.Move(folder, Stage(), state, key.AccountSid.ToLowerInvariant()));
                Check(Directory.Exists(folder) && !Directory.Exists(aside) && all.All(k => File.Exists(Path.Combine(folder, Name(k) + (k == locked ? ".lock" : k == unfinished ? ".tmp" : "")))),
                    $"a move refuses {key.Id}, a seat that the folder names, as the new host");
            }
            Directory.CreateDirectory(aside);
            Throws<IOException>(() => SeatHoldEnrollment.Move(folder, Stage(), state, NewHost));
            Check(Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(aside).Any(), "a move does not mix the records with those of an earlier move");
            Directory.Delete(aside);
            foreach (var key in all) File.Delete(Path.Combine(state, "seat-hold-" + key.Id));

            // Interrupted after the original folder has gone, and then enrolled by someone who does not finish the move.
            Throws<DirectoryNotFoundException>(() => SeatHoldEnrollment.Move(folder, Path.Combine(root, "absent"), state, NewHost));
            Check(!Directory.Exists(folder) && all.All(Marked) && Files(aside).Count == before.Count && Files(aside).All(f => before[f.Key] == f.Value),
                "an interrupted move has marked every seat and still has every record");
            Directory.CreateDirectory(folder);
            Check(all.All(key => SeatHoldEnrollment.Enroll(folder, state, key) == SeatHoldEnrollment.Outcome.Missing && Refused(folder, key)) &&
                Files(folder).Count == 0, "enrolling after an interrupted move creates no clear record for any seat, with a record or only a trace");
            Directory.Delete(folder, true);

            // Interrupted before the first copy, and before the other. A stage that another run left is never used.
            foreach (var key in new[] { held, clear })
            {
                string stage = Stage();
                File.WriteAllText(Path.Combine(stage, Name(key)), "partial");
                Throws<IOException>(() => SeatHoldEnrollment.Move(folder, stage, state, NewHost));
                Check(!Directory.Exists(folder) && Files(aside).Count == before.Count && Files(aside).All(f => before[f.Key] == f.Value),
                    $"a move that fails to copy {key.Id} still has every original record");
            }
            var left = Finish();
            var moved = Files(folder);
            Check(left.SequenceEqual([damaged]) && moved.Count == 2 && new[] { held, clear }.All(key => moved[Name(key)] == before[Name(key)]) &&
                SeatUsageHoldFile.Open(folder, held).Read().Held && Files(retired).Count == before.Count,
                "the move is finished from the set-aside folder: valid records arrive unchanged and a damaged one stays behind");
            Check(all.Select(key => SeatHoldEnrollment.Enroll(folder, state, key)).SequenceEqual([SeatHoldEnrollment.Outcome.Kept,
                SeatHoldEnrollment.Outcome.Kept, SeatHoldEnrollment.Outcome.Missing, SeatHoldEnrollment.Outcome.Missing, SeatHoldEnrollment.Outcome.Missing]) &&
                Refused(folder, held) && !Refused(folder, clear), "after the move only the seats with a valid record have one, and a held seat is still held");

            // The old records are a stale copy from now on: the clear seat reaches its limit, and then the new folder is lost.
            SeatUsageHoldFile.Open(folder, clear).End(Guid.NewGuid(), usageLimited: true);
            Directory.Delete(folder, true);
            Throws<DirectoryNotFoundException>(() => SeatHoldEnrollment.Move(folder, Stage(), state, NewHost));
            Check(!Directory.Exists(folder) && !Directory.Exists(aside), "a finished move is not taken for an interrupted one, so its old records never come back");
        }
        finally { foreach (string directory in new[] { root, state }) Directory.Delete(directory, true); }
    }

    static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"FAIL expected {typeof(T).Name}.");
    }

    static async Task CheckCleanStopAsync(X509Certificate2 server, RoomsPilot.Options options,
        IReadOnlyList<SeatActivation> activations, AlphaRoomCommand? interrupt, bool limited = false)
    {
        string data = Integration.PrivateDirectory(), directory = Integration.PrivateDirectory();
        try
        {
            var keys = activations.Select(SeatHoldKey.For).ToArray();
            foreach (var key in keys) SeatUsageHoldFile.Initialize(directory, key);
            var clock = new NativeTurnClock();
            var entered = new TaskCompletionSource<TurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanup = limited ? TimeSpan.Zero : TimeSpan.FromSeconds(interrupt is null ? 3 : 2);
            int calls = 0;
            var fixture = ForBroker(directory, async (_, request, ct) =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult(request);
                await WaitForCancellationAsync(ct);
                await Task.Delay(cleanup);
                cleanupFinished.TrySetResult();
                return limited ? new(TurnStatus.UsageLimited, null, null, "provider.usage_limited", [])
                    : new(TurnStatus.Cancelled, null, null, "runtime.cancelled", []);
            });
            await using var app = await RoomsPilot.BuildAsync(options, server, data, activations,
                alphaHooks: new(Clock: clock, NativeFixture: fixture));
            var (host, owner) = Services(app.Services);
            var draft = await Create(host, owner, Participants(options), deadlineMinutes: 60);
            var running = await Command(host, owner, draft, AlphaRoomCommand.Start);
            var roomId = running.Room.RoomId;
            var step = host.Rooms.StepAsync(owner, roomId, default);
            var request = await entered.Task.WaitAsync(TestBound);
            Check(request.DeadlineUtc - clock.GetUtcNow() == TimeSpan.FromSeconds(RoomLimits.Pilot.TurnTimeoutSeconds) &&
                request.DeadlineUtc < running.Room.Budget.DeadlineUtc && SeatUsageHoldFile.Open(directory, keys[0]).Read().Pending.Count == 1,
                $"native {interrupt?.ToString() ?? "deadline"} starts an A02 attempt with the pilot turn bound");
            if (interrupt is { } command)
            {
                var current = await host.Rooms.GetAsync(owner, roomId, default);
                await Command(host, owner, current, command);
            }
            else clock.ExpireTurn(request.DeadlineUtc);

            await step.WaitAsync(TestBound);
            var stopped = await host.Rooms.GetAsync(owner, roomId, default);
            var settled = stopped.Events.Single(e => e.Kind == PeerEventKind.Settled);
            var store = (AlphaRoomService)host.Rooms;
            // The room records the stop as it does without a limit (Amendment 3), so only the seat's own record holds the account.
            if (limited)
                Check(stopped.State.OpenClaim is null && settled.Answer is null && SeatUsageHoldFile.Open(directory, keys[0]).Read() is { Held: true, Pending.Count: 0 } &&
                    SeatUsageHoldFile.Open(directory, keys[1]).Read() is { Held: false, Pending.Count: 0 } &&
                    await store.GetHoldAsync(AlphaAccounts.FromHoldKey(keys[0].Id), default) is null &&
                    (await host.AgentsAsync(owner, default)).All(a => a.Selectable == (a.Id != options.Seats![0].AgentId)),
                    $"native {interrupt?.ToString() ?? "deadline"} with a usage limit holds the seat that reported it and no other");
            else Check(cleanupFinished.Task.IsCompletedSuccessfully && stopped.State.OpenClaim is null && settled.Answer is null &&
                keys.All(key => SeatUsageHoldFile.Open(directory, key).Read() is { Held: false, Pending.Count: 0 }) &&
                await store.GetHoldAsync(AlphaAccounts.FromHoldKey(keys[0].Id), default) is null &&
                (await host.AgentsAsync(owner, default)).All(a => a.Selectable),
                $"native {interrupt?.ToString() ?? "deadline"} waits through {cleanup.TotalSeconds} seconds of verified cleanup without holding the account");
            switch (interrupt)
            {
                case null:
                    Check(settled is { Status: TurnStatus.TimedOut, Reason: "turn.timed_out" } &&
                        stopped.State is { State: PeerRoomState.Paused, StateReason: PeerReasons.TimedOut }, "native clean deadline settles TimedOut once and pauses the room");
                    break;
                case AlphaRoomCommand.Pause:
                    Check(stopped.State.State == PeerRoomState.Paused &&
                        stopped.State.Items.Single(item => item.Item.ItemId == settled.ItemId).State == PeerItemState.Queued &&
                        settled is { Status: TurnStatus.Cancelled, Reason: PeerReasons.Interrupted } &&
                        (await host.AllowedActionsAsync(stopped, default, true)).Contains("resume") == !limited,
                        "native clean Pause returns the original item to the queue and " + (limited ? "offers no Resume while the seat is at its limit" : "allows explicit Resume"));
                    if (limited)
                    {
                        await Denied(() => Command(host, owner, stopped, AlphaRoomCommand.Resume));
                        var reset = DateTimeOffset.UtcNow;
                        SeatUsageHoldFile.Clear(directory, keys[0], new(keys[0], reset, true, reset));
                        Check(calls == 1 && (await host.AllowedActionsAsync(stopped, default, true)).Contains("resume"),
                            "the paused room is refused without contacting the seat, and can be resumed once the seat's hold is cleared");
                    }
                    await Command(host, owner, stopped, AlphaRoomCommand.Resume);
                    break;
                case AlphaRoomCommand.Cancel:
                    Check(stopped.State.State == PeerRoomState.Cancelled &&
                        settled is { Status: TurnStatus.Cancelled, Reason: PeerReasons.Operator } &&
                        !await host.Rooms.StepAsync(owner, roomId, default), "native clean Cancel settles once and leaves no work to run");
                    break;
            }
        }
        finally { Directory.Delete(data, true); Directory.Delete(directory, true); }
    }

    // A timer can fire a little before the clock reaches its time. The seat then reports that it was cancelled. A turn that ran out of
    // its own time is recorded as that all the same, and a turn that reached the room's deadline ends the room with it.
    static async Task CheckEarlyTimerAsync(X509Certificate2 server, RoomsPilot.Options options, IReadOnlyList<SeatActivation> activations, bool roomEnds)
    {
        string data = Integration.PrivateDirectory(), directory = Integration.PrivateDirectory();
        try
        {
            foreach (var key in activations.Select(SeatHoldKey.For)) SeatUsageHoldFile.Initialize(directory, key);
            var clock = new NativeTurnClock();
            var entered = new TaskCompletionSource<TurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fixture = ForBroker(directory, async (_, request, ct) =>
            {
                entered.TrySetResult(request);
                await WaitForCancellationAsync(ct);
                return new(TurnStatus.Cancelled, null, null, "runtime.cancelled", []);
            });
            await using var app = await RoomsPilot.BuildAsync(options, server, data, activations, alphaHooks: new(Clock: clock, NativeFixture: fixture));
            var (host, owner) = Services(app.Services);
            var room = await Command(host, owner, await Create(host, owner, Participants(options), deadlineMinutes: roomEnds ? 1 : 60), AlphaRoomCommand.Start);
            var step = host.Rooms.StepAsync(owner, room.Room.RoomId, default);
            var request = await entered.Task.WaitAsync(TestBound);
            await clock.FireEarlyAsync(request.DeadlineUtc, step);
            await step.WaitAsync(TestBound);
            await host.Rooms.StepAsync(owner, room.Room.RoomId, default);
            var ended = await host.Rooms.GetAsync(owner, room.Room.RoomId, default);
            var settled = ended.Events.Single(e => e.Kind == PeerEventKind.Settled);
            Check((request.DeadlineUtc == room.Room.Budget.DeadlineUtc) == roomEnds && settled.Status == TurnStatus.TimedOut && (roomEnds
                ? ended.State is { State: PeerRoomState.Completed, StateReason: PeerReasons.Deadline }
                : settled.Reason == "turn.timed_out" && ended.State is { State: PeerRoomState.Paused, StateReason: PeerReasons.TimedOut }),
                $"native timer just before the {(roomEnds ? "room's deadline" : "turn's own limit")}: the turn timed out and the room {(roomEnds ? "ends at its deadline" : "is paused")} ({settled.Status}, {settled.Reason}, {ended.State.State}, {ended.State.StateReason})");
        }
        finally { Directory.Delete(data, true); Directory.Delete(directory, true); }
    }

    static async Task WaitForCancellationAsync(CancellationToken ct)
    {
        try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal sealed class NativeTurnClock : TimeProvider
    {
        long utcTicks = DateTimeOffset.UtcNow.UtcTicks;
        ITimer? turnTimer;
        readonly System.Collections.Concurrent.ConcurrentQueue<ITimer> limits = [];

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref utcTicks), TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromSeconds(RoomLimits.Pilot.TurnTimeoutSeconds))
                Interlocked.CompareExchange(ref turnTimer, timer, null);
            if (dueTime >= TimeSpan.FromSeconds(10)) limits.Enqueue(timer);
            return timer;
        }

        internal void Advance(TimeSpan by) => Interlocked.Add(ref utcTicks, by.Ticks);

        // Every limit of this turn and its room fires while the clock is still just before this time. Then the clock reaches it.
        internal async Task FireEarlyAsync(DateTimeOffset deadline, Task turn)
        {
            Interlocked.Exchange(ref utcTicks, deadline.AddMilliseconds(-5).UtcTicks);
            foreach (var timer in limits) timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            await Task.WhenAny(turn, Task.Delay(300));
            Interlocked.Exchange(ref utcTicks, deadline.UtcTicks);
        }

        internal void ExpireTurn(DateTimeOffset deadline)
        {
            Interlocked.Exchange(ref utcTicks, deadline.UtcTicks);
            if (turnTimer?.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan) != true)
                throw new InvalidOperationException("Missing active native turn deadline timer.");
        }
    }

    static RoomsPilot.SeatOptions Seat(string family, string rid) => new(family, Guid.NewGuid(), Guid.NewGuid(), family + "-stand-in",
        "S-1-5-21-100-200-300-" + rid, @"C:\Fixture\" + family + ".exe", new string('a', 64), OperatorConsentUtc: DateTimeOffset.UtcNow.AddMinutes(-1),
        AcceptedRisks: family == "codex" ? [SeatRisks.CodexApplyPatchReads] : null);

    // Calls back before each status read.
    sealed class WatchedSeat(INativeSeat seat, Action beforeStatus) : INativeSeat
    {
        public Guid AgentId => seat.AgentId;
        public NativeSeatProvider Provider => seat.Provider;
        public SeatHoldKey HoldKey => seat.HoldKey;
        public Task<NativeSeatStatus> StatusAsync(CancellationToken ct) { beforeStatus(); return seat.StatusAsync(ct); }
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => seat.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => seat.HealthAsync(ct);
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct) => seat.InvokeAsync(request, ct);
    }

    static AlphaNativeFixture ForBroker(string directory, Func<SeatActivation, TurnRequest, CancellationToken, Task<TurnResult>> invoke) =>
        new(directory, (activation, hold, clock) => NativeSeats.ForCheck(activation, (request, ct) => invoke(activation, request, ct), hold, clock));

    static IReadOnlyList<SeatActivation> Plan(RoomsPilot.Options options) => RoomsPilot.PlanSeats(options, HostSid, Image, Install,
        directory =>
        {
            var seat = options.Seats!.Single(s => directory == Install + @"\rooms-seat-" + s.Family);
            return new SeatEnrollment(seat.Family, seat.AgentId, seat.ProviderId, seat.ModelId, seat.AccountSid, HostSid,
                seat.Executable, seat.ExecutableSha256, null, null, Image, seat.OperatorConsentUtc!.Value.AddMinutes(-1));
        }, TimeProvider.System, () => new([], []));

    static ImmutableArray<Participant> Participants(RoomsPilot.Options options) =>
        [new(options.Seats![0].AgentId, "Compare assumptions"), new(options.Seats[1].AgentId, "Check constraints")];

    static (AlphaRooms Host, Caller Owner) Services(IServiceProvider provider) =>
        (provider.GetRequiredService<AlphaRooms>(), provider.GetRequiredService<Caller>());

    static Task<AlphaRoomSnapshot> Create(AlphaRooms host, Caller owner, ImmutableArray<Participant> participants, int deadlineMinutes = 1) =>
        host.CreateAsync(owner, Guid.NewGuid(), "Native fixture room", "Compare the local fixture designs.", participants, deadlineMinutes, default);

    static Task<AlphaRoomSnapshot> Command(AlphaRooms host, Caller owner, AlphaRoomSnapshot room, AlphaRoomCommand command) =>
        host.Rooms.CommandAsync(owner, room.Room.RoomId, room.State.Version, Guid.NewGuid(), command, null, default);

    static async Task<JsonElement> Get(AlphaHostChecks.InMemoryServer server, X509Certificate2 peer, string path)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Connection.ClientCertificate = peer;
        http.Request.Scheme = "https";
        http.Request.Host = new("127.0.0.1:8741");
        http.Request.Method = "GET";
        http.Request.Path = path;
        using var response = new MemoryStream();
        http.Response.Body = response;
        await server.Dispatch(http.Features);
        Check(http.Response.StatusCode == 200, $"authenticated native Alpha GET {path}");
        return JsonSerializer.Deserialize<JsonElement>(response.ToArray(), Json).GetProperty("data");
    }

    static async Task Denied(Func<Task> action)
    {
        try { await action(); }
        catch (ContractException error) when (error.Code == ErrorCode.Denied) { return; }
        throw new InvalidOperationException("Alpha native admission should have been denied.");
    }

    static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }
}
