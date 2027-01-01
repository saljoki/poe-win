using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

// #190: the attended runner on Windows, with the seat stand-in planted as claude.exe. The hosted runner's token is elevated,
// so the process mechanics (pin, digest set, job, attestation, environment, scratch, bounds, termination) run with
// ordinaryTokenOnly false, and the ordinary-token rule is shown separately to refuse this token before any process. Nothing
// here creates an account or touches a real client or sign-in.
[SupportedOSPlatform("windows")]
internal static class WindowsAttendedDrill
{
    const string Canary = "C04-synthetic-secret-not-a-credential";
    sealed record Report(bool Probe, int Pid, int Child, string Cwd, string Temp, string[] Names, bool InJob, uint Flags, uint Active,
        long ProcessBytes, long JobBytes, string Input);

    // One copy of the stand-in as <directory>\claude.exe, with its plan and report.
    sealed class Plant : IDisposable
    {
        internal readonly string Folder, Executable, ReportPath;
        internal Plant(string stage, string fixture, string scenario)
        {
            string id = Guid.NewGuid().ToString("N")[..12];
            Folder = Path.Combine(stage, "attended-" + scenario + "-" + id);
            Directory.CreateDirectory(Folder);
            Executable = Path.Combine(Folder, "claude.exe");
            File.Copy(fixture, Executable);
            ReportPath = Path.Combine(stage, "attended-" + scenario + "-" + id + ".report.jsonl");
            File.WriteAllText(Path.Combine(Folder, "attended.json"), JsonSerializer.Serialize(new { Scenario = scenario, Report = ReportPath }));
        }

        internal Report[] Reports
        {
            get
            {
                for (int attempt = 0; ; attempt++)
                    try { return File.Exists(ReportPath) ? [.. File.ReadAllLines(ReportPath).Select(l => JsonSerializer.Deserialize<Report>(l)!)] : []; }
                    catch (IOException) when (attempt < 20) { Thread.Sleep(50); }
            }
        }

        public void Dispose()
        {
            try { Directory.Delete(Folder, true); File.Delete(ReportPath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.WriteLine("NOTE attended drill left " + Folder); }
        }
    }

    sealed class DrillPlatform(string sid, string digest) : IAttendedPlatform
    {
        public bool Contained => Environment.Is64BitProcess;
        // The hosted token is elevated; the seat's own token rule is covered by the portable checks and by step 2 below.
        public AttendedToken Token() => new(sid, false, false);
        public ManagedPolicyFinding? Policy(NativeFamily family, string operatorSid) => null;
        public string? Digest(string path) => digest;
    }

    static void Require(bool passed, string check) => Program.Require(passed, check);
    static string Hash(string path) { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant(); }
    static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    static bool Exited(int pid)
    {
        if (pid == 0) return true;
        try { using var process = Process.GetProcessById(pid); return process.WaitForExit(10_000); }
        catch (ArgumentException) { return true; }
    }

    static AttendedLaunch Launch(AttendedLaunchKind kind, string executable, string digest, string sid, byte[]? input = null) =>
        new(kind, NativeFamily.Claude, executable, [digest], sid,
            kind == AttendedLaunchKind.Probe ? AttendedLoginProbe.Arguments(NativeFamily.Claude) : NativeInvocation.Arguments(NativeFamily.Claude), input ?? []);

    static TurnRequest Turn(Guid agent)
    {
        var room = Guid.NewGuid();
        var message = new Message(Guid.NewGuid(), room, 1, SenderKind.Operator, Guid.NewGuid(), [], MessageKind.Question, null, null,
            DateTimeOffset.UtcNow, "Review the synthetic change summary.", [], "operator", Visibility.Room);
        return new(room, Guid.NewGuid(), agent, 1, TurnPurpose.InitialAssessment, RoomMode.Roundtable, "reviewer", new([message], false, null),
            DateTimeOffset.UtcNow.AddMinutes(2), [Capability.StructuredResponse]);
    }

    static INativeSeat Seat(Plant plant, string sid, string digest, Guid agent, ISeatUsageHold hold, IAttendedRunner runner)
    {
        var now = DateTimeOffset.UtcNow;
        return AttendedSeats.ForCheck(new(NativeFamily.Claude, agent, Guid.NewGuid(), "stand-in", plant.Executable,
                new(NativeFamily.Claude, "drill", now.AddHours(-1), now.AddDays(1), true, ["max"])),
            sid, hold, (_, _) => ValueTask.FromResult(true), value => value.Contains(Canary, StringComparison.Ordinal),
            new DrillPlatform(sid, digest), runner, new(true, _ => "drill", _ => [digest], _ => null));
    }

    // The host of step 6c, in a process of its own: it begins a launch in the record and runs its client until the drill ends this process.
    internal static async Task<int> Host(string holds, string executable, string digest)
    {
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User!.Value;
        var hold = SeatUsageHoldFile.Open(holds, SeatHoldKey.Create(NativeSeatProvider.Claude, sid));
        var runner = new WindowsAttendedRunner(ordinaryTokenOnly: false, recorder: hold.Recorder(SeatLaunches.Probe));
        WindowsLaunchRecord.Begin(hold);
        var result = await runner.TurnAsync(Launch(AttendedLaunchKind.Turn, executable, digest, sid, "{}"u8.ToArray()), default);
        Console.WriteLine($"attended drill: the second host's turn ended by itself as {result.Status} ({result.DiagnosticCode ?? "ok"})");
        return 1;
    }

    internal static async Task Run()
    {
        string stage = Environment.GetEnvironmentVariable("POE_SEAT_STAGE") ?? throw new InvalidOperationException("POE_SEAT_STAGE is required");
        string fixture = Path.Combine(stage, "Poe.Rooms.SeatFixture.exe");
        if (!File.Exists(fixture)) throw new InvalidOperationException("The seat stand-in is not staged");
        string digest = Hash(fixture);
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User!.Value;
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        // The host's own variables, which the client must never see.
        foreach (var name in new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN", "CLAUDE_CONFIG_DIR", "ANTHROPIC_BASE_URL",
            "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_HOME", "HTTPS_PROXY" })
            Environment.SetEnvironmentVariable(name, Canary);
        var runner = new WindowsAttendedRunner(ordinaryTokenOnly: false, step => Console.WriteLine($"attended drill: cleanup not proven: {step.Step}, Win32 {step.Code}"));
        string prompt = new RoomPrompt(_ => false).Render(Turn(Guid.NewGuid()));
        byte[] input = Encoding.UTF8.GetBytes(prompt);
        string[] allowed = ["APPDATA", "CLAUDE_CODE_DISABLE_AUTO_MEMORY", "CLAUDE_CODE_DISABLE_CLAUDE_MDS", "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC",
            "CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL", "HOME", "LOCALAPPDATA", "SystemRoot", "TEMP", "TMP", "USERPROFILE", "WINDIR"];

        // 1. One probe and one turn: the client's start as it saw it.
        using (var plant = new Plant(stage, fixture, "answer"))
        {
            var probe = await runner.ProbeAsync(Launch(AttendedLaunchKind.Probe, plant.Executable, digest, sid), default);
            var login = AttendedLoginProbe.Read(NativeFamily.Claude, probe.ExitCode, probe.Stdout, probe.Stderr, probe.Overflow, RandomNumberGenerator.GetBytes(32));
            Require(probe.Stop is null && probe.ExitCode == 0 && !probe.Overflow && login.State == AttendedLoginState.Subscription && login.Plan == "max",
                "attended drill: the login probe runs once and its bounded output is read");
            var seen = plant.Reports.Single();
            Require(seen.Probe && seen.Names.SequenceEqual(allowed.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase),
                "attended drill: the client's whole environment is the allow-list, none of the host's keys: " + string.Join(",", seen.Names));
            string cwd = Path.TrimEndingDirectorySeparator(seen.Cwd), leaf = Path.GetFileName(cwd);
            Require(leaf.StartsWith("PoeRoom-", StringComparison.Ordinal) && Guid.TryParseExact(leaf["PoeRoom-".Length..], "N", out _) &&
                string.Equals(Path.GetDirectoryName(cwd), local, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(cwd, Path.TrimEndingDirectorySeparator(seen.Temp), StringComparison.OrdinalIgnoreCase),
                "attended drill: the working and temporary folder is a fresh private scratch, not the repository or the profile");
            Require(!Directory.Exists(cwd), "attended drill: the scratch is removed after the probe");
            Require(seen.InJob && seen.Flags == 0x2308 && seen.Active == 16 && seen.ProcessBytes == 1L << 30 && seen.JobBytes == 2L << 30,
                "attended drill: the client runs in a kill-on-close job with process and memory limits");
            var turn = await runner.TurnAsync(Launch(AttendedLaunchKind.Turn, plant.Executable, digest, sid, input), default);
            var reports = plant.Reports;
            Require(turn.Status == TurnStatus.Success && turn.Answer == "synthetic seat response" && reports.Length == 2 && !reports[1].Probe &&
                reports[1].Input == Hash(input) && reports[0].Input == Hash(Array.Empty<byte>()),
                "attended drill: the turn receives exactly the rendered prompt on stdin and its transcript is read; the probe received nothing");
            Require(!Directory.Exists(reports[1].Cwd) && Exited(reports[0].Pid) && Exited(reports[1].Pid), "attended drill: both processes ended and both scratches are gone");
        }

        // 2. Refusals before any process.
        using (var plant = new Plant(stage, fixture, "refuse"))
        {
            var unaudited = await runner.TurnAsync(Launch(AttendedLaunchKind.Turn, plant.Executable, new string('0', 64), sid, input), default);
            Require(unaudited.Status == TurnStatus.Denied && unaudited.DiagnosticCode == AttendedSeats.ClientUnqualifiedCode && plant.Reports.Length == 0,
                "attended drill: an executable outside the audited digests is refused under its pin, and never starts");
            var other = await runner.ProbeAsync(Launch(AttendedLaunchKind.Probe, plant.Executable, digest, "S-1-5-21-1111-2222-3333-1190"), default);
            Require(other.Stop is { Status: TurnStatus.Denied, DiagnosticCode: AttendedSeats.IdentityUnsafeCode } && plant.Reports.Length == 0,
                "attended drill: a launch for another account is refused before any process");
            var token = SeatJob.CurrentAttendedToken();
            if (token.Elevated || token.FullAdministrator)
            {
                var ordinary = await new WindowsAttendedRunner().ProbeAsync(Launch(AttendedLaunchKind.Probe, plant.Executable, digest, sid), default);
                Require(ordinary.Stop is { Status: TurnStatus.Denied, DiagnosticCode: AttendedSeats.IdentityUnsafeCode } && plant.Reports.Length == 0,
                    "attended drill: the production runner refuses this elevated token before any process");
            }
            else Console.WriteLine("NOTE attended drill: this token is not elevated; the elevated-token refusal is covered by the portable checks");
            bool threw = false;
            try { await runner.TurnAsync(Launch(AttendedLaunchKind.Probe, plant.Executable, digest, sid), default); } catch (ArgumentException) { threw = true; }
            Require(threw && plant.Reports.Length == 0, "attended drill: a turn with the probe's vector is refused before any process");
            threw = false;
            try
            {
                await runner.ProbeAsync(new(AttendedLaunchKind.Probe, NativeFamily.Claude, plant.Executable, [digest], sid,
                    NativeInvocation.Arguments(NativeFamily.Claude), []), default);
            }
            catch (ArgumentException) { threw = true; }
            Require(threw && plant.Reports.Length == 0, "attended drill: a probe with the turn's vector is refused before any process");
            // The same planted file reached through the administrative share: a network path, refused before it is opened.
            string share = @"\\localhost\" + plant.Executable[0] + "$" + plant.Executable[2..];
            Require(SeatJob.OnFixedDrive(plant.Executable) && !SeatJob.OnFixedDrive(share) && !SeatJob.OnFixedDrive("claude.exe") &&
                !SeatJob.OnFixedDrive(@"\\?\" + plant.Executable), "attended drill: only a drive-letter path on a fixed disk qualifies");
            var remote = await runner.TurnAsync(Launch(AttendedLaunchKind.Turn, share, digest, sid, input), default);
            Require(remote.Status == TurnStatus.Denied && remote.DiagnosticCode == AttendedSeats.ClientUnqualifiedCode && plant.Reports.Length == 0 &&
                new WindowsAttendedPlatform().Digest(share) is null,
                "attended drill: the client reached through a network path is refused by the runner and unhashed by status");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var early = await runner.TurnAsync(Launch(AttendedLaunchKind.Turn, plant.Executable, digest, sid, input), cancelled.Token);
            Require(early.Status == TurnStatus.Cancelled && plant.Reports.Length == 0, "attended drill: a cancelled turn never starts");
        }

        // 3. Cancellation terminates the client and its descendant and removes the scratch.
        using (var plant = new Plant(stage, fixture, "hold"))
        {
            using var cts = new CancellationTokenSource();
            var running = runner.TurnAsync(Launch(AttendedLaunchKind.Turn, plant.Executable, digest, sid, input), cts.Token);
            var watch = Stopwatch.StartNew();
            Report? seen = null;
            while (seen is null && watch.Elapsed < TimeSpan.FromSeconds(60) && !running.IsCompleted)
            {
                await Task.Delay(100);
                seen = plant.Reports.FirstOrDefault(r => r.Child != 0);
            }
            // While the turn runs, the operator's profile folder must still accept a rename into it, as an atomic save does.
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string first = Path.Combine(profile, "poe-attended-" + Guid.NewGuid().ToString("N") + ".tmp"), second = first + ".saved";
            bool renamed;
            try { File.WriteAllText(first, "x"); File.Move(first, second); renamed = File.Exists(second); }
            catch (IOException) { renamed = false; }
            finally { File.Delete(first); File.Delete(second); }
            cts.Cancel();
            var result = await running;
            Require(renamed, "attended drill: during a turn the operator's profile accepts renames; the start pins were released");
            Require(seen is not null && result.Status == TurnStatus.Cancelled && Exited(seen.Pid) && Exited(seen.Child) && !Directory.Exists(seen.Cwd),
                "attended drill: cancellation ends the client and its descendant and removes the scratch");
        }

        // 3a. A usage limit that the client had reported outlives the cancellation that ends the client.
        using (var plant = new Plant(stage, fixture, "limit"))
        {
            using var cts = new CancellationTokenSource();
            var running = runner.TurnAsync(Launch(AttendedLaunchKind.Turn, plant.Executable, digest, sid, input), cts.Token);
            var watch = Stopwatch.StartNew();
            while (plant.Reports.Length == 0 && watch.Elapsed < TimeSpan.FromSeconds(60) && !running.IsCompleted) await Task.Delay(100);
            var seen = plant.Reports.FirstOrDefault();
            bool ran = !running.IsCompleted;
            cts.Cancel();
            var result = await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(60))) == running ? await running : null;
            Require(seen is not null && ran && result is { Status: TurnStatus.UsageLimited } && Exited(seen.Pid) && !Directory.Exists(seen.Cwd),
                "attended drill: a client that reported a usage limit and was then cancelled returned " + (result is null ? "nothing within 60 s" : result.Status + " (" + (result.DiagnosticCode ?? "ok") + ")") +
                ", expected UsageLimited; until then the client " + (seen is null ? "never reported" : ran ? "was running" : "had not kept running"));
        }

        // 3b. A scratch that stays in use leaves the cleanup unproven. The turn then is Unknown, whether the client gave its answer, as in 3c, or was
        // cancelled. The step and its code go to the drill alone.
        foreach (string scenario in new[] { "orphan", "hold" })
        {
            using var plant = new Plant(stage, fixture, scenario);
            using var cts = new CancellationTokenSource();
            var steps = new List<SeatCleanup>();
            var running = new WindowsAttendedRunner(ordinaryTokenOnly: false, steps.Add).TurnAsync(Launch(AttendedLaunchKind.Turn, plant.Executable, digest, sid, input), cts.Token);
            var watch = Stopwatch.StartNew();
            Report? seen = null;
            while (seen is null && watch.Elapsed < TimeSpan.FromSeconds(60) && !running.IsCompleted)
            {
                await Task.Delay(100);
                seen = plant.Reports.FirstOrDefault(r => r.Child != 0);
            }
            if (seen is null) throw new InvalidDataException("attended drill: the client never reported its scratch");
            TurnResult result;
            using (WindowsSeatDrill.HoldFolder(seen.Cwd))
            {
                if (scenario == "hold") cts.Cancel();
                result = await running;
            }
            Require(result is { Status: TurnStatus.Unknown, DiagnosticCode: "runtime.cleanup_unverified", Answer: null } && steps is [{ Code: 32 }] &&
                Exited(seen.Pid) && Exited(seen.Child) && Directory.Exists(seen.Cwd),
                $"attended drill: a scratch that stays in use after {(scenario == "hold" ? "a cancellation" : "an answer")} leaves the turn {result.Status} ({result.DiagnosticCode ?? "ok"}) {(result.Answer is null ? "without" : "with")} an answer; reported: {string.Join("; ", steps.Select(s => $"{s.Step}, Win32 {s.Code}"))}");
            Directory.Delete(seen.Cwd, true);
        }

        // 3c. A descendant that outlives a normal exit is ended, and the answer is still read.
        using (var plant = new Plant(stage, fixture, "orphan"))
        {
            var watch = Stopwatch.StartNew();
            var turn = await runner.TurnAsync(Launch(AttendedLaunchKind.Turn, plant.Executable, digest, sid, input), default);
            var seen = plant.Reports.Single();
            Require(turn.Status == TurnStatus.Success && turn.Answer == "synthetic seat response" && seen.Child != 0 &&
                watch.Elapsed < TimeSpan.FromSeconds(60) && Exited(seen.Pid) && Exited(seen.Child) && !Directory.Exists(seen.Cwd),
                "attended drill: after the client exits, its surviving descendant is ended, the answer is read and the scratch removed");
        }

        // 4. A probe that outlives its bound is refused, never guessed, and its process is ended.
        using (var plant = new Plant(stage, fixture, "hang-probe"))
        {
            var watch = Stopwatch.StartNew();
            var probe = await runner.ProbeAsync(Launch(AttendedLaunchKind.Probe, plant.Executable, digest, sid), default);
            var seen = plant.Reports.Single();
            Require(probe.Stop is { Status: TurnStatus.Denied, DiagnosticCode: AttendedSeats.BillingUnverifiedCode } &&
                watch.Elapsed >= TimeSpan.FromSeconds(SeatJob.AttendedProbeSeconds - 1) && watch.Elapsed < TimeSpan.FromSeconds(SeatJob.AttendedProbeSeconds + 30) &&
                Exited(seen.Pid) && !Directory.Exists(seen.Cwd),
                "attended drill: a probe past its " + SeatJob.AttendedProbeSeconds + " s bound is refused as unverified and ended");
        }

        // 5. Output beyond the bounds.
        using (var plant = new Plant(stage, fixture, "flood"))
        {
            var probe = await runner.ProbeAsync(Launch(AttendedLaunchKind.Probe, plant.Executable, digest, sid), default);
            Require(probe.Stop is null && probe.Overflow && probe.Stdout.Length == AttendedLoginProbe.MaxBytes &&
                AttendedLoginProbe.Read(NativeFamily.Claude, probe.ExitCode, probe.Stdout, probe.Stderr, probe.Overflow, new byte[32]).State == AttendedLoginState.Unverified,
                "attended drill: probe output past 16 KiB is cut and unverified");
            var turn = await runner.TurnAsync(Launch(AttendedLaunchKind.Turn, plant.Executable, digest, sid, input), default);
            Require(turn.Status == TurnStatus.Failed && turn.Answer is null, "attended drill: a transcript past its bound is refused");
        }

        // 6. Through the seat: exactly one probe and one turn on success, and nothing from status.
        using (var plant = new Plant(stage, fixture, "answer"))
        {
            string holds = Path.Combine(Path.GetTempPath(), "attended-holds-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(holds);
            try
            {
                var key = SeatHoldKey.Create(NativeSeatProvider.Claude, sid);
                SeatUsageHoldFile.Initialize(holds, key);
                var agent = Guid.NewGuid();
                var seat = Seat(plant, sid, digest, agent, SeatUsageHoldFile.Open(holds, key), runner);
                var status = await seat.StatusAsync(default);
                Require(status.Availability == NativeSeatAvailability.Ready && plant.Reports.Length == 0, "attended drill: status starts no process");
                var result = await seat.InvokeAsync(Turn(agent), default);
                var reports = plant.Reports;
                Require(result.Status == TurnStatus.Success && reports.Length == 2 && reports[0].Probe && !reports[1].Probe &&
                    SeatUsageHoldFile.Open(holds, key).Read() is { Held: false, Pending.Count: 0 },
                    "attended drill: a successful turn starts exactly one probe and one turn process, and ends its launch");
            }
            finally { Directory.Delete(holds, true); }
        }

        // 6a. #176: the seat's record names each client while it is still suspended, and a later host does not take the launch as ended.
        using (var plant = new Plant(stage, fixture, "answer"))
        using (var record = new WindowsLaunchRecord(NativeSeatProvider.Claude, sid))
        {
            var agent = Guid.NewGuid();
            var hold = record.Open();
            var recorder = hold.Recorder(SeatLaunches.Probe);
            var noted = new List<(int Pid, bool First)>();
            var recording = new WindowsAttendedRunner(ordinaryTokenOnly: false, recorder: recorder with { Started = pid =>
            {
                recorder.Started(pid);
                // A client that could run would have reported by then.
                Thread.Sleep(TimeSpan.FromSeconds(1));
                noted.Add(((int)pid, plant.Reports.Length == noted.Count && record.Names(pid, "claude.exe") && !record.Ended));
            } });
            var result = await Seat(plant, sid, digest, agent, hold, recording).InvokeAsync(Turn(agent), default);
            Require(result.Status == TurnStatus.Success && noted.Count == 2 && noted.All(n => n.First) && plant.Reports.Select(r => r.Pid).SequenceEqual(noted.Select(n => n.Pid)),
                "attended drill: the probe's and the turn's client each stood in the seat's record before it had done anything, and did not count as ended");
            Require(record.Processes is null && hold.Read() is { Held: false, Pending.Count: 0 }, "attended drill: the end of the turn leaves no launch and no process in the record");
            // The production seat is composed with the same recorder. That starts nothing, and no turn is asked of it.
            var production = record.Open();
            _ = AttendedSeats.Create(new(NativeFamily.Claude, agent, Guid.NewGuid(), "stand-in", plant.Executable, null), production, (_, _) => ValueTask.FromResult(false), _ => false);
            WindowsLaunchRecord.Begin(production);
            Require(record.Processes is [], "attended drill: the production seat records the clients it starts");
        }

        // 6b. A client that the record does not take never runs.
        using (var plant = new Plant(stage, fixture, "answer"))
        {
            int suspended = 0;
            var refused = await new WindowsAttendedRunner(ordinaryTokenOnly: false, recorder: new(pid => { suspended = (int)pid; throw new InvalidDataException("synthetic record failure"); }, _ => { }))
                .TurnAsync(Launch(AttendedLaunchKind.Turn, plant.Executable, digest, sid, input), default);
            Require(refused is { Status: TurnStatus.Denied, DiagnosticCode: "runtime.attestation_failed", Answer: null } && suspended != 0 && Exited(suspended) && plant.Reports.Length == 0,
                "attended drill: a client that the record does not take is ended while it is still suspended, and the turn is refused");
        }

        // 6c. The host is ended while its client runs, as by a crash. What comes after it may end the launch once the client has gone.
        using (var plant = new Plant(stage, fixture, "hold"))
        using (var record = new WindowsLaunchRecord(NativeSeatProvider.Claude, sid))
        {
            using var host = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false,
                ArgumentList = { "--fixture-attended-host", record.Folder, plant.Executable, digest } }) ?? throw new IOException("The drill's second host did not start");
            try
            {
                var watch = Stopwatch.StartNew();
                Report? seen = null;
                while (seen is null && watch.Elapsed < TimeSpan.FromSeconds(60) && !host.HasExited)
                {
                    await Task.Delay(100);
                    seen = plant.Reports.FirstOrDefault(r => r.Child != 0);
                }
                if (seen is null) throw new InvalidDataException("attended drill: the second host's client never reported; the host " + (host.HasExited ? "exited with " + host.ExitCode : "still ran"));
                using var client = Process.GetProcessById(seen.Pid);
                using var descendant = Process.GetProcessById(seen.Child);
                _ = client.SafeHandle; _ = descendant.SafeHandle; // Both stay the same processes, whatever becomes of their numbers.
                Require(await record.NamesAsync("claude.exe", seen.Pid, seen.Child) && !record.Ended && !client.HasExited,
                    "attended drill: a second host's running client and its descendant stand in the record, and the launch does not count as ended");
                host.Kill();
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
                Require(await record.EndAsync(TimeSpan.FromSeconds(30)) && client.WaitForExit(5000) && descendant.WaitForExit(5000),
                    "attended drill: after that host was killed its launch could be ended in the record, and its client and descendant had gone");
                await WindowsLaunchRecord.RemoveAsync(() => Directory.Delete(seen.Cwd, true));
            }
            finally { if (!host.HasExited) host.Kill(entireProcessTree: true); }
        }

        // 6d. Windows cannot finish ending a descendant whose client has gone. The turn is Unknown, and the launch stays until the descendant has
        // gone too. hold: the turn is cancelled. own-job: the client answers and exits, and Windows ends the descendant with the client's own job.
        foreach (string scenario in new[] { "hold", "own-job" })
        using (var plant = new Plant(stage, fixture, scenario))
        using (var record = new WindowsLaunchRecord(NativeSeatProvider.Claude, sid))
        {
            using var cts = new CancellationTokenSource();
            var hold = record.Open();
            var steps = new List<SeatCleanup>();
            var recorder = hold.Recorder(SeatLaunches.Probe);
            Process? client = null;
            // The record refuses the client's processes while the client runs. So only a look after its end can bring the descendant in.
            var recording = new WindowsAttendedRunner(ordinaryTokenOnly: false, steps.Add, recorder with { Joined = pids =>
            {
                if (client is not { HasExited: true }) throw new IOException("synthetic record failure");
                recorder.Joined(pids);
            } });
            WindowsLaunchRecord.Begin(hold);
            var running = recording.TurnAsync(Launch(AttendedLaunchKind.Turn, plant.Executable, digest, sid, input), cts.Token);
            var watch = Stopwatch.StartNew();
            Report? seen = null;
            while (seen is null && watch.Elapsed < TimeSpan.FromSeconds(60) && !running.IsCompleted)
            {
                await Task.Delay(100);
                seen = plant.Reports.FirstOrDefault(r => r.Child != 0);
            }
            if (seen is null) throw new InvalidDataException("attended drill: the client never reported its descendant");
            using var descendant = Process.GetProcessById(seen.Child);
            _ = descendant.SafeHandle;
            using var leader = Process.GetProcessById(seen.Pid);
            _ = leader.SafeHandle;
            client = leader;
            bool refused = !record.Names((uint)seen.Child, "claude.exe");
            using (var stuck = await StuckProcess.HoldAsync(seen.Child))
            {
                if (scenario == "hold") cts.Cancel();
                var result = await running.WaitAsync(TimeSpan.FromSeconds(60));
                Require(result is { Status: TurnStatus.Unknown, DiagnosticCode: "runtime.cleanup_unverified", Answer: null } && stuck.Stuck && Exited(seen.Pid) &&
                    steps.FirstOrDefault()?.Step == "wait for the job's last process",
                    $"attended drill/{scenario}: a descendant that Windows cannot finish ending leaves the turn {result.Status} ({result.DiagnosticCode ?? "ok"}); reported: {string.Join("; ", steps.Select(s => $"{s.Step}, Win32 {s.Code}"))}");
                Require(refused && record.Names((uint)seen.Child, "claude.exe") && !record.Ended && !await record.EndAsync(TimeSpan.FromSeconds(1)),
                    $"attended drill/{scenario}: a look after the client's end brought that descendant into the record, and its launch cannot be ended although the client has gone");
            }
            Require(descendant.WaitForExit(5000) && await record.EndAsync(TimeSpan.FromSeconds(30)), $"attended drill/{scenario}: once the descendant has gone the launch can be ended");
            if (Directory.Exists(seen.Cwd)) await WindowsLaunchRecord.RemoveAsync(() => Directory.Delete(seen.Cwd, true));
        }

        // 7. The production platform reads the machine without starting anything.
        var platform = new WindowsAttendedPlatform();
        Require(platform.Contained && platform.Digest(fixture) == digest && platform.Digest(fixture) == digest && platform.Digest(stage) is null &&
            platform.Digest(fixture + ".missing") is null && string.Equals(platform.Token().Sid, sid, StringComparison.OrdinalIgnoreCase),
            "attended drill: the production platform hashes the executable, refuses folders and missing files, and reads this token");
        // Its policy probe sees a planted Claude managed-settings folder (this runner is disposable), and nothing once it is gone.
        WindowsPolicyPlant.RequireNone(sid, "before the attended policy check");
        Require(platform.Policy(NativeFamily.Claude, sid) is null, "attended drill: the production policy probe finds no managed source on a clean runner");
        using (var planted = WindowsPolicyPlant.SettingsDirectory())
            Require(platform.Policy(NativeFamily.Claude, sid) is { State: ManagedSourceState.Present } found && found.Source.Reason == planted.Reason,
                "attended drill: the production policy probe sees a planted " + planted.Reason);
        Require(platform.Policy(NativeFamily.Claude, sid) is null, "attended drill: the planted policy is removed again"); 
    }
}
