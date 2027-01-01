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

    readonly AgentRegistration approved;
    readonly ImmutableArray<string> acceptedRisks;
    readonly INativeSeat runtime;
    readonly NativeSeatAccount account;
    readonly bool qualified;

    AlphaNativeSeat(AgentRegistration approved, SeatHoldKey key, ImmutableArray<string> acceptedRisks, INativeSeat runtime, string directory,
        TimeProvider clock, bool qualified, ISeatProcessProbe? processes)
    {
        if (runtime.AgentId != approved.AgentId || runtime.HoldKey != key || runtime.Provider != key.Provider)
            throw new InvalidDataException("The Alpha runtime seat does not match its enrollment.");
        this.approved = approved;
        this.acceptedRisks = acceptedRisks;
        this.runtime = runtime;
        this.qualified = qualified;
        account = new(runtime, directory, clock, processes);
    }

    public Guid AgentId => runtime.AgentId;
    public SeatHoldKey Key => runtime.HoldKey;
    internal string DisplayName => Name(runtime.Provider);
    internal bool Qualified => qualified;

    // A provider without a name of its own stops the host: it is never shown as another one.
    internal static string Name(NativeSeatProvider provider) => provider switch
    {
        NativeSeatProvider.Claude => "Claude Code",
        NativeSeatProvider.Codex => "Codex",
        NativeSeatProvider.Antigravity => "Antigravity",
        NativeSeatProvider.Grok => "Grok Build",
        _ => throw new InvalidDataException("The Alpha seat's provider has no name.")
    };

    internal static ImmutableArray<AlphaNativeSeat> Compose(IReadOnlyList<SeatActivation> activations,
        string data, TimeProvider clock, AlphaNativeFixture? fixture)
    {
        if (activations.Count == 0) return [];
        string directory;
        if (fixture is null)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Alpha native seats require Windows.");
            directory = SeatHoldEnrollment.Folder;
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

        var seats = ImmutableArray.CreateBuilder<AlphaNativeSeat>();
        foreach (var activation in activations)
        {
            var hold = SeatUsageHoldFile.Open(directory, SeatHoldKey.For(activation), clock);
            var runtime = fixture is null ? NativeSeats.Activated(activation, hold, clock) : fixture.CreateSeat(activation, hold, clock);
            // The two-seat production qualification is still pending. Only the offline broker is selectable.
            seats.Add(new(NativeSeats.Registration(activation.Seat), hold.Key, activation.AcceptedRisks, runtime, directory, clock, fixture?.Qualified == true,
                fixture?.Processes));
        }
        foreach (var other in fixture?.Others ?? [])
        {
            var hold = SeatUsageHoldFile.Open(directory, other.Key, clock);
            seats.Add(new(other.Approved, hold.Key, [], other.CreateSeat(hold, clock), directory, clock, fixture!.Qualified,
                fixture.Processes));
        }
        return seats.ToImmutable();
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

    public bool LaunchesEnded(IReadOnlySet<Guid> earlier) => account.LaunchesEnded(earlier);
    public bool EndLaunches(IReadOnlySet<Guid> earlier) => qualified && account.EndLaunches(earlier);

    public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct) => qualified
        ? runtime.InvokeAsync(request, ct)
        : Task.FromResult(new TurnResult(TurnStatus.Denied, null, null, QualificationRequired, []));

    internal AgentPolicyPin PolicyPin(AgentRegistration registration, long revision)
    {
        if (registration.AgentId != approved.AgentId || registration.ProviderId != approved.ProviderId || registration.ModelId != approved.ModelId ||
            registration.ExecutionProfile != approved.ExecutionProfile || !registration.Capabilities.SequenceEqual([Capability.StructuredResponse]))
            throw new ContractException(ErrorCode.Denied);
        return new(registration.AgentId, registration.ProviderId, Key.Id, registration.ModelId, registration.ExecutionProfile,
            RoomTurnAuthority.Capabilities, revision, registration.Enabled, registration.PolicyStatus,
            qualified ? TermsAttestation.Permitted : TermsAttestation.Unverified, BillingMode.Subscription, false,
            IsolationTier.ReadOnlyPilotSeat, false, acceptedRisks);
    }
}

internal sealed record AlphaNativeFixture(string HoldDirectory,
    Func<SeatActivation, SeatUsageHoldFile, TimeProvider, INativeSeat> CreateSeat, bool Qualified = true,
    IReadOnlyList<AlphaStandInSeat>? Others = null, ISeatProcessProbe? Processes = null);

// A Grok or Antigravity stand-in beside the enrolled pair, for the offline checks only. Production composes no fixture, and
// no configuration can name such a seat: a third native seat needs the owner's approval (#174).
internal sealed record AlphaStandInSeat(AgentRegistration Approved, SeatHoldKey Key, Func<SeatUsageHoldFile, TimeProvider, INativeSeat> CreateSeat);
