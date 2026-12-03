using System.Diagnostics;
using Poe.Contracts;

namespace Poe.Runtime.Linux;

internal sealed class CleanupUnverifiedException(Exception cause) : IOException("Transient unit cleanup could not be verified", cause);

// A host constructs one binding after authorization. The request cannot specify a command or profile.
public sealed class LinuxTurnLauncher : ITurnLauncher
{
    readonly Guid room;
    readonly AgentRegistration enrolled;
    readonly Func<TurnRequest, TimeSpan, CancellationToken, Task<TurnResult>> dispatch;
    readonly TimeProvider clock;
    public LinuxTurnLauncher(Guid roomId, AgentRegistration registration)
        : this(roomId, registration, RunFixtureAsync, TimeProvider.System) { }

    internal LinuxTurnLauncher(Guid roomId, AgentRegistration registration,
        Func<TurnRequest, TimeSpan, CancellationToken, Task<TurnResult>> dispatch, TimeProvider clock)
    {
        if (roomId == Guid.Empty || registration is null) throw new ContractException(ErrorCode.InvalidInput);
        registration.Validate();
        room = roomId; enrolled = registration; this.dispatch = dispatch; this.clock = clock;
    }

    public async Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation)
    {
        if (registration is null || request is null) throw new ContractException(ErrorCode.InvalidInput);
        registration.Validate(); request.Validate();
        if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled);
        var remaining = request.DeadlineUtc - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) return Stop(TurnStatus.TimedOut);
        if (!enrolled.Enabled || enrolled.PolicyStatus != Entitlement.Permitted ||
            enrolled.ExecutionProfile != "fixture.linux" || enrolled.ModelId != "synthetic-v1" ||
            registration.AgentId != enrolled.AgentId || registration.ProviderId != enrolled.ProviderId ||
            registration.ModelId != enrolled.ModelId || registration.ExecutionProfile != enrolled.ExecutionProfile ||
            !registration.Enabled || registration.PolicyStatus != Entitlement.Permitted ||
            !registration.Capabilities.SequenceEqual(enrolled.Capabilities) ||
            enrolled.Capabilities.Any(c => c != Capability.StructuredResponse) ||
            request.RoomId != room || request.AgentId != enrolled.AgentId || request.Mode != RoomMode.Roundtable ||
            request.AllowedCapabilities.Any(c => !enrolled.Capabilities.Contains(c))) return Stop(TurnStatus.Denied);
        var budget = TimeSpan.FromSeconds(RoomLimits.Pilot.TurnTimeoutSeconds);
        if (remaining > budget) remaining = budget;
        var started = clock.GetTimestamp();
        using var deadline = new CancellationTokenSource(remaining, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token);
        try
        {
            var result = await dispatch(request, remaining, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (clock.GetElapsedTime(started) >= remaining) return Stop(TurnStatus.TimedOut);
            result.Validate();
            return result;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        { return Stop(cancellation.IsCancellationRequested ? TurnStatus.Cancelled : TurnStatus.TimedOut); }
        catch (CleanupUnverifiedException) { return new(TurnStatus.Unknown, null, null, "runtime.cleanup_unverified", []); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ContractException)
        {
            if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled);
            if (deadline.IsCancellationRequested || clock.GetElapsedTime(started) >= remaining) return Stop(TurnStatus.TimedOut);
            return Stop(TurnStatus.Denied);
        }
    }

    static TurnResult Stop(TurnStatus status) => new(status, null, null, status switch {
        TurnStatus.Cancelled => "runtime.cancelled", TurnStatus.TimedOut => "runtime.deadline", _ => "runtime.denied"
    }, []);

    static Task<TurnResult> RunFixtureAsync(TurnRequest request, TimeSpan remaining, CancellationToken ct) =>
        RunUnitAsync(request, remaining, ct, Guid.NewGuid(), hold: false);

    internal static async Task<TurnResult> RunUnitAsync(TurnRequest request, TimeSpan remaining, CancellationToken ct, Guid nonce, bool hold)
    {
        ct.ThrowIfCancellationRequested();
        if (!Sandbox.Supported()) return Stop(TurnStatus.Denied);
        using var proc = Process.Start(Sandbox.Turn(nonce, remaining, hold)) ?? throw new IOException("Unit launch failed");
        var drain = proc.StandardError.BaseStream.CopyToAsync(Stream.Null);
        bool finished = false;
        FileStream? kill = null;
        try
        {
            var ready = new byte[1];
            await proc.StandardOutput.BaseStream.ReadExactlyAsync(ready, ct);
            if (ready[0] != Sandbox.Ready || !Sandbox.LimitsEnforced(Sandbox.Cgroup(nonce)))
                throw new IOException("Kernel resource limits were not verified");
            // Pin this specific kernel group before handing the worker its first frame.
            kill = new FileStream(Path.Combine(Sandbox.Cgroup(nonce), "cgroup.kill"), FileMode.Open,
                FileAccess.Write, FileShare.ReadWrite, bufferSize: 1);
            // While the coordinator owns this pipe the worker can run. Closing it also stops an interrupted fixture.
            await TurnFrame.WriteAsync(proc.StandardInput.BaseStream, request, ct);
            var reply = await TurnFrame.ReadAsync<TurnResult>(proc.StandardOutput.BaseStream, ct);
            if (await proc.StandardOutput.BaseStream.ReadAsync(new byte[1], ct) != 0) throw new ContractException(ErrorCode.InvalidInput);
            await proc.WaitForExitAsync(ct);
            await drain.WaitAsync(ct);
            if (proc.ExitCode != 0) return Stop(TurnStatus.Denied);
            finished = true;
            return reply;
        }
        finally
        {
            try
            {
                if (!finished && kill != null)
                {
                    try { kill.WriteByte((byte)'1'); kill.Flush(); }
                    catch (IOException) { /* A finished/collected unit may already be gone. Verify below. */ }
                }
            }
            finally
            {
                kill?.Dispose();
                try { proc.StandardInput.Close(); }
                catch (IOException) when (!finished) { /* Continue to the unit stop on a broken pipe. */ }
            }
            try
            {
                if (!finished)
                {
                    // Before readiness no turn has been released. Close the creator and stop any queued unit.
                    try { if (!proc.HasExited) proc.Kill(); }
                    catch (InvalidOperationException) when (proc.HasExited) { }
                    finally { await StopUnitAsync(nonce); }
                    await Task.WhenAll(proc.WaitForExitAsync(), drain).WaitAsync(TimeSpan.FromSeconds(3));
                }
                await VerifyCollectedAsync(nonce);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException or System.ComponentModel.Win32Exception or InvalidOperationException)
            { throw new CleanupUnverifiedException(error); }
        }
    }

    static async Task VerifyCollectedAsync(Guid nonce)
    {
        string group = Sandbox.Cgroup(nonce);
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            // The unit has exited or systemctl stop has acknowledged it. Some systemd/kernel
            // combinations leave the empty leaf behind after SIGKILL. populated is recursive;
            // rmdir is non-recursive and the kernel also refuses a live/non-leaf cgroup.
            try
            {
                if (File.ReadAllLines(Path.Combine(group, "cgroup.events")).Contains("populated 0"))
                    Directory.Delete(group, recursive: false);
            }
            catch (FileNotFoundException) when (!Directory.Exists(group)) { return; }
            catch (DirectoryNotFoundException) { return; }
            catch (IOException) when (elapsed.Elapsed < TimeSpan.FromSeconds(5)) { }
            // Check the directory itself; a missing control file alone never proves collection.
            try { _ = File.GetAttributes(group); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            if (elapsed.Elapsed > TimeSpan.FromSeconds(5)) throw new IOException("Turn cgroup still exists");
            await Task.Delay(40);
        }
    }

    static async Task StopUnitAsync(Guid nonce)
    {
        var info = Sandbox.StartInfo("/usr/bin/systemctl");
        foreach (var arg in new[] { "--system", "--no-ask-password", "stop", "poe-rooms-turn-" + nonce.ToString("N") + ".service" }) info.ArgumentList.Add(arg);
        using var ctl = Process.Start(info) ?? throw new IOException("Cannot stop fixture unit");
        ctl.StandardInput.Close();
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await Task.WhenAll(ctl.StandardOutput.BaseStream.CopyToAsync(Stream.Null, bound.Token),
                ctl.StandardError.BaseStream.CopyToAsync(Stream.Null, bound.Token), ctl.WaitForExitAsync(bound.Token));
        }
        catch (OperationCanceledException) { if (!ctl.HasExited) ctl.Kill(); throw new IOException("Unit cleanup timed out"); }
        // systemctl stop returns 5 for an already collected transient unit.
        if (ctl.ExitCode is not (0 or 5)) throw new IOException("Unit cleanup failed");
    }
}
