using System.Security.AccessControl;
using System.Security.Principal;
using Poe.Contracts;
using Poe.Memory;
using Poe.Memory.Host;

internal sealed class Fixture : IMemoryAuthority, IDisposable
{
    public readonly string DirectoryPath = PrivateDirectory();
    public readonly string ControlDirectory = PrivateDirectory();
    public readonly Witness Freshness = new(new(Guid.NewGuid(), 0));
    public readonly ManualClock Clock = new();
    public readonly Guid Session = Guid.NewGuid();
    public readonly Room Origin, Destination;
    public readonly MemoryRevision.Observed Source;
    public readonly Candidate Candidate;
    public OperatorGrant Owner;
    public TurnGrant Current;
    public OperatorAction? Forbidden;

    static string PrivateDirectory()
    {
        var dir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), $"poe-c14-{Guid.NewGuid():N}"));
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            dir.Create(acl);
        }
        else Directory.CreateDirectory(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return dir.FullName;
    }

    public Fixture()
    {
        var agent = new AgentRegistration(Guid.NewGuid(), Guid.NewGuid(), "fixture", [], "fixture", true, Entitlement.Permitted);
        Origin = new Room(Guid.NewGuid(), Guid.NewGuid(), "source", RoomMode.Roundtable, RoomState.Running, 1, Clock.GetUtcNow(),
            [new(agent.AgentId, "author"), new(Guid.NewGuid(), "reviewer")], RoomLimits.Pilot,
            Classification.Restricted, "fixture-v1", Visibility.Room, [agent.ProviderId]);
        Destination = Origin with { RoomId = Guid.NewGuid(), Title = "destination" };
        Owner = new(Guid.NewGuid(), new(Guid.NewGuid()), Origin, Classification.Restricted);
        var turn = new TurnRequest(Destination.RoomId, Guid.NewGuid(), agent.AgentId, 1, TurnPurpose.InitialAssessment,
            Destination.Mode, "author", new([], false, null), Clock.GetUtcNow().AddDays(30), []);
        Current = new(turn, Destination, agent, Classification.Restricted);
        var message = new Message(Guid.NewGuid(), Origin.RoomId, 1, SenderKind.Agent, agent.AgentId, [], MessageKind.Evidence,
            null, null, Clock.GetUtcNow(), "cedar survey evidence", [], "provider", Visibility.Room);
        Source = new(Origin, message, 1, SourceChannel.Visible, true);
        var today = DateOnly.FromDateTime(Clock.GetUtcNow().UtcDateTime);
        Candidate = new(Guid.NewGuid(), NoteKind.Evidence, message.MessageId, 1, 0, message.Content, agent.ProviderId,
            true, today.AddDays(4), today.AddDays(7));
    }

    public OperatorGrant? ResolveOperator(Guid session, OperatorAction action) =>
        session == Session && action != Forbidden ? Owner : null;
    public TurnGrant? ResolveTurn(Guid turn) => turn == Current.Turn.TurnId ? Current : null;
    public ProjectMemoryHost Start(params MemoryRevision[] sources) =>
        ProjectMemoryHost.Start(true, DirectoryPath, ControlDirectory, () => sources, this, Freshness, Clock)!;
    public Packet Recall(ProjectMemoryHost host) => Wire.Decode<Packet>(host.Recall(Current.Turn.TurnId, "cedar")!);
    public void Publish(ProjectMemoryHost host, Candidate proposal) =>
        host.Promote(Session, host.Approve(Session, proposal), proposal);
    public void Dispose() { Directory.Delete(DirectoryPath, true); Directory.Delete(ControlDirectory, true); }
}

internal sealed class ManualClock : TimeProvider
{
    internal DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddYears(60);
    internal bool ReadUnavailable;
    public Action? AfterRead;
    public override DateTimeOffset GetUtcNow()
    {
        if (ReadUnavailable) throw new IOException("Trusted fixture clock unavailable");
        var observed = Now;
        var callback = AfterRead;
        AfterRead = null;
        callback?.Invoke();
        return observed;
    }
    internal FixtureTimer? Timer;
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        Timer = new(callback, state, dueTime, period);
}

internal sealed class FixtureTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period) : ITimer
{
    internal TimeSpan Due = due, Period = period;
    internal bool Disposed;
    internal void FireQueued() => callback(state);
    public bool Change(TimeSpan dueTime, TimeSpan period)
    {
        if (Disposed) return false;
        Due = dueTime;
        Period = period;
        return true;
    }
    public void Dispose() => Disposed = true;
    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
}

internal sealed class Witness(MemoryCheckpoint initial) : IMemoryFreshness
{
    public MemoryCheckpoint? Current = initial;
    public bool UnavailableOnAdvance, DropAdvance, LoseReply, FailFinalize;
    public bool ReadUnavailable;
    public Action? OnRead;
    public Action<MemoryCheckpoint, MemoryCheckpoint>? BeforeAdvance;
    public MemoryCheckpoint? Read()
    {
        OnRead?.Invoke();
        return ReadUnavailable ? throw new IOException("Fixture witness read unavailable") : Current;
    }
    public void Advance(MemoryCheckpoint expected, MemoryCheckpoint next)
    {
        if (UnavailableOnAdvance || (FailFinalize && next.Phase == MemoryCheckpointPhase.Committed)) throw new IOException("Fixture checkpoint unavailable");
        BeforeAdvance?.Invoke(expected, next);
        if (Current != expected || !expected.CanAdvanceTo(next))
            throw new InvalidOperationException("Stale fixture checkpoint");
        if (!DropAdvance) Current = next;
        if (LoseReply) throw new IOException("Fixture lost acknowledgement after reserving");
    }
}
