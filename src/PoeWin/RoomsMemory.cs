using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Poe.Memory.Personal;

namespace PoeWin;

// The operator's personal notes on the Rooms host (C29, #117). Only the memory endpoints reach the store. No room, turn or
// agent is given it, and nothing here calls RecallForAgent.
internal sealed class RoomsMemory : BackgroundService
{
    internal const string Folder = "personal-memory";
    // Notes expire by the day. An hourly look costs nothing when there is nothing to wipe, and a wait of a day would grow by
    // however long the PC sleeps.
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);

    readonly PersonalMemoryStore store;
    readonly ILogger<RoomsMemory> logger;
    readonly TimeProvider clock;
    internal PersonalMemoryService Service { get; }

    // The notes stay out of the data folder, which the operator copies whole before an upgrade. Putting back an old copy of
    // the notes would bring back deleted text, consent and provider permissions.
    internal RoomsMemory(string rooms, ILogger<RoomsMemory> logger, TimeProvider clock)
    {
        (this.logger, this.clock) = (logger, clock);
        string folder = Path.Combine(rooms, Folder);
        RoomsPilot.CreatePrivateDirectory(new DirectoryInfo(folder));
        // After the folder exists, because a link that points at nothing yet cannot be compared.
        foreach (string project in new[] { ProjectMemoryDeployment.ContentFolder, ProjectMemoryDeployment.ControlFolder })
            PersonalStorageGuard.RequireSeparateDirectories(folder, Path.Combine(rooms, project));
        store = PersonalMemoryStore.OpenPrivateDirectory(folder, new(Enabled: true), utcNow: clock.GetUtcNow);
        Service = new(store, clock);
    }

    // An expired note is hidden at once. This removes it from the file.
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (true)
        {
            try { store.Expire(); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // The rooms go on. The exception's own text stays out of the log.
                logger.LogError(new EventId(5130, "PersonalMemorySweep"),
                    "Personal memory could not wipe expired notes ({Reason}). Retrying in {RetryMinutes} minutes.", e.GetType().Name, SweepInterval.TotalMinutes);
            }
            await Task.Delay(SweepInterval, clock, stopping);
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        store.Dispose();
    }
}
