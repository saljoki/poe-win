using System.Net.Http.Headers;
using Poe.Memory.Host;
using PoeWin;

internal static partial class MemoryWitnessChecks
{
    static void VerifyWriteReceipts()
    {
        var pending = new MemoryCheckpoint(Lineage, 1, Guid.NewGuid(), MemoryCheckpointPhase.Pending, 0, null, Guid.NewGuid());
        foreach (var (name, tags) in new (string, string[])[]
        {
            ("missing", []), ("weak", ["W/\"1\""]), ("wildcard", ["*"]), ("malformed", ["unquoted"]),
            ("unchanged", ["\"a\""]), ("ambiguous", ["\"1\"", "\"second\""])
        })
        {
            var store = new Store
            {
                OnCreated = response =>
                {
                    response.Headers.Remove("ETag");
                    if (tags.Length != 0) response.Headers.TryAddWithoutValidation("ETag", tags);
                }
            };
            using var witness = Make(store);
            Refused(() => witness.Advance(Genesis, pending), $"201 response with {name} ETag cannot acknowledge a write");
            Check(witness.Read() == pending && store.Writes == 1,
                $"fresh GET reconciles the committed write after a 201 with {name} ETag without another PUT");
        }

        foreach (bool restore in new[] { false, true })
        {
            var control = Integration.PrivateDirectory();
            var content = Integration.PrivateDirectory();
            try
            {
                var clock = new SweepClock();
                var authority = new ExportAuthority();
                var blob = new Store();
                using var mounted = WitnessedProjectMemory.Start(true, content, control, () => [], authority, () => Make(blob),
                    clock, Lineage, MemoryOpenMode.ProvisionNew)!;
                clock.Now = clock.Now.AddDays(1);
                if (restore)
                {
                    blob.OnCreated = _ =>
                    {
                        // The server has already prepared the successful reservation reply. A different
                        // writer finalizes, then an external restore republishes the saved reservation.
                        blob.OnCreated = null;
                        string saved = blob.Bytes!;
                        using var other = Make(blob);
                        var reservation = other.Read()!;
                        other.Advance(reservation, reservation.Committed());
                        blob.Bytes = saved;
                        blob.Tag = "\"restored\"";
                        blob.ServedTag = new EntityTagHeaderValue(blob.Tag);
                    };
                    Refused(() => mounted.Host.Export(authority.Session),
                        "restoring this host's acknowledged PUT under a new ETag before read-back withholds export");
                    Check(mounted.Host.Completion.IsFaulted && blob.Writes == 4,
                        "the writer faults on the restored reservation without a repair PUT");
                }
                else
                {
                    Check(mounted.Host.Export(authority.Session).Length == 0 && !mounted.Host.Completion.IsCompleted && blob.Writes == 4,
                        "read-back of the host's own acknowledged reservation and finalization permits export");
                }
            }
            finally { Directory.Delete(content, true); Directory.Delete(control, true); }
        }
    }
}
