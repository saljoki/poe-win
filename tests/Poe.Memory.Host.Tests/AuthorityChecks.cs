using System.Collections;
using System.Diagnostics;
using System.Reflection;
using Poe.Contracts;
using Poe.Memory;
using Poe.Memory.Host;

internal static class AuthorityChecks
{
    internal static void Run(Action<bool, string> check)
    {
        RecallGrants(check);
        OperatorGrants(check);
        WithdrawnSource(check);
        LinkedParent(check);
    }

    static void Refuses<T>(Action action, Action<bool, string> check, string name) where T : Exception
    {
        try { action(); }
        catch (T) { check(true, name); return; }
        check(false, name);
    }

    sealed class StaleTurnResolver(Fixture f) : IMemoryAuthority
    {
        public OperatorGrant? ResolveOperator(Guid session, OperatorAction action) => f.ResolveOperator(session, action);
        public TurnGrant ResolveTurn(Guid claim) => f.Current;
    }

    static void RecallGrants(Action<bool, string> check)
    {
        using var f = new Fixture();
        using var host = ProjectMemoryHost.Start(true, f.DirectoryPath, f.ControlDirectory,
            () => [f.Source], new StaleTurnResolver(f), f.Freshness, f.Clock)!;
        Refuses<UnauthorizedAccessException>(() => host.Recall(Guid.NewGuid(), "cedar"), check,
            "the host rejects a resolver's valid grant for a different claimed turn");

        // Completed call handles are deliberately unreachable through the host API. Observe the store's
        // active handles here so a leaked agent session is visible even if its random ID never leaves the host.
        var store = (ProjectMemory)typeof(ProjectMemoryHost).GetField("store", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
        var handles = (IDictionary)typeof(ProjectMemory).GetField("sessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
        f.Publish(host, f.Candidate);
        int operatorHandles = handles.Count;
        check(operatorHandles == 1 && f.Recall(host).Items.Single().Note == f.Candidate.Note && handles.Count == operatorHandles,
            "successful recall releases its per-call agent handle");
        Refuses<ArgumentOutOfRangeException>(() => host.Recall(f.Current.Turn.TurnId, ""), check,
            "invalid search fails after registering the per-call agent");
        check(handles.Count == operatorHandles, "throwing recall releases its per-call agent handle");
    }

    static void OperatorGrants(Action<bool, string> check)
    {
        using var f = new Fixture();
        using var host = f.Start(f.Source);
        f.Publish(host, f.Candidate);
        var original = f.Owner;
        var proposal = f.Candidate with { Note = Guid.NewGuid() };

        f.Owner = original with { Clearance = Classification.NonSensitive };
        check(host.Export(f.Session).Length == 0, "a clearance-only change cannot reuse the former operator's clearance");
        f.Owner = original;
        check(host.Export(f.Session).Length == 1, "restoring the operator clearance permits its project export");

        f.Owner = original with { Room = original.Room with { ProjectId = Guid.NewGuid() } };
        check(host.Export(f.Session).Length == 0, "a project-only change cannot reuse the former operator's project");
        f.Owner = original;
        check(host.Export(f.Session).Length == 1, "the original project still holds its note");

        f.Owner = original with { Room = f.Destination };
        Refuses<UnauthorizedAccessException>(() => host.Approve(f.Session, proposal), check,
            "a room-only change cannot reuse the former operator's source room");
        f.Owner = original;

        var receipt = host.Approve(f.Session, proposal);
        f.Forbidden = OperatorAction.Export;
        Refuses<UnauthorizedAccessException>(() => host.Export(f.Session), check, "the resolver denies this operator action");
        f.Forbidden = null;
        Refuses<UnauthorizedAccessException>(() => host.Promote(f.Session, receipt, proposal), check,
            "a denied resolve invalidates pending receipts even when the original grant returns");
        f.Publish(host, proposal);
        check(host.Export(f.Session).Length == 2, "a fresh approval works after operator access returns");
    }

    static void WithdrawnSource(Action<bool, string> check)
    {
        using var f = new Fixture();
        using var host = f.Start(f.Source);
        var receipt = host.Approve(f.Session, f.Candidate);
        host.Observe(new MemoryRevision.Withdrawn(f.Origin.ProjectId!.Value, f.Origin.RoomId, f.Candidate.Source, 2));
        Refuses<UnauthorizedAccessException>(() => host.Approve(f.Session, f.Candidate), check,
            "a withdrawn source cannot receive a fresh approval");
        Refuses<UnauthorizedAccessException>(() => host.Promote(f.Session, receipt, f.Candidate), check,
            "a pending receipt cannot promote an already withdrawn source");
        check(host.Export(f.Session).Length == 0, "withdrawal before promotion leaves no exported note");
    }

    static void LinkedParent(Action<bool, string> check)
    {
        using var f = new Fixture();
        using var layout = new Fixture();
        var target = Path.Combine(layout.DirectoryPath, "target");
        var child = Path.Combine(target, "content");
        var link = Path.Combine(layout.DirectoryPath, "alias");
        Directory.CreateDirectory(target);
        // Preserve the fixture's real private DACL/mode. Only its parent in the supplied path is redirected.
        Directory.Move(f.DirectoryPath, child);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // A local junction is a reparse point and needs no symbolic-link privilege. All command
                // arguments are fixed literals; the fixture's private directory is the working directory.
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
                { WorkingDirectory = layout.DirectoryPath, UseShellExecute = false };
                foreach (var arg in new[] { "/d", "/c", "mklink", "/J", "alias", "target" }) start.ArgumentList.Add(arg);
                using var junction = Process.Start(start)!;
                junction.WaitForExit();
                if (junction.ExitCode != 0) throw new IOException("Cannot create the test junction");
            }
            else Directory.CreateSymbolicLink(link, target);
            Refuses<UnauthorizedAccessException>(() =>
            {
                using var host = ProjectMemoryHost.Start(true, Path.Combine(link, "content"), f.ControlDirectory,
                    () => [f.Source], f, f.Freshness, f.Clock);
            }, check, "a private content directory below a linked parent refuses startup");
            check(!Directory.EnumerateFileSystemEntries(child).Any(), "a linked parent refusal leaves the real content directory untouched");
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            Directory.Move(child, f.DirectoryPath);
        }
    }
}
