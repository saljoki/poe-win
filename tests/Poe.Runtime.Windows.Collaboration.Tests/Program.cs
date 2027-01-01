using System.Buffers.Binary;
using Poe.Contracts;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

internal static class Program
{
    static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 0) { await PortableChecks(); await SeatPortableChecks.Run(Require); await RevisionChecks.Run(Require); await ActivationChecks.Run(Require); await ToolSeatChecks.Run(Require); await ContainedChecks.Run(Require); await NativeSeatChecks.Run(Require); await SeatLaunchChecks.Run(Require); await AttendedSeatChecks.Run(Require); QualificationEvidence.Run(Require); WindowsCaptureEvidence.Run(Require); ClaudeCaptureReduction.Run(Require); CodexCaptureReduction.Run(Require); CodexCaptureEvidence.Run(Require); CodexAuthorEvidence.Run(Require); CaptureWait.Run(Require); DrillChecks.Run(Require); return 0; }
            if (args is ["--seat-scratch"] && OperatingSystem.IsWindows()) { await WindowsSeatDrill.RunScratch(); return 0; }
            if (args is ["--seat-boundary"] && OperatingSystem.IsWindows()) { await WindowsSeatDrill.Run(); return 0; }
            if (args is ["--attended-drill"] && OperatingSystem.IsWindows()) { await WindowsAttendedDrill.Run(); return 0; }
            if (args is ["--claude-windows-capture", var package, var output] && OperatingSystem.IsWindows()) return await ClaudeWindowsCapture.Run(package, output);
            if (args is ["--codex-windows-capture", var codexPackage, var codexOutput] && OperatingSystem.IsWindows()) return await CodexWindowsCapture.Run(codexPackage, codexOutput);
            if (args is ["--codex-author-windows-capture", var authorPackage, var authorOutput] && OperatingSystem.IsWindows()) return await CodexAuthorWindowsCapture.Run(authorPackage, authorOutput);
            if (args is ["--fixture-seat-worker",var family,var ticket,var metrics] && OperatingSystem.IsWindows())
                return await WindowsSeatDrill.Worker(family,ticket,metrics);
            if (args is ["--fixture-attended-host", var holds, var client, var digest] && OperatingSystem.IsWindows())
                return await WindowsAttendedDrill.Host(holds, client, digest);
            if (args is ["--fixture-job-owner"] && OperatingSystem.IsWindows()) return WindowsJobDrill.Owner();
            if (args is ["--disposable-windows"] && OperatingSystem.IsWindows())
            {
                await WindowsChecks.Run();
                return 0;
            }
            Console.Error.WriteLine("Use no arguments for portable checks. Native --disposable-windows, --seat-boundary, --seat-scratch, --attended-drill, --claude-windows-capture, --codex-windows-capture and --codex-author-windows-capture <package.tgz> <output> require elevated disposable Windows.");
            return 2;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"FAIL {e.GetType().Name}: {e.Message}");
            return 1;
        }
    }

    internal static byte[] Frame(int declared, byte[] payload)
    {
        byte[] frame = new byte[sizeof(int) + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, declared);
        payload.CopyTo(frame, sizeof(int));
        return frame;
    }

    sealed class Fragmented(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancel = default) =>
            base.ReadAsync(destination[..Math.Min(359, destination.Length)], cancel);
    }

    sealed class BlockedRead(byte[] first) : MemoryStream(first)
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> bytes, CancellationToken cancel = default)
        {
            if (Position < Length) return await base.ReadAsync(bytes, cancel);
            Waiting.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancel);
            throw new InvalidOperationException("Unreachable");
        }
    }

    // An early negative read can pass simply because a later ACL has not yet
    // been installed. Every reader must observe the final set of grants.
    internal static void ProbeFinalGrants<T>(IReadOnlyList<T> pairs,Action<T> grant,Action<T> probe)
    {
        foreach (var pair in pairs) grant(pair);
        foreach (var pair in pairs) probe(pair);
    }

    static async Task PortableChecks()
    {
        var owners=new HashSet<string>(StringComparer.Ordinal);
        var simulatedGrants=new HashSet<(string Reader,string Owner)>();
        var views=new List<int>();
        var leaks=new List<(string Reader,string Owner)>();
        ProbeFinalGrants(new[]{"room-a-author","room-a-peer","room-b-author"},owner=>
        {
            owners.Add(owner);
            simulatedGrants.Add((owner,owner));
            if (owner=="room-b-author") simulatedGrants.Add(("room-a-author",owner));
        },reader=>
        {
            views.Add(owners.Count);
            leaks.AddRange(simulatedGrants.Where(g=>g.Reader==reader && g.Owner!=reader));
        });
        Require(views.SequenceEqual([3,3,3]) && leaks.SequenceEqual([("room-a-author","room-b-author")]),
            "every SID probes final grants and detects a late cross-room read in the portable matrix");

        var command = new RoomCommand(1, Guid.NewGuid());
        byte[] encoded = Wire.Encode(command);
        foreach (int size in new[] {encoded.Length, Wire.MaxFrameBytes})
        {
            var payload = new byte[size];
            Array.Fill(payload, (byte)' ');
            encoded.CopyTo(payload, 0);
            using var stream = new Fragmented(Frame(size, payload));
            Require(await RoomPipeFrame.ReadAsync<RoomCommand>(stream, default) == command && stream.Position == stream.Length,
                "fragmented v1 frame at size " + size);
        }
        foreach (int size in new[] {0, -1, Wire.MaxFrameBytes + 1, int.MaxValue})
        {
            using var stream = new Fragmented(Frame(size, [0]));
            try { await RoomPipeFrame.ReadAsync<RoomCommand>(stream, default); }
            catch (ContractException e) when (e.Code == (size > 0 ? ErrorCode.TooLarge : ErrorCode.InvalidInput))
            { Require(stream.Position == sizeof(int), "refuse length " + size + " before reading payload"); continue; }
            throw new Exception("Accepted invalid frame length");
        }
        foreach (byte[] bytes in new[] {new byte[3], Frame(4, new byte[3])})
        {
            using var stream = new Fragmented(bytes);
            try { await RoomPipeFrame.ReadAsync<RoomCommand>(stream, default); }
            catch (EndOfStreamException) { Console.WriteLine("PASS truncated " + (bytes.Length == 3 ? "header" : "body")); continue; }
            throw new Exception("Accepted truncated frame");
        }
        using (var invalid = new Fragmented(Frame(1, [0xff])))
        {
            try { await RoomPipeFrame.ReadAsync<RoomCommand>(invalid, default); throw new Exception("Accepted invalid contract"); }
            catch (ContractException e) when (e.Code == ErrorCode.InvalidInput) { Require(true, "framing validates payload against v1"); }
        }
        foreach (var partial in new[] { Array.Empty<byte>(), Frame(4, [42]) })
        {
            using var deadline = new CancellationTokenSource();
            using var blocked = new BlockedRead(partial);
            var pending = RoomPipeFrame.ReadAsync<RoomCommand>(blocked, deadline.Token);
            await blocked.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Require(!pending.IsCompleted, "read blocked on " + (partial.Length == 0 ? "header" : "body"));
            deadline.CancelAfter(TimeSpan.FromMilliseconds(50));
            try { await pending.WaitAsync(TimeSpan.FromSeconds(4)); throw new Exception("Deadline ignored"); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            { Require(true, "in-flight " + (partial.Length == 0 ? "header" : "body") + " read cancelled by deadline"); }
        }
        var agent = Guid.NewGuid();
        var room = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        Message Msg(int seq, int characters) => new(Guid.NewGuid(),room,seq,SenderKind.Agent,agent,[],MessageKind.Review,null,null,
            now,new string('a', characters),[],"fixture",Visibility.Room);
        var messages = new[] { Msg(1,Wire.MaxTextBytes),Msg(2,Wire.MaxTextBytes),Msg(3,Wire.MaxTextBytes),Msg(4,1) };
        var request = new TurnRequest(room,Guid.NewGuid(),agent,1,TurnPurpose.InitialAssessment,RoomMode.Roundtable,"author",
            new([..messages],false,null),now.AddMinutes(5),[]);
        int low=1, high=Wire.MaxTextBytes;
        while (low<high)
        {
            int mid=(low+high+1)/2;
            messages[3]=messages[3] with {Content=new string('a',mid)};
            try { new ContextSnapshot([..messages],false,null).Validate();low=mid; }
            catch (ContractException e) when(e.Code==ErrorCode.TooLarge) { high=mid-1; }
        }
        messages[3]=messages[3] with {Content=new string('a',low)};
        request=request with {Context=new([..messages],false,null)};
        var wire=Wire.Encode(request);
        using (var full=new Fragmented(Frame(wire.Length,wire)))
            Require(wire.Length>65536 && (await RoomPipeFrame.ReadAsync<TurnRequest>(full,default)).TurnId==request.TurnId,
                "frozen turn with full context exceeds 64 KiB and fits IPC");

        ITurnLauncher launcher=new WindowsTurnLauncher();
        var registration=new AgentRegistration(agent,Guid.NewGuid(),"test",[],"fixture",true,Entitlement.Permitted);
        Require((await launcher.LaunchAsync(registration,request,default)).Status==TurnStatus.Denied,"even a permitted registration requires a verified boundary");
        Require((await launcher.LaunchAsync(registration,request with {DeadlineUtc=now.AddMinutes(-1)},default)).Status==TurnStatus.TimedOut,"expired turn refuses before launch");
        Require((await launcher.LaunchAsync(registration,request,new CancellationToken(true))).Status==TurnStatus.Cancelled,"cancelled turn refuses before launch");
    }

    internal static void Require(bool passed, string check)
    {
        if (!passed) throw new InvalidDataException(check);
        Console.WriteLine("PASS " + check);
    }
}
