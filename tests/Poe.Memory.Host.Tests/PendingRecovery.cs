using Poe.Memory.Host;

internal static class PendingRecovery
{
    internal static void Run(Action<bool, string> check)
    {
        DroppedFinalization(check);
        CompetingTerminals(check);
        MixedPredecessors(check);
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
            var committed = pending.Committed();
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

    static void DroppedFinalization(Action<bool, string> check)
    {
        using var f = new Fixture();
        using var host = f.Start(f.Source);
        f.Publish(host, f.Candidate);
        f.Freshness.BeforeAdvance = (_, next) => f.Freshness.DropAdvance = next.Phase == MemoryCheckpointPhase.Committed;
        RetentionLifecycle.Refuses<InvalidOperationException>(() => host.Delete(f.Session, f.Candidate.Note, 1), check,
            "a dropped final CAS cannot acknowledge deletion without reading the terminal witness back");
        var pending = f.Freshness.Current!;
        check(host.Completion.IsFaulted && pending.Phase == MemoryCheckpointPhase.Pending,
            "a missing terminal receipt closes the writer and leaves the recoverable reservation");
        f.Freshness.BeforeAdvance = null;
        f.Freshness.DropAdvance = false;
        using var recovered = f.Start(f.Source);
        check(recovered.Export(f.Session).Length == 0 && f.Freshness.Current == pending.Committed(),
            "durable delete survives a dropped external publish");
    }

    static void CompetingTerminals(Action<bool, string> check)
    {
        foreach (bool deletionWins in new[] { true, false })
        {
            using var live = new Fixture();
            using var clone = new Fixture();
            using (var seed = live.Start(live.Source)) live.Publish(seed, live.Candidate);
            RestoreControls.CloneEnrolled(live, clone);
            ProjectMemoryHost OpenClone() => ProjectMemoryHost.Start(true, clone.DirectoryPath, clone.ControlDirectory,
                () => [live.Source], live, live.Freshness, live.Clock)!;
            if (deletionWins)
            {
                // SQLite has durably deleted the note. Pause publication until the old copy has
                // also durably stamped its competing abandonment receipt, on separate files.
                using (var writer = live.Start(live.Source))
                {
                    live.Freshness.FailFinalize = true;
                    RetentionLifecycle.Refuses<IOException>(() => writer.Delete(live.Session, live.Candidate.Note, 1),
                        check, "an unconfirmed local delete does not acknowledge success");
                }
                live.Freshness.FailFinalize = false;
                var pending = live.Freshness.Current!;
                live.Freshness.BeforeAdvance = (_, _) =>
                {
                    live.Freshness.BeforeAdvance = null;
                    using var winner = live.Start(live.Source);
                    check(winner.Export(live.Session).Length == 0, "the exact deletion wins during the stale copy's abandonment CAS");
                };
                RetentionLifecycle.Refuses<InvalidOperationException>(() => OpenClone().Dispose(), check,
                    "a clone whose abandonment loses CAS cannot return a stale reader");
                RetentionLifecycle.Refuses<InvalidOperationException>(() => OpenClone().Dispose(), check,
                    "the losing clone cannot reopen against the published deletion");
                check(live.Freshness.Current == pending.Committed(), "the failed abandonment cannot change a published deletion");
            }
            else
            {
                using var writer = live.Start(live.Source);
                live.Freshness.BeforeAdvance = (pending, _) =>
                {
                    if (pending.Phase != MemoryCheckpointPhase.Pending) return;
                    live.Freshness.BeforeAdvance = null;
                    using var winner = OpenClone();
                    check(live.Freshness.Current == pending.Abandoned() && winner.Export(live.Session).Length == 1,
                        "an exact predecessor clone can take the distinct abandonment terminal");
                };
                RetentionLifecycle.Refuses<InvalidOperationException>(() => writer.Delete(live.Session, live.Candidate.Note, 1),
                    check, "a stale writer cannot acknowledge deletion after abandonment wins");
                RetentionLifecycle.Refuses<ObjectDisposedException>(() => writer.Export(live.Session), check,
                    "the superseded writer stays closed");
                RetentionLifecycle.Refuses<InvalidOperationException>(() => live.Start(live.Source).Dispose(), check,
                    "SQLite carrying the losing operation receipt cannot reopen against abandonment");
            }
        }
    }

    static void MixedPredecessors(Action<bool, string> check)
    {
        foreach (bool content in new[] { true, false })
        foreach (bool changeId in new[] { true, false })
        {
            using var f = new Fixture();
            using (var h = f.Start(f.Source))
            {
                f.Publish(h, f.Candidate);
                f.Freshness.LoseReply = true;
                RetentionLifecycle.Refuses<IOException>(() => h.Delete(f.Session, f.Candidate.Note, 1), check,
                    "a lost deletion reservation reply closes the writer");
            }
            f.Freshness.LoseReply = false;
            var pending = f.Freshness.Current!;
            using (var db = content ? RestoreControls.Open(f.DirectoryPath, "project-memory.sqlite") :
                RestoreControls.Open(f.ControlDirectory, "project-memory-control.sqlite"))
            using (var cmd = db.CreateCommand())
            {
                string table = content ? "host_binding" : "note_authority";
                string alteredGeneration = content ? "generation=0" : "generation=7";
                cmd.CommandText = $"UPDATE {table} SET " + (changeId ? "reservation=$id" : alteredGeneration);
                cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToByteArray());
                cmd.ExecuteNonQuery();
            }
            RetentionLifecycle.Refuses<InvalidOperationException>(() => f.Start(f.Source).Dispose(), check,
                $"abandonment rejects a different {(content ? "content" : "control")} predecessor {(changeId ? "receipt" : "generation")}");
            check(f.Freshness.Current == pending, "refusing mismatched predecessors preserves the external reservation");
        }
    }

}
