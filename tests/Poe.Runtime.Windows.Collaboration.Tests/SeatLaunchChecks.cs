using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

// #176, 1 January 2027: which processes the seat's hold record keeps for a pending launch, that the worker is among them before it
// has the turn, and when a later host may take the launch as ended. The process list is a stand-in; the record is the real one.
internal static class SeatLaunchChecks
{
    const string Sid = "S-1-5-21-1111-2222-3333-1042", Image = "PoeWin.exe";
    // No number that this process can have, which would count as ended: Linux stays below it, and those of Windows are multiples of 4.
    const uint Worker = 4_194_305;

    // The process list. It always shows another PoeWin.
    internal sealed class Listed : ISeatProcessProbe
    {
        public List<SeatProcess> Running = [new(4, 0, "System", null), new(900, 4, Image, null)];
        public Exception? Fault;
        public int Reads;
        public Listed Start(uint pid, string name = Image, uint parent = 4) { Running.Add(new(pid, parent, name, null)); return this; }
        public void Stop(uint pid) => Running.RemoveAll(p => p.Pid == pid);
        public IReadOnlyList<SeatProcess> List() { Reads++; return Fault is null ? [.. Running] : throw Fault; }
    }

    // One seat's record. Opening it again is another host.
    sealed class Rig
    {
        public readonly string Dir = NativeSeatChecks.NewDirectory();
        public readonly SeatHoldKey Key = SeatHoldKey.Create(NativeSeatProvider.Claude, Sid);
        public readonly NativeSeatChecks.StepClock Clock = new(DateTimeOffset.Parse(Time(0)));
        public readonly Listed Processes = new();
        public readonly Guid Owner = Guid.NewGuid();
        public Rig() => SeatUsageHoldFile.Initialize(Dir, Key);
        string Path => System.IO.Path.Combine(Dir, Key.Id + ".hold.json");
        public string Text { get => File.ReadAllText(Path); set => File.WriteAllText(Path, value); }
        public SeatLaunchProcess[]? Recorded => SeatLaunchChecks.Recorded(Dir, Key);
        public SeatUsageHoldFile Open() => SeatUsageHoldFile.Open(Dir, Key, Clock);
        public void At(int minute) => Clock.Now = DateTimeOffset.Parse(Time(minute));

        public Guid Begin(SeatUsageHoldFile store)
        {
            var launch = Guid.NewGuid();
            if (store.TryBegin(Owner, launch) != SeatUsageAdmission.Admitted) throw new InvalidDataException("The launch was not admitted.");
            return launch;
        }
        public string Pending(Guid launch, int minute = 0) => $$"""{"Launch":"{{launch}}","Owner":"{{Owner}}","BegunUtc":"{{Time(minute)}}"}""";
    }

    // The processes in the record, or null when it has no such list.
    internal static SeatLaunchProcess[]? Recorded(string directory, SeatHoldKey key)
    {
        using var record = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, key.Id + ".hold.json")));
        return record.RootElement.TryGetProperty("Processes", out var processes) ? processes.Deserialize<SeatLaunchProcess[]>() : null;
    }

    static string Time(int minute) => $"2026-12-12T10:{minute:00}:00+00:00";
    static string Process(uint pid, string name = Image) => $$"""{"Pid":{{pid}},"Name":"{{name}}"}""";

    // The whole file. Without processes it is, byte for byte, what the build before #176's second decision wrote.
    static string Record(int? held = null, string pending = "", int? cleared = null, string? processes = null) =>
        $$"""{"Version":1,"Provider":"Claude","AccountSid":"{{Sid}}","Held":{{(held is null ? "false" : "true")}},"HeldUtc":{{Utc(held)}},"Pending":[{{pending}}],"ClearedUtc":{{Utc(cleared)}}""" +
        (processes is null ? "" : $",\"Processes\":[{processes}]") + "}";
    static string Utc(int? minute) => minute is { } m ? "\"" + Time(m) + "\"" : "null";

    static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return true; }
        return false;
    }

    internal static async Task Run(Action<bool, string> check)
    {
        Format(check);
        Malformed(check);
        Lists(check);
        Recorder(check);
        Decision(check);
        Ending(check);
        await Broker(check);
        await LostWorker(check);
        await Composition(check);
    }

    static void Format(Action<bool, string> check)
    {
        var rig = new Rig();
        check(rig.Text == Record(), "launch record: a new record is what the earlier build wrote");
        var store = rig.Open();
        var started = store.Recorder(rig.Processes.Start(Worker).Start(Worker + 1, "a \u00e4.exe"));
        check(rig.Text == Record(), "launch record: taking the recorder writes nothing");
        var first = rig.Begin(store);
        check(rig.Text == Record(pending: rig.Pending(first), processes: ""), "launch record: a launch that records its processes begins with an empty list");
        started(Worker);
        check(rig.Text == Record(pending: rig.Pending(first), processes: Process(Worker)), "launch record: a started process is kept with its number and its name");
        started(Worker + 1);
        check(rig.Recorded is [_, var other] && other == new SeatLaunchProcess(Worker + 1, "a \u00e4.exe") && rig.Open().Read().Pending.Single().Launch == first,
            "launch record: a name outside ASCII is read back");
        rig.At(1);
        store.End(first, false);
        check(rig.Text == Record(), "launch record: after an ordinary end the record is again what the earlier build wrote");
        var limited = rig.Begin(store);
        started(Worker);
        rig.At(2);
        store.End(limited, true);
        check(rig.Text == Record(held: 2), "launch record: after a usage limit it is the earlier build's held record");
        rig.At(4);
        SeatUsageHoldFile.ClearWithoutUnendedLaunches(rig.Dir, rig.Key, new(rig.Key, rig.Clock.Now.AddMinutes(-1), false, rig.Clock.Now), rig.Clock);
        check(rig.Text == Record(cleared: 4), "launch record: after a clearance it is the earlier build's cleared record");
        rig.Begin(store);
        started(Worker);
        rig.At(6);
        SeatUsageHoldFile.Clear(rig.Dir, rig.Key, new(rig.Key, rig.Clock.Now.AddMinutes(-1), true, rig.Clock.Now), rig.Clock);
        check(rig.Text == Record(cleared: 6), "launch record: the owner's reviewed clearance also leaves no process behind");
    }

    static void Malformed(Action<bool, string> check)
    {
        var rig = new Rig();
        var launch = Guid.NewGuid();
        string pending = rig.Pending(launch), good = Process(Worker);
        string Many(int count) => string.Join(",", Enumerable.Repeat(good, count));
        foreach (var (name, text) in new[] {
            ("a full list", Record(pending: pending, processes: Many(SeatLaunches.MaxProcesses))),
            ("the longest name", Record(pending: pending, processes: Process(uint.MaxValue, new('a', SeatLaunches.MaxNameLength)))),
            ("an empty list", Record(pending: pending, processes: "")) })
        {
            rig.Text = text;
            check(rig.Open().Read().Pending.Single() == new SeatPendingLaunch(launch, rig.Owner), "launch record: " + name + " is read");
        }
        foreach (var (name, text) in new[] {
            ("a process without a pending launch", Record(processes: good)),
            ("an empty list without a pending launch", Record(processes: "")),
            ("a held record with a process and no launch", Record(held: 0, processes: good)),
            ("a null entry", Record(pending: pending, processes: good + ",null")),
            ("no process number", Record(pending: pending, processes: """{"Name":"PoeWin.exe"}""")),
            ("process number 0", Record(pending: pending, processes: Process(0))),
            ("a negative process number", Record(pending: pending, processes: """{"Pid":-1,"Name":"PoeWin.exe"}""")),
            ("a process number that is too large", Record(pending: pending, processes: """{"Pid":4294967296,"Name":"PoeWin.exe"}""")),
            ("a process number as text", Record(pending: pending, processes: """{"Pid":"4321","Name":"PoeWin.exe"}""")),
            ("no name", Record(pending: pending, processes: """{"Pid":4321}""")),
            ("a null name", Record(pending: pending, processes: """{"Pid":4321,"Name":null}""")),
            ("an empty name", Record(pending: pending, processes: Process(Worker, ""))),
            ("a name that is too long", Record(pending: pending, processes: Process(Worker, new('a', SeatLaunches.MaxNameLength + 1)))),
            ("a name with a control character", Record(pending: pending, processes: Process(Worker, @"Poe\nWin.exe"))),
            ("a path for a name", Record(pending: pending, processes: Process(Worker, @"C:\\PoeWin.exe"))),
            ("a path with slashes for a name", Record(pending: pending, processes: Process(Worker, "C:/PoeWin.exe"))),
            ("an unknown member in a process", Record(pending: pending, processes: """{"Pid":4321,"Name":"PoeWin.exe","Created":1}""")),
            ("more processes than are kept", Record(pending: pending, processes: Many(SeatLaunches.MaxProcesses + 1))) })
        {
            rig.Text = text;
            var store = rig.Open();
            var earlier = new HashSet<Guid> { launch };
            check(Throws<InvalidDataException>(() => store.Read()) && Throws<InvalidDataException>(() => store.TryBegin(rig.Owner, Guid.NewGuid())) &&
                Throws<InvalidDataException>(() => store.LaunchesEnded(earlier, rig.Processes)) && Throws<InvalidDataException>(() => store.EndLaunches(earlier, rig.Processes)) &&
                rig.Text == text, "launch record: " + name + " is refused as malformed and stays as it is");
        }
    }

    // Which launches have a list: only a launch path that took the recorder starts one, and a launch beside it that did not ends it.
    static void Lists(Action<bool, string> check)
    {
        {
            var rig = new Rig();
            var plain = rig.Open();
            var launch = rig.Begin(plain);
            check(rig.Text == Record(pending: rig.Pending(launch)), "launch list: a launch path that does not record leaves the record of the earlier build");
            var recording = rig.Open();
            var started = recording.Recorder(rig.Processes.Start(Worker));
            var second = rig.Begin(recording);
            check(rig.Recorded is null && Throws<InvalidDataException>(() => started(Worker)), "launch list: a recording launch beside one without a list gets none, and its process is refused");
            plain.End(launch, false);
            check(rig.Recorded is null && !rig.Open().LaunchesEnded(new HashSet<Guid> { second }, new Listed()), "launch list: it gets none either once the other has ended, and is not confirmed");
            recording.End(second, false);
            rig.Begin(recording);
            check(rig.Recorded is [], "launch list: the next launch of the recording path starts a list again");
        }
        {
            var rig = new Rig();
            var recording = rig.Open();
            var started = recording.Recorder(rig.Processes.Start(Worker).Start(Worker + 1));
            Guid first = rig.Begin(recording);
            started(Worker);
            Guid second = rig.Begin(recording);
            check(rig.Recorded is [{ Pid: Worker }], "launch list: a second recording launch keeps the processes of the first");
            started(Worker + 1);
            recording.End(first, false);
            check(rig.Recorded is [{ Pid: Worker }, { Pid: Worker + 1 }], "launch list: the end of one of two launches keeps every process");
            recording.End(second, false);
            check(rig.Text == Record(), "launch list: the end of the last launch clears the processes");
            first = rig.Begin(recording);
            started(Worker);
            var plain = rig.Open();
            second = rig.Begin(plain);
            check(rig.Recorded is null && !rig.Open().LaunchesEnded(new HashSet<Guid> { first, second }, new Listed()) && Throws<InvalidDataException>(() => started(Worker + 1)),
                "launch list: a launch that does not record ends the list of the one beside it, so neither is confirmed");
        }
    }

    static void Recorder(Action<bool, string> check)
    {
        void Refuses<T>(Rig rig, Action<uint> started, string name) where T : Exception
        {
            string before = rig.Text;
            check(Throws<T>(() => started(Worker)) && rig.Text == before, "launch recorder: " + name + " is refused and the record stays as it was");
        }
        check(Throws<ArgumentNullException>(() => new Rig().Open().Recorder(null!)), "launch recorder: a process list is required");
        {
            var rig = new Rig();
            var store = rig.Open();
            var started = store.Recorder(rig.Processes.Start(Worker));
            Refuses<InvalidDataException>(rig, started, "a process without a pending launch");
            // The same seat account, in another host or another part of this one.
            var beside = rig.Open();
            var other = beside.Recorder(rig.Processes);
            var launch = rig.Begin(beside);
            Refuses<InvalidDataException>(rig, started, "a process for a launch that somebody else began");
            other(Worker);
            check(rig.Recorded is [{ Pid: Worker }], "launch recorder: whoever began the launch records the process");
            beside.End(launch, false);
            Refuses<InvalidDataException>(rig, other, "a process after the end of its launch");
        }
        {
            var rig = new Rig();
            var store = rig.Open();
            var started = store.Recorder(rig.Processes);
            var launch = rig.Begin(store);
            Refuses<InvalidDataException>(rig, started, "a process that the process list does not show");
            rig.Processes.Start(Worker, "");
            Refuses<InvalidDataException>(rig, started, "a process without a usable name");
            rig.Processes.Stop(Worker);
            rig.Processes.Start(Worker).Fault = new Win32Exception(5);
            Refuses<Win32Exception>(rig, started, "a process while the process list cannot be read");
            rig.Processes.Fault = null;
            for (int i = 0; i < SeatLaunches.MaxProcesses; i++) started(Worker);
            Refuses<InvalidDataException>(rig, started, "one process more than the record keeps");
            check(rig.Open().Read().Pending.Single().Launch == launch, "launch recorder: a full list is still read");
        }
        {
            // A later host has taken the launch as ended. Whoever began it can start nothing under it any more, nor undo a launch of that host.
            var rig = new Rig();
            var store = rig.Open();
            var started = store.Recorder(rig.Processes.Start(Worker));
            var launch = rig.Begin(store);
            var later = rig.Open();
            later.Recorder(rig.Processes);
            check(later.EndLaunches(new HashSet<Guid> { launch }, rig.Processes), "launch recorder: a launch that had started nothing is ended by a later host");
            Refuses<InvalidDataException>(rig, started, "a process for a launch that a later host has ended");
            var next = rig.Begin(later);
            Refuses<InvalidDataException>(rig, started, "a process of the ended launch beside the later host's own");
            store.End(launch, false);
            check(rig.Text == Record(pending: rig.Pending(next), processes: ""), "launch recorder: a late end of the ended launch leaves the later host's launch alone");
        }
    }

    static void Decision(Action<bool, string> check)
    {
        var own = (uint)Environment.ProcessId;
        foreach (var (name, started, now, ended) in new (string, uint[], Action<Listed>, bool)[] {
            ("the worker still runs", [Worker], _ => { }, false),
            ("the worker has gone", [Worker], p => p.Stop(Worker), true),
            ("its number belongs to another program", [Worker], p => { p.Stop(Worker); p.Start(Worker, "notepad.exe"); }, true),
            ("its number belongs to a program of the same name", [Worker], p => { p.Stop(Worker); p.Start(Worker); }, false),
            ("its number belongs to a program of the same name in capitals", [Worker], p => { p.Stop(Worker); p.Start(Worker, "POEWIN.EXE"); }, false),
            ("only one of two processes has gone", [Worker, Worker + 1], p => p.Stop(Worker), false),
            ("both processes have gone", [Worker, Worker + 1], p => { p.Stop(Worker); p.Stop(Worker + 1); }, true),
            // The worker held the client's job, so Windows was ending the client when the worker went, and a driver can delay that.
            ("the worker has gone, but its client is still listed", [Worker], p => { p.Start(Worker + 1, "claude.exe", Worker); p.Stop(Worker); }, false),
            ("its number belongs to another program, which has a child", [Worker], p => { p.Stop(Worker); p.Start(Worker, "notepad.exe"); p.Start(Worker + 1, "child.exe", Worker); }, true),
            ("this host was started under that number", [Worker], p => { p.Stop(Worker); p.Start(own, Image, Worker); }, true),
            ("the process list cannot be read", [Worker], p => { p.Stop(Worker); p.Fault = new Win32Exception(5); }, false),
            ("there is no process list", [Worker], p => { p.Stop(Worker); p.Fault = new PlatformNotSupportedException(); }, false),
            ("the process list is empty", [Worker], p => p.Running = [], false),
            ("its client was never started", [], _ => { }, true),
            ("its client was never started, but the process list cannot be read", [], p => p.Fault = new Win32Exception(5), false),
            // This process opened the record later, so its own number was the worker's before.
            ("its number is now this host's own", [own], _ => { }, true) })
        {
            var rig = new Rig();
            var store = rig.Open();
            var recorder = store.Recorder(rig.Processes);
            var earlier = new HashSet<Guid> { rig.Begin(store), Guid.NewGuid() };
            foreach (uint pid in started) { rig.Processes.Start(pid); recorder(pid); }
            now(rig.Processes);
            string before = rig.Text;
            var later = rig.Open();
            check(later.LaunchesEnded(earlier, rig.Processes) == ended && rig.Text == before, $"launch end: {name}: {(ended ? "ended" : "not confirmed")}, and asking changes nothing");
            check(later.EndLaunches(earlier, rig.Processes) == ended && rig.Text == (ended ? Record() : before),
                $"launch end: {name}: the launch {(ended ? "is removed" : "stays")}");
        }
        {
            var rig = new Rig();
            rig.Processes.Fault = new InvalidOperationException("no list is needed");
            string before = rig.Text;
            check(rig.Open().LaunchesEnded(new HashSet<Guid>(), rig.Processes) && rig.Open().EndLaunches(new HashSet<Guid>(), rig.Processes) && rig.Processes.Reads == 0 && rig.Text == before,
                "launch end: with nothing pending there is nothing to end, and no process list is read");
        }
        {
            var rig = new Rig();
            var store = rig.Open();
            var recorder = store.Recorder(rig.Processes.Start(Worker));
            var earlier = new HashSet<Guid> { rig.Begin(store) };
            recorder(Worker);
            rig.Processes.Stop(Worker);
            bool could = rig.Open().LaunchesEnded(earlier, rig.Processes);
            rig.Begin(store);
            string before = rig.Text;
            check(could && !rig.Open().LaunchesEnded(earlier, rig.Processes) && !rig.Open().EndLaunches(earlier, rig.Processes) && rig.Text == before,
                "launch end: a launch that began after the host opened keeps both, also when it began between the question and the write");
            check(!rig.Open().EndLaunches(new HashSet<Guid>(), rig.Processes) && rig.Text == before, "launch end: a host that saw no launch when it opened ends none");
        }
        {
            // What a build before #176's second decision left behind.
            var rig = new Rig();
            var launch = Guid.NewGuid();
            string old = Record(pending: rig.Pending(launch));
            foreach (var (name, text) in new[] { ("no list", old), ("null for a list", old[..^1] + ",\"Processes\":null}") })
            {
                rig.Text = text;
                check(rig.Open().Read().Pending.Single() == new SeatPendingLaunch(launch, rig.Owner) && !rig.Open().LaunchesEnded(new HashSet<Guid> { launch }, rig.Processes) &&
                    !rig.Open().EndLaunches(new HashSet<Guid> { launch }, rig.Processes) && rig.Text == text,
                    "launch end: a record with a launch and " + name + " is read, and the launch is never confirmed");
            }
            check(Throws<ArgumentNullException>(() => rig.Open().LaunchesEnded(null!, rig.Processes)) && Throws<ArgumentNullException>(() => rig.Open().EndLaunches(new HashSet<Guid>(), null!)),
                "launch end: the earlier launches and a process list are required");
        }
        if (!OperatingSystem.IsWindows())
        {
            var rig = new Rig();
            var store = rig.Open();
            store.Recorder(rig.Processes);
            var earlier = new HashSet<Guid> { rig.Begin(store) };
            check(!rig.Open().LaunchesEnded(earlier, SeatLaunches.Probe) && !rig.Open().EndLaunches(earlier, SeatLaunches.Probe), "launch end: outside Windows nothing is confirmed");
        }
    }

    // Ending the launches is not a clearance: a usage hold and both of its times stay.
    static void Ending(Action<bool, string> check)
    {
        var rig = new Rig();
        rig.At(2);
        SeatUsageHoldFile.ClearWithoutUnendedLaunches(rig.Dir, rig.Key, new(rig.Key, rig.Clock.Now.AddMinutes(-1), false, rig.Clock.Now), rig.Clock);
        var store = rig.Open();
        var started = store.Recorder(rig.Processes.Start(Worker));
        rig.At(3);
        Guid lost = rig.Begin(store), limited = rig.Begin(store);
        started(Worker);
        rig.At(4);
        store.End(limited, true);
        check(rig.Text == Record(held: 4, pending: rig.Pending(lost, 3), cleared: 2, processes: Process(Worker)), "launch end: a usage limit beside an unended launch is kept with its process");
        rig.At(5);
        rig.Processes.Stop(Worker);
        var later = rig.Open();
        check(later.EndLaunches(new HashSet<Guid> { lost }, rig.Processes) && rig.Text == Record(held: 4, cleared: 2), "launch end: only the launch goes; the usage hold, its time and the last clearance stay");
        check(later.EndLaunches(new HashSet<Guid> { lost }, rig.Processes) && rig.Text == Record(held: 4, cleared: 2), "launch end: a second time changes nothing");
        check(later.TryBegin(Guid.NewGuid(), Guid.NewGuid()) == SeatUsageAdmission.Held, "launch end: the seat stays held until its limit is cleared");
    }

    // The worker's end of the broker's pipe. arrived runs when the first byte of a turn reaches it.
    sealed class WorkerPipe(byte[] answer, Action arrived) : MemoryStream(answer)
    {
        internal readonly MemoryStream Sent = new();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancel = default)
        {
            if (Sent.Length == 0) arrived();
            Sent.Write(bytes.Span);
            return ValueTask.CompletedTask;
        }
    }

    // A seat whose turns go through the broker's own exchange. Only the two ends of the pipe are stand-ins.
    sealed class SeatRig
    {
        public readonly Rig Rig = new();
        public readonly SeatActivation Activation = NativeSeatChecks.Activation(NativeFamily.Claude);
        public readonly List<string> Steps = [];
        public uint? Authenticated = Worker;
        public Action? Before;
        public Action<uint>? Failure;
        public byte[] Answer = [];
        public WorkerPipe? Pipe;
        public int Exchanges;
        public SeatLaunchProcess[]? AtArrival;

        public INativeSeat Build()
        {
            var hold = Rig.Open();
            var recorder = hold.Recorder(Rig.Processes);
            return NativeSeats.ForCheck(Activation, (turn, ct) =>
            {
                Exchanges++;
                Pipe = new WorkerPipe(Answer, () => { Steps.Add("sent"); AtArrival = Rig.Recorded; });
                return SeatBroker.ExchangeAsync(() => { Steps.Add("authenticated"); Before?.Invoke(); return Task.FromResult(Authenticated); }, Pipe, turn, null,
                    pid => { (Failure ?? recorder)(pid); Steps.Add("recorded"); }, ct);
            }, hold);
        }

        public TurnRequest Turn() => NativeSeatChecks.Turn(Activation.Seat.AgentId);
    }

    static async Task Broker(Action<bool, string> check)
    {
        byte[] success = Wire.Encode(new TurnResult(TurnStatus.Success, "ok", null, null, [])), answer = Program.Frame(success.Length, success);
        {
            var seat = new SeatRig { Answer = answer };
            seat.Rig.Processes.Start(Worker);
            var turn = seat.Turn();
            var r = await seat.Build().InvokeAsync(turn, default);
            check(r is { Status: TurnStatus.Success, Answer: "ok" } && seat.Steps.SequenceEqual(["authenticated", "recorded", "sent"]) && seat.AtArrival is [{ Pid: Worker, Name: Image }],
                "launch broker: the worker stands in the seat's record before the first byte of the turn reaches it");
            seat.Pipe!.Sent.Position = 0;
            check((await RoomPipeFrame.ReadAsync<TurnRequest>(seat.Pipe.Sent, default)).TurnId == turn.TurnId && seat.Rig.Text == Record(),
                "launch broker: the turn is then sent whole, and its end leaves the record at rest");
        }
        {
            var seat = new SeatRig { Answer = answer, Authenticated = null };
            var r = await seat.Build().InvokeAsync(seat.Turn(), default);
            check(r is { Status: TurnStatus.Denied, DiagnosticCode: "runtime.attestation_failed", Answer: null } && seat.Steps.SequenceEqual(["authenticated"]) && seat.Rig.Text == Record(),
                "launch broker: a worker that is not authenticated is neither recorded nor sent anything");
        }
        foreach (var (name, prepare) in new (string, Action<SeatRig>)[] {
            ("the process list does not show the worker", _ => { }),
            ("the process list cannot be read", s => s.Rig.Processes.Start(Worker).Fault = new Win32Exception(5)),
            ("a later host has ended the launch", s => { s.Rig.Processes.Start(Worker); s.Before = () =>
                check(s.Rig.Open().EndLaunches(s.Rig.Open().Read().Pending.Select(p => p.Launch).ToHashSet(), s.Rig.Processes), "launch broker: a later host ends a launch whose worker has not connected"); }),
            ("the record cannot be written", s => s.Failure = _ => throw new IOException("synthetic")),
            ("the record may not be written", s => s.Failure = _ => throw new UnauthorizedAccessException("synthetic")) })
        {
            var seat = new SeatRig { Answer = answer };
            prepare(seat);
            var built = seat.Build();
            var r = await built.InvokeAsync(seat.Turn(), default);
            check(r is { Status: TurnStatus.Denied, DiagnosticCode: "runtime.attestation_failed", Answer: null } && seat.Steps.SequenceEqual(["authenticated"]) && seat.Pipe!.Sent.Length == 0 &&
                seat.Exchanges == 1, "launch broker: when " + name + ", the turn is refused once and nothing is sent to the worker");
            check(seat.Rig.Text == Record() && (await built.StatusAsync(default)).Availability == NativeSeatAvailability.Ready, "launch broker: when " + name + ", no client ran, so the launch has ended and the seat is free");
        }
        {
            using var stop = new CancellationTokenSource();
            var seat = new SeatRig { Answer = answer, Failure = _ => { stop.Cancel(); throw new IOException("synthetic"); } };
            var r = await seat.Build().InvokeAsync(seat.Turn(), stop.Token);
            check(r.Status == TurnStatus.Cancelled && seat.Pipe!.Sent.Length == 0 && seat.Rig.Text == Record(), "launch broker: a turn that is stopped while its worker is recorded is cancelled, and nothing is sent");
        }
    }

    // The whole way of a turn whose worker is lost: Unknown, held after a restart, and free again only once the worker has gone.
    static async Task LostWorker(Action<bool, string> check)
    {
        var seat = new SeatRig();
        seat.Rig.Processes.Start(Worker);
        var r = await seat.Build().InvokeAsync(seat.Turn(), default);
        check(r is { Status: TurnStatus.Unknown, DiagnosticCode: "runtime.cleanup_unverified", Answer: null } && seat.Rig.Recorded is [{ Pid: Worker, Name: Image }],
            "launch lost: a worker that breaks off after the turn was sent leaves it Unknown, and its launch pending with its process");
        var restarted = seat.Build();
        var earlier = seat.Rig.Open().Read().Pending.Select(p => p.Launch).ToHashSet();
        check(earlier.Count == 1 && (await restarted.StatusAsync(default)).Code == NativeSeats.UnendedCode && !seat.Rig.Open().EndLaunches(earlier, seat.Rig.Processes) &&
            (await restarted.InvokeAsync(seat.Turn(), default)).DiagnosticCode == NativeSeats.UnendedCode && seat.Exchanges == 1,
            "launch lost: a restarted host starts nothing while the worker still runs");
        seat.Rig.Processes.Stop(Worker);
        check((await restarted.StatusAsync(default)).Code == NativeSeats.UnendedCode && seat.Rig.Open().EndLaunches(earlier, seat.Rig.Processes) && seat.Rig.Text == Record() &&
            (await restarted.StatusAsync(default)).Availability == NativeSeatAvailability.Ready && seat.Exchanges == 1,
            "launch lost: the worker's end alone frees nothing; once the launch is ended in the record the seat is Ready, and nothing was sent again");
    }

    // Which seats take the recorder. AttendedSeats.Create runs on Windows only, where the attended drill looks at it.
    static async Task Composition(Action<bool, string> check)
    {
        var activation = NativeSeatChecks.Activation(NativeFamily.Claude);
        {
            var rig = new Rig();
            var hold = rig.Open();
            NativeSeats.Activated(activation, hold);
            rig.Begin(hold);
            check(rig.Recorded is [], "launch composition: the production seat records its workers");
        }
        {
            // Without this a client could run while the record shows that the launch has started nothing.
            var rig = new Rig();
            rig.Processes.Start(Worker);
            SeatLaunchProcess[]? given = null;
            var seat = NativeSeats.Activated(activation, rig.Open(), null, rig.Processes, (_, _, _, started, _) =>
            {
                started?.Invoke(Worker);
                given = rig.Recorded;
                return Task.FromResult(new TurnResult(TurnStatus.Success, "ok", null, null, []));
            });
            var r = await seat.InvokeAsync(NativeSeatChecks.Turn(activation.Seat.AgentId), default);
            check(r.Status == TurnStatus.Success && given is [{ Pid: Worker, Name: Image }], "launch composition: the production seat hands its recorder to the Windows request of a turn");
        }
        foreach (var (name, begin) in new (string, Func<ISeatUsageHold, Guid, Guid, bool>)[] {
            ("Grok", (hold, owner, launch) => new NativeSeats.GrokHoldView(hold).TryBegin(owner, launch) == Poe.Providers.Grok.GrokUsageAdmission.Admitted),
            ("Antigravity", (hold, owner, launch) => new NativeSeats.AntigravityHoldView(hold).TryBegin(owner, launch) == Poe.Providers.Google.AntigravityUsageAdmission.Admitted) })
        {
            var rig = new Rig();
            var launch = Guid.NewGuid();
            check(begin(rig.Open(), rig.Owner, launch) && rig.Recorded is null && !rig.Open().EndLaunches(new HashSet<Guid> { launch }, rig.Processes),
                "launch composition: " + name + "'s adapter records no process, so its launch is never confirmed as ended");
        }
    }
}
