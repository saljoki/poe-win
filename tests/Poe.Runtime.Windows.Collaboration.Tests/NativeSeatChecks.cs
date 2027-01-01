using System.Reflection;
using Poe.Contracts;
using Poe.Providers;
using Poe.Providers.Google;
using Poe.Providers.Grok;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

// A02 (#175): the native seat seam over the #63/#64 activated seat, with a stand-in for the Windows seat request.
internal static class NativeSeatChecks
{
    const string SeatSid = "S-1-5-21-1111-2222-3333-1042", HostSid = "S-1-5-21-1111-2222-3333-1050";
    static string Image => @"C:\Program Files\PoeWin\" + new string('a', 64) + @"\PoeWin.exe";

    sealed class Broker(Func<TurnRequest, CancellationToken, Task<TurnResult>> respond)
    {
        public int Calls;
        public readonly List<TurnRequest> Seen = [];
        public Task<TurnResult> Run(TurnRequest turn, CancellationToken ct) { Interlocked.Increment(ref Calls); lock (Seen) Seen.Add(turn); return respond(turn, ct); }
    }

    static TurnResult R(TurnStatus status, string? code = null, string? answer = null) => new(status, answer, null, code, []);

    internal static async Task Run(Action<bool, string> check)
    {
        foreach (var family in new[] { NativeFamily.Claude, NativeFamily.Codex })
        {
            await Identity(check, family);
            await Lifecycle(check, family);
        }
        await HoldFile(check);
        LatestStop(check);
        RouteClearance(check);
        await StoreFaults(check);
        await Antigravity(check);
        await Grok(check);
        await GrokHold(check);
        Environment(check);
    }

    internal static SeatActivation Activation(NativeFamily family)
    {
        string name = family == NativeFamily.Claude ? "claude" : "codex";
        var seat = new WindowsSeat(family, Guid.NewGuid(), Guid.NewGuid(), "stand-in", SeatSid, @"C:\Program Files\Stand-in\" + name + ".exe",
            new string('b', 64), DateTimeOffset.UtcNow.AddMinutes(-5), new());
        return SeatActivation.Create(seat, family == NativeFamily.Codex ? [SeatRisks.CodexApplyPatchReads] : [],
            new("PoeRooms-Seat-" + (family == NativeFamily.Claude ? "Claude" : "Codex"), @"C:\Program Files\PoeWin\rooms-seat-" + name, Image, HostSid));
    }

    internal static TurnRequest Turn(Guid agent, double seconds = 120, Capability[]? caps = null) => new(Guid.NewGuid(), Guid.NewGuid(), agent, 1,
        TurnPurpose.InitialAssessment, RoomMode.Roundtable, "reviewer", new([], false, null), DateTimeOffset.UtcNow.AddSeconds(seconds),
        [.. caps ?? [Capability.StructuredResponse]]);

    internal static string NewDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "a02-holds-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static SeatUsageHoldFile Store(string dir, SeatHoldKey key, bool init = true)
    {
        if (init) SeatUsageHoldFile.Initialize(dir, key);
        return SeatUsageHoldFile.Open(dir, key);
    }
    static SeatUsageHoldFile Store(string dir, SeatActivation a) => Store(dir, SeatHoldKey.For(a));

    static async Task Identity(Action<bool, string> check, NativeFamily family)
    {
        var a = Activation(family); var dir = NewDirectory(); var store = Store(dir, a);
        var broker = new Broker((_, _) => Task.FromResult(R(TurnStatus.Success, null, "ok")));
        var seat = NativeSeats.ForCheck(a, broker.Run, store);
        check(seat.AgentId == a.Seat.AgentId && seat.Provider.ToString() == family.ToString(), family + ": seat carries its enrolled agent and provider");
        check(seat.HoldKey == SeatHoldKey.For(a) && seat.HoldKey.Id == family.ToString().ToLowerInvariant() + "-" + SeatSid &&
            NativeSeats.Activated(a, store).HoldKey == seat.HoldKey,
            family + ": the seat's account key is provider and Windows account SID, never a GUID");
        var reg = await seat.DiscoverAsync(default);
        check(reg.AgentId == a.Seat.AgentId && reg.ProviderId == a.Seat.ProviderId && reg.ModelId == a.Seat.ModelId &&
            reg.ExecutionProfile == "native." + family.ToString().ToLowerInvariant() && reg.Capabilities.SequenceEqual([Capability.StructuredResponse]) && reg.Enabled,
            family + ": discovery is the pinned seat identity, text only");

        var wrong = await seat.InvokeAsync(Turn(Guid.NewGuid()), default);
        check(wrong.Status == TurnStatus.Denied && wrong.DiagnosticCode == NativeSeats.WrongAgentCode && broker.Calls == 0 && store.Read().Pending.Count == 0,
            family + ": another agent's turn is denied before admission or launch");
        var tools = await seat.InvokeAsync(Turn(a.Seat.AgentId, caps: [Capability.StructuredResponse, Capability.ReadOnlyTools]), default);
        check(tools.Status == TurnStatus.Denied && broker.Calls == 0, family + ": a turn asking for tools is denied without launch");
        var streaming = await seat.InvokeAsync(Turn(a.Seat.AgentId, caps: [Capability.Streaming]), default);
        check(streaming.Status == TurnStatus.Denied && broker.Calls == 0, family + ": a turn asking for streaming is denied without launch");
        var debate = await seat.InvokeAsync(Turn(a.Seat.AgentId) with { Mode = RoomMode.Debate }, default);
        check(debate.Status == TurnStatus.Denied && broker.Calls == 0, family + ": only Roundtable is admitted");
        var expired = await seat.InvokeAsync(Turn(a.Seat.AgentId, seconds: -1), default);
        check(expired.Status == TurnStatus.TimedOut && broker.Calls == 0 && store.Read().Pending.Count == 0, family + ": an expired turn never launches");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            var r = await seat.InvokeAsync(Turn(a.Seat.AgentId), cancelled.Token);
            check(r.Status == TurnStatus.Cancelled && broker.Calls == 0 && store.Read().Pending.Count == 0, family + ": a cancelled turn never launches");
        }
        var turn = Turn(a.Seat.AgentId);
        var ok = await seat.InvokeAsync(turn, default);
        check(ok.Status == TurnStatus.Success && ok.Answer == "ok" && broker.Calls == 1 && ReferenceEquals(broker.Seen[0], turn),
            family + ": a turn reaches the seat request once, unchanged");
        var state = store.Read();
        check(!state.Held && state.Pending.Count == 0, family + ": a finished launch is recorded as ended");
        var status = await seat.StatusAsync(default);
        check(status == new NativeSeatStatus(a.Seat.AgentId, seat.Provider, NativeSeatAvailability.Ready, null), family + ": a clear seat reports Ready");
    }

    static async Task Lifecycle(Action<bool, string> check, NativeFamily family)
    {
        // Admission is durable before launch.
        {
            var a = Activation(family); var dir = NewDirectory(); var store = Store(dir, a);
            int pendingAtLaunch = -1;
            var broker = new Broker((_, _) => { pendingAtLaunch = store.Read().Pending.Count; return Task.FromResult(R(TurnStatus.Success, null, "ok")); });
            await NativeSeats.ForCheck(a, broker.Run, store).InvokeAsync(Turn(a.Seat.AgentId), default);
            check(pendingAtLaunch == 1, family + ": the launch is recorded durably before it starts");
        }
        // Caller cancellation during a turn: confirmed stop, no retry, launch ended.
        {
            var a = Activation(family); var dir = NewDirectory(); var store = Store(dir, a);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var broker = new Broker(async (_, ct) =>
            {
                var pending = Task.Delay(Timeout.Infinite, ct);
                started.TrySetResult();
                await pending;
                return R(TurnStatus.Success, null, "late");
            });
            var seat = NativeSeats.ForCheck(a, broker.Run, store);
            using var cts = new CancellationTokenSource();
            var turn = seat.InvokeAsync(Turn(a.Seat.AgentId), cts.Token);
            // A slow admission must not turn this into the pre-cancelled case tested above.
            try { await started.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally { cts.Cancel(); }
            var r = await turn.WaitAsync(TimeSpan.FromSeconds(10));
            check(r.Status == TurnStatus.Cancelled && broker.Calls == 1 && store.Read().Pending.Count == 0 && !store.Read().Held,
                family + ": cancellation stops the one launch, records its end and does not retry");
        }
        // Fire the adapter's deadline inside the broker, after durable admission. A slow
        // file system must not turn this into the separate pre-launch deadline case.
        {
            var a = Activation(family); var dir = NewDirectory(); var store = Store(dir, a);
            var clock = new RevisionChecks.ManualClock();
            var turn = Turn(a.Seat.AgentId);
            var broker = new Broker(async (_, ct) =>
            {
                var pending = Task.Delay(Timeout.Infinite, ct);
                check(!ct.IsCancellationRequested && store.Read().Pending.Count == 1 && clock.Expire is not null &&
                    clock.DueTime == turn.DeadlineUtc - clock.GetUtcNow(),
                    family + ": the deadline is armed for the remaining budget before the broker starts work");
                clock.Expire!();
                await pending;
                return R(TurnStatus.Success, null, "late");
            });
            var r = await NativeSeats.ForCheck(a, broker.Run, store, clock).InvokeAsync(turn, default).WaitAsync(TimeSpan.FromSeconds(10));
            check(r.Status == TurnStatus.TimedOut && broker.Calls == 1 && store.Read() is { Pending.Count: 0, Held: false },
                family + ": the deadline stops the one launch without retry");
        }
        // The account was found at its limit while the turn was being stopped: the caller sees the stop, the store the limit.
        foreach (bool expires in new[] { false, true })
        {
            string label = family + ": a usage limit after " + (expires ? "the deadline" : "cancellation");
            var a = Activation(family); var dir = NewDirectory(); var store = Store(dir, a);
            var clock = new RevisionChecks.ManualClock();
            using var cts = new CancellationTokenSource();
            bool told = false;
            var broker = new Broker((_, ct) =>
            {
                if (expires) clock.Expire!(); else cts.Cancel();
                told = ct.IsCancellationRequested;
                return Task.FromResult(R(TurnStatus.UsageLimited, "provider.usage_limited"));
            });
            var seat = NativeSeats.ForCheck(a, broker.Run, store, clock);
            var r = await seat.InvokeAsync(Turn(a.Seat.AgentId), cts.Token);
            check(told && r.Status == (expires ? TurnStatus.TimedOut : TurnStatus.Cancelled) && store.Read() is { Held: true, Pending.Count: 0 },
                label + " still ends the turn as " + r.Status + " and holds the seat");
            foreach (var (host, next) in new[] { ("the same host", seat), ("a restarted host", NativeSeats.ForCheck(a, broker.Run, SeatUsageHoldFile.Open(dir, SeatHoldKey.For(a)), clock)) })
            {
                var again = await next.InvokeAsync(Turn(a.Seat.AgentId, seconds: 600), default);
                check(again.Status == TurnStatus.UsageLimited && again.DiagnosticCode == NativeSeats.HoldCode && broker.Calls == 1 &&
                    (await next.StatusAsync(default)).Availability == NativeSeatAvailability.UsageHeld, label + ": " + host + " starts nothing more");
            }
        }
        // Unknown (cleanup unverified) holds the seat across restart; never replayed.
        {
            var a = Activation(family); var dir = NewDirectory(); var store = Store(dir, a);
            using var cts = new CancellationTokenSource();
            var broker = new Broker((_, _) => { cts.Cancel(); return Task.FromResult(R(TurnStatus.Unknown, "runtime.cleanup_unverified")); });
            var seat = NativeSeats.ForCheck(a, broker.Run, store);
            var r = await seat.InvokeAsync(Turn(a.Seat.AgentId), cts.Token);
            check(r.Status == TurnStatus.Unknown && r.DiagnosticCode == "runtime.cleanup_unverified", family + ": Unknown is kept even when cancellation fired");
            check(store.Read().Pending.Count == 1, family + ": an Unknown launch stays unended in the store");
            var again = await seat.InvokeAsync(Turn(a.Seat.AgentId), default);
            check(again.Status == TurnStatus.UsageLimited && again.DiagnosticCode == NativeSeats.UnendedCode && broker.Calls == 1,
                family + ": after Unknown the seat refuses further launches (no replay)");
            check((await seat.StatusAsync(default)).Availability == NativeSeatAvailability.Unknown, family + ": status surfaces Unknown");
            var restarted = NativeSeats.ForCheck(a, broker.Run, SeatUsageHoldFile.Open(dir, SeatHoldKey.For(a)));
            var after = await restarted.InvokeAsync(Turn(a.Seat.AgentId), default);
            check(after.Status == TurnStatus.UsageLimited && broker.Calls == 1 && (await restarted.StatusAsync(default)).Code == NativeSeats.UnendedCode,
                family + ": a restarted host still refuses the seat with an unended launch");
        }
        // A thrown seat fault has unknown effect: rethrown for C15 to settle as Unknown, seat held.
        {
            var a = Activation(family); var dir = NewDirectory(); var store = Store(dir, a);
            var broker = new Broker((_, _) => throw new InvalidOperationException("seat fault"));
            var seat = NativeSeats.ForCheck(a, broker.Run, store);
            bool threw = false;
            try { await seat.InvokeAsync(Turn(a.Seat.AgentId), default); } catch (InvalidOperationException) { threw = true; }
            check(threw && store.Read().Pending.Count == 1, family + ": a thrown fault propagates and leaves the launch unended");
            var again = await seat.InvokeAsync(Turn(a.Seat.AgentId), default);
            check(again.Status == TurnStatus.UsageLimited && broker.Calls == 1, family + ": the seat is held after a thrown fault");
        }
        // Malformed seat output is refused and holds the seat.
        {
            var a = Activation(family); var dir = NewDirectory(); var store = Store(dir, a);
            var broker = new Broker((_, _) => Task.FromResult(new TurnResult(TurnStatus.Success, null, null, null, [])));
            var seat = NativeSeats.ForCheck(a, broker.Run, store);
            bool threw = false;
            try { await seat.InvokeAsync(Turn(a.Seat.AgentId), default); } catch (ContractException) { threw = true; }
            check(threw && (await seat.InvokeAsync(Turn(a.Seat.AgentId), default)).Status == TurnStatus.UsageLimited && broker.Calls == 1,
                family + ": malformed seat output is refused and holds the seat");
        }
        // UsageLimited records the durable hold, which survives restart and a Rooms restore.
        {
            var a = Activation(family); var dir = NewDirectory(); var store = Store(dir, a);
            var rooms = NewDirectory(); File.WriteAllText(Path.Combine(rooms, "rooms.db"), "checkpoint");
            var broker = new Broker((_, _) => Task.FromResult(R(TurnStatus.UsageLimited, "provider.usage_limited")));
            var seat = NativeSeats.ForCheck(a, broker.Run, store);
            var r = await seat.InvokeAsync(Turn(a.Seat.AgentId), default);
            check(r.Status == TurnStatus.UsageLimited && store.Read().Held && store.Read().Pending.Count == 0, family + ": a usage-limit stop records the hold");
            // A restore replaces the Rooms data directory only; the hold directory is outside it.
            Directory.Delete(rooms, true); Directory.CreateDirectory(rooms); File.WriteAllText(Path.Combine(rooms, "rooms.db"), "older checkpoint");
            var restarted = NativeSeats.ForCheck(a, broker.Run, SeatUsageHoldFile.Open(dir, SeatHoldKey.For(a)));
            var status = await restarted.StatusAsync(default);
            var again = await restarted.InvokeAsync(Turn(a.Seat.AgentId), default);
            check(status.Availability == NativeSeatAvailability.UsageHeld && status.Code == NativeSeats.HoldCode &&
                again.Status == TurnStatus.UsageLimited && again.DiagnosticCode == NativeSeats.HoldCode && broker.Calls == 1,
                family + ": the hold survives a host restart and a Rooms restore, and nothing launches");
            check(await restarted.HealthAsync(default) == ProviderHealth.UsageLimited, family + ": health reports UsageLimited while held");
            var reenrolled = SeatActivation.Create(a.Seat with { AgentId = Guid.NewGuid(), ProviderId = Guid.NewGuid() }, a.AcceptedRisks, a.Settings);
            var renamed = NativeSeats.ForCheck(reenrolled, broker.Run, SeatUsageHoldFile.Open(dir, SeatHoldKey.For(reenrolled)));
            check((await renamed.InvokeAsync(Turn(reenrolled.Seat.AgentId), default)).Status == TurnStatus.UsageLimited && broker.Calls == 1,
                family + ": re-enrolling the seat under new agent and provider GUIDs does not clear its hold");
            var otherAccount = SeatActivation.Create(a.Seat with { AccountSid = "S-1-5-21-1111-2222-3333-1077" }, a.AcceptedRisks, a.Settings);
            Refuses<ArgumentException>(() => NativeSeats.ForCheck(otherAccount, broker.Run, SeatUsageHoldFile.Open(dir, SeatHoldKey.For(a))),
                family + ": a seat cannot be composed over another account's hold");
            Refuses<ArgumentException>(() => NativeSeats.Activated(otherAccount, SeatUsageHoldFile.Open(dir, SeatHoldKey.For(a))),
                family + ": the public factory refuses another account's hold");
            await Task.Delay(50);
            var t = DateTimeOffset.UtcNow;
            SeatUsageHoldFile.Clear(dir, SeatHoldKey.For(a), new(SeatHoldKey.For(a), t.AddMilliseconds(-20), true, t.AddMilliseconds(-10)));
            check((await restarted.StatusAsync(default)).Availability == NativeSeatAvailability.Ready, family + ": the owner's clearance releases the hold");
        }
        // AuthRequired is surfaced and cleared by a later success.
        {
            var a = Activation(family); var dir = NewDirectory(); var store = Store(dir, a);
            var next = TurnStatus.AuthRequired;
            var broker = new Broker((_, _) => Task.FromResult(next == TurnStatus.Success ? R(next, null, "ok") : R(next)));
            var seat = NativeSeats.ForCheck(a, broker.Run, store);
            var r = await seat.InvokeAsync(Turn(a.Seat.AgentId), default);
            var status = await seat.StatusAsync(default);
            check(r.Status == TurnStatus.AuthRequired && status.Availability == NativeSeatAvailability.AuthRequired && status.Code == NativeSeats.AuthCode &&
                await seat.HealthAsync(default) == ProviderHealth.AuthRequired && !store.Read().Held && broker.Calls == 1,
                family + ": AuthRequired is surfaced without a hold or retry");
            next = TurnStatus.Success;
            var again = await seat.InvokeAsync(Turn(a.Seat.AgentId), default);
            check(again.Status == TurnStatus.AuthRequired && again.DiagnosticCode == NativeSeats.AuthCode && broker.Calls == 1 &&
                (await seat.StatusAsync(default)).Availability == NativeSeatAvailability.AuthRequired && store.Read().Pending.Count == 0,
                family + ": after AuthRequired this host never contacts the seat again, nor records a launch");
            var restarted = NativeSeats.ForCheck(a, broker.Run, SeatUsageHoldFile.Open(dir, SeatHoldKey.For(a)));
            var signedIn = await restarted.InvokeAsync(Turn(a.Seat.AgentId), default);
            check(signedIn.Status == TurnStatus.Success && broker.Calls == 2 && (await restarted.StatusAsync(default)).Availability == NativeSeatAvailability.Ready,
                family + ": after the owner signs in and the host restarts, the seat is Ready again");
        }
        // Concurrent turns on one seat: every admission is recorded; nothing leaks.
        {
            var a = Activation(family); var dir = NewDirectory(); var store = Store(dir, a);
            var broker = new Broker(async (_, _) => { await Task.Delay(20); return R(TurnStatus.Success, null, "ok"); });
            var seat = NativeSeats.ForCheck(a, broker.Run, store);
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => seat.InvokeAsync(Turn(a.Seat.AgentId), default)));
            check(results.All(x => x.Status == TurnStatus.Success) && broker.Calls == 8 && store.Read().Pending.Count == 0,
                family + ": concurrent turns are each admitted and ended once");
        }
    }

    static async Task HoldFile(Action<bool, string> check)
    {
        var key = SeatHoldKey.Create(NativeSeatProvider.Claude, SeatSid); var dir = NewDirectory();
        Refuses<ArgumentException>(() => SeatHoldKey.Create(NativeSeatProvider.Claude, "S-1-5-18"), "hold key: a non-local account is refused");
        Refuses<ArgumentException>(() => SeatHoldKey.Create((NativeSeatProvider)9, SeatSid), "hold key: an undefined provider is refused");
        check(SeatHoldKey.Create(NativeSeatProvider.Claude, SeatSid.ToLowerInvariant()) == key, "hold key: the account SID is normalised");
        Refuses<ArgumentException>(() => SeatUsageHoldFile.Open("relative", key), "hold: a relative directory is refused");
        Refuses<ArgumentException>(() => SeatUsageHoldFile.Open(dir + "/../" + Path.GetFileName(dir), key), "hold: a non-canonical directory is refused");
        Refuses<DirectoryNotFoundException>(() => SeatUsageHoldFile.Open(dir + "-missing", key), "hold: a missing directory is refused");
        Refuses<ArgumentNullException>(() => SeatUsageHoldFile.Open(dir, null!), "hold: a key is required");
        var store = SeatUsageHoldFile.Open(dir, key);
        Refuses<FileNotFoundException>(() => store.Read(), "hold: a missing record is never read as clear");
        Refuses<FileNotFoundException>(() => store.TryBegin(Guid.NewGuid(), Guid.NewGuid()), "hold: a missing record admits nothing");
        SeatUsageHoldFile.Initialize(dir, key);
        Refuses<IOException>(() => SeatUsageHoldFile.Initialize(dir, key), "hold: initialisation never overwrites a record");
        Guid owner = Guid.NewGuid(), other = Guid.NewGuid(), l1 = Guid.NewGuid();
        Refuses<ArgumentException>(() => store.TryBegin(Guid.Empty, l1), "hold: an empty owner is refused");
        Refuses<ArgumentException>(() => store.TryBegin(owner, Guid.Empty), "hold: an empty launch is refused");
        check(store.TryBegin(owner, l1) == SeatUsageAdmission.Admitted, "hold: a clear record admits");
        check(store.TryBegin(other, Guid.NewGuid()) == SeatUsageAdmission.ForeignLaunch, "hold: another owner's unended launch refuses admission");
        Refuses<InvalidDataException>(() => store.TryBegin(owner, l1), "hold: a duplicate launch is refused");
        var now = DateTimeOffset.UtcNow;
        // Concurrent begin/clear: an attested reset older than an unended launch is stale.
        Refuses<ArgumentException>(() => SeatUsageHoldFile.Clear(dir, key, new(key, now.AddMinutes(-10), true, now.AddSeconds(-1))),
            "hold clear: a reset seen before an unended launch began is stale");
        check(store.Read().Pending.Count == 1, "hold clear: the unended launch remains after a stale clearance");
        store.End(l1, true);
        check(store.TryBegin(owner, Guid.NewGuid()) == SeatUsageAdmission.Held && store.Read().Held, "hold: a usage-limit end holds the seat");
        store.End(Guid.NewGuid(), false);
        check(store.Read().Held, "hold: a later ordinary end never clears the hold");
        string path = Path.Combine(dir, "claude-" + SeatSid + ".hold.json");
        // The key's public constructor bypasses Create: Open validates and normalises it again.
        check(SeatUsageHoldFile.Open(dir, new SeatHoldKey(NativeSeatProvider.Claude, SeatSid.ToLowerInvariant())).Read().Held,
            "hold: a key built with a lower-case SID opens the same record, not a second, clear one");
        Refuses<ArgumentException>(() => SeatUsageHoldFile.Open(dir, new SeatHoldKey(NativeSeatProvider.Claude, "..\\..\\x")),
            "hold: a key built with a path-like account is refused");
        Refuses<IOException>(() => SeatUsageHoldFile.Initialize(dir, new SeatHoldKey(NativeSeatProvider.Claude, SeatSid.ToLowerInvariant())),
            "hold: a lower-case key cannot initialise a second record for the same account");
        check(File.Exists(path) && !File.Exists(path + ".tmp"), "hold: one record per provider and account, and a refused initialisation leaves no trace");
        // An interrupted first write leaves only the temporary file. Nothing takes it for a record or writes over it.
        string interrupted = NewDirectory(), unfinished = Path.Combine(interrupted, "claude-" + SeatSid + ".hold.json");
        File.WriteAllText(unfinished + ".tmp", "{");
        Refuses<IOException>(() => SeatUsageHoldFile.Initialize(interrupted, key), "hold: initialisation refuses the trace of an interrupted write");
        check(!File.Exists(unfinished) && File.ReadAllText(unfinished + ".tmp") == "{", "hold: a refused initialisation creates no record and keeps the trace");
        // The record of another host account is copied with its hold; one that cannot be read is not.
        string newHost = NewDirectory(), copied = Path.Combine(newHost, "claude-" + SeatSid + ".hold.json");
        SeatUsageHoldFile.Copy(dir, newHost, key);
        check(File.ReadAllBytes(copied).SequenceEqual(File.ReadAllBytes(path)) && SeatUsageHoldFile.Open(newHost, key).Read().Held, "hold: a copied record keeps its hold");
        Refuses<IOException>(() => SeatUsageHoldFile.Copy(dir, newHost, key), "hold: a copy never overwrites a record");
        File.WriteAllText(copied, "");
        Refuses<InvalidDataException>(() => SeatUsageHoldFile.Copy(newHost, interrupted, key), "hold: a record that cannot be read is not copied");
        check(!File.Exists(unfinished), "hold: a refused copy creates no record");

        // Owner clearance rules: each case changes one field of an otherwise valid clearance.
        await Task.Delay(1500);
        var t = DateTimeOffset.UtcNow;
        DateTimeOffset reset = t.AddMilliseconds(-800), at = t.AddMilliseconds(-400);
        var otherKey = SeatHoldKey.Create(NativeSeatProvider.Codex, SeatSid);
        foreach (var (name, c) in new (string, SeatHoldClearance)[] {
            ("another seat key", new(otherKey, reset, true, at)),
            ("launches not reviewed", new(key, reset, false, at)),
            ("reset after clearing", new(key, at.AddMilliseconds(100), true, at)),
            ("clearance in the future", new(key, reset, true, t.AddMinutes(5))),
            ("stale reset before the hold", new(key, now.AddMinutes(-5), true, at)),
            ("no reset seen", new(key, default, true, at)),
            ("non-UTC reset", new(key, reset.ToOffset(TimeSpan.FromHours(5)), true, at)),
            ("non-UTC clearance", new(key, reset, true, at.ToOffset(TimeSpan.FromHours(-1)))) })
        {
            Refuses<ArgumentException>(() => SeatUsageHoldFile.Clear(dir, key, c), "hold clear: refused with " + name);
            check(store.Read().Held, "hold clear: still held after refused " + name);
        }
        Refuses<ArgumentNullException>(() => SeatUsageHoldFile.Clear(dir, key, null!), "hold clear: refused without a clearance");
        SeatUsageHoldFile.Clear(dir, key, new(key, reset, true, at));
        check(!store.Read().Held && store.Read().Pending.Count == 0, "hold clear: the owner's clearance clears the hold and unended launches");
        var cleared = t;
        var missing = SeatHoldKey.Create(NativeSeatProvider.Codex, "S-1-5-21-1111-2222-3333-1099");
        Refuses<FileNotFoundException>(() => SeatUsageHoldFile.Clear(dir, missing, new(missing, cleared.AddMilliseconds(-500), true, cleared.AddMilliseconds(-100))),
            "hold clear: a missing record is not recreated by clearing");

        // Concurrent begins and a clear never lose an admission or admit a foreign owner.
        {
            var cdir = NewDirectory(); SeatUsageHoldFile.Initialize(cdir, key);
            var s1 = SeatUsageHoldFile.Open(cdir, key); var s2 = SeatUsageHoldFile.Open(cdir, key);
            Guid o1 = Guid.NewGuid(), o2 = Guid.NewGuid();
            var outcomes = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => (i % 2 == 0 ? s1 : s2).TryBegin(i % 2 == 0 ? o1 : o2, Guid.NewGuid()))));
            var state = s1.Read();
            check(state.Pending.Select(p => p.Owner).Distinct().Count() == 1 &&
                outcomes.Count(o => o == SeatUsageAdmission.Admitted) == state.Pending.Count,
                "hold: concurrent begins from two owners admit only one owner, and every admission is recorded");
        }

        // Unreadable, inaccessible and substituted witnesses: every one is held.
        var bytes = File.ReadAllBytes(path);
        string text = System.Text.Encoding.UTF8.GetString(bytes);
        static byte[] U(string v) => System.Text.Encoding.UTF8.GetBytes(v);
        string pending(string launch, string ownerId, string begun = "2026-12-12T10:00:00+00:00") =>
            "\"Pending\":[{\"Launch\":\"" + launch + "\",\"Owner\":\"" + ownerId + "\",\"BegunUtc\":\"" + begun + "\"}]";
        foreach (var (name, content) in new (string, byte[])[] {
            ("empty", []),
            ("garbage", "not json"u8.ToArray()),
            ("unknown member", U(text.Replace("{\"Version\"", "{\"Extra\":1,\"Version\""))),
            ("duplicate member", U(text.Replace("{\"Version\":1", "{\"Version\":1,\"Version\":1"))),
            ("substituted account", U(text.Replace(SeatSid, "S-1-5-21-1111-2222-3333-1077"))),
            ("substituted provider", U(text.Replace("\"Claude\"", "\"Codex\""))),
            ("numeric provider", U(text.Replace("\"Claude\"", "0"))),
            ("wrong version", U(text.Replace("\"Version\":1", "\"Version\":2"))),
            ("missing held", U(text.Replace("\"Held\":false,", ""))),
            ("held without a time", U(text.Replace("\"Held\":false", "\"Held\":true"))),
            ("hold time without a hold", U(text.Replace("\"HeldUtc\":null", "\"HeldUtc\":\"2026-12-12T10:00:00+00:00\""))),
            ("non-UTC hold time", U(text.Replace("\"Held\":false", "\"Held\":true").Replace("\"HeldUtc\":null", "\"HeldUtc\":\"2026-12-12T10:00:00+05:00\""))),
            ("null pending", U(text.Replace("\"Pending\":[]", "\"Pending\":null"))),
            ("null pending entry", U(text.Replace("\"Pending\":[]", "\"Pending\":[null]"))),
            ("empty launch", U(text.Replace("\"Pending\":[]", pending(Guid.Empty.ToString(), owner.ToString())))),
            ("empty owner", U(text.Replace("\"Pending\":[]", pending(l1.ToString(), Guid.Empty.ToString())))),
            ("non-UTC launch time", U(text.Replace("\"Pending\":[]", pending(l1.ToString(), owner.ToString(), "2026-12-12T10:00:00+01:00")))),
            ("repeated launch", U(text.Replace("\"Pending\":[]", pending(l1.ToString(), owner.ToString()).Replace("}]", "},{\"Launch\":\"" + l1 + "\",\"Owner\":\"" + owner + "\",\"BegunUtc\":\"2026-12-12T10:00:00+00:00\"}]")))),
            ("oversized", U(text + new string(' ', SeatUsageHoldFile.MaxBytes))) })
        {
            File.WriteAllBytes(path, content);
            bool refused = false;
            try { store.Read(); } catch (Exception e) when (e is InvalidDataException or FileNotFoundException) { refused = true; }
            check(refused, "hold: a " + name + " record is refused");
            var broker = new Broker((_, _) => Task.FromResult(R(TurnStatus.Success, null, "ok")));
            var probe = new GatedSeatProbe(store, broker);
            var r = await probe.Seat.InvokeAsync(Turn(probe.AgentId), default);
            check(r.Status == TurnStatus.UsageLimited && r.DiagnosticCode == NativeSeats.HoldUnreadableCode && broker.Calls == 0,
                "hold: a " + name + " record launches nothing");
        }
        File.WriteAllBytes(path, bytes);
        check(!store.Read().Held, "hold: the original record reads again");
        // Inaccessible: the lock or the record cannot be opened as a file.
        foreach (var (name, target) in new[] { ("lock", path + ".lock"), ("record", path) })
        {
            var saved = File.Exists(target) ? File.ReadAllBytes(target) : null;
            File.Delete(target); Directory.CreateDirectory(target);
            var broker = new Broker((_, _) => Task.FromResult(R(TurnStatus.Success, null, "ok")));
            var probe = new GatedSeatProbe(store, broker);
            var st = await probe.Seat.StatusAsync(default);
            var r = await probe.Seat.InvokeAsync(Turn(probe.AgentId), default);
            check(st.Availability == NativeSeatAvailability.UsageHeld && st.Code == NativeSeats.HoldUnreadableCode &&
                r.Status == TurnStatus.UsageLimited && broker.Calls == 0, "hold: an inaccessible " + name + " file is held and launches nothing");
            Directory.Delete(target);
            if (saved != null) File.WriteAllBytes(target, saved);
        }
        File.Delete(path);
        var deleted = new GatedSeatProbe(store, new Broker((_, _) => Task.FromResult(R(TurnStatus.Success, null, "ok"))));
        var gone = await deleted.Seat.StatusAsync(default);
        check(gone.Availability == NativeSeatAvailability.UsageHeld && gone.Code == NativeSeats.HoldUnreadableCode, "hold: a deleted record is surfaced as held");
    }

    // Codex review 6314173449: a reset seen between two usage-limit stops must not clear the later one. The record keeps the
    // latest stop across concurrent launches; an ordinary end and a clock running backwards never move it.
    static void LatestStop(Action<bool, string> check)
    {
        var key = SeatHoldKey.Create(NativeSeatProvider.Codex, SeatSid); var dir = NewDirectory();
        SeatUsageHoldFile.Initialize(dir, key);
        static DateTimeOffset At(int h, int m) => new(2026, 12, 12, h, m, 0, TimeSpan.Zero);
        var clock = new StepClock(At(10, 0));
        var store = SeatUsageHoldFile.Open(dir, key, clock);
        Guid owner = Guid.NewGuid(), a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid();
        check(new[] { a, b, c, d }.All(l => store.TryBegin(owner, l) == SeatUsageAdmission.Admitted), "latest stop: one owner's four concurrent launches are admitted");
        clock.Now = At(10, 1); store.End(a, true);
        clock.Now = At(10, 3); store.End(b, true);
        clock.Now = At(10, 5); store.End(c, false);
        clock.Now = At(9, 0); store.End(d, true);
        clock.Now = At(10, 10);
        foreach (var (name, reset) in new[] { ("before the latest stop", At(10, 2)), ("exactly at the latest stop", At(10, 3)) })
        {
            bool refused = false;
            try { SeatUsageHoldFile.Clear(dir, key, new(key, reset, true, At(10, 6)), clock); } catch (ArgumentException) { refused = true; }
            var reopened = SeatUsageHoldFile.Open(dir, key, clock);
            check(refused && reopened.Read().Held && reopened.TryBegin(Guid.NewGuid(), Guid.NewGuid()) == SeatUsageAdmission.Held,
                "latest stop: a reset " + name + " is refused and the hold persists after reopening");
        }
        SeatUsageHoldFile.Clear(dir, key, new(key, At(10, 4), true, At(10, 6)), clock);
        var after = SeatUsageHoldFile.Open(dir, key, clock);
        check(!after.Read().Held && after.TryBegin(owner, Guid.NewGuid()) == SeatUsageAdmission.Admitted,
            "latest stop: a reset after the latest stop clears it; the ordinary end and the backwards clock did not move the stop");
    }

    // Codex review 7816473856 (#176): the release route reads the record, then clears it. A launch that begins in between, even
    // under a clock that ran backwards so that it seems to predate the attested reset, must survive with the hold.
    static void RouteClearance(Action<bool, string> check)
    {
        var key = SeatHoldKey.Create(NativeSeatProvider.Codex, SeatSid); var dir = NewDirectory();
        SeatUsageHoldFile.Initialize(dir, key);
        static DateTimeOffset At(int h, int m) => new(2026, 12, 12, h, m, 0, TimeSpan.Zero);
        var clock = new StepClock(At(10, 0));
        var store = SeatUsageHoldFile.Open(dir, key, clock);
        Guid owner = Guid.NewGuid(), first = Guid.NewGuid(), late = Guid.NewGuid();
        store.TryBegin(owner, first);
        clock.Now = At(10, 1); store.End(first, true);
        clock.Now = At(10, 10);
        SeatHoldClearance Route(DateTimeOffset reset) => new(key, reset, UnendedLaunchesReviewed: false, clock.Now);
        bool Refused(SeatHoldClearance clearance, bool route = true)
        {
            try
            {
                if (route) SeatUsageHoldFile.ClearWithoutUnendedLaunches(dir, key, clearance, clock);
                else SeatUsageHoldFile.Clear(dir, key, clearance, clock);
            }
            catch (ArgumentException) { return true; }
            return false;
        }
        check(Refused(Route(At(10, 1))) && store.Read().Held, "route clearance: a reset at the hold is stale and the hold persists");
        check(Refused(new(key, At(10, 5), true, clock.Now)) && store.Read().Held,
            "route clearance: a clearance that claims a launch review is refused and the hold persists");
        check(Refused(new(key, At(10, 5), false, clock.Now), route: false) && store.Read().Held,
            "route clearance: Clear still refuses a clearance without a review");
        check(!Refused(Route(At(10, 5))) && store.Read() is { Held: false, Pending.Count: 0 },
            "route clearance: a held record with nothing pending is cleared");
        check(!Refused(Route(At(10, 5))) && store.Read() is { Held: false, Pending.Count: 0 },
            "route clearance: a clear record with nothing pending is cleared again, so a retry after a partial write completes");

        // A launch begun after the host read the record, under a clock rolled back before the attested reset.
        clock.Now = At(10, 3);
        check(store.TryBegin(Guid.NewGuid(), late) == SeatUsageAdmission.Admitted, "route clearance: another host begins a launch");
        clock.Now = At(10, 12);
        check(Refused(Route(At(10, 5))) && store.Read().Pending.Select(p => p.Launch).SequenceEqual([late]),
            "route clearance: an unended launch that seems to predate the reset is never erased");
        check(!Refused(new(key, At(10, 5), true, clock.Now), route: false) && store.Read().Pending.Count == 0,
            "route clearance: the same launch is cleared only by the reviewed Clear");
        clock.Now = At(10, 13);
        store.TryBegin(Guid.NewGuid(), Guid.NewGuid());
        clock.Now = At(10, 14);
        check(Refused(Route(At(10, 6))) && store.Read().Pending.Count == 1 && !store.Read().Held,
            "route clearance: a launch that began after the reset is refused too, and the record stays as it was");
    }

    // The gated seat over an activation whose agent is the given one.
    sealed class GatedSeatProbe
    {
        public INativeSeat Seat { get; }
        public Guid AgentId { get; }
        public GatedSeatProbe(ISeatUsageHold store, Broker broker)
        {
            var a = Activation(NativeFamily.Claude);
            AgentId = a.Seat.AgentId;
            Seat = NativeSeats.ForCheck(a, broker.Run, store);
        }
    }

    sealed class FaultyStore(bool readThrows, bool beginThrows, bool endThrows, SeatUsageHoldState? state = null) : ISeatUsageHold
    {
        public int Begins, Ends;
        public Action? OnBegin;
        public SeatUsageAdmission Admission = SeatUsageAdmission.Admitted;
        public SeatUsageHoldState Read() => readThrows ? throw new IOException("read") : state!;
        public SeatUsageAdmission TryBegin(Guid owner, Guid launch) { Begins++; OnBegin?.Invoke(); return beginThrows ? throw new IOException("begin") : Admission; }
        public void End(Guid launch, bool usageLimited) { Ends++; if (endThrows) throw new IOException("end"); }
    }

    internal sealed class StepClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    static async Task StoreFaults(Action<bool, string> check)
    {
        var a = Activation(NativeFamily.Claude); var clear = new SeatUsageHoldState(false, []);
        {
            var broker = new Broker((_, _) => Task.FromResult(R(TurnStatus.Success, null, "ok")));
            var store = new FaultyStore(true, false, false);
            var r = await NativeSeats.ForCheck(a, broker.Run, store).InvokeAsync(Turn(a.Seat.AgentId), default);
            check(r.Status == TurnStatus.UsageLimited && r.DiagnosticCode == NativeSeats.HoldUnreadableCode && broker.Calls == 0 && store.Begins == 0,
                "store: an unreadable hold admits nothing");
        }
        {
            var broker = new Broker((_, _) => Task.FromResult(R(TurnStatus.Success, null, "ok")));
            var r = await NativeSeats.ForCheck(a, broker.Run, new FaultyStore(false, false, false, null)).InvokeAsync(Turn(a.Seat.AgentId), default);
            check(r.Status == TurnStatus.UsageLimited && broker.Calls == 0, "store: a null hold state admits nothing");
        }
        {
            var broker = new Broker((_, _) => Task.FromResult(R(TurnStatus.Success, null, "ok")));
            var store = new FaultyStore(false, true, false, clear);
            var seat = NativeSeats.ForCheck(a, broker.Run, store);
            var r = await seat.InvokeAsync(Turn(a.Seat.AgentId), default);
            var again = await seat.InvokeAsync(Turn(a.Seat.AgentId), default);
            check(r.Status == TurnStatus.UsageLimited && broker.Calls == 0 && again.DiagnosticCode == NativeSeats.UnendedCode && store.Begins == 1,
                "store: an unacknowledged admission launches nothing and latches the seat");
        }
        {
            var broker = new Broker((_, _) => Task.FromResult(R(TurnStatus.Success, null, "ok")));
            var store = new FaultyStore(false, false, true, clear);
            var seat = NativeSeats.ForCheck(a, broker.Run, store);
            var r = await seat.InvokeAsync(Turn(a.Seat.AgentId), default);
            var again = await seat.InvokeAsync(Turn(a.Seat.AgentId), default);
            check(r.Status == TurnStatus.Success && again.Status == TurnStatus.UsageLimited && broker.Calls == 1 && store.Ends == 1,
                "store: a failed end record latches the seat");
        }
        foreach (var (name, state) in new (string, SeatUsageHoldState)[] {
            ("held", new(true, [])), ("foreign launch", new(false, [new(Guid.NewGuid(), Guid.NewGuid())])) })
        {
            var broker = new Broker((_, _) => Task.FromResult(R(TurnStatus.Success, null, "ok")));
            var store = new FaultyStore(false, false, false, state);
            var r = await NativeSeats.ForCheck(a, broker.Run, store).InvokeAsync(Turn(a.Seat.AgentId), default);
            check(r.Status == TurnStatus.UsageLimited && broker.Calls == 0 && store.Begins == 0, "store: a " + name + " record admits nothing");
        }
        // A hold or another owner's launch committed between the read and the admission still stops the turn.
        foreach (var (admission, code) in new[] { (SeatUsageAdmission.Held, NativeSeats.HoldCode), (SeatUsageAdmission.ForeignLaunch, NativeSeats.UnendedCode) })
        {
            var broker = new Broker((_, _) => Task.FromResult(R(TurnStatus.Success, null, "ok")));
            var store = new FaultyStore(false, false, false, clear) { Admission = admission };
            var r = await NativeSeats.ForCheck(a, broker.Run, store).InvokeAsync(Turn(a.Seat.AgentId), default);
            check(r.Status == TurnStatus.UsageLimited && r.DiagnosticCode == code && broker.Calls == 0 && store.Ends == 0,
                "store: an admission refused as " + admission + " after a clear read launches nothing");
        }
        // The admission write takes time: cancellation and the deadline are checked again before launch.
        {
            var clock = new StepClock(DateTimeOffset.UtcNow);
            var turn = Turn(a.Seat.AgentId, seconds: 60);
            var broker = new Broker((_, _) => Task.FromResult(R(TurnStatus.Success, null, "ok")));
            var store = new FaultyStore(false, false, false, clear) { OnBegin = () => clock.Now = turn.DeadlineUtc.AddSeconds(1) };
            var r = await NativeSeats.ForCheck(a, broker.Run, store, clock).InvokeAsync(turn, default);
            check(r.Status == TurnStatus.TimedOut && broker.Calls == 0 && store.Ends == 1, "seam: a deadline passed during admission launches nothing and ends the launch");
        }
        {
            using var cts = new CancellationTokenSource();
            var broker = new Broker((_, _) => Task.FromResult(R(TurnStatus.Success, null, "ok")));
            var store = new FaultyStore(false, false, false, clear) { OnBegin = cts.Cancel };
            var r = await NativeSeats.ForCheck(a, broker.Run, store).InvokeAsync(Turn(a.Seat.AgentId), cts.Token);
            check(r.Status == TurnStatus.Cancelled && broker.Calls == 0 && store.Ends == 1, "seam: a cancellation during admission launches nothing and ends the launch");
        }
        Refuses<ArgumentNullException>(() => NativeSeats.Activated(a, null!), "seam: an activated seat needs a hold store");
        Refuses<ArgumentNullException>(() => NativeSeats.Activated(null!, new FaultyStore(false, false, false, clear)), "seam: an activated seat needs an activation");
        // Off Windows the real seat request is refused, so the public seat never launches here.
        var dir = NewDirectory(); var real = NativeSeats.Activated(a, Store(dir, a));
        if (!OperatingSystem.IsWindows())
        {
            var r = await real.InvokeAsync(Turn(a.Seat.AgentId), default);
            check(r.Status == TurnStatus.Denied && r.DiagnosticCode == "runtime.containment_unverified", "seam: off Windows the activated seat is refused");
        }
    }

    static AntigravityRoutineEnrollment Grant(AntigravityEnrollment items) =>
        (AntigravityRoutineEnrollment)typeof(AntigravityRoutineEnrollment).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, [typeof(AntigravityEnrollment)])!
            .Invoke([items]);

    static async Task Antigravity(Action<bool, string> check)
    {
        var agent = Guid.NewGuid();
        var registration = new AgentRegistration(agent, Guid.NewGuid(), AntigravityInvocation.Model, [Capability.StructuredResponse],
            AntigravityAdapter.NativeProfile, true, Entitlement.Permitted);
        var dir = NewDirectory(); var store = Store(dir, SeatHoldKey.Create(NativeSeatProvider.Antigravity, SeatSid));
        Refuses<ArgumentException>(() => NativeSeats.Antigravity(registration, Grant(new(true, true, true, "1", true)), r => null,
            Store(dir, SeatHoldKey.Create(NativeSeatProvider.Claude, SeatSid))), "antigravity: another provider's hold is refused");
        AntigravityRoomPolicy? Policy(Guid room) => new(room, true, true);
        Refuses<ArgumentException>(() => NativeSeats.Antigravity(registration, Grant(new(true, true, true, "1", true)), Policy,
            new FaultyStore(false, false, false, new(false, []))), "antigravity: only the durable hold record is accepted");
        check(NativeSeats.Antigravity(registration, Grant(new(true, true, true, "1", true)), Policy, store).HoldKey ==
            SeatHoldKey.Create(NativeSeatProvider.Antigravity, SeatSid), "antigravity: the seat's account key comes from its hold record");
        foreach (var (name, items, code) in new (string, AntigravityEnrollment, string)[] {
            ("complete grant without a reviewed pin", new(true, true, true, "1.0.0", true), "antigravity.client-not-verified"),
            ("no permission", new(false, true, true, "1.0.0", true), "antigravity.permission-not-established"),
            ("paid route not excluded", new(true, true, false, "1.0.0", true), "antigravity.paid-route-not-excluded") })
        {
            var seat = NativeSeats.Antigravity(registration, Grant(items), Policy, store);
            var status = await seat.StatusAsync(default);
            var discovered = await seat.DiscoverAsync(default);
            var r = await seat.InvokeAsync(Turn(agent), default);
            check(seat.Provider == NativeSeatProvider.Antigravity && status.Availability == NativeSeatAvailability.Denied && status.Code == code &&
                !discovered.Enabled && r.Status == TurnStatus.Denied && r.DiagnosticCode == code && await seat.HealthAsync(default) == ProviderHealth.Denied,
                "antigravity: " + name + " is denied with " + code);
            var wrong = await seat.InvokeAsync(Turn(Guid.NewGuid()), default);
            check(wrong.Status == TurnStatus.Denied && wrong.DiagnosticCode == NativeSeats.WrongAgentCode, "antigravity: " + name + ": another agent is denied");
        }
        check(store.Read().Pending.Count == 0 && !store.Read().Held, "antigravity: nothing was admitted or launched");
        Refuses<ArgumentNullException>(() => NativeSeats.Antigravity(registration, Grant(new(true, true, true, "1", true)), Policy, null!),
            "antigravity: a hold store is required");
        Refuses<ArgumentNullException>(() => NativeSeats.Antigravity(registration, null!, Policy, store), "antigravity: a grant is required");
    }

    static GrokEnrollment GrokGrant(bool permission = true, bool subscription = true, bool noPaidRoute = true, bool containment = true) =>
        (GrokEnrollment)typeof(GrokEnrollment).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single()
            .Invoke([permission, subscription, noPaidRoute, "1.0.0", containment]);

    static async Task Grok(Action<bool, string> check)
    {
        var agent = Guid.NewGuid();
        var registration = new AgentRegistration(agent, Guid.NewGuid(), "fixture-model", [Capability.StructuredResponse], GrokAdapter.NativeProfile, true, Entitlement.Permitted);
        var dir = NewDirectory(); var store = Store(dir, SeatHoldKey.Create(NativeSeatProvider.Grok, SeatSid));
        GrokRoomPolicy? Policy(Guid room) => new(room, true, true);
        Refuses<ArgumentException>(() => NativeSeats.Grok(registration, GrokGrant(), Policy, Store(dir, SeatHoldKey.Create(NativeSeatProvider.Antigravity, SeatSid))),
            "grok: another provider's hold is refused");
        Refuses<ArgumentException>(() => NativeSeats.Grok(registration, GrokGrant(), Policy, new FaultyStore(false, false, false, new(false, []))),
            "grok: only the durable hold record is accepted");
        Refuses<ArgumentNullException>(() => NativeSeats.Grok(registration, GrokGrant(), Policy, null!), "grok: a hold store is required");
        Refuses<ArgumentNullException>(() => NativeSeats.Grok(registration, null!, Policy, store), "grok: a grant is required");
        Refuses<ArgumentNullException>(() => NativeSeats.Grok(registration, GrokGrant(), null!, store), "grok: a room policy is required");
        check(NativeSeats.Grok(registration, GrokGrant(), Policy, store).HoldKey.Id == "grok-" + SeatSid, "grok: the seat's account key comes from its hold record");
        foreach (var (name, grant, code) in new[] {
            ("complete grant without a reviewed pin", GrokGrant(), "grok.client-not-verified"),
            ("no permission", GrokGrant(permission: false), "grok.permission-not-established"),
            ("no subscription sign-in", GrokGrant(subscription: false), "grok.subscription-login-not-verified"),
            ("paid route not excluded", GrokGrant(noPaidRoute: false), "grok.paid-route-not-excluded") })
        {
            var seat = NativeSeats.Grok(registration, grant, Policy, store);
            var status = await seat.StatusAsync(default);
            var r = await seat.InvokeAsync(Turn(agent), default);
            check(seat.Provider == NativeSeatProvider.Grok && status.Availability == NativeSeatAvailability.Denied && status.Code == code &&
                !(await seat.DiscoverAsync(default)).Enabled && r.Status == TurnStatus.Denied && r.DiagnosticCode == code && await seat.HealthAsync(default) == ProviderHealth.Denied,
                "grok: " + name + " is denied with " + code);
            var wrong = await seat.InvokeAsync(Turn(Guid.NewGuid()), default);
            check(wrong.Status == TurnStatus.Denied && wrong.DiagnosticCode == NativeSeats.WrongAgentCode, "grok: " + name + ": another agent is denied");
        }
        check(store.Read().Pending.Count == 0 && !store.Read().Held, "grok: nothing was admitted or launched");
    }

    sealed class GrokFixtureLauncher(Func<TurnResult> result) : ITurnLauncher
    {
        internal int Calls;
        public Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation) { Calls++; return Task.FromResult(result()); }
    }

    // The adapter's fixture route over the durable record that the native seat will use.
    static async Task GrokHold(Action<bool, string> check)
    {
        var agent = Guid.NewGuid();
        var registration = new AgentRegistration(agent, Guid.NewGuid(), "fixture-model", [Capability.StructuredResponse], GrokAdapter.FixtureProfile, true, Entitlement.Permitted);
        var key = SeatHoldKey.Create(NativeSeatProvider.Grok, SeatSid); var dir = NewDirectory();
        Store(dir, key);
        SeatUsageHoldFile? during = null;
        var status = TurnStatus.UsageLimited;
        var launcher = new GrokFixtureLauncher(() => { during = SeatUsageHoldFile.Open(dir, key); check(during.Read().Pending.Count == 1, "grok hold: the launch is recorded before it starts"); return new(status, null, null, "grok.usage-limit", []); });
        GrokAdapter Adapter() => new(registration, room => new(room, true, true), launcher, null, new NativeSeats.GrokHoldView(SeatUsageHoldFile.Open(dir, key)));
        var adapter = Adapter();
        check((await adapter.InvokeAsync(Turn(agent), default)).Status == TurnStatus.UsageLimited && launcher.Calls == 1 &&
            SeatUsageHoldFile.Open(dir, key).Read() is { Held: true, Pending.Count: 0 }, "grok hold: a usage limit is recorded durably");
        foreach (var (name, next) in new[] { ("the same adapter", adapter), ("a restarted host", Adapter()) })
        {
            var held = await next.InvokeAsync(Turn(agent), default);
            check(held.Status == TurnStatus.UsageLimited && held.DiagnosticCode == "grok.usage-hold" && launcher.Calls == 1 &&
                await next.HealthAsync(default) == ProviderHealth.UsageLimited, "grok hold: " + name + " launches nothing while the seat is held");
        }

        var other = SeatHoldKey.Create(NativeSeatProvider.Grok, "S-1-5-21-1111-2222-3333-1077");
        Store(dir, other);
        var view = new NativeSeats.GrokHoldView(SeatUsageHoldFile.Open(dir, other));
        Guid owner = Guid.NewGuid(), launch = Guid.NewGuid();
        check(view.TryBegin(owner, launch) == GrokUsageAdmission.Admitted && view.Read() is { Held: false } state && state.Pending.Single() == new GrokPendingLaunch(launch, owner),
            "grok hold: an admitted launch is read back with its owner");
        check(view.TryBegin(Guid.NewGuid(), Guid.NewGuid()) == GrokUsageAdmission.ForeignLaunch, "grok hold: another owner's unended launch refuses admission");
        view.End(launch, true);
        check(view.TryBegin(owner, Guid.NewGuid()) == GrokUsageAdmission.Held, "grok hold: a held seat refuses admission");
        File.WriteAllText(Path.Combine(dir, other.Id + ".hold.json"), "{}");
        Refuses<InvalidDataException>(() => view.Read(), "grok hold: a damaged record is not read as clear");
    }

    static void Environment(Action<bool, string> check)
    {
        foreach (var family in new[] { NativeFamily.Claude, NativeFamily.Codex })
        {
            var env = SeatEnvironment.Build(family, @"C:\Windows", @"C:\Users\seat", @"C:\Users\seat\AppData\Roaming", @"C:\Users\seat\AppData\Local", @"C:\scratch");
            string[] expected = ["SystemRoot", "WINDIR", "USERPROFILE", "HOME", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP",
                .. family == NativeFamily.Claude ? new[] { "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL" } : []];
            check(env.Keys.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)) &&
                !env.Keys.Any(k => k.Contains("KEY", StringComparison.OrdinalIgnoreCase) || k.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)),
                family + ": the seat environment is built from fixed names only; no host variable or credential is inherited");
        }
    }

    static void Refuses<T>(Action action, string name) where T : Exception
    {
        try { action(); }
        catch (T) { Program.Require(true, name); return; }
        throw new InvalidDataException("Accepted: " + name);
    }
}
