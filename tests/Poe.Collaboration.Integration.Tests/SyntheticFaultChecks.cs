using System.Collections.Immutable;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Data.Sqlite;
using Poe.AgentRegistry;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using Poe.Policy;
using Poe.Usage;
using PoeWin;

internal static class SyntheticFaultChecks
{
    const string PrivateDiagnostic = "fixture-private-provider-detail";
    static readonly string Screened = "ghp_" + new string('x', 25);
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }

    sealed record Settlement(PeerState State, UsageTotals Usage, PeerEvent Event);

    sealed class Trace
    {
        internal List<TurnRequest> Calls { get; } = [];
        internal List<Settlement> Settlements { get; } = [];
        internal List<SyntheticDispatchContext> Dispatches { get; } = [];
        internal Action<SyntheticDispatchContext>? BeforeDispatch { get; init; }
        internal Action<SyntheticDispatchContext,Settlement>? AfterSettlement { get; init; }
        internal Func<TurnRequest,CancellationToken,Task<TurnResult>?>? Substitute { get; init; }
        internal TimeProvider? Clock { get; init; }

        internal SyntheticWorkspaceHooks Hooks() => new(
            Decorate: adapter => new RecordingAdapter(this, adapter),
            BeforeDispatch: context =>
            {
                Dispatches.Add(context);
                BeforeDispatch?.Invoke(context);
            },
            AfterSettlement: (state, usage, entry) =>
            {
                var receipt = new Settlement(state, usage, entry);
                Settlements.Add(receipt);
                AfterSettlement?.Invoke(Dispatches[^1], receipt);
            },
            Clock: Clock);
    }

    sealed class RecordingAdapter(Trace trace, IProviderAdapter inner) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => inner.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => inner.HealthAsync(ct);
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct)
        {
            trace.Calls.Add(request);
            return trace.Substitute?.Invoke(request, ct) ?? inner.InvokeAsync(request, ct);
        }
    }

    sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        internal ITimer? TurnTimer;
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromSeconds(10)) TurnTimer = timer;
            return timer;
        }
    }

    // Enter through the host's normal BuildAsync path. Every exercise gets new identities and real in-memory
    // registry, C28 and usage databases. The only substitute is the local synthetic adapter under observation.
    static async Task RefusedHost(string name, Trace trace, RoomsPilot.Options config, X509Certificate2 server,
        CancellationToken stop = default)
    {
        var root = Integration.PrivateDirectory();
        var path = Path.Combine(root, "data");
        try
        {
            using var output = new StringWriter();
            var prior = Console.Out;
            Exception? error = null;
            try
            {
                Console.SetOut(output);
                await using var host = await RoomsPilot.BuildAsync(config, server, path, syntheticHooks: trace.Hooks(),
                    syntheticCancellation: stop).WaitAsync(Bound);
            }
            catch (Exception ex) when (ex is not TimeoutException) { error = ex; }
            finally { Console.SetOut(prior); }
            // Policy's answers are kept even when the exercise fails, so the folder holds their log and nothing else.
            Check(error is not null && Directory.GetFileSystemEntries(path).SequenceEqual([Path.Combine(path, HostPolicy.DecisionFile)]),
                name + " refuses before the Rooms store opens");
            var published = output.ToString() + error;
            Check(!published.Contains(PrivateDiagnostic) && !published.Contains(Screened) &&
                !published.Contains("Synthetic synthesis.") && !published.Contains(new string('Z', 256)),
                name + " publishes no synthesis or untrusted diagnostic");
        }
        finally { Directory.Delete(root, true); }
    }

    internal static async Task Run(RoomsPilot.Options config, X509Certificate2 server)
    {
        await CheckAuthorityInputs();
        await AdmissionChecks(config, server);
        await SettlementChecks(config, server);
        await StopChecks(config, server);
    }

    // Issue an authentic but insufficient grant, retaining its actual ID and revision. This isolates C28's
    // refused capability decision from the independent guards against replaced grants and stale revisions.
    sealed class Grants(bool narrow) : IGrantAuthority
    {
        readonly InMemoryGrantAuthority grants = new();
        public PolicyGrant Issue(GrantScope scope, ImmutableArray<string> caps, ImmutableArray<ResourceScope> resources,
            string policy, DateTimeOffset until) => grants.Issue(scope, narrow ? [PolicyCapabilities.TurnStructured] : caps, resources, policy, until);
        public long RevokeGrant(Guid id) => grants.RevokeGrant(id);
        public long RevokeScope(Guid room, Guid? agent = null) => grants.RevokeScope(room, agent);
        public bool IsRevoked(Guid id) => grants.IsRevoked(id);
        public long HighWaterRevision() => grants.HighWaterRevision();
        public long CurrentRevision(Guid room, Guid? agent = null) => grants.CurrentRevision(room, agent);
        public ActiveGrantSnapshot GetActiveSnapshot(GrantScope scope, DateTimeOffset now) => grants.GetActiveSnapshot(scope, now);
        public ImmutableArray<PolicyGrant> GetActiveGrants(GrantScope scope, DateTimeOffset now) => grants.GetActiveGrants(scope, now);
    }

    static async Task CheckAuthorityInputs()
    {
        var owner = new Caller(Guid.NewGuid());
        bool tested = false;
        bool currentClaim = false;
        var admissions = new Dictionary<string, (string? Denied, UsageTotals Totals)>();
        using var decisions = new PolicyDecisionChecks.Fixture();
        var exercise = await SyntheticWorkspace.StartAsync(owner, new Uri("https://127.0.0.1:18741"), decisions.Log, default,
            new SyntheticWorkspaceHooks(BeforeDispatch: c =>
            {
                if (tested) return;
                currentClaim = c.State.OpenClaim == c.Work.Item.ItemId && c.ClaimVersion == c.State.Version;
                foreach (var scenario in new[] { "control", "insufficient capability grant", "different admitted model", "stale room version" })
                {
                    using var db = new SqliteConnection("Data Source=:memory:;Pooling=False");
                    db.Open();
                    var ledger = new UsageLedger(db);
                    var seats = c.Registry.List(c.Owner, null, 10).Select(e =>
                    {
                        var pin = c.Enrollments[e.AgentId].Approved;
                        if (scenario == "different admitted model" && pin.AgentId == c.Work.Item.To)
                            pin = pin with { ModelId = "previously-admitted-fixture" };
                        return (e, pin);
                    });
                    var authority = new SyntheticTurnAuthority(c.Owner, c.Spec, c.Registry, ledger, seats,
                        new Grants(scenario == "insufficient capability grant"), decisions.Log, c.Work.DeadlineUtc, TimeProvider.System);
                    var token = Guid.NewGuid();
                    string? denied = null;
                    try
                    {
                        authority.ReserveAsync(c.Work.Item.To, c.Work.Item.ItemId, token, c.ClaimVersion,
                            () => c.State.Version + (scenario == "stale room version" ? 1 : 0), default).GetAwaiter().GetResult();
                    }
                    catch (ContractException error) when (error.Code == ErrorCode.Denied) { denied = RoomTurnAuthority.Refusal(error); }
                    var totals = ledger.Totals(c.Spec.ProjectId!.Value, BudgetDimension.Room, c.Spec.RoomId);
                    admissions.Add(scenario, (denied, totals));
                    if (denied is null) authority.Settle(token, null);
                }
                tested = true;
            }));
        Check(currentClaim, "the admitted room version is the current durable C15 claim sequence");
        foreach (var (scenario, outcome) in admissions)
            Check(scenario == "control" ? outcome.Denied is null && outcome.Totals.OpenReservations == 1 :
                outcome.Denied == (scenario switch
                {
                    "insufficient capability grant" => "policy.capability_not_negotiated",
                    "different admitted model" => "policy.agent_identity_digest_mismatch",
                    _ => "host.admission_refused"   // The host's own check of the room version comes first.
                }) && outcome.Totals.OpenReservations == 0 && outcome.Totals.BudgetConsumed == 0,
                "independent C28 admission and real C30 charge for " + scenario);
        Check(tested && exercise.ReadSynthesis(owner).Contains("Planner", StringComparison.Ordinal),
            "isolated authority comparisons leave the original synthetic exercise able to finish");
    }

    static async Task AdmissionChecks(RoomsPilot.Options config, X509Certificate2 server)
    {
        foreach (var fault in new[] { "C28 revoked seat", "C28 reissued grant", "room cap", "other seat unenrolled", "other model changed", "registry history" })
        {
            bool last = fault.StartsWith("other",StringComparison.Ordinal);
            int dispatch = 0;
            bool wholeAudit = false;
            var trace = new Trace { BeforeDispatch = c =>
            {
                if (++dispatch != (last ? 4 : 2)) return;
                var other = c.Spec.Seats[1].AgentId;
                switch (fault)
                {
                    case "C28 revoked seat":
                        c.Grants.RevokeScope(c.Spec.RoomId, c.Work.Item.To);
                        break;
                    case "C28 reissued grant":
                        c.Grants.RevokeScope(c.Spec.RoomId, c.Work.Item.To);
                        c.Grants.Issue(new(c.Spec.RoomId, null, c.Work.Item.To), c.Work.EffectiveCapabilities,
                            [], c.Spec.PolicyVersion, c.Work.DeadlineUtc);
                        break;
                    case "room cap":
                        c.Usage.SetBudget(c.Spec.ProjectId!.Value, BudgetDimension.Room, c.Spec.RoomId, 300);
                        break;
                    case "other seat unenrolled":
                        c.Enrollments.Remove(other);
                        break;
                    case "other model changed":
                        var prior = c.Enrollments[other];
                        c.Enrollments[other] = prior with { Approved = prior.Approved with { ModelId = "changed-fixture" } };
                        break;
                    case "registry history":
                        var selected = c.Spec.Seats[0];
                        long revision = selected.ExpectedEnrollmentRevision;
                        // The roster starts with six events. Cross an entire audit page so a prefix cannot identify the version.
                        for (int i = 0; i < RoomApi.MaxPageSize + 2; ++i)
                            revision = c.Registry.SetEnabledAsync(c.Owner, selected.AgentId, revision, i % 2 != 0, default)
                                .GetAwaiter().GetResult().Revision;
                        wholeAudit = SyntheticTurnAuthority.RegistryWatermark(c.Registry, c.Owner) ==
                            c.Spec.RegistryRevision + RoomApi.MaxPageSize + 2;
                        break;
                }
            } };
            await RefusedHost(fault, trace, config, server);
            Check(dispatch == (last ? 4 : 2) && trace.Calls.Count == (last ? 3 : 1),
                fault + " prevents the rejected adapter call and all later calls");
            Check(trace.Settlements.Count != 0 && trace.Settlements.All(s => s.Usage.OpenReservations == 0),
                fault + " leaves no open usage reservation");
            if (fault == "registry history") Check(wholeAudit, "policy compares the full registry audit watermark after the first page");
        }
        foreach (var refusedPurpose in new[] { TurnPurpose.InitialAssessment, TurnPurpose.Synthesis })
        {
            var trace = new Trace
            {
                BeforeDispatch = c =>
                {
                    if (c.Purpose == refusedPurpose) c.Grants.RevokeScope(c.Spec.RoomId, c.Work.Item.To);
                }
            };
            await RefusedHost("opt-in Tools with revoked " + refusedPurpose, trace,
                config with { Features = config.Features! with { Tools = true } }, server);
            Check(trace.Calls.Count == (refusedPurpose == TurnPurpose.Synthesis ? 3 : 0),
                "opt-in Tools skips the revoked seat before its adapter is contacted");
        }
    }

    static Task<TurnResult> Return(TurnStatus status, string? answer = null) =>
        Task.FromResult(new TurnResult(status, answer, null, null, []));

    static async Task SettlementChecks(RoomsPilot.Options config, X509Certificate2 server)
    {
        foreach (var fault in new[] { "Unknown", "Denied", "Failed", "Cancelled", "credential", "oversize", "throws", "null", "malformed Unknown", "second sensitive" })
        {
            var trace = new Trace { Substitute = (request, _) =>
            {
                if (fault == "second sensitive")
                    return request.Role == "Reviewer" ? Return(TurnStatus.Success, Screened) : null;
                if (request.Purpose != TurnPurpose.Synthesis) return null;
                return fault switch
                {
                    "credential" => Return(TurnStatus.Success, Screened),
                    "oversize" => Return(TurnStatus.Success, new string('Z', 400_000)),
                    "throws" => Task.FromException<TurnResult>(new InvalidOperationException(PrivateDiagnostic)),
                    "null" => Task.FromResult<TurnResult>(null!),
                    "malformed Unknown" => Return(TurnStatus.Unknown, PrivateDiagnostic),
                    _ => Return(Enum.Parse<TurnStatus>(fault))
                };
            } };
            await RefusedHost(fault, trace, config, server);
            Check(trace.Calls.Count == (fault=="second sensitive" ? 2 : 4), fault + " stops at the affected seat");
            var final = trace.Settlements.Last();
            Check(final.Event.Status != TurnStatus.Success && final.Event.Answer == null &&
                final.State.OpenClaim == null && final.Usage.OpenReservations == 0,
                fault + " settles once without an answer or an open reservation");
            if (fault is "throws" or "malformed Unknown" or "null" or "oversize")
                Check(final.Event.Status == TurnStatus.Unknown && final.Event.Reason == PeerReasons.ProviderDiagnostic &&
                    final.State.State == PeerRoomState.Paused && final.State.StateReason == PeerReasons.TurnUnknown,
                    fault + " is the coordinator's paused Unknown with a sanitized diagnostic");
            if (fault is "credential" or "second sensitive")
                Check(final.Event.Reason == PeerReasons.Sensitive, fault + " is screened by C15 before publication");
        }
    }

    static async Task StopChecks(RoomsPilot.Options config, X509Certificate2 server)
    {
        foreach (var fault in new[] { "confirmed stop", "other cancellation", "late success", "deadline", "waiting deadline", "unsettled adapter" })
        {
            using var stop = new CancellationTokenSource();
            var clock = new Clock();
            var delayed = new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool accountedAttempt = false;
            var trace = new Trace { Clock = clock, AfterSettlement = (ctx, settled) =>
            {
                if (ctx.Purpose != TurnPurpose.Synthesis || settled.Event.ClaimToken is not Guid token) return;
                var scope = new UsageScope(ctx.Spec.ProjectId!.Value, ctx.Spec.RoomId, ctx.Enrollments[ctx.Work.Item.To].Approved.ProviderId);
                accountedAttempt = token != settled.Event.ItemId && ctx.Usage.Reserve(token, scope, 256) == Admission.AlreadyRecorded;
            }, Substitute = (request, ct) =>
            {
                if (request.Purpose != TurnPurpose.Synthesis) return null;
                if (fault == "waiting deadline")
                {
                    // The adapter has actually entered. Trigger the registered turn timer while its result is outstanding.
                    var waiting = delayed.Task.WaitAsync(ct);
                    clock.Now = request.DeadlineUtc;
                    if (clock.TurnTimer?.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan) != true)
                        throw new InvalidOperationException("Missing active synthesis deadline timer.");
                    return waiting;
                }
                if (fault == "deadline") clock.Now = request.DeadlineUtc.AddTicks(1);
                else stop.Cancel();
                if (fault == "confirmed stop") ct.ThrowIfCancellationRequested();
                if (fault == "other cancellation")
                    return Task.FromCanceled<TurnResult>(new CancellationToken(true));
                if (fault == "unsettled adapter") return delayed.Task;
                return Return(TurnStatus.Success, PrivateDiagnostic);
            } };
            try { await RefusedHost(fault, trace, config, server, stop.Token); }
            finally { delayed.TrySetResult(new(TurnStatus.Success, PrivateDiagnostic, null, null, [])); }
            var final = trace.Settlements.Last();
            Check(trace.Calls.Count==4 && final.Event.Answer == null && final.Usage.OpenReservations == 0,
                fault + " withholds the late synthesis and settles its real quota reservation");
            Check(accountedAttempt, fault + " retains the settled C30 receipt on the claim token so a new attempt has a distinct identity");
            if (fault is "other cancellation" or "unsettled adapter")
                Check(final.Event is { Status: TurnStatus.Unknown, Reason: PeerReasons.ProviderDiagnostic } &&
                    final.State.StateReason == PeerReasons.TurnUnknown, fault + " during host stop cannot requeue");
            if (fault == "confirmed stop")
                Check(final.Event.Reason == PeerReasons.Interrupted && final.State.Items.Last().State == PeerItemState.Queued &&
                    final.Event.ClaimToken != final.Event.ItemId, "confirmed coordinator stop requeues its original work item");
            if (fault == "late success")
                Check(final.Event is { Status: TurnStatus.Cancelled, Reason: PeerReasons.InterruptedLate },
                    "a known success after host stop is settled once as an unpublished late cancellation");
            if (fault is "deadline" or "waiting deadline")
                Check(final.Event.Status == TurnStatus.TimedOut, fault + " settles synthesis as timed out");
        }
    }
}
