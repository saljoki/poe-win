using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;
using PoeWin;

internal static partial class DesktopRoundtableChecks
{
    // Real attended admission, account hold and coordinator. Only the platform,
    // catalogue and two process calls are stand-ins. No real client can run.
    sealed class OfflineClient(string sid) : IAttendedPlatform, IAttendedRunner, ISeatProcessProbe
    {
        public bool Contained => true;
        public AttendedToken Token() => new(sid, false, false);
        public ManagedPolicyFinding? Policy(NativeFamily family, string operatorSid) => null;
        public string? Digest(string path) => FirstHash;
        internal int Probes, Turns;
        internal Action? DuringProbe;
        internal bool BadLogin, SignedOut;
        // How the next turns end. Without it they succeed.
        internal Func<CancellationToken, Task<TurnStatus>>? Turn;
        // The stand-in for Windows' process list, and where a launch writes its client, as AttendedSeats.Create gives it to the real runner.
        internal readonly List<SeatProcess> Running = [new(4, 0, "System", null)];
        internal Action<uint>? Started;
        // Numbers that this process cannot have: Linux stays below them, and those of Windows are multiples of 4.
        internal SeatProcess Last = new(4_194_301, 4, "codex.exe", null);

        public IReadOnlyList<SeatProcess> List() => [.. Running];

        SeatProcess Start()
        {
            Last = Last with { Pid = Last.Pid + 4 };
            Running.Add(Last);
            Started?.Invoke(Last.Pid);
            return Last;
        }

        public Task<AttendedProbeOutput> ProbeAsync(AttendedLaunch launch, CancellationToken cancellation)
        {
            Probes++;
            Running.Remove(Start());
            DuringProbe?.Invoke();
            if (SignedOut) return Task.FromResult(new AttendedProbeOutput(null, 1, [], "Not logged in\n"u8.ToArray(), false));
            return Task.FromResult(new AttendedProbeOutput(null, 0, [],
                BadLogin ? "unverified"u8.ToArray() : "Logged in using ChatGPT\n"u8.ToArray(), false));
        }

        public async Task<TurnResult> TurnAsync(AttendedLaunch launch, CancellationToken cancellation)
        {
            Turns++;
            var process = Start();
            var status = Turn is { } turn ? await turn(cancellation) : TurnStatus.Success;
            // A lost turn is one whose client may still be running, so here it is.
            if (status != TurnStatus.Unknown) Running.Remove(process);
            return new(status, status == TurnStatus.Success ? "Second answer." : null, null, null, []);
        }
    }

    sealed class SnapshotClock : TimeProvider
    {
        internal long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    static async Task AttendedRecoveryAsync()
    {
        foreach (string change in new[] { "slow", "edited", "billing" })
        {
            using var fixture = new Fixture();
            var clock = new SnapshotClock();
            var pin = fixture.Codex.Enrollment.Approved;
            var key = fixture.Codex.HoldKey;
            SeatUsageHoldFile.Initialize(fixture.DirectoryPath, key);
            var client = new OfflineClient(key.AccountSid);
            DesktopRoundtable? current = null;
            var now = DateTimeOffset.UtcNow;
            var seat = AttendedSeats.ForCheck(new(NativeFamily.Codex, pin.AgentId, pin.ProviderId, pin.ModelId,
                @"C:\Programs\Stand-in\codex.exe", new(NativeFamily.Codex, "test", now.AddMinutes(-1), now.AddDays(1), true, ["chatgpt"])),
                key.AccountSid, SeatUsageHoldFile.Open(fixture.DirectoryPath, key),
                (request, ct) => current!.ApproveTurnAsync(Owner, request, ct), SecretScan.Matches,
                client, client, new(true, _ => "test", _ => [FirstHash], _ => null));
            bool slow = false, slowPreview = true;
            async Task<DesktopSnapshot> Capture(DesktopSnapshotSource source, CancellationToken ct)
            {
                if (slowPreview) clock.Ticks += TimeSpan.FromSeconds(5).Ticks;
                if (slow) await Task.Delay(TimeSpan.FromSeconds(6), ct);
                return fixture.Snapshot;
            }
            using var host = await DesktopRoundtable.OpenAsync(fixture.DirectoryPath, Owner,
                [fixture.Claude.Enrollment, new(seat, pin, SecondHash)], Capture, default, clock);
            current = host;
            bool refused = false;
            try { await fixture.PreviewAsync(host); }
            catch (DesktopRoundtable.SlowCaptureException) { refused = true; }
            Check(refused && client.Probes == 0 && client.Turns == 0 && (await host.ListAsync(Owner, default)).Length == 0,
                "a capture at the five-second boundary refuses preview before admission");
            slowPreview = false;
            var draft = await Create(host, await fixture.PreviewAsync(host));
            var id = draft.Room.RoomId;
            await Command(host, draft, AlphaRoomCommand.Start);
            await host.StepAsync(Owner, id, default);
            var original = fixture.Snapshot;
            client.DuringProbe = () =>
            {
                if (change == "slow") slow = true;
                if (change == "edited") fixture.Snapshot = original with { Context = Patch + "\nchanged during sign-in" };
                if (change == "billing") client.BadLogin = true;
            };
            await host.StepAsync(Owner, id, default);
            var paused = await host.GetAsync(Owner, id, default);
            Check(paused.State.State == PeerRoomState.Paused && paused.State.OpenClaim is null &&
                fixture.Turns.Count == 1 && client.Probes == 1 && client.Turns == 0, change + " stops before second model");
            if (change == "billing")
            {
                Check(paused.State.Items.Any(i => i.Status == TurnStatus.Denied) &&
                    paused.Events.Any(e => e.Reason == AttendedSeats.BillingUnverifiedCode), "billing denial remains settled");
                continue;
            }
            Check(paused.Events[^1].Reason == PeerReasons.Interrupted &&
                !await host.StepAsync(Owner, id, default), change + " requeues without automatic retry");
            if (change == "edited")
                await Refused(() => Command(host, paused, AlphaRoomCommand.Resume), ErrorCode.StaleVersion,
                    "resume still checks a change made during sign-in");
            client.DuringProbe = null;
            slow = false;
            fixture.Snapshot = original;
            await Command(host, paused, AlphaRoomCommand.Resume);
            await host.StepAsync(Owner, id, default);
            var resumed = await host.GetAsync(Owner, id, default);
            Check(fixture.Turns.Count == 1 && client.Probes == 2 && client.Turns == 1 &&
                resumed.State.Items.Count(i => i.Status == TurnStatus.Success) == 2 &&
                resumed.Events.Last(e => e.Kind == PeerEventKind.Claimed).ItemId == paused.Events[^1].ItemId,
                change + " resumes the interrupted item exactly once without replay of the first assessment");
        }
    }
}
