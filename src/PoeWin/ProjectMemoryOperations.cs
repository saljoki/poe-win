using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Poe.Memory.Host;

namespace PoeWin;

// The installed host opens only the VM-identity-backed independent witness.
internal sealed class ProjectMemoryOperations(
    Func<ProjectMemoryDeployment, CancellationToken, Task> verifyDeployment,
    Func<ProjectMemoryDeployment, AzureBlobMemoryWitness> openWitness, TimeProvider trustedClock)
{
    internal static ProjectMemoryOperations AzureVm { get; } = new(
        (deployment, ct) => deployment.VerifyVmAsync(ct),
        deployment => AzureBlobMemoryWitness.ForAzureVm(deployment.Account, deployment.Container, deployment.Slot, deployment.SystemAssignedPrincipalId),
        TimeProvider.System);

    internal async Task<WitnessedProjectMemory> OpenAsync(string roomsRoot, MemoryOpenMode mode, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var deployment = ProjectMemoryDeployment.Read(roomsRoot);
        await verifyDeployment(deployment, cancellation);
        cancellation.ThrowIfCancellationRequested();
        // C14 refuses an incomplete replay. Without authoritative source revisions this maintenance-only mount
        // can reopen its own empty-source enrollment, but cannot silently adopt an existing source-bearing store.
        return WitnessedProjectMemory.Start(true, deployment.ContentDirectory, deployment.ControlDirectory,
            static () => [], MaintenanceAuthority.Instance, () => openWitness(deployment), trustedClock, deployment.Lineage, mode)!;
    }

    private sealed class MaintenanceAuthority : IMemoryAuthority
    {
        internal static readonly MaintenanceAuthority Instance = new();
        public OperatorGrant? ResolveOperator(Guid authenticatedSession, OperatorAction action) => null;
        public TurnGrant? ResolveTurn(Guid claimedTurn) => null;
    }
}

// Registered only for ProjectMemory. The public Rooms API receives neither the mount nor the memory authority.
internal sealed class ProjectMemoryRetention(ProjectMemoryOperations operations, ILogger<ProjectMemoryRetention> logger,
    TimeProvider clock) : BackgroundService
{
    internal static readonly TimeSpan ReportInterval = TimeSpan.FromHours(1);
    private WitnessedProjectMemory? mount;
    private Task? completion;
    internal Task Completion => completion ?? throw new InvalidOperationException("Project memory has not opened.");

    internal async Task ReopenAsync(string roomsRoot, CancellationToken cancellation)
    {
        mount = await operations.OpenAsync(roomsRoot, MemoryOpenMode.Reopen, cancellation);
        completion = mount.Host.Completion;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var ended = Completion;
        do
        {
            // The memory host tries again by itself. This only tells the operator.
            if (OwesWipe())
                logger.LogError(new EventId(5131, "ProjectMemoryWipe"),
                    "Project memory has not erased the text of removed notes from its content file yet. It tries again within the hour.");
            await Task.WhenAny(ended, Task.Delay(ReportInterval, clock, stoppingToken));
        }
        while (!ended.IsCompleted && !stoppingToken.IsCancellationRequested);
        await ended.WaitAsync(stoppingToken);
        if (!stoppingToken.IsCancellationRequested)
            throw new InvalidOperationException("Project memory maintenance ended unexpectedly.");
    }

    // A stopped host cannot say. Completion then ends this service, and with it the Rooms host.
    private bool OwesWipe()
    {
        try { return mount?.Host.ForgottenTextErased == false; }
        catch (ObjectDisposedException) { return false; }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try { await base.StopAsync(cancellationToken); }
        finally { Interlocked.Exchange(ref mount, null)?.Dispose(); }
    }

    public override void Dispose()
    {
        try { base.Dispose(); }
        finally { Interlocked.Exchange(ref mount, null)?.Dispose(); }
    }
}
