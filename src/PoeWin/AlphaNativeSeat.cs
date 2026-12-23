using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Policy;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace PoeWin;

// Alpha can enroll a pinned seat while its runtime is unavailable. Registry probes and room admission
// read StatusAsync for readiness. A02 checks the hold again at launch.
internal sealed class AlphaNativeSeat : IProviderAdapter, IAlphaSeatAccount
{
    internal const string QualificationRequired = "seat.qualification_required";

    readonly SeatActivation activation;
    readonly INativeSeat runtime;
    readonly NativeSeatAccount account;
    readonly bool qualified;

    AlphaNativeSeat(SeatActivation activation, INativeSeat runtime, string directory, TimeProvider clock, bool qualified)
    {
        if (runtime.AgentId != activation.Seat.AgentId || runtime.HoldKey != SeatHoldKey.For(activation) ||
            runtime.Provider != runtime.HoldKey.Provider)
            throw new InvalidDataException("The Alpha runtime seat does not match its enrollment.");
        this.activation = activation;
        this.runtime = runtime;
        this.qualified = qualified;
        account = new(runtime, directory, clock);
    }

    public Guid AgentId => runtime.AgentId;
    public SeatHoldKey Key => runtime.HoldKey;
    internal string DisplayName => runtime.Provider == NativeSeatProvider.Claude ? "Claude Code" : "Codex";
    internal bool Qualified => qualified;

    internal static ImmutableArray<AlphaNativeSeat> Compose(IReadOnlyList<SeatActivation> activations,
        string data, TimeProvider clock, AlphaNativeFixture? fixture)
    {
        if (activations.Count == 0) return [];
        string directory;
        if (fixture is null)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Alpha native seats require Windows.");
            directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PoeWin", "seat-holds");
            if (!Path.IsPathFullyQualified(directory)) throw new InvalidDataException("Missing ProgramData for native seat holds.");
            RoomsPilot.CheckPrivate(new DirectoryInfo(directory));
            foreach (var activation in activations)
            {
                var record = new FileInfo(Path.Combine(directory, SeatHoldKey.For(activation).Id + ".hold.json"));
                var fileLock = new FileInfo(record.FullName + ".lock");
                foreach (var file in new[] { record, fileLock })
                    if (file.Exists || file.LinkTarget is not null) RoomsPilot.CheckPrivate(file);
            }
        }
        else directory = fixture.HoldDirectory;

        string relative = Path.GetRelativePath(Path.GetFullPath(data), directory);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("The native seat holds must be outside the Rooms data directory.");

        var seats = ImmutableArray.CreateBuilder<AlphaNativeSeat>(activations.Count);
        foreach (var activation in activations)
        {
            var hold = SeatUsageHoldFile.Open(directory, SeatHoldKey.For(activation), clock);
            var runtime = fixture is null ? NativeSeats.Activated(activation, hold, clock) : fixture.CreateSeat(activation, hold, clock);
            // The two-seat production qualification is still pending. Only the offline broker is selectable.
            seats.Add(new(activation, runtime, directory, clock, fixture?.Qualified == true));
        }
        return seats.MoveToImmutable();
    }

    public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => runtime.DiscoverAsync(ct);

    public async Task<ProviderHealth> HealthAsync(CancellationToken ct) => (await StatusAsync(ct)).Availability switch
    {
        NativeSeatAvailability.Ready => ProviderHealth.Ready,
        NativeSeatAvailability.AuthRequired => ProviderHealth.AuthRequired,
        NativeSeatAvailability.UsageHeld => ProviderHealth.UsageLimited,
        NativeSeatAvailability.Denied => ProviderHealth.Denied,
        NativeSeatAvailability.Unavailable => ProviderHealth.Unavailable,
        _ => ProviderHealth.Unknown
    };

    public async Task<NativeSeatStatus> StatusAsync(CancellationToken ct)
    {
        var status = await runtime.StatusAsync(ct);
        return qualified ? status : status with
        {
            Availability = status.Availability == NativeSeatAvailability.Ready ? NativeSeatAvailability.Denied : status.Availability,
            Code = QualificationRequired
        };
    }

    public SeatUsageHoldState ReadUsageHold() => account.ReadUsageHold();

    public void ClearUsageHold(SeatHoldClearance clearance)
    {
        if (!qualified) throw new ArgumentException("The Alpha native seat has not been qualified.");
        account.ClearUsageHold(clearance);
    }

    public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct) => qualified
        ? runtime.InvokeAsync(request, ct)
        : Task.FromResult(new TurnResult(TurnStatus.Denied, null, null, QualificationRequired, []));

    internal AgentPolicyPin PolicyPin(AgentRegistration registration, long revision)
    {
        var seat = activation.Seat;
        if (registration.AgentId != seat.AgentId || registration.ProviderId != seat.ProviderId || registration.ModelId != seat.ModelId ||
            registration.ExecutionProfile != "native." + seat.FamilyName || !registration.Capabilities.SequenceEqual([Capability.StructuredResponse]))
            throw new ContractException(ErrorCode.Denied);
        return new(registration.AgentId, registration.ProviderId, Key.Id, registration.ModelId, registration.ExecutionProfile,
            RoomTurnAuthority.Capabilities, revision, registration.Enabled, registration.PolicyStatus,
            qualified ? TermsAttestation.Permitted : TermsAttestation.Unverified, BillingMode.Subscription, false,
            IsolationTier.ReadOnlyPilotSeat, false, activation.AcceptedRisks);
    }
}

internal sealed record AlphaNativeFixture(string HoldDirectory,
    Func<SeatActivation, SeatUsageHoldFile, TimeProvider, INativeSeat> CreateSeat, bool Qualified = true);
