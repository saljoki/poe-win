using Poe.Memory.Host;

namespace PoeWin;

// Staged composition. C27's eventual supervisor must observe Host.Completion.
internal sealed class WitnessedProjectMemory : IDisposable
{
    readonly AzureBlobMemoryWitness witness;
    internal ProjectMemoryHost Host { get; }

    WitnessedProjectMemory(AzureBlobMemoryWitness witness, ProjectMemoryHost host)
    {
        this.witness = witness;
        Host = host;
    }

    internal static WitnessedProjectMemory? Start(bool enabled, string contentDirectory, string controlDirectory,
        Func<IEnumerable<MemoryRevision>> currentSources, IMemoryAuthority authority,
        Func<AzureBlobMemoryWitness> openEnrolledWitness, TimeProvider trustedClock, Guid enrolledLineage, MemoryOpenMode mode)
    {
        if (!enabled) return null;
        ArgumentNullException.ThrowIfNull(trustedClock);
        RoomsPilot.SelectHostSqlite();
        var witness = openEnrolledWitness();
        try
        {
            var host = ProjectMemoryHost.Start(true, contentDirectory, controlDirectory, currentSources, authority,
                witness, trustedClock, enrolledLineage, mode);
            return new(witness, host!);
        }
        catch
        {
            witness.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        try { Host.Dispose(); } finally { witness.Dispose(); }
    }
}
