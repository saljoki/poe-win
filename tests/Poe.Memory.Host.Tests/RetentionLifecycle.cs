using Poe.Memory.Host;

internal static class RetentionLifecycle
{
    internal static void Refuses<T>(Action test, Action<bool, string> check, string name) where T : Exception
    {
        try { test(); } catch (T) { check(true, name); return; }
        throw new Exception("FAIL " + name);
    }

    internal static void Run(Action<bool, string> check)
    {
        using (var f = new Fixture())
        {
            check(ProjectMemoryHost.Start(false, f.DirectoryPath, f.ControlDirectory, null!, null!, null!, f.Clock) is null &&
                f.Clock.Timer is null && Directory.GetFileSystemEntries(f.DirectoryPath).Length == 0,
                "disabled lifecycle acquires no lease, reads no authority and creates no timer");
            Refuses<ArgumentNullException>(() => ProjectMemoryHost.Start(true, f.DirectoryPath, f.ControlDirectory,
                () => [f.Source], f, f.Freshness), check, "enabled lifecycle requires a host-supplied trusted clock");
        }
        using (var f = new Fixture())
        {
            using var h = f.Start(f.Source);
            f.Clock.ReadUnavailable = true;
            f.Clock.Timer!.FireQueued();
            check(h.Completion.IsFaulted, "timer reports loss of the trusted clock before returning");
            Refuses<IOException>(() => h.Completion.GetAwaiter().GetResult(), check, "a clock failure on the timer is observable");
            Refuses<ObjectDisposedException>(() => h.Export(f.Session), check, "loss of trusted time stops service before any checkpoint write");
            f.Clock.ReadUnavailable = false;
            using var resumed = f.Start(f.Source);
            check(resumed.Export(f.Session).Length == 0 && f.Freshness.Current!.Generation == 0,
                "reliable time and the unchanged witness permit a verified restart");
        }
        foreach (string action in new[] { "startup", "timer", "export", "recall" })
        {
            using var f = new Fixture();
            var start = f.Clock.Now.AddHours(17);
            f.Clock.Now = start;
            using (var initial = f.Start(f.Source)) f.Publish(initial, f.Candidate);
            if (action == "startup") f.Clock.Now = start.AddDays(8);
            FixtureTimer timer;
            using (var h = f.Start(f.Source))
            {
                timer = f.Clock.Timer!;
                check(timer.Due == TimeSpan.FromHours(7) && timer.Period == TimeSpan.FromDays(1),
                    "trusted UTC midnight schedules the next sweep for " + action);
                f.Clock.Now = start.AddDays(8);
                if (action == "timer") timer.FireQueued();
                if (action == "export") _ = h.Export(f.Session);
                if (action == "recall") _ = f.Recall(h);
                check(f.Freshness.Current!.Generation == 2, action + " catches up overdue retention durably");
                timer.FireQueued();
                check(f.Freshness.Current.Generation == 2, action + " repeats with no new witness reservation");
                if (action == "timer")
                {
                    f.Clock.Now = start;
                    var stale = f.Candidate with { Note = Guid.NewGuid() };
                    Refuses<UnauthorizedAccessException>(() => f.Publish(h, stale), check,
                        "clock rewind cannot introduce an already expired note under a fresh ID");
                }
                h.Dispose();
                check(h.Completion.IsCompletedSuccessfully && timer.Disposed, "shutdown releases the maintenance timer for " + action);
            }
            f.Clock.Now = start;
            Refuses<InvalidOperationException>(() => f.Start(f.Source).Dispose(), check,
                action + " restarted with an earlier clock refuses before serving");
            f.Clock.Now = start.AddDays(8);
            using var restored = f.Start(f.Source);
            timer.FireQueued();
            check(f.Recall(restored).Items.Count == 0 && restored.Export(f.Session).Length == 0 &&
                f.Freshness.Current!.Generation == 2, action + " retirement survives restart, clock rewind and a queued callback after stop");
        }
        using (var f = new Fixture())
        {
            using (var initial = f.Start(f.Source)) f.Publish(initial, f.Candidate);
            using var host = f.Start(f.Source);
            f.Clock.Now = f.Clock.Now.AddDays(8);
            f.Freshness.UnavailableOnAdvance = true;
            f.Clock.Timer!.FireQueued();
            check(host.Completion.IsFaulted, "failed scheduled expiry faults supervision before returning");
            Refuses<IOException>(() => host.Completion.GetAwaiter().GetResult(), check, "scheduled failure reaches host supervision");
            Refuses<ObjectDisposedException>(() => f.Recall(host), check, "failed scheduled retirement closes the service");
            Refuses<IOException>(() => f.Start(f.Source), check, "startup refuses before serving if due cleanup cannot reserve");
            f.Freshness.UnavailableOnAdvance = false;
            using var retry = f.Start(f.Source);
            check(retry.Export(f.Session).Length == 0 && f.Freshness.Current!.Generation == 2,
                "verified restart retries a rejected retirement and releases both store leases");
        }
    }
}
