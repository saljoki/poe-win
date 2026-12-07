using Poe.Memory.Host;

internal static class PendingRecovery
{
    internal static void Run(Action<bool, string> check)
    {
        using var f = new Fixture();
        using var old = new Fixture();
        using (var h = f.Start(f.Source)) f.Publish(h, f.Candidate);
        RestoreControls.CopyClosed(f.DirectoryPath, old.DirectoryPath);
        var before = f.Freshness.Current!;
        using (var h = f.Start(f.Source))
        {
            f.Freshness.FailFinalize = true;
            RetentionLifecycle.Refuses<IOException>(() => h.Delete(f.Session, f.Candidate.Note, 1), check,
                "committed SQLite cannot acknowledge deletion if the witness cannot finalize");
            RetentionLifecycle.Refuses<ObjectDisposedException>(() => h.Export(f.Session), check,
                "a pending finalization closes the writer");
        }
        var pending = f.Freshness.Current!;
        check(before.CanAdvanceTo(pending) && pending.ReservationId is not null && pending.ReservationId != before.ReservationId &&
            pending.Phase == MemoryCheckpointPhase.Pending, "the witness holds a fresh, operation-specific pending reservation");
        f.Freshness.FailFinalize = false;
        RetentionLifecycle.Refuses<InvalidOperationException>(() => ProjectMemoryHost.Start(true, old.DirectoryPath, f.ControlDirectory,
            () => [f.Source], f, f.Freshness, f.Clock), check, "pending recovery requires matching content as well as matching controls");
        void SetReceipt(bool content, Guid id)
        {
            using var db = content
                ? RestoreControls.Open(f.DirectoryPath, "project-memory.sqlite")
                : RestoreControls.Open(f.ControlDirectory, "project-memory-control.sqlite");
            using var change = db.CreateCommand();
            change.CommandText = content ? "UPDATE host_binding SET reservation=$id" : "UPDATE note_authority SET reservation=$id";
            change.Parameters.AddWithValue("$id", id.ToByteArray());
            if (change.ExecuteNonQuery() != 1) throw new InvalidOperationException("Fixture binding missing");
        }
        SetReceipt(true, Guid.NewGuid());
        RetentionLifecycle.Refuses<InvalidOperationException>(() => f.Start(f.Source), check,
            "matching control and generation cannot certify a different content-side receipt");
        SetReceipt(true, pending.ReservationId!.Value);
        SetReceipt(false, Guid.NewGuid());
        RetentionLifecycle.Refuses<InvalidOperationException>(() => f.Start(f.Source), check,
            "matching content and generation cannot certify a different control-side receipt");
        SetReceipt(false, pending.ReservationId.Value);
        RetentionLifecycle.Refuses<InvalidOperationException>(() => f.Start(), check,
            "an incomplete source replay cannot finalize an external pending reservation");
        check(f.Freshness.Current == pending, "failed recovery leaves the pending witness untouched");
        f.Freshness.Current = pending with { ReservationId = Guid.NewGuid() };
        RetentionLifecycle.Refuses<InvalidOperationException>(() => f.Start(f.Source), check,
            "a foreign pending reservation at the same lineage and generation cannot be finalized");
        f.Freshness.Current = pending;
        using (var recovered = f.Start(f.Source))
        {
            var committed = pending with { Phase = MemoryCheckpointPhase.Committed };
            check(f.Freshness.Current == committed && committed.Generation == before.Generation + 1 &&
                f.Recall(recovered).Items.Count == 0 && recovered.Export(f.Session).Length == 0,
                "verified restart finalizes the exact SQLite receipt without replaying the deletion");
            check(!committed.CanAdvanceTo(pending) && !pending.CanAdvanceTo(before) &&
                !committed.CanAdvanceTo(pending with { Generation = committed.Generation + 1 }) &&
                !pending.CanAdvanceTo(committed with { ReservationId = Guid.NewGuid() }),
                "the witness rejects rollback, generation reuse, token reuse and unrelated finalization");
        }
        SetReceipt(true, Guid.NewGuid());
        RetentionLifecycle.Refuses<InvalidOperationException>(() => f.Start(f.Source), check,
            "a committed witness with the right generation refuses a divergent content receipt");
        SetReceipt(true, pending.ReservationId.Value);
        f.Freshness.Current = f.Freshness.Current! with { ReservationId = Guid.NewGuid() };
        RetentionLifecycle.Refuses<InvalidOperationException>(() => f.Start(f.Source), check,
            "committed stores must still match the exact independently held reservation");
    }
}
