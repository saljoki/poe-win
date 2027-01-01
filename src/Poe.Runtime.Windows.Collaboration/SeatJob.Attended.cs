using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

// #190: the attended runner. It runs in the operator's own desktop host, as the operator, so the client finds its own sign-in
// in the operator's profile. What it keeps from the isolated seat: the executable pinned and hashed under an open handle, an
// allow-listed environment, a fresh private scratch as working directory, creation suspended inside a kill-on-close job with
// process and memory limits, attestation before resume, bounded output, and termination of the whole tree on every path.
// What it cannot keep: a separate account. desktop-providers.md lists the residual risks of same-user execution.
[SupportedOSPlatform("windows")]
internal sealed class WindowsAttendedRunner(bool ordinaryTokenOnly = true, Action<SeatCleanup>? unproven = null,
    SeatLaunchRecorder? recorder = null) : IAttendedRunner
{
    // ordinaryTokenOnly is false only in the elevated CI drill, which then proves the process mechanics, not the token rule. Only that drill
    // gives unproven. recorder is given each client's process while it is still suspended. If it throws, the client never runs.
    public Task<AttendedProbeOutput> ProbeAsync(AttendedLaunch launch, CancellationToken cancellation) =>
        SeatJob.AttendedProbeAsync(launch, ordinaryTokenOnly, unproven, recorder, cancellation);
    public Task<TurnResult> TurnAsync(AttendedLaunch launch, CancellationToken cancellation) =>
        SeatJob.AttendedTurnAsync(launch, ordinaryTokenOnly, unproven, recorder, cancellation);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsAttendedPlatform : IAttendedPlatform
{
    readonly object gate = new();
    (string Path, long Length, DateTime Written, string Digest)? cached;

    public bool Contained => Environment.Is64BitProcess;
    public AttendedToken Token() => SeatJob.CurrentAttendedToken();

    public ManagedPolicyFinding? Policy(NativeFamily family, string operatorSid) =>
        ManagedPolicy.InspectAttended(family, new WindowsManagedPolicyProbe(operatorSid));

    // Status hashes a client of several hundred MiB, so the digest is cached by path, length and write time. A launch never
    // uses this: it hashes the file again under its pin.
    public string? Digest(string path)
    {
        if (!SeatJob.OnFixedDrive(path)) return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return null;
            lock (gate)
                if (cached is { } hit && hit.Path == path && hit.Length == info.Length && hit.Written == info.LastWriteTimeUtc) return hit.Digest;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)).ToLowerInvariant();
            lock (gate) cached = (path, info.Length, info.LastWriteTimeUtc, digest);
            return digest;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
    }
}

internal static partial class SeatJob
{
    internal const int AttendedProbeSeconds = 20;
    static readonly SeatLimits AttendedLimits = new();

    internal static AttendedToken CurrentAttendedToken()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var own = ObserveIdentity(identity);
        return new(own.Sid, own.Elevated, own.Admin);
    }

    // A drive-letter path on a local fixed disk. A mapped network drive or removable medium can change under a local pin.
    internal static bool OnFixedDrive(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || Path.GetPathRoot(path) is not { Length: 3 } root)
                return false;
            return new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
    }

    internal static async Task<AttendedProbeOutput> AttendedProbeAsync(AttendedLaunch launch, bool ordinary, Action<SeatCleanup>? unproven,
        SeatLaunchRecorder? recorder, CancellationToken cancel)
    {
        if (launch.Kind != AttendedLaunchKind.Probe || launch.Input.Length != 0 || !launch.Arguments.SequenceEqual(AttendedLoginProbe.Arguments(launch.Family)))
            throw new ArgumentException("Not a probe launch");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(AttendedProbeSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, timeout.Token);
        var (stop, output) = await RunAttendedAsync(launch, ordinary, unproven, recorder, linked.Token, async (stdout, stderr, exit) =>
        {
            var o = ReadBoundedAsync(stdout, AttendedLoginProbe.MaxBytes);
            var e = ReadBoundedAsync(stderr, AttendedLoginProbe.MaxBytes);
            await Task.WhenAll(o, e, exit);
            return new AttendedProbeOutput(null, await exit, (await o).Bytes, (await e).Bytes, (await o).Over || (await e).Over);
        });
        // A probe that outlives its own bound, with the turn still live, cannot verify the sign-in: refuse, never guess.
        if (stop is { Status: TurnStatus.Cancelled } && timeout.IsCancellationRequested && !cancel.IsCancellationRequested)
            stop = WindowsTurnLauncher.Stop(TurnStatus.Denied, AttendedSeats.BillingUnverifiedCode);
        return stop is not null ? AttendedProbeOutput.Stopped(stop) : output!;
    }

    internal static async Task<TurnResult> AttendedTurnAsync(AttendedLaunch launch, bool ordinary, Action<SeatCleanup>? unproven,
        SeatLaunchRecorder? recorder, CancellationToken cancel)
    {
        if (launch.Kind != AttendedLaunchKind.Turn || !launch.Arguments.SequenceEqual(NativeInvocation.Arguments(launch.Family)))
            throw new ArgumentException("Not a turn launch");
        var (stop, result) = await RunAttendedAsync(launch, ordinary, unproven, recorder, cancel,
            (stdout, stderr, exit) => NativeTranscript.CaptureAsync(launch.Family, stdout, stderr, exit, CancellationToken.None));
        return stop ?? result!;
    }

    static async Task<(byte[] Bytes, bool Over)> ReadBoundedAsync(Stream stream, int max)
    {
        var buffer = new byte[4096];
        using var kept = new MemoryStream();
        bool over = false;
        int count;
        while ((count = await stream.ReadAsync(buffer)) != 0)
        {
            int room = max - (int)kept.Length;
            if (count > room) over = true;
            if (room > 0) kept.Write(buffer, 0, Math.Min(room, count));
        }
        return (kept.ToArray(), over);
    }

    static async Task<(TurnResult? Stop, T? Value)> RunAttendedAsync<T>(AttendedLaunch launch, bool ordinary, Action<SeatCleanup>? unproven,
        SeatLaunchRecorder? recorder, CancellationToken cancel, Func<Stream, Stream, Task<int>, Task<T>> capture) where T : class
    {
        if (cancel.IsCancellationRequested) return (Cancelled(), null);
        if (!Environment.Is64BitProcess) return (Refuse(AttendedSeats.ContainmentCode), null);
        using var pins = new Pins();
        ScratchLease? lease = null;
        bool cleanupFailed = false;
        string failure = "runtime.attestation_failed";
        (TurnResult? Stop, T? Value) outcome;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var own = ObserveIdentity(identity);
            if (!string.Equals(own.Sid, launch.OperatorSid, StringComparison.OrdinalIgnoreCase) || (ordinary && (own.Elevated || own.Admin)))
                return (Refuse(AttendedSeats.IdentityUnsafeCode), null);
            string Folder(Environment.SpecialFolder name)
            {
                var value = Environment.GetFolderPath(name);
                pins.DirectoryPath(value);
                return value;
            }
            var profile = Folder(Environment.SpecialFolder.UserProfile);
            var local = Folder(Environment.SpecialFolder.LocalApplicationData);
            var roaming = Folder(Environment.SpecialFolder.ApplicationData);
            failure = AttendedSeats.ClientUnqualifiedCode;
            if (!OnFixedDrive(launch.Executable)) return (Refuse(AttendedSeats.ClientUnqualifiedCode), null);
            string digest = pins.ImageDigest(launch.Executable);
            if (!launch.Digests.Contains(digest, StringComparer.OrdinalIgnoreCase)) return (Refuse(AttendedSeats.ClientUnqualifiedCode), null);
            failure = "runtime.attestation_failed";
            lease = ScratchLease.Create(local, new SecurityIdentifier(launch.OperatorSid));
            using var scratchPin = lease.PinForExecution();
            var values = AttendedEnvironment.Build(launch.Family, Environment.GetFolderPath(Environment.SpecialFolder.Windows), profile, roaming, local, lease.Path);
            outcome = await RunAttendedInJobAsync(launch, ordinary, lease.Path, AttendedEnvironment.Block(values), pins, unproven, recorder, cancel, capture);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { outcome = (Cancelled(), null); }
        catch (Exception e) when (BoundaryFailure(e)) { outcome = (Refuse(failure), null); }
        finally
        {
            if (lease != null)
            {
                try { await lease.RemoveAsync(); }
                catch (Exception e) when (BoundaryFailure(e)) { unproven?.Invoke(SeatCleanup.Of(e)); cleanupFailed = true; }
                finally { lease.Dispose(); }
            }
        }
        return cleanupFailed ? (Unknown(), null) : outcome;
    }

    static void AttestAttended(SafeProcessHandle process, SafeFileHandle job, AttendedLaunch launch, bool ordinary)
    {
        Require(IsProcessInJob(process, job, out bool inside), "attest create-time job membership");
        Require(OpenProcessToken(process, 0xA, out var token), "open suspended process token");
        (string? Sid, bool Elevated, bool Admin, bool Unsplit) user;
        using (token)
        using (var child = new WindowsIdentity(token.DangerousGetHandle())) user = ObserveIdentity(child);
        int chars = 32768;
        var actualPath = new StringBuilder(chars);
        Require(QueryFullProcessImageNameW(process, 0, actualPath, ref chars), "read suspended process image");
        Require(QueryLimits(job, 9, out var actual, Marshal.SizeOf<JobLimits>(), 0), "read back kernel limits");
        bool allowed = string.Equals(user.Sid, launch.OperatorSid, StringComparison.OrdinalIgnoreCase) && (!ordinary || (!user.Elevated && !user.Admin)) &&
            string.Equals(actualPath.ToString(), launch.Executable, StringComparison.OrdinalIgnoreCase) && inside && actual.Basic.Flags == JobFlags &&
            actual.Basic.Active == AttendedLimits.Processes && actual.ProcessMemory == (nuint)AttendedLimits.ProcessBytes &&
            actual.JobMemory == (nuint)AttendedLimits.JobBytes;
        if (!allowed) throw new UnauthorizedAccessException("Attended attestation refused");
    }

    // startPins holds the executable and the profile folder chains read-share-only. Here they are the operator's own folders,
    // so they are released once the suspended process is attested: held for a whole turn they would refuse every rename into
    // the operator's profile, including the client's own writes to ~/.claude.json. The created process keeps its image.
    static async Task<(TurnResult? Stop, T? Value)> RunAttendedInJobAsync<T>(AttendedLaunch launch, bool ordinary, string scratch, string environment,
        IDisposable startPins, Action<SeatCleanup>? unproven, SeatLaunchRecorder? recorder, CancellationToken cancel, Func<Stream, Stream, Task<int>, Task<T>> capture) where T : class
    {
        using var job = CreateJobObjectW(0, 0);
        Require(!job.IsInvalid, "create attended job");
        var limits = new JobLimits { Basic = new BasicLimits { Flags = JobFlags, Active = AttendedLimits.Processes },
            ProcessMemory = (nuint)AttendedLimits.ProcessBytes, JobMemory = (nuint)AttendedLimits.JobBytes };
        Require(SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<JobLimits>()), "configure attended job");
        using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        cancel.ThrowIfCancellationRequested();
        var child = StartSuspended(launch.Executable, [launch.Executable, .. launch.Arguments], job, scratch, environment, input, output, error);
        using var process = child.Process;
        using var thread = child.Thread;
        using var watch = new SeatJobWatch(new ClientJob(job), recorder?.Joined);
        var exit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? writing = null;
        Task<T>? reading = null;
        (TurnResult? Stop, T? Value) outcome = (Refuse(), null);
        bool exited = false, resumed = false, clean;
        try
        {
            input.DisposeLocalCopyOfClientHandle(); output.DisposeLocalCopyOfClientHandle(); error.DisposeLocalCopyOfClientHandle();
            AttestAttended(process, job, launch, ordinary);
            startPins.Dispose();
            recorder?.Started(child.Pid);
            cancel.ThrowIfCancellationRequested();
            uint suspended = ResumeThread(thread);
            resumed = suspended != uint.MaxValue;
            Require(suspended == 1, "resume attested attended process");
            // Synchronous pipe handles: independent threads, so a child that fills stdout before reading stdin cannot block.
            reading = Task.Run(() => capture(output, error, exit.Task));
            writing = Task.Run(async () =>
            {
                try { if (launch.Input.Length > 0) await input.WriteAsync(launch.Input); }
                finally { input.Dispose(); }
            });
            if (await SeatEnding.ExitAsync(() => { watch.Look(); return ExitCode(process); }, cancel) is { } code) { exit.TrySetResult(code); exited = true; }
            else outcome = (Cancelled(), null);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { outcome = (Cancelled(), null); }
        // Before resume nothing ran: refuse. After it the client may have reached its provider: the turn failed, not refused.
        catch (Exception e) when (BoundaryFailure(e))
        { outcome = (resumed ? WindowsTurnLauncher.Stop(TurnStatus.Failed, "runtime.io_failed") : Refuse(), null); }
        finally
        {
            // Terminate even after a normal exit: a descendant can still hold a pipe or the scratch.
            clean = await StopTreeAsync(job, watch, null, unproven);
            exit.TrySetResult(1);
        }
        if (reading != null && writing != null)
        {
            var io = Task.WhenAll(writing, reading);
            try
            {
                await io.WaitAsync(TimeSpan.FromSeconds(3));
                if (exited) outcome = (null, await reading);
            }
            catch (Exception e) when (e is TimeoutException || BoundaryFailure(e))
            {
                _ = io.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                if (exited) outcome = (WindowsTurnLauncher.Stop(TurnStatus.Failed, "runtime.io_failed"), null);
            }
        }
        var said = reading is { IsCompletedSuccessfully: true } ? reading.Result as TurnResult : null;
        return SeatEnding.Replacement(clean, cancel.IsCancellationRequested, outcome.Stop ?? outcome.Value as TurnResult, said) is { } ended ? (ended, null) : outcome;
    }
}
