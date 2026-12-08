using Poe.Memory.Host;

internal static class LiveReaderChecks
{
    sealed class ReadAuthority(Fixture fixture) : IMemoryAuthority
    {
        public Action? BeforeGrant;
        public TurnGrant? ResolveTurn(Guid turn)
        {
            BeforeGrant?.Invoke();
            return fixture.ResolveTurn(turn);
        }
        public OperatorGrant? ResolveOperator(Guid session, OperatorAction action)
        {
            BeforeGrant?.Invoke();
            return fixture.ResolveOperator(session, action);
        }
    }

    internal static void Run(Action<bool, string> check)
    {
        foreach (bool export in new[] { true, false })
        foreach (bool alreadyDeleted in new[] { true, false })
        {
            using var original = new Fixture();
            using var clone = new Fixture();
            using (var seed = original.Start(original.Source)) original.Publish(seed, original.Candidate);
            RestoreControls.CloneEnrolled(original, clone);
            var authority = new ReadAuthority(original);
            using var reader = ProjectMemoryHost.Start(true, clone.DirectoryPath, clone.ControlDirectory,
                () => [original.Source], authority, original.Freshness, clone.Clock)!;
            using var writer = original.Start(original.Source);
            string operation = export ? "export" : "recall";
            original.Freshness.UnavailableOnAdvance = true;
            check(reader.Export(original.Session).Length == 1 && original.Recall(reader).Items.Single().Note == original.Candidate.Note,
                $"{operation} fixture serves the shared checkpoint without advancing the witness");
            original.Freshness.UnavailableOnAdvance = false;
            void Delete() => writer.Delete(original.Session, original.Candidate.Note, 1);
            if (alreadyDeleted) Delete(); else authority.BeforeGrant = Delete;
            void Read()
            {
                if (export) reader.Export(original.Session); else original.Recall(reader);
            }
            string timing = alreadyDeleted ? "before" : "during";
            RetentionLifecycle.Refuses<InvalidOperationException>(Read, check,
                $"a separate live host deleting {timing} {operation} prevents stale delivery");
            check(reader.Completion.IsFaulted && reader.Completion.Exception!.InnerException is InvalidOperationException,
                $"{operation} checkpoint drift closes the reader and faults its supervisor");
            RetentionLifecycle.Refuses<ObjectDisposedException>(Read, check, $"{operation} cannot reuse a stale reader");
            check(writer.Export(original.Session).Length == 0, "refusing the stale reader preserves the writer's deletion");
        }

        foreach (string failure in new[] { "absent", "unavailable", "unavailable on recall", "pending", "lineage", "reservation" })
        {
            using var fixture = new Fixture();
            using var reader = fixture.Start(fixture.Source);
            fixture.Publish(reader, fixture.Candidate);
            var trusted = fixture.Freshness.Current!;
            fixture.Freshness.Current = failure switch {
                "absent" => null,
                "pending" => trusted with { Phase = MemoryCheckpointPhase.Pending },
                "lineage" => trusted with { Lineage = Guid.NewGuid() },
                "reservation" => trusted with { ReservationId = Guid.NewGuid() },
                _ => trusted
            };
            fixture.Freshness.ReadUnavailable = failure is "unavailable" or "unavailable on recall";
            void Read()
            {
                if (failure == "unavailable on recall") fixture.Recall(reader); else reader.Export(fixture.Session);
            }
            if (fixture.Freshness.ReadUnavailable)
                RetentionLifecycle.Refuses<IOException>(Read, check, $"{failure} preserves the witness read error and withholds the result");
            else
                RetentionLifecycle.Refuses<InvalidOperationException>(Read, check, $"a live read refuses {failure} witness evidence");
            check(reader.Completion.IsFaulted, $"{failure} read evidence faults supervision");
        }
    }
}
