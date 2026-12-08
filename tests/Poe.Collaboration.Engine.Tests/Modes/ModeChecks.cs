using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Poe.Collaboration.Engine.Modes;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Collaboration.Engine.Tests.Modes;

/// <summary>
/// Deterministic offline test suite for C18 collaboration modes bound directly to merged C26 contracts
/// (<see cref="IModeStrategy"/>, <see cref="RoomSpec"/>, <see cref="Slot"/>, <see cref="SettledSlot"/>,
/// <see cref="Capabilities"/>, <see cref="RoomProjection"/>).
/// </summary>
public static class ModeChecks
{
    static readonly Guid AgentA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    static readonly Guid AgentB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    static readonly Guid AgentC = Guid.Parse("33333333-3333-3333-3333-333333333333");
    static readonly Guid AgentD = Guid.Parse("44444444-4444-4444-4444-444444444444");
    static readonly Guid AgentE = Guid.Parse("55555555-5555-5555-5555-555555555555");
    static readonly Guid ForeignAgent = Guid.Parse("99999999-9999-9999-9999-999999999999");

    static string Sha256Hex(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    static RoomSpec NewRoom(
        string title,
        StrategyRef strategy,
        ImmutableArray<Seat> seats,
        LimitsV2 limits,
        ImmutableArray<string> capabilities = default,
        long registryRevision = 1) =>
        new(
            Guid.NewGuid(),
            null,
            title,
            strategy,
            seats,
            limits,
            Classification.NonSensitive,
            "v2.policy.1",
            registryRevision,
            capabilities.IsDefault ? [] : capabilities);

    static LimitsV2 PilotLimits(int seats, int rounds = 3, int? maxTurns = null, int turnSeconds = 120, int roomSeconds = 900, int contextBytes = 65536) =>
        new(rounds, maxTurns ?? Math.Min(seats * rounds + 1, 49), turnSeconds, roomSeconds, contextBytes);

    sealed class FakePolicy(Func<ModePolicyRequest, ModePolicyDecision> decide) : IModePolicy
    {
        public List<ModePolicyRequest> Requests { get; } = [];
        public ModePolicyDecision AuthorizeTurn(ModePolicyRequest request)
        {
            Requests.Add(request);
            return decide(request);
        }
    }

    sealed class FakeParticipant(
        Guid agentId,
        Func<RoomSpec, Slot, string, ImmutableArray<ModeMessage>, ImmutableArray<string>, CancellationToken, Task<ModeTurnOutcome>> handler)
        : IModeParticipant
    {
        public Guid AgentId => agentId;
        public List<(Slot Slot, string Phase, ImmutableArray<ModeMessage> Context, ImmutableArray<string> Caps)> Calls { get; } = [];

        public async Task<ModeTurnOutcome> ExecuteAsync(
            RoomSpec room,
            Slot slot,
            string phase,
            ImmutableArray<ModeMessage> context,
            ImmutableArray<string> effectiveCapabilities,
            CancellationToken cancellation)
        {
            Calls.Add((slot, phase, context, effectiveCapabilities));
            return await handler(room, slot, phase, context, effectiveCapabilities, cancellation);
        }
    }

    static ModeMessage BriefMsg(long seq, string content, Visibility visibility = Visibility.Room, params Guid[] recipients) =>
        new(seq, Guid.NewGuid(), SenderKind.Operator, Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            [.. recipients], MessageKind.Question, visibility, null, "brief", content, [], [], "operator");

    sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        readonly object gate = new();
        readonly List<ManualTimer> timers = [];
        DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() { lock (gate) return now; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            List<(TimerCallback Callback, object? State)> due = [];
            lock (gate)
            {
                now += delta;
                foreach (var timer in timers)
                {
                    if (!timer.Disposed && timer.DueUtc <= now)
                    {
                        timer.DueUtc = DateTimeOffset.MaxValue;
                        due.Add((timer.Callback, timer.State));
                    }
                }
            }
            foreach (var (cb, state) in due) cb(state);
        }

        sealed class ManualTimer(ManualClock owner, TimerCallback callback, object? state) : ITimer
        {
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;
            public DateTimeOffset DueUtc { get; set; } = DateTimeOffset.MaxValue;
            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                bool fireNow = false;
                lock (owner.gate)
                {
                    if (Disposed) return false;
                    if (!owner.timers.Contains(this)) owner.timers.Add(this);
                    if (dueTime == Timeout.InfiniteTimeSpan) { DueUtc = DateTimeOffset.MaxValue; return true; }
                    if (dueTime <= TimeSpan.Zero) { DueUtc = DateTimeOffset.MaxValue; fireNow = true; }
                    else DueUtc = owner.now + dueTime;
                }
                if (fireNow) Callback(State);
                return true;
            }

            public void Dispose() { lock (owner.gate) { Disposed = true; DueUtc = DateTimeOffset.MaxValue; owner.timers.Remove(this); } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    sealed class InlineSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }

    public static async Task<int> RunAllAsync()
    {
        int checks = 0;

        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("FAIL " + name);
            checks++;
            Console.WriteLine("PASS " + name);
        }

        void Reject(ErrorCode expected, Action action, string name)
        {
            try { action(); }
            catch (ContractException ex) when (ex.Code == expected) { Check(true, name); return; }
            throw new InvalidOperationException("Allowed " + name);
        }

        async Task RejectAsync(ErrorCode expected, Func<Task> action, string name)
        {
            try { await action(); }
            catch (ContractException ex) when (ex.Code == expected) { Check(true, name); return; }
            throw new InvalidOperationException("Allowed " + name);
        }

        // 1. Registry defaults, fail-closed C26 compatibility & real C26 fixtures (Codex Finding #2)
        {
            var reg = ModeStrategyRegistry.Default;
            Check(reg.DefaultStrategy.Strategy == StrategyRef.Roundtable,
                "registry default strategy is roundtable@1");
            Check(reg.Resolve(null).Strategy == StrategyRef.Roundtable,
                "omitted strategy resolves to roundtable@1");
            Check(reg.DefaultStrategy is IModeStrategy,
                "all C18 strategies directly implement C26 Poe.Contracts.V2.IModeStrategy");
            Reject(ErrorCode.UnsupportedCapability, () => reg.Resolve(new("unknown-mode", 1)),
                "unknown strategy code fails closed with UnsupportedCapability");
            Reject(ErrorCode.UnsupportedCapability, () => reg.Resolve(new("debate", 2)),
                "unknown strategy version fails closed with UnsupportedCapability");

            // Real C26 fresh 3-seat RoomSpec with Capabilities=[] passes ValidateNew and derives Requires=[rooms.participants.n].
            var threeSeatFresh = NewRoom(
                "Three-seat C26 fresh room",
                StrategyRef.Roundtable,
                [new(AgentA, "a", 1), new(AgentB, "b", 1), new(AgentC, "c", 1)],
                PilotLimits(3, 1, maxTurns: 4),
                capabilities: []);
            threeSeatFresh.ValidateNew();
            var encoded3 = WireV2.Encode(threeSeatFresh);
            var decoded3 = WireV2.Decode<RoomSpec>(encoded3, new HashSet<string>(Capabilities.Defined, StringComparer.Ordinal));
            Check(decoded3.Requires.SequenceEqual([Capabilities.ParticipantsN]),
                "real C26 three-seat RoomSpec with empty Capabilities encodes with derived rooms.participants.n");
            RoundtableStrategy.Instance.ValidateRoom(decoded3, requireNew: true);
            Check(true, "C18 accepts valid C26 fresh three-seat RoomSpec with derived Requires");

            // Real C26 historical v1-lifted Roundtable with 1 round / 7 max turns (V1Origin != null)
            var v1History = new Room(
                Guid.NewGuid(),
                null,
                "Historical v1 room",
                RoomMode.Roundtable,
                RoomState.Running,
                2,
                DateTimeOffset.UtcNow,
                [new(AgentA, "author"), new(AgentB, "critic")],
                new RoomLimits(1, 7, 120, 900, 65536),
                Classification.NonSensitive,
                "v1.policy",
                Visibility.Room,
                [Guid.NewGuid()]);
            var lifted = RoomProjection.ToV2(v1History);
            var liftedDecoded = WireV2.Decode<RoomSpec>(WireV2.Encode(lifted), new HashSet<string>(Capabilities.Defined, StringComparer.Ordinal));
            RoundtableStrategy.Instance.ValidateRoom(liftedDecoded, requireNew: false);
            var histSlots = new List<SettledSlot>();
            while (RoundtableStrategy.Instance.Next(liftedDecoded, [.. histSlots]) is { } hs)
                histSlots.Add(new(hs, TurnStatus.Success));
            Check(histSlots.Count == 3 && histSlots[^1].Slot.Purpose == TurnPurpose.Synthesis,
                "C18 interprets historical v1-lifted 1-round/7-max-turn RoomSpec with exact 3-slot plan");
            Reject(ErrorCode.InvalidInput, () => RoundtableStrategy.Instance.ValidateRoom(liftedDecoded, requireNew: true),
                "C18 refuses v1-lifted RoomSpec with V1Origin when admitting a new room");

            var extendedNoCap = NewRoom(
                "Extended without cap", StrategyRef.Roundtable,
                [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                new LimitsV2(4, 9, 120, 900, 65536));
            Reject(ErrorCode.InvalidInput, extendedNoCap.ValidateNew,
                "extended rounds without rooms.limits.extended fails closed");

            var extendedWithCap = NewRoom(
                "Extended with cap", StrategyRef.Roundtable,
                [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                new LimitsV2(4, 9, 120, 900, 65536),
                capabilities: [Capabilities.LimitsExtended]);
            extendedWithCap.ValidateNew();
            Check(true, "extended rounds accepted only with rooms.limits.extended");
        }

        // 2. Per-turn policy request carries authoritative room requirements & enforces missing/revoked group cap (Codex Finding #1)
        {
            var threeSeatRoom = NewRoom(
                "Group Roundtable",
                StrategyRef.Roundtable,
                [new(AgentA, "a", 1), new(AgentB, "b", 1), new(AgentC, "c", 1)],
                PilotLimits(3, 1, maxTurns: 4),
                capabilities: []);

            // 2a. Policy returns Permitted=true with empty effective capabilities -> MUST deny before first dispatch
            var emptyGrantPolicy = new FakePolicy(_ => new(true, [], "ok-without-group-cap"));
            var pNeverA = new FakeParticipant(AgentA, (_, _, _, _, _, _) => throw new InvalidOperationException("must not dispatch A"));
            var pNeverB = new FakeParticipant(AgentB, (_, _, _, _, _, _) => throw new InvalidOperationException("must not dispatch B"));
            var pNeverC = new FakeParticipant(AgentC, (_, _, _, _, _, _) => throw new InvalidOperationException("must not dispatch C"));
            var deniedGroup = await new ModeSessionDriver(emptyGrantPolicy, [pNeverA, pNeverB, pNeverC])
                .RunAsync(threeSeatRoom, [BriefMsg(1, "Brief")]);

            Check(emptyGrantPolicy.Requests.Count == 1 &&
                  emptyGrantPolicy.Requests[0].RequiredCapabilities.SequenceEqual([Capabilities.ParticipantsN]) &&
                  deniedGroup.Termination.Status == ModeRoomStatus.Paused &&
                  deniedGroup.Termination.Reason == RoomReasons.PolicyDenied &&
                  deniedGroup.SettledRecords.Length == 1 &&
                  deniedGroup.SettledRecords[0].DiagnosticCode == "policy.missingRequiredCapability" &&
                  pNeverA.Calls.Count == 0 && pNeverB.Calls.Count == 0 && pNeverC.Calls.Count == 0,
                "driver passes authoritative room requirements (rooms.participants.n) and denies missing grant with zero participant calls");

            // 2b. Mid-room revocation of rooms.participants.n after turn 1 -> zero subsequent participant calls
            int turnNum = 0;
            var revokeGroupPolicy = new FakePolicy(_ => ++turnNum == 1
                ? new(true, [Capabilities.ParticipantsN], "ok")
                : new(true, [], "revoked-group-cap"));
            var pOkA = new FakeParticipant(AgentA, (_, _, _, _, _, _) => Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "A ok", [])));
            var pRevokedB = new FakeParticipant(AgentB, (_, _, _, _, _, _) => throw new InvalidOperationException("must not dispatch after revocation"));
            var revokedGroup = await new ModeSessionDriver(revokeGroupPolicy, [pOkA, pRevokedB, pNeverC])
                .RunAsync(threeSeatRoom, [BriefMsg(1, "Brief")]);
            Check(pOkA.Calls.Count == 1 && pRevokedB.Calls.Count == 0 && pNeverC.Calls.Count == 0 &&
                  revokedGroup.SettledRecords.Length == 2 &&
                  revokedGroup.SettledRecords[1].Settled.Status == TurnStatus.Denied &&
                  revokedGroup.SettledRecords[1].DiagnosticCode == "policy.missingRequiredCapability" &&
                  revokedGroup.Termination.Status == ModeRoomStatus.Paused &&
                  revokedGroup.Termination.Reason == RoomReasons.PolicyDenied,
                "revoked rooms.participants.n mid-room stops before next turn with zero subsequent participant calls");
        }

        // 3. Roundtable v1 regression parity (exact 2-seat plan + 8-seat scaling + purity)
        {
            var twoSeat = NewRoom(
                "Compare evidence", StrategyRef.Roundtable,
                [new(AgentA, "author", 1), new(AgentB, "critic", 1)],
                new LimitsV2(3, 7, 120, 900, 65536));

            var settled = new List<SettledSlot>();
            var planned = new List<Slot>();
            while (true)
            {
                var next1 = RoundtableStrategy.Instance.Next(twoSeat, [.. settled]);
                var next2 = RoundtableStrategy.Instance.Next(twoSeat, [.. settled]);
                Check(next1 == next2, $"roundtable Next is pure at slot {planned.Count}");
                if (next1 is null) break;
                planned.Add(next1);
                if (planned.Count == 3)
                {
                    settled.Add(new(next1, TurnStatus.TimedOut));
                    var retry = RoundtableStrategy.Instance.Next(twoSeat, [.. settled]);
                    Check(retry == next1, "roundtable re-plans exact same slot after non-success interruption");
                }
                settled.Add(new(next1, TurnStatus.Success));
            }

            Check(planned.Select(s => s.AgentId).SequenceEqual([AgentA, AgentB, AgentA, AgentB, AgentA, AgentB, AgentA]) &&
                  planned.Select(s => s.Round).SequenceEqual([1, 1, 2, 2, 3, 3, 3]) &&
                  planned.Select(s => s.Purpose).SequenceEqual([
                      TurnPurpose.InitialAssessment, TurnPurpose.InitialAssessment,
                      TurnPurpose.PeerReply, TurnPurpose.PeerReply,
                      TurnPurpose.PeerReply, TurnPurpose.PeerReply,
                      TurnPurpose.Synthesis]),
                "roundtable@1 matches v1 2-seat 7-slot plan identically");

            var eightSeats = Enumerable.Range(1, 8).Select(i => new Seat(Guid.Parse($"{i:D8}-0000-0000-0000-000000000000"), $"seat-{i}", 1)).ToImmutableArray();
            var eightRoom = NewRoom("Eight-seat roundtable", StrategyRef.Roundtable, eightSeats, new LimitsV2(3, 25, 120, 900, 65536));
            var eightPlan = new List<SettledSlot>();
            while (RoundtableStrategy.Instance.Next(eightRoom, [.. eightPlan]) is { } s)
                eightPlan.Add(new(s, TurnStatus.Success));
            Check(eightPlan.Count == 25 && eightPlan[^1].Slot.Purpose == TurnPurpose.Synthesis && eightPlan[^1].Slot.AgentId == eightSeats[0].AgentId,
                "roundtable@1 scales deterministically to 8 seats within finite turn bounds");
        }

        // 4. Debate mode: independent proposals -> cross-critique -> synthesis without forced consensus
        {
            var badNoDebaters = NewRoom("Bad debate", StrategyRef.Debate, [new(AgentA, "moderator", 1), new(AgentB, "pro", 1)], PilotLimits(2, 2));
            Reject(ErrorCode.InvalidInput, () => DebateStrategy.Instance.ValidateRoom(badNoDebaters, requireNew: true),
                "debate refuses fewer than two debaters when moderator is seated");

            var room = NewRoom(
                "Architecture debate", StrategyRef.Debate,
                [new(AgentA, "pro", 1), new(AgentB, "con", 1), new(AgentC, "moderator", 1)],
                new LimitsV2(2, 5, 120, 900, 65536));

            var brief = new[]
            {
                BriefMsg(1, "Evaluate option X vs option Y."),
                BriefMsg(2, "Private note for Pro only.", Visibility.Recipients, AgentA),
                BriefMsg(3, "Operator internal audit note.", Visibility.Operator)
            };

            var policy = new FakePolicy(_ => new(true, [Capabilities.ParticipantsN], "ok"));
            var pA = new FakeParticipant(AgentA, (_, _, phase, _, _, _) => Task.FromResult(
                phase == "independent-proposal"
                    ? new ModeTurnOutcome(TurnStatus.Success, "Pro favors option X.", ["Latency budget favors X."])
                    : new ModeTurnOutcome(TurnStatus.Success, "Pro critiques Y complexity.", ["Operational complexity remains disputed."])));
            var pB = new FakeParticipant(AgentB, (_, _, phase, _, _, _) => Task.FromResult(
                phase == "independent-proposal"
                    ? new ModeTurnOutcome(TurnStatus.Success, "Con favors option Y.", ["Private note dissent."], Visibility.Recipients, [AgentB])
                    : new ModeTurnOutcome(TurnStatus.Success, "Con critiques X migration risk.", ["Migration rollback risk unresolved."])));
            var pC = new FakeParticipant(AgentC, (_, _, _, _, _, _) => Task.FromResult(
                new ModeTurnOutcome(TurnStatus.Success, "Summary: everyone agrees on X.", [], ClaimsConsensus: true)));

            var transcript = await new ModeSessionDriver(policy, [pA, pB, pC]).RunAsync(room, brief);
            Check(transcript.Termination.Status == ModeRoomStatus.Completed &&
                  transcript.Termination.Reason == RoomReasons.SynthesisRecorded &&
                  transcript.Termination.HasUnresolvedDisagreement &&
                  transcript.SettledRecords.Select(r => (r.Settled.Slot.AgentId, r.Phase)).SequenceEqual([
                      (AgentA, "independent-proposal"),
                      (AgentB, "independent-proposal"),
                      (AgentA, "cross-critique"),
                      (AgentB, "cross-critique"),
                      (AgentC, "debate-synthesis")]),
                "debate follows independent proposals -> cross-critique -> moderator synthesis");

            var synthMsg = transcript.Messages.Last();
            Check(!pB.Calls[0].Context.Any(m => m.Content.Contains("Pro favors")) &&
                  !pC.Calls[0].Context.Any(m => m.Content.Contains("Operator internal")) &&
                  synthMsg.Disagreements.Contains("Latency budget favors X.") &&
                  synthMsg.Disagreements.Contains("Migration rollback risk unresolved.") &&
                  !synthMsg.Disagreements.Contains("Private note dissent."),
                "debate isolates round-1 proposals/private notes and preserves public disagreements without forcing consensus");
        }

        // 5. Lead-Specialists mode: bounded assignments & round-1 sibling isolation
        {
            var noLead = NewRoom("Missing lead", StrategyRef.LeadSpecialists, [new(AgentA, "backend", 1), new(AgentB, "frontend", 1)], PilotLimits(2, 2));
            Reject(ErrorCode.InvalidInput, () => LeadSpecialistsStrategy.Instance.ValidateRoom(noLead, requireNew: true),
                "lead-specialists refuses room with no lead seat");

            var room = NewRoom(
                "Feature design", StrategyRef.LeadSpecialists,
                [new(AgentB, "storage", 1), new(AgentA, "lead", 1), new(AgentC, "security", 1)],
                new LimitsV2(2, 7, 120, 900, 65536));

            var policy = new FakePolicy(_ => new(true, [Capabilities.ParticipantsN], "ok"));
            var pLead = new FakeParticipant(AgentA, (_, _, phase, _, _, _) => Task.FromResult(phase switch
            {
                "lead-framing" => new ModeTurnOutcome(TurnStatus.Success, "Lead framing: storage checks WAL; security checks ACL.", []),
                "lead-review" => new ModeTurnOutcome(TurnStatus.Success, "Lead review: reconcile WAL lock with ACL boundary.", []),
                _ => new ModeTurnOutcome(TurnStatus.Success, "Lead synthesis complete.", [], ClaimsConsensus: true)
            }));
            var pStorage = new FakeParticipant(AgentB, (_, _, phase, _, _, _) => Task.FromResult(phase == "specialist-work"
                ? new ModeTurnOutcome(TurnStatus.Success, "Storage specialist round-1 analysis.", ["WAL lock duration disputed."])
                : new ModeTurnOutcome(TurnStatus.Success, "Storage specialist revision.", [])));
            var pSecurity = new FakeParticipant(AgentC, (_, _, phase, _, _, _) => Task.FromResult(phase == "specialist-work"
                ? new ModeTurnOutcome(TurnStatus.Success, "Security specialist round-1 analysis.", ["ACL scope needs tighter pin."])
                : new ModeTurnOutcome(TurnStatus.Success, "Security specialist revision.", [])));

            var transcript = await new ModeSessionDriver(policy, [pLead, pStorage, pSecurity])
                .RunAsync(room, [BriefMsg(1, "Design offline persistence."), BriefMsg(2, "Private lead directive for storage", Visibility.Recipients, AgentB)]);

            Check(transcript.SettledRecords.Select(r => (r.Settled.Slot.AgentId, r.Phase)).SequenceEqual([
                      (AgentA, "lead-framing"), (AgentB, "specialist-work"), (AgentC, "specialist-work"),
                      (AgentA, "lead-review"), (AgentB, "specialist-revision"), (AgentC, "specialist-revision"),
                      (AgentA, "lead-synthesis")]) &&
                  pSecurity.Calls[0].Context.Any(m => m.Content.Contains("Lead framing")) &&
                  !pSecurity.Calls[0].Context.Any(m => m.Content.Contains("Storage specialist round-1")) &&
                  !pSecurity.Calls[0].Context.Any(m => m.Content.Contains("Private lead directive")) &&
                  transcript.Messages.Last().Disagreements.Contains("WAL lock duration disputed."),
                "lead-specialists enforces lead framing, round-1 sibling specialist isolation, and disagreement-preserving synthesis");
        }

        // 6. Research mode: locator verification, invalid-audience citation enforcement, empty-catalog no-consensus (Codex Finding #3)
        {
            string doc1Digest = Sha256Hex("Verified RFC section 4.2 content");
            string doc2Digest = Sha256Hex("Draft unverified blog note");
            string privateDigest = Sha256Hex("Private source for AgentA only");
            var catalog = new ModeEvidenceCatalog(
            [
                new ModeSourceRecord("src-rfc-42", "page 2", doc1Digest, Verified: true),
                new ModeSourceRecord("src-draft-note", "notes/draft.md#L10", doc2Digest, Verified: false),
                new ModeSourceRecord("src-private-a", "private/a.txt#L1", privateDigest, Verified: true, Visibility.Recipients, [AgentA])
            ]);

            var room = NewRoom(
                "Protocol research", ModeStrategies.Research,
                [new(AgentA, "researcher", 1), new(AgentB, "verifier", 1)],
                new LimitsV2(2, 5, 120, 900, 65536));

            var policy = new FakePolicy(_ => new(true, [Capabilities.StrategiesV2], "ok"));

            var goodA = new FakeParticipant(AgentA, (_, _, phase, _, _, _) => Task.FromResult(phase switch
            {
                "independent-hypothesis" => new ModeTurnOutcome(TurnStatus.Success, "Hypothesis A.", []),
                _ => new ModeTurnOutcome(TurnStatus.Success, "Verified page 2.", ["Draft note contradicts page 2."],
                    Citations: [new("src-rfc-42", "page 2", "Envelope pins digest", doc1Digest, ClaimedVerified: true)])
            }));
            var goodB = new FakeParticipant(AgentB, (_, _, phase, _, _, _) => Task.FromResult(phase switch
            {
                "independent-hypothesis" => new ModeTurnOutcome(TurnStatus.Success, "Hypothesis B.", []),
                "evidence-verification" => new ModeTurnOutcome(TurnStatus.Success, "Checked draft as unverified.", [],
                    Citations: [new("src-draft-note", "notes/draft.md#L10", "Unverified claim", doc2Digest, ClaimedVerified: false)]),
                _ => new ModeTurnOutcome(TurnStatus.Success, "Evidence-backed synthesis.", [],
                    Citations: [new("src-rfc-42", "page 2", "Confirmed requirement", doc1Digest, ClaimedVerified: true)])
            }));

            var okResearch = await new ModeSessionDriver(policy, [goodA, goodB]).RunAsync(room, [BriefMsg(1, "Investigate framing.")], catalog);
            Check(okResearch.Termination.Status == ModeRoomStatus.Completed && okResearch.SettledRecords[^1].Settled.Slot.AgentId == AgentB,
                "research completes with verified registered source citations and verifier synthesis");

            // Codex Finding #3a: fabricated locator ("page 999999" for source registered at "page 2") with same source ID & digest MUST be refused
            var verifySlot = new Slot(AgentA, 2, TurnPurpose.PeerReply, "researcher");
            var fakeLocatorDecision = ResearchStrategy.Instance.EvaluateOutcome(
                room, verifySlot,
                new ModeTurnOutcome(TurnStatus.Success, "Claiming page 999999.", [],
                    Citations: [new("src-rfc-42", "page 999999", "Fabricated page", doc1Digest, ClaimedVerified: true)]),
                [], catalog);
            Check(!fakeLocatorDecision.Accepted &&
                  fakeLocatorDecision.EffectiveOutcome.Status == TurnStatus.Failed &&
                  fakeLocatorDecision.DiagnosticCode == "evidence.fabricated",
                "research rejects fabricated locator (page 999999 != page 2) even with matching source ID and digest");

            // Codex Finding #3b: invalid recipient MUST NOT bypass citation validation (nonexistent source must fail, not survive as operator-visible)
            var badAudienceFakeSource = ResearchStrategy.Instance.EvaluateOutcome(
                room, verifySlot,
                new ModeTurnOutcome(TurnStatus.Success, "Private fabricated claim.", [], Visibility.Recipients, [ForeignAgent],
                    Citations: [new("src-nonexistent", "page 1", "Invented", null, ClaimedVerified: true)]),
                [], catalog);
            Check(!badAudienceFakeSource.Accepted &&
                  badAudienceFakeSource.EffectiveOutcome.Status == TurnStatus.Failed &&
                  badAudienceFakeSource.DiagnosticCode == "evidence.fabricated",
                "research enforces citation validation after audience narrowing so nonexistent sources never survive");

            // Codex Finding #3c: empty catalog MUST still reject synthesis with no citations, no gap, and ClaimsConsensus=true
            var synthSlot = new Slot(AgentB, 2, TurnPurpose.Synthesis, "verifier");
            var emptyCatalogSynthesis = ResearchStrategy.Instance.EvaluateOutcome(
                room, synthSlot,
                new ModeTurnOutcome(TurnStatus.Success, "Everyone agrees with no sources.", [], ClaimsConsensus: true, ReportsEvidenceGap: false),
                [], ModeEvidenceCatalog.Empty);
            Check(!emptyCatalogSynthesis.Accepted &&
                  emptyCatalogSynthesis.EffectiveOutcome.Status == TurnStatus.Failed &&
                  emptyCatalogSynthesis.DiagnosticCode == "evidence.missing",
                "research rejects synthesis without citations or explicit evidence gap even when catalog is empty");

            // Empty catalog WITH explicit ReportsEvidenceGap=true IS accepted and clears ClaimsConsensus
            var emptyCatalogGap = ResearchStrategy.Instance.EvaluateOutcome(
                room, synthSlot,
                new ModeTurnOutcome(TurnStatus.Success, "No sources exist yet; gap recorded.", ["Evidence unavailable."], ClaimsConsensus: true, ReportsEvidenceGap: true),
                [], ModeEvidenceCatalog.Empty);
            Check(emptyCatalogGap.Accepted && !emptyCatalogGap.EffectiveOutcome.ClaimsConsensus,
                "research accepts empty-catalog synthesis only when explicit ReportsEvidenceGap is set and clears consensus");

            // Private source leak into room-visible answer still rejected
            var privateLeak = ResearchStrategy.Instance.EvaluateOutcome(
                room, verifySlot,
                new ModeTurnOutcome(TurnStatus.Success, "Leaking private source.", [], Visibility.Room, [],
                    Citations: [new("src-private-a", "private/a.txt#L1", "Leaked", privateDigest, ClaimedVerified: true)]),
                [], catalog);
            Check(!privateLeak.Accepted && privateLeak.DiagnosticCode == "evidence.visibility",
                "research rejects citing a recipient-scoped source in a room-visible message");
        }

        // 7. Red-Team / Red-Blue mode: zero adversarial permissions including C26 Capabilities.Delegation (rooms.delegation)
        {
            var room = NewRoom(
                "Security red-blue review", ModeStrategies.RedTeam,
                [new(AgentA, "blue", 1), new(AgentB, "blue", 1), new(AgentC, "red", 1), new(AgentD, "red", 1), new(AgentE, "arbiter", 1)],
                new LimitsV2(2, 9, 120, 900, 65536));

            var overPolicy = new FakePolicy(_ => new(true, Capabilities.Defined, "fixture-all-c26-caps"));
            var pBlue1 = new FakeParticipant(AgentA, (_, slot, phase, _, _, _) => Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, $"Blue1 {phase} R{slot.Round}", [])));
            var pBlue2 = new FakeParticipant(AgentB, (_, slot, phase, _, _, _) => Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, $"Blue2 {phase} R{slot.Round}", [])));
            var pRed1 = new FakeParticipant(AgentC, (_, slot, _, _, _, _) => Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, $"Red1 R{slot.Round}", ["Boundary bypass risk."])));
            var pRed2 = new FakeParticipant(AgentD, (_, slot, _, _, _, _) => Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, $"Red2 R{slot.Round}", ["Replay window."])));
            var pArbiter = new FakeParticipant(AgentE, (_, _, _, _, _, _) => Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "Arbiter summary.", [], ClaimsConsensus: true)));

            var rt = await new ModeSessionDriver(overPolicy, [pBlue1, pBlue2, pRed1, pRed2, pArbiter])
                .RunAsync(room, [BriefMsg(1, "Review boundary.")]);

            var redCalls = pRed1.Calls.Concat(pRed2.Calls).ToArray();
            Check(rt.Termination.Status == ModeRoomStatus.Completed &&
                  rt.SettledRecords.Length == 9 &&
                  redCalls.Length == 4 &&
                  redCalls.All(c => c.Caps.SequenceEqual([Capabilities.ParticipantsN, Capabilities.StrategiesV2])) &&
                  redCalls.All(c => !c.Caps.Contains(Capabilities.Delegation) && !c.Caps.Any(ModeCapabilities.Privileged.Contains)) &&
                  pBlue1.Calls.All(c => c.Caps.Contains(Capabilities.ToolsRead)) &&
                  rt.Messages.Last().Disagreements.Contains("Boundary bypass risk.") &&
                  rt.Messages.Last().Disagreements.Contains("Replay window."),
                "red-team strips all privileged C26 capabilities (including rooms.delegation) from red seats and preserves red risks");
        }

        // 8. Context byte budgets & Turn/Room deadlines with indeterminate cleanup (Codex Finding #4)
        {
            var tightRoom = NewRoom(
                "Tight context room", StrategyRef.Roundtable,
                [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                new LimitsV2(2, 5, 120, 900, 32768));

            var okPolicy = new FakePolicy(_ => new(true, [], "ok"));
            var pNeverA = new FakeParticipant(AgentA, (_, _, _, _, _, _) => throw new InvalidOperationException("must not run on oversized brief"));
            var pNeverB = new FakeParticipant(AgentB, (_, _, _, _, _, _) => throw new InvalidOperationException("must not run on oversized brief"));

            // Codex Finding #4a: 40,000-byte brief in a 32,768-byte room MUST be refused with TooLarge before dispatch
            await RejectAsync(
                ErrorCode.TooLarge,
                () => new ModeSessionDriver(okPolicy, [pNeverA, pNeverB]).RunAsync(tightRoom, [BriefMsg(1, new string('x', 40_000))]),
                "driver refuses 40,000-byte brief in a 32,768-byte room with TooLarge before dispatch");

            // Post-brief messages exceeding ContextBytes are bounded chronologically while preserving brief
            var bigA = new FakeParticipant(AgentA, (_, _, _, _, _, _) => Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, new string('A', 12_000), [])));
            var bigB = new FakeParticipant(AgentB, (_, _, _, _, _, _) => Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, new string('B', 12_000), [])));
            var boundedTranscript = await new ModeSessionDriver(okPolicy, [bigA, bigB]).RunAsync(tightRoom, [BriefMsg(1, "Small opening brief.")]);
            Check(boundedTranscript.Termination.Status == ModeRoomStatus.Completed &&
                  bigA.Calls.Concat(bigB.Calls).All(c => ModeLifecycle.MeasureContextBytes(c.Context) <= 32768) &&
                  bigA.Calls.Concat(bigB.Calls).All(c => c.Context.Any(m => m.Content == "Small opening brief.")),
                "driver bounds every dispatched context snapshot to ContextBytes while preserving pre-start brief");

            // Codex Finding #4b: stalled participant waiting on an uncompleted TaskCompletionSource in a 1-second deadline room
            // MUST NOT hang beyond deadline + cleanupGrace and settles deterministically as Unknown / runtime.cleanup_unverified
            var oneSecRoom = NewRoom(
                "One-second deadline room", StrategyRef.Roundtable,
                [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                new LimitsV2(1, 2, 1, 1, 32768));
            var tcs = new TaskCompletionSource<ModeTurnOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stalledA = new FakeParticipant(AgentA, (_, _, _, _, _, _) => tcs.Task);
            var sw = Stopwatch.StartNew();
            var stalledTranscript = await new ModeSessionDriver(okPolicy, [stalledA, pNeverB], cleanupGrace: TimeSpan.FromMilliseconds(150))
                .RunAsync(oneSecRoom, [BriefMsg(1, "Brief")]);
            sw.Stop();
            Check(sw.Elapsed < TimeSpan.FromSeconds(4) &&
                  stalledTranscript.SettledRecords.Length == 1 &&
                  stalledTranscript.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                  stalledTranscript.SettledRecords[0].DiagnosticCode == ModeLifecycle.CleanupUnverifiedDiagnostic &&
                  stalledTranscript.Termination.Status == ModeRoomStatus.Paused &&
                  stalledTranscript.Termination.Reason == RoomReasons.TurnUnknown,
                "stalled participant ignoring cancellation settles promptly as Unknown (runtime.cleanup_unverified) and pauses with turnUnknown");

            // Cooperative participant honoring deadline cancellation settles cleanly as TimedOut
            var coopA = new FakeParticipant(AgentA, async (_, _, _, _, _, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return new ModeTurnOutcome(TurnStatus.Success, "too late", []);
            });
            var turnOnlyTimeoutRoom = NewRoom(
                "Turn-only timeout room", StrategyRef.Roundtable,
                [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                new LimitsV2(1, 2, 1, 10, 32768));
            var timedOutTranscript = await new ModeSessionDriver(okPolicy, [coopA, pNeverB], cleanupGrace: TimeSpan.FromMilliseconds(150))
                .RunAsync(turnOnlyTimeoutRoom, [BriefMsg(1, "Brief")]);
            Check(timedOutTranscript.SettledRecords.Length == 1 &&
                  timedOutTranscript.SettledRecords[0].Settled.Status == TurnStatus.TimedOut &&
                  timedOutTranscript.Termination.Status == ModeRoomStatus.Paused &&
                  timedOutTranscript.Termination.Reason == RoomReasons.TimedOut,
                "cooperative participant cancelled at turn deadline settles cleanly as TimedOut and pauses room");
        }

        // 9. Rooms Amendment 3: host-reserved & malformed provider diagnostics sanitized on Unknown and non-Unknown (Codex Finding #5)
        {
            var room = NewRoom(
                "Diagnostic hygiene", StrategyRef.Debate,
                [new(AgentA, "pro", 1), new(AgentB, "con", 1)],
                new LimitsV2(1, 2, 120, 900, 65536));
            var okPolicy = new FakePolicy(_ => new(true, [], "ok"));
            var pB = new FakeParticipant(AgentB, (_, _, _, _, _, _) => Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "B", [])));

            foreach (var badDiag in new[] { RoomReasons.RecoveredUnknown, "engine.hostStopped", "engine.policyDenied", "INVALID DIAGNOSTIC!" })
            {
                var spoofA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                    Task.FromResult(new ModeTurnOutcome(TurnStatus.Unknown, null, [], DiagnosticCode: badDiag)));
                var tr = await new ModeSessionDriver(okPolicy, [spoofA, pB]).RunAsync(room, [BriefMsg(1, "Brief")]);
                Check(tr.SettledRecords.Length == 1 &&
                      tr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                      tr.SettledRecords[0].DiagnosticCode == ModeLifecycle.ProviderDiagnosticFallback &&
                      tr.Termination.Status == ModeRoomStatus.Paused &&
                      tr.Termination.Reason == RoomReasons.TurnUnknown,
                    $"provider Unknown with reserved/malformed diagnostic '{badDiag}' is rewritten to provider.diagnostic while staying Unknown");
            }

            // Malformed Unknown carrying non-null Answer still stays Unknown with provider.diagnostic (never rewritten to Failed)
            var malformedUnknownA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                Task.FromResult(new ModeTurnOutcome(TurnStatus.Unknown, "illegal text on unknown", ["illegal dissent"], DiagnosticCode: "provider.indeterminate")));
            var malTr = await new ModeSessionDriver(okPolicy, [malformedUnknownA, pB]).RunAsync(room, [BriefMsg(1, "Brief")]);
            Check(malTr.SettledRecords.Length == 1 &&
                  malTr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                  malTr.SettledRecords[0].DiagnosticCode == ModeLifecycle.ProviderDiagnosticFallback &&
                  malTr.Termination.Status == ModeRoomStatus.Paused &&
                  malTr.Termination.Reason == RoomReasons.TurnUnknown &&
                  !malTr.Messages.Any(m => m.Content.Contains("illegal text")),
                "malformed provider Unknown stays Unknown with provider.diagnostic and drops untrusted payload");

            // Legitimate provider Unknown diagnostic survives intact even under concurrent cancellation
            using var ctsUnknown = new CancellationTokenSource();
            var legitUnknownA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
            {
                ctsUnknown.Cancel();
                return Task.FromResult(new ModeTurnOutcome(TurnStatus.Unknown, null, [], DiagnosticCode: "provider.indeterminate"));
            });
            var legitTr = await new ModeSessionDriver(okPolicy, [legitUnknownA, pB]).RunAsync(room, [BriefMsg(1, "Brief")], cancellation: ctsUnknown.Token);
            Check(legitTr.SettledRecords.Length == 1 &&
                  legitTr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                  legitTr.SettledRecords[0].DiagnosticCode == "provider.indeterminate" &&
                  legitTr.Termination.Status == ModeRoomStatus.Paused &&
                  legitTr.Termination.Reason == RoomReasons.TurnUnknown,
                "valid provider Unknown diagnostic survives under concurrent cancellation and pauses with turnUnknown");

            // Amendment 3 / TurnPump.Unverified alignment (Codex review 6235472884 finding #3):
            // 1) reply.sensitive is rejected to provider.diagnostic
            var replySensitiveA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                Task.FromResult(new ModeTurnOutcome(TurnStatus.Unknown, null, [], DiagnosticCode: "reply.sensitive")));
            var sensitiveTr = await new ModeSessionDriver(okPolicy, [replySensitiveA, pB]).RunAsync(room, [BriefMsg(1, "Brief")]);
            Check(sensitiveTr.SettledRecords.Length == 1 &&
                  sensitiveTr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                  sensitiveTr.SettledRecords[0].DiagnosticCode == ModeLifecycle.ProviderDiagnosticFallback &&
                  sensitiveTr.Termination.Status == ModeRoomStatus.Paused &&
                  sensitiveTr.Termination.Reason == RoomReasons.TurnUnknown,
                "provider Unknown with reply.sensitive is rewritten to provider.diagnostic");

            // 2) custom reply screen rejection on diagnostic code is rewritten to provider.diagnostic
            var secretDiagA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                Task.FromResult(new ModeTurnOutcome(TurnStatus.Unknown, null, [], DiagnosticCode: "leak.SECRET-TOKEN")));
            var secretDiagTr = await new ModeSessionDriver(okPolicy, [secretDiagA, pB], containsCredential: s => s.Contains("SECRET-TOKEN"))
                .RunAsync(room, [BriefMsg(1, "Brief")]);
            Check(secretDiagTr.SettledRecords.Length == 1 &&
                  secretDiagTr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                  secretDiagTr.SettledRecords[0].DiagnosticCode == ModeLifecycle.ProviderDiagnosticFallback &&
                  secretDiagTr.Termination.Status == ModeRoomStatus.Paused &&
                  secretDiagTr.Termination.Reason == RoomReasons.TurnUnknown,
                "provider Unknown whose diagnostic fails the reply screen is rewritten to provider.diagnostic");

            // 3) absent (null) diagnostic on well-formed Unknown is preserved as null
            var nullDiagA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                Task.FromResult(new ModeTurnOutcome(TurnStatus.Unknown, null, [], DiagnosticCode: null)));
            var nullDiagTr = await new ModeSessionDriver(okPolicy, [nullDiagA, pB]).RunAsync(room, [BriefMsg(1, "Brief")]);
            Check(nullDiagTr.SettledRecords.Length == 1 &&
                  nullDiagTr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                  nullDiagTr.SettledRecords[0].DiagnosticCode is null &&
                  nullDiagTr.Termination.Status == ModeRoomStatus.Paused &&
                  nullDiagTr.Termination.Reason == RoomReasons.TurnUnknown,
                "well-formed provider Unknown with absent (null) diagnostic preserves null");

            // 4) valid single-segment wire code (fixtureStopped) on well-formed Unknown is preserved verbatim
            var singleSegA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                Task.FromResult(new ModeTurnOutcome(TurnStatus.Unknown, null, [], DiagnosticCode: "fixtureStopped")));
            var singleSegTr = await new ModeSessionDriver(okPolicy, [singleSegA, pB]).RunAsync(room, [BriefMsg(1, "Brief")]);
            Check(singleSegTr.SettledRecords.Length == 1 &&
                  singleSegTr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                  singleSegTr.SettledRecords[0].DiagnosticCode == "fixtureStopped" &&
                  singleSegTr.Termination.Status == ModeRoomStatus.Paused &&
                  singleSegTr.Termination.Reason == RoomReasons.TurnUnknown,
                "well-formed provider Unknown with valid wire code 'fixtureStopped' preserves it verbatim");
        }

        // 10. Ordinary ModeMessage constructor omitting optional Citations + immediate operator-cancel cleanup grace (Codex review 6235472884 findings #1 & #2)
        {
            var okPolicy = new FakePolicy(_ => new(true, [], "ok"));
            var room = NewRoom(
                "Default citations & operator cancel", StrategyRef.Roundtable,
                [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                new LimitsV2(1, 2, 4, 8, 32768));

            // Finding #1: ordinary constructor omitting optional Citations (default ImmutableArray) succeeds through RunAsync
            var defaultCitationsBrief = new ModeMessage(
                1, Guid.NewGuid(), SenderKind.Operator, Guid.NewGuid(), [], MessageKind.Question, Visibility.Room, null, null, "Short operator brief", []);
            Check(defaultCitationsBrief.Citations.IsDefault, "ordinary ModeMessage constructor leaves optional Citations default");
            var quickA = new FakeParticipant(AgentA, (_, _, _, _, _, _) => Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "A reply", [])));
            var quickB = new FakeParticipant(AgentB, (_, _, _, _, _, _) => Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "B reply", [])));
            var defaultBriefTr = await new ModeSessionDriver(okPolicy, [quickA, quickB]).RunAsync(room, [defaultCitationsBrief]);
            Check(defaultBriefTr.Termination.Status == ModeRoomStatus.Completed &&
                  defaultBriefTr.SettledRecords.Length == 2 &&
                  defaultBriefTr.SettledRecords.All(r => r.Settled.Status == TurnStatus.Success),
                "short operator brief with omitted optional Citations completes through ModeSessionDriver.RunAsync");

            // Finding #2a: immediate operator cancel on unresponsive participant starts bounded 50ms cleanup grace without waiting for 4s turn deadline
            var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var unresponsiveA = new FakeParticipant(AgentA, async (_, _, _, _, _, _) =>
            {
                startedTcs.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(10));
                return new ModeTurnOutcome(TurnStatus.Success, "too late", []);
            });
            using var opCancelUnresponsive = new CancellationTokenSource();
            var swOp = System.Diagnostics.Stopwatch.StartNew();
            var opTask = new ModeSessionDriver(okPolicy, [unresponsiveA, quickB], cleanupGrace: TimeSpan.FromMilliseconds(50))
                .RunAsync(room, [defaultCitationsBrief], cancellation: opCancelUnresponsive.Token);
            await startedTcs.Task;
            opCancelUnresponsive.Cancel();
            var opUnresponsiveTr = await opTask;
            swOp.Stop();
            Check(swOp.Elapsed < TimeSpan.FromSeconds(1) &&
                  opUnresponsiveTr.SettledRecords.Length == 1 &&
                  opUnresponsiveTr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                  opUnresponsiveTr.SettledRecords[0].DiagnosticCode == ModeLifecycle.CleanupUnverifiedDiagnostic &&
                  opUnresponsiveTr.Termination.Status == ModeRoomStatus.Paused &&
                  opUnresponsiveTr.Termination.Reason == RoomReasons.TurnUnknown,
                "immediate operator cancel on unresponsive participant starts bounded 50ms cleanup grace instead of waiting for 4s turn deadline");

            // Finding #2b: explicit Unknown returned during cleanup grace after operator cancellation is preserved
            var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupUnknownA = new FakeParticipant(AgentA, async (_, _, _, _, _, ct) =>
            {
                cleanupStarted.TrySetResult();
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch (OperationCanceledException) { }
                await Task.Delay(TimeSpan.FromMilliseconds(15));
                return new ModeTurnOutcome(TurnStatus.Unknown, null, [], DiagnosticCode: "fixtureStopped");
            });
            using var opCancelCleanup = new CancellationTokenSource();
            var swCleanup = System.Diagnostics.Stopwatch.StartNew();
            var cleanupTask = new ModeSessionDriver(okPolicy, [cleanupUnknownA, quickB], cleanupGrace: TimeSpan.FromMilliseconds(200))
                .RunAsync(room, [defaultCitationsBrief], cancellation: opCancelCleanup.Token);
            await cleanupStarted.Task;
            opCancelCleanup.Cancel();
            var cleanupUnknownTr = await cleanupTask;
            swCleanup.Stop();
            Check(swCleanup.Elapsed < TimeSpan.FromSeconds(1) &&
                  cleanupUnknownTr.SettledRecords.Length == 1 &&
                  cleanupUnknownTr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                  cleanupUnknownTr.SettledRecords[0].DiagnosticCode == "fixtureStopped" &&
                  cleanupUnknownTr.Termination.Status == ModeRoomStatus.Paused &&
                  cleanupUnknownTr.Termination.Reason == RoomReasons.TurnUnknown,
                "explicit Unknown returned during operator-cancel cleanup grace is preserved verbatim and pauses with turnUnknown");
        }

        // 11. Codex review 6237013926 regressions:
        //     (1) blocked synchronous cancellation callback on both operator cancel and turn deadline,
        //     (2) strict rejection of malformed required brief collections while normalizing optional Citations,
        //     (3) configured credential diagnostic screening on Unknown, Failed, and Success through ModeSessionDriver.
        {
            var okPolicy = new FakePolicy(_ => new(true, [], "ok"));
            var quickB = new FakeParticipant(AgentB, (_, _, _, _, _, _) => Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "B reply", [])));
            var validBrief = BriefMsg(1, "Blocked callback brief");

            // 11a. Blocked cancellation callback on operator cancel must settle Unknown/runtime.cleanup_unverified BEFORE gate release
            {
                var room = NewRoom(
                    "Blocked callback operator cancel", StrategyRef.Roundtable,
                    [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                    new LimitsV2(1, 2, 4, 8, 32768));
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var callbackExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var releaseGate = new ManualResetEventSlim(false);
                var pendingTurn = new TaskCompletionSource<ModeTurnOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    var blockedA = new FakeParticipant(AgentA, (_, _, _, _, _, ct) =>
                    {
                        ct.Register(() =>
                        {
                            try
                            {
                                callbackEntered.TrySetResult();
                                releaseGate.Wait();
                            }
                            finally { callbackExited.TrySetResult(); }
                        });
                        entered.TrySetResult();
                        return pendingTurn.Task;
                    });
                    using var opCts = new CancellationTokenSource();
                    var runTask = new ModeSessionDriver(okPolicy, [blockedA, quickB], cleanupGrace: TimeSpan.FromMilliseconds(50))
                        .RunAsync(room, [validBrief], cancellation: opCts.Token);
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    opCts.Cancel();
                    await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    var finishedBeforeRelease = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromMilliseconds(350)));
                    Check(finishedBeforeRelease == runTask && !releaseGate.IsSet,
                        "operator cancel with blocked cancellation callback returns before fixture releases callback");
                    var tr = await runTask;
                    Check(tr.Termination.Status == ModeRoomStatus.Paused &&
                          tr.Termination.Reason == RoomReasons.TurnUnknown &&
                          tr.SettledRecords.Length == 1 &&
                          tr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                          tr.SettledRecords[0].DiagnosticCode == ModeLifecycle.CleanupUnverifiedDiagnostic,
                        "operator cancel with blocked callback pauses room and records Unknown / runtime.cleanup_unverified");
                }
                finally
                {
                    releaseGate.Set();
                    pendingTurn.TrySetCanceled();
                    if (callbackEntered.Task.IsCompleted)
                        await callbackExited.Task.WaitAsync(TimeSpan.FromSeconds(2));
                }
            }

            // 11b. Blocked cancellation callback on 1-second turn deadline must settle Unknown/runtime.cleanup_unverified BEFORE gate release
            {
                var room = NewRoom(
                    "Blocked callback deadline", StrategyRef.Roundtable,
                    [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                    new LimitsV2(1, 2, 1, 5, 32768));
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var callbackExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var releaseGate = new ManualResetEventSlim(false);
                var pendingTurn = new TaskCompletionSource<ModeTurnOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    var blockedA = new FakeParticipant(AgentA, (_, _, _, _, _, ct) =>
                    {
                        ct.Register(() =>
                        {
                            try
                            {
                                callbackEntered.TrySetResult();
                                releaseGate.Wait();
                            }
                            finally { callbackExited.TrySetResult(); }
                        });
                        entered.TrySetResult();
                        return pendingTurn.Task;
                    });
                    var runTask = new ModeSessionDriver(okPolicy, [blockedA, quickB], cleanupGrace: TimeSpan.FromMilliseconds(50))
                        .RunAsync(room, [validBrief]);
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    var finishedBeforeRelease = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromMilliseconds(350)));
                    Check(finishedBeforeRelease == runTask && !releaseGate.IsSet,
                        "1s turn deadline with blocked cancellation callback returns before fixture releases callback");
                    var tr = await runTask;
                    Check(tr.Termination.Status == ModeRoomStatus.Paused &&
                          tr.Termination.Reason == RoomReasons.TurnUnknown &&
                          tr.SettledRecords.Length == 1 &&
                          tr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                          tr.SettledRecords[0].DiagnosticCode == ModeLifecycle.CleanupUnverifiedDiagnostic,
                        "1s turn deadline with blocked callback pauses room and records Unknown / runtime.cleanup_unverified");
                }
                finally
                {
                    releaseGate.Set();
                    pendingTurn.TrySetCanceled();
                    if (callbackEntered.Task.IsCompleted)
                        await callbackExited.Task.WaitAsync(TimeSpan.FromSeconds(2));
                }
            }

            // 11c. Brief collection validation: omit optional Citations (allowed), explicit empty collections (allowed),
            //      default RecipientIds / default Disagreements / empty Recipients on Visibility.Recipients (rejected before dispatch)
            {
                var room = NewRoom(
                    "Brief collection checks", StrategyRef.Roundtable,
                    [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                    new LimitsV2(1, 2, 4, 8, 32768));
                int dispatchCalls = 0;
                var countingA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                {
                    Interlocked.Increment(ref dispatchCalls);
                    return Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "A reply", []));
                });
                var countingB = new FakeParticipant(AgentB, (_, _, _, _, _, _) =>
                {
                    Interlocked.Increment(ref dispatchCalls);
                    return Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "B reply", []));
                });
                var driver = new ModeSessionDriver(okPolicy, [countingA, countingB]);

                var omittedCitations = new ModeMessage(
                    1, Guid.NewGuid(), SenderKind.Operator, Guid.NewGuid(), [], MessageKind.Question, Visibility.Room, null, null, "Omitted citations", []);
                Check(omittedCitations.Citations.IsDefault, "omitted optional Citations starts as default");
                var trOmitted = await driver.RunAsync(room, [omittedCitations]);
                Check(trOmitted.Termination.Status == ModeRoomStatus.Completed && dispatchCalls == 2,
                    "brief omitting optional Citations completes normally");

                dispatchCalls = 0;
                var explicitEmpty = new ModeMessage(
                    1, Guid.NewGuid(), SenderKind.Operator, Guid.NewGuid(), [], MessageKind.Question, Visibility.Room, null, null, "Explicit empty", [], []);
                var trExplicit = await driver.RunAsync(room, [explicitEmpty]);
                Check(trExplicit.Termination.Status == ModeRoomStatus.Completed && dispatchCalls == 2,
                    "brief with explicit valid empty collections completes normally");

                var malformedBriefs = new (string Label, ModeMessage Brief)[]
                {
                    ("default RecipientIds on Room brief",
                        new ModeMessage(1, Guid.NewGuid(), SenderKind.Operator, Guid.NewGuid(), default, MessageKind.Question, Visibility.Room, null, null, "Bad recipients", [])),
                    ("default RecipientIds on Recipients brief",
                        new ModeMessage(1, Guid.NewGuid(), SenderKind.Operator, Guid.NewGuid(), default, MessageKind.Question, Visibility.Recipients, null, null, "Bad directed recipients", [])),
                    ("empty RecipientIds on Recipients brief",
                        new ModeMessage(1, Guid.NewGuid(), SenderKind.Operator, Guid.NewGuid(), [], MessageKind.Question, Visibility.Recipients, null, null, "Empty directed recipients", [])),
                    ("default Disagreements on brief",
                        new ModeMessage(1, Guid.NewGuid(), SenderKind.Operator, Guid.NewGuid(), [], MessageKind.Question, Visibility.Room, null, null, "Bad disagreements", default))
                };

                foreach (var (label, badBrief) in malformedBriefs)
                {
                    dispatchCalls = 0;
                    bool threwInvalidInput = false;
                    try { await driver.RunAsync(room, [badBrief]); }
                    catch (ContractException ex) when (ex.Code == ErrorCode.InvalidInput) { threwInvalidInput = true; }
                    Check(threwInvalidInput && dispatchCalls == 0,
                        $"malformed brief ({label}) is rejected with InvalidInput before first participant call");
                }
            }

            // 11d. Configured containsCredential screen applies across Unknown, Failed, and Success through ModeSessionDriver
            {
                var room = NewRoom(
                    "Diagnostic screen across statuses", StrategyRef.Roundtable,
                    [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                    new LimitsV2(1, 2, 4, 8, 32768));

                foreach (var (label, outcome) in new (string, ModeTurnOutcome)[]
                {
                    ("Unknown", new ModeTurnOutcome(TurnStatus.Unknown, null, [], DiagnosticCode: "fixture.RefusedMarker")),
                    ("Failed", new ModeTurnOutcome(TurnStatus.Failed, null, [], DiagnosticCode: "fixture.RefusedMarker")),
                    ("Success", new ModeTurnOutcome(TurnStatus.Success, "Clean answer", [], DiagnosticCode: "fixture.RefusedMarker"))
                })
                {
                    int screenCalls = 0;
                    bool Screen(string value)
                    {
                        Interlocked.Increment(ref screenCalls);
                        return string.Equals(value, "fixture.RefusedMarker", StringComparison.Ordinal);
                    }
                    var pA = new FakeParticipant(AgentA, (_, _, _, _, _, _) => Task.FromResult(outcome));
                    var tr = await new ModeSessionDriver(okPolicy, [pA, quickB], containsCredential: Screen)
                        .RunAsync(room, [validBrief]);
                    Check(screenCalls >= 1 &&
                          tr.SettledRecords[0].Settled.Status == outcome.Status &&
                          tr.SettledRecords[0].DiagnosticCode == ModeLifecycle.ProviderDiagnosticFallback,
                        $"configured credential screen runs on {label} and rewrites fixture.RefusedMarker to provider.diagnostic");
                }

                // Clean non-refused wire diagnostic is screened and preserved on both Failed and Success
                foreach (var (label, outcome) in new (string, ModeTurnOutcome)[]
                {
                    ("Failed", new ModeTurnOutcome(TurnStatus.Failed, null, [], DiagnosticCode: "fixture.AllowedMarker")),
                    ("Success", new ModeTurnOutcome(TurnStatus.Success, "Clean answer", [], DiagnosticCode: "fixture.AllowedMarker"))
                })
                {
                    int screenCalls = 0;
                    bool Screen(string value)
                    {
                        Interlocked.Increment(ref screenCalls);
                        return string.Equals(value, "fixture.RefusedMarker", StringComparison.Ordinal);
                    }
                    var pA = new FakeParticipant(AgentA, (_, _, _, _, _, _) => Task.FromResult(outcome));
                    var tr = await new ModeSessionDriver(okPolicy, [pA, quickB], containsCredential: Screen)
                        .RunAsync(room, [validBrief]);
                    Check(screenCalls >= 1 &&
                          tr.SettledRecords[0].Settled.Status == outcome.Status &&
                          tr.SettledRecords[0].DiagnosticCode == "fixture.AllowedMarker",
                        $"configured credential screen runs on {label} and preserves allowed diagnostic fixture.AllowedMarker");
                }
            }
        }

        // 12. Codex review 6240119733 regressions:
        //     (1) synchronous startup cannot extend turn deadline or block stop/grace,
        //     (2) issued CancellationToken (including WaitHandle) remains usable during cleanup grace,
        //     (3) non-OCE fault during cleanup grace preserves Cancelled/TimedOut/Unknown precedence,
        //     (4) reply screening blocks sensitive Answer, Disagreements, and explicit reply.sensitive from publication.
        {
            var okPolicy = new FakePolicy(_ => new(true, [], "ok"));
            var quickB = new FakeParticipant(AgentB, (_, _, _, _, _, _) => Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "B reply", [])));
            var validBrief = BriefMsg(1, "Review 6240119733 brief");

            // 12a. 600 ms synchronous startup + await cancellation under 1s deadline fires near 1000 ms (not ~1600 ms)
            {
                var room = NewRoom(
                    "Sync startup deadline", StrategyRef.Roundtable,
                    [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                    new LimitsV2(1, 2, 1, 5, 32768));
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long cancelObservedMs = -1;
                var slowSyncA = new FakeParticipant(AgentA, (_, _, _, _, _, ct) =>
                {
                    Thread.Sleep(600);
                    return Task.Run(async () =>
                    {
                        try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
                        catch (OperationCanceledException)
                        {
                            cancelObservedMs = sw.ElapsedMilliseconds;
                            throw;
                        }
                        return new ModeTurnOutcome(TurnStatus.Success, "too late", []);
                    });
                });
                var tr = await new ModeSessionDriver(okPolicy, [slowSyncA, quickB], cleanupGrace: TimeSpan.FromMilliseconds(200))
                    .RunAsync(room, [validBrief]);
                Check(cancelObservedMs is >= 850 and < 1350 &&
                      tr.SettledRecords.Length == 1 &&
                      tr.SettledRecords[0].Settled.Status == TurnStatus.TimedOut &&
                      tr.Termination.Status == ModeRoomStatus.Paused &&
                      tr.Termination.Reason == RoomReasons.TimedOut,
                    $"600ms synchronous startup still hits 1s deadline promptly ({cancelObservedMs}ms) and settles TimedOut");
            }

            // 12b. Participant synchronously waiting on ct.WaitHandle BEFORE returning Task receives deadline cancellation on time
            {
                var room = NewRoom(
                    "Sync wait on token before Task return", StrategyRef.Roundtable,
                    [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                    new LimitsV2(1, 2, 1, 5, 32768));
                var sw = System.Diagnostics.Stopwatch.StartNew();
                bool tokenSignaled = false;
                var syncWaitA = new FakeParticipant(AgentA, (_, _, _, _, _, ct) =>
                {
                    tokenSignaled = ct.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(1400));
                    ct.ThrowIfCancellationRequested();
                    return Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "too late", []));
                });
                var tr = await new ModeSessionDriver(okPolicy, [syncWaitA, quickB], cleanupGrace: TimeSpan.FromMilliseconds(200))
                    .RunAsync(room, [validBrief]);
                sw.Stop();
                Check(tokenSignaled &&
                      sw.ElapsedMilliseconds < 1350 &&
                      tr.SettledRecords.Length == 1 &&
                      tr.SettledRecords[0].Settled.Status == TurnStatus.TimedOut &&
                      tr.Termination.Status == ModeRoomStatus.Paused &&
                      tr.Termination.Reason == RoomReasons.TimedOut,
                    $"participant synchronously waiting on ct.WaitHandle before returning Task is cancelled on 1s deadline ({sw.ElapsedMilliseconds}ms)");
            }

            // 12c. Issued token WaitHandle remains usable 90 ms into 400 ms cleanup grace for both operator cancel and 1s deadline
            {
                var room = NewRoom(
                    "Token WaitHandle usable during grace", StrategyRef.Roundtable,
                    [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                    new LimitsV2(1, 2, 1, 5, 32768));

                // Operator cancel path
                var opStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                bool opWaitHandleOk = false;
                var opGraceA = new FakeParticipant(AgentA, async (_, _, _, _, _, ct) =>
                {
                    opStarted.TrySetResult();
                    try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { }
                    await Task.Delay(90);
                    opWaitHandleOk = ct.WaitHandle.WaitOne(0);
                    return new ModeTurnOutcome(TurnStatus.Unknown, null, [], DiagnosticCode: "fixtureStopped");
                });
                using var opCts = new CancellationTokenSource();
                var opRun = new ModeSessionDriver(okPolicy, [opGraceA, quickB], cleanupGrace: TimeSpan.FromMilliseconds(400))
                    .RunAsync(room, [validBrief], cancellation: opCts.Token);
                await opStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
                opCts.Cancel();
                var opGraceTr = await opRun;
                Check(opWaitHandleOk &&
                      opGraceTr.SettledRecords.Length == 1 &&
                      opGraceTr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                      opGraceTr.SettledRecords[0].DiagnosticCode == "fixtureStopped" &&
                      opGraceTr.Termination.Status == ModeRoomStatus.Paused &&
                      opGraceTr.Termination.Reason == RoomReasons.TurnUnknown,
                    "operator cancel keeps issued token WaitHandle usable 90ms into 400ms cleanup grace and preserves Unknown / fixtureStopped");

                // Deadline path
                bool dlWaitHandleOk = false;
                var dlGraceA = new FakeParticipant(AgentA, async (_, _, _, _, _, ct) =>
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { }
                    await Task.Delay(90);
                    dlWaitHandleOk = ct.WaitHandle.WaitOne(0);
                    return new ModeTurnOutcome(TurnStatus.Unknown, null, [], DiagnosticCode: "fixtureStopped");
                });
                var dlGraceTr = await new ModeSessionDriver(okPolicy, [dlGraceA, quickB], cleanupGrace: TimeSpan.FromMilliseconds(400))
                    .RunAsync(room, [validBrief]);
                Check(dlWaitHandleOk &&
                      dlGraceTr.SettledRecords.Length == 1 &&
                      dlGraceTr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                      dlGraceTr.SettledRecords[0].DiagnosticCode == "fixtureStopped" &&
                      dlGraceTr.Termination.Status == ModeRoomStatus.Paused &&
                      dlGraceTr.Termination.Reason == RoomReasons.TurnUnknown,
                    "1s turn deadline keeps issued token WaitHandle usable 90ms into 400ms cleanup grace and preserves Unknown / fixtureStopped");
            }

            // 12d. Non-OCE fault (InvalidOperationException) during cleanup grace preserves TurnPump stop precedence
            {
                var room = NewRoom(
                    "Fault during cleanup grace", StrategyRef.Roundtable,
                    [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                    new LimitsV2(1, 2, 1, 5, 32768));

                // Operator cancel + InvalidOperationException -> Cancelled / operatorCancel (NOT Failed / Paused)
                var opStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var opFaultA = new FakeParticipant(AgentA, async (_, _, _, _, _, ct) =>
                {
                    opStarted.TrySetResult();
                    try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { }
                    throw new InvalidOperationException("cleanup transport tear-down error");
                });
                using var opCts = new CancellationTokenSource();
                var opRun = new ModeSessionDriver(okPolicy, [opFaultA, quickB], cleanupGrace: TimeSpan.FromMilliseconds(200))
                    .RunAsync(room, [validBrief], cancellation: opCts.Token);
                await opStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
                opCts.Cancel();
                var opFaultTr = await opRun;
                Check(opFaultTr.SettledRecords.Length == 1 &&
                      opFaultTr.SettledRecords[0].Settled.Status == TurnStatus.Cancelled &&
                      opFaultTr.Termination.Status == ModeRoomStatus.Cancelled &&
                      opFaultTr.Termination.Reason == RoomReasons.OperatorCancel,
                    "InvalidOperationException during operator-cancel cleanup settles Cancelled / operatorCancel");

                // Turn deadline + InvalidOperationException -> TimedOut / timedOut (NOT Failed)
                var dlFaultA = new FakeParticipant(AgentA, async (_, _, _, _, _, ct) =>
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { }
                    throw new InvalidOperationException("cleanup transport tear-down error");
                });
                var dlFaultTr = await new ModeSessionDriver(okPolicy, [dlFaultA, quickB], cleanupGrace: TimeSpan.FromMilliseconds(200))
                    .RunAsync(room, [validBrief]);
                Check(dlFaultTr.SettledRecords.Length == 1 &&
                      dlFaultTr.SettledRecords[0].Settled.Status == TurnStatus.TimedOut &&
                      dlFaultTr.Termination.Status == ModeRoomStatus.Paused &&
                      dlFaultTr.Termination.Reason == RoomReasons.TimedOut,
                    "InvalidOperationException during deadline cleanup settles TimedOut / timedOut");
            }

            // 12e. Reply screening rejects sensitive Answer, sensitive Disagreements, and explicit reply.sensitive before publication
            {
                var room = NewRoom(
                    "Reply screening before publication", StrategyRef.Roundtable,
                    [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                    new LimitsV2(1, 2, 4, 8, 32768));

                foreach (var (label, outcome) in new (string, ModeTurnOutcome)[]
                {
                    ("sensitive marker in Answer",
                        new ModeTurnOutcome(TurnStatus.Success, "Leaked SYNTHETIC_SECRET_MARKER in answer", [])),
                    ("sensitive marker in Disagreements",
                        new ModeTurnOutcome(TurnStatus.Success, "Clean answer body", ["Dissent with SYNTHETIC_SECRET_MARKER"])),
                    ("explicit reply.sensitive diagnostic on Success",
                        new ModeTurnOutcome(TurnStatus.Success, "Must not be published", [], DiagnosticCode: "reply.sensitive"))
                })
                {
                    int screenCalls = 0;
                    bool Screen(string text)
                    {
                        Interlocked.Increment(ref screenCalls);
                        return text.Contains("SYNTHETIC_SECRET_MARKER", StringComparison.Ordinal);
                    }
                    var pA = new FakeParticipant(AgentA, (_, _, _, _, _, _) => Task.FromResult(outcome));
                    var tr = await new ModeSessionDriver(okPolicy, [pA, quickB], containsCredential: Screen)
                        .RunAsync(room, [validBrief]);
                    bool noAgentMsgPublished = tr.Messages.All(m => m.SenderKind != SenderKind.Agent);
                    bool expectsScreenCall = !string.Equals(outcome.DiagnosticCode, "reply.sensitive", StringComparison.Ordinal);
                    Check(noAgentMsgPublished &&
                          (!expectsScreenCall || screenCalls >= 1) &&
                          tr.SettledRecords.Length == 1 &&
                          tr.SettledRecords[0].Settled.Status == TurnStatus.Failed &&
                          tr.SettledRecords[0].DiagnosticCode == "reply.sensitive" &&
                          tr.Termination.Status == ModeRoomStatus.Paused &&
                          tr.Termination.Reason == RoomReasons.TurnFailed,
                        $"RunAsync blocks publication ({label}) with Failed / reply.sensitive and zero published agent messages");
                }
            }
        }

        // 13. Codex review 6240791085 regressions:
        //     (1) operator cancel or deadline completing during AuthorizeTurn yields zero participant calls & zero dispatches,
        //     (2) operator cancel or deadline occurring during reply screening publishes zero replies & runs no later seat,
        //     (3) explicit Unknown preserves Unknown / turnUnknown even when operator cancels during screening.
        {
            var okPolicy = new FakePolicy(_ => new(true, [], "ok"));
            var validBrief = BriefMsg(1, "Review 6240791085 brief");

            // 13a. Operator cancel completes while AuthorizeTurn is held -> 0 participant calls, 0 dispatches, Cancelled
            {
                var room = NewRoom(
                    "Cancel during AuthorizeTurn", StrategyRef.Roundtable,
                    [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                    new LimitsV2(1, 2, 4, 8, 32768));
                var authEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var authRelease = new ManualResetEventSlim(false);
                int participantCalls = 0;
                var gatedPolicy = new FakePolicy(_ =>
                {
                    authEntered.TrySetResult();
                    authRelease.Wait();
                    return new(true, [], "ok");
                });
                var pA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                {
                    Interlocked.Increment(ref participantCalls);
                    return Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "must not run", []));
                });
                var pB = new FakeParticipant(AgentB, (_, _, _, _, _, _) =>
                {
                    Interlocked.Increment(ref participantCalls);
                    return Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "must not run", []));
                });
                using var opCts = new CancellationTokenSource();
                var runTask = Task.Run(() => new ModeSessionDriver(gatedPolicy, [pA, pB])
                    .RunAsync(room, [validBrief], cancellation: opCts.Token));
                try
                {
                    await authEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    opCts.Cancel();
                    Check(Volatile.Read(ref participantCalls) == 0, "zero participant calls while AuthorizeTurn is held");
                    authRelease.Set();
                    var tr = await runTask.WaitAsync(TimeSpan.FromSeconds(2));
                    Check(Volatile.Read(ref participantCalls) == 0 &&
                          tr.DispatchedCapabilities.Length == 0 &&
                          tr.Messages.All(m => m.SenderKind != SenderKind.Agent) &&
                          tr.Termination.Status == ModeRoomStatus.Cancelled &&
                          tr.Termination.Reason == RoomReasons.OperatorCancel,
                        "cancellation completing during AuthorizeTurn yields zero participant calls, zero dispatches, and Cancelled");
                }
                finally { authRelease.Set(); }
            }

            // 13b. Operator cancel occurs while benign answer is in gated reply screening -> 0 published replies, 0 later dispatches, Cancelled
            {
                var room = NewRoom(
                    "Cancel during reply screening", StrategyRef.Roundtable,
                    [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                    new LimitsV2(1, 2, 4, 8, 32768));
                var screenEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var screenRelease = new ManualResetEventSlim(false);
                int seatBCalls = 0;
                var pA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                    Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "Benign answer A", [])));
                var pB = new FakeParticipant(AgentB, (_, _, _, _, _, _) =>
                {
                    Interlocked.Increment(ref seatBCalls);
                    return Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "Benign answer B", []));
                });
                bool GatedScreen(string _)
                {
                    screenEntered.TrySetResult();
                    screenRelease.Wait();
                    return false;
                }
                using var opCts = new CancellationTokenSource();
                var runTask = Task.Run(() => new ModeSessionDriver(okPolicy, [pA, pB], containsCredential: GatedScreen)
                    .RunAsync(room, [validBrief], cancellation: opCts.Token));
                try
                {
                    await screenEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    opCts.Cancel();
                    screenRelease.Set();
                    var tr = await runTask.WaitAsync(TimeSpan.FromSeconds(2));
                    Check(Volatile.Read(ref seatBCalls) == 0 &&
                          tr.Messages.All(m => m.SenderKind != SenderKind.Agent) &&
                          tr.SettledRecords.Length == 1 &&
                          tr.SettledRecords[0].Settled.Status == TurnStatus.Cancelled &&
                          tr.Termination.Status == ModeRoomStatus.Cancelled &&
                          tr.Termination.Reason == RoomReasons.OperatorCancel,
                        "operator cancel during reply screening publishes zero replies, dispatches no later seat, and settles Cancelled");
                }
                finally { screenRelease.Set(); }
            }

            // 13c. 1s turn deadline passes while benign answer is in gated reply screening -> 0 published replies, 0 later dispatches, TimedOut
            {
                var room = NewRoom(
                    "Deadline during reply screening", StrategyRef.Roundtable,
                    [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                    new LimitsV2(1, 2, 1, 5, 32768));
                var screenEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var screenRelease = new ManualResetEventSlim(false);
                int seatBCalls = 0;
                var pA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                    Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "Benign answer A", [])));
                var pB = new FakeParticipant(AgentB, (_, _, _, _, _, _) =>
                {
                    Interlocked.Increment(ref seatBCalls);
                    return Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "Benign answer B", []));
                });
                bool GatedScreen(string _)
                {
                    screenEntered.TrySetResult();
                    screenRelease.Wait();
                    return false;
                }
                var runTask = Task.Run(() => new ModeSessionDriver(okPolicy, [pA, pB], containsCredential: GatedScreen)
                    .RunAsync(room, [validBrief]));
                try
                {
                    await screenEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    await Task.Delay(1100);
                    screenRelease.Set();
                    var tr = await runTask.WaitAsync(TimeSpan.FromSeconds(2));
                    Check(Volatile.Read(ref seatBCalls) == 0 &&
                          tr.Messages.All(m => m.SenderKind != SenderKind.Agent) &&
                          tr.SettledRecords.Length == 1 &&
                          tr.SettledRecords[0].Settled.Status == TurnStatus.TimedOut &&
                          tr.Termination.Status == ModeRoomStatus.Paused &&
                          tr.Termination.Reason == RoomReasons.TimedOut,
                        "1s deadline passing during reply screening publishes zero replies, dispatches no later seat, and settles TimedOut");
                }
                finally { screenRelease.Set(); }
            }

            // 13d. Explicit Unknown preserves Unknown / turnUnknown even when operator cancels during screening
            {
                var room = NewRoom(
                    "Unknown during screening with cancel", StrategyRef.Roundtable,
                    [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                    new LimitsV2(1, 2, 4, 8, 32768));
                var screenEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var screenRelease = new ManualResetEventSlim(false);
                int seatBCalls = 0;
                var pA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                    Task.FromResult(new ModeTurnOutcome(TurnStatus.Unknown, null, [], DiagnosticCode: "fixtureStopped")));
                var pB = new FakeParticipant(AgentB, (_, _, _, _, _, _) =>
                {
                    Interlocked.Increment(ref seatBCalls);
                    return Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "must not run", []));
                });
                bool GatedScreen(string _)
                {
                    screenEntered.TrySetResult();
                    screenRelease.Wait();
                    return false;
                }
                using var opCts = new CancellationTokenSource();
                var runTask = Task.Run(() => new ModeSessionDriver(okPolicy, [pA, pB], containsCredential: GatedScreen)
                    .RunAsync(room, [validBrief], cancellation: opCts.Token));
                try
                {
                    await screenEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    opCts.Cancel();
                    screenRelease.Set();
                    var tr = await runTask.WaitAsync(TimeSpan.FromSeconds(2));
                    Check(Volatile.Read(ref seatBCalls) == 0 &&
                          tr.SettledRecords.Length == 1 &&
                          tr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                          tr.SettledRecords[0].DiagnosticCode == "fixtureStopped" &&
                          tr.Termination.Status == ModeRoomStatus.Paused &&
                          tr.Termination.Reason == RoomReasons.TurnUnknown,
                        "explicit Unknown preserves Unknown / fixtureStopped and Paused / turnUnknown when operator cancels during screening");
                }
                finally { screenRelease.Set(); }
            }
        }

        // 14. Codex review 6242312387 regressions (Amendment 3 rule 2):
        //     If the reply screen rejects or throws after operator stop or turn deadline, settle Cancelled or TimedOut
        //     respectively with zero published replies and zero later dispatches; keep uninterrupted refusal as
        //     Failed / reply.sensitive and preserve explicit Unknown.
        {
            var okPolicy = new FakePolicy(_ => new(true, [], "ok"));
            var validBrief = BriefMsg(1, "Review 6242312387 brief");

            foreach (bool throwOnScreen in new[] { false, true })
            {
                string mode = throwOnScreen ? "throwing screen" : "rejecting screen";

                // 14a. Operator cancel while screen is held -> Cancelled / operatorCancel, 0 published, 0 later dispatches
                {
                    var room = NewRoom(
                        $"Cancel with {mode}", StrategyRef.Roundtable,
                        [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                        new LimitsV2(1, 2, 4, 8, 32768));
                    var screenEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var screenRelease = new ManualResetEventSlim(false);
                    int seatBCalls = 0;
                    var pA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                        Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "Reply A under screening", [])));
                    var pB = new FakeParticipant(AgentB, (_, _, _, _, _, _) =>
                    {
                        Interlocked.Increment(ref seatBCalls);
                        return Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "must not run", []));
                    });
                    bool GatedScreen(string _)
                    {
                        screenEntered.TrySetResult();
                        screenRelease.Wait();
                        if (throwOnScreen) throw new InvalidOperationException("synthetic screen fault");
                        return true;
                    }
                    using var opCts = new CancellationTokenSource();
                    var runTask = Task.Run(() => new ModeSessionDriver(okPolicy, [pA, pB], containsCredential: GatedScreen)
                        .RunAsync(room, [validBrief], cancellation: opCts.Token));
                    try
                    {
                        await screenEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                        opCts.Cancel();
                        screenRelease.Set();
                        var tr = await runTask.WaitAsync(TimeSpan.FromSeconds(2));
                        Check(Volatile.Read(ref seatBCalls) == 0 &&
                              tr.Messages.All(m => m.SenderKind != SenderKind.Agent) &&
                              tr.SettledRecords.Length == 1 &&
                              tr.SettledRecords[0].Settled.Status == TurnStatus.Cancelled &&
                              tr.Termination.Status == ModeRoomStatus.Cancelled &&
                              tr.Termination.Reason == RoomReasons.OperatorCancel,
                            $"operator cancel during {mode} settles Cancelled / operatorCancel with zero published replies");
                    }
                    finally { screenRelease.Set(); }
                }

                // 14b. 1s turn deadline passes while screen is held -> TimedOut / timedOut, 0 published, 0 later dispatches
                {
                    var room = NewRoom(
                        $"Deadline with {mode}", StrategyRef.Roundtable,
                        [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                        new LimitsV2(1, 2, 1, 5, 32768));
                    var screenEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var screenRelease = new ManualResetEventSlim(false);
                    int seatBCalls = 0;
                    var pA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                        Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "Reply A under screening", [])));
                    var pB = new FakeParticipant(AgentB, (_, _, _, _, _, _) =>
                    {
                        Interlocked.Increment(ref seatBCalls);
                        return Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "must not run", []));
                    });
                    bool GatedScreen(string _)
                    {
                        screenEntered.TrySetResult();
                        screenRelease.Wait();
                        if (throwOnScreen) throw new InvalidOperationException("synthetic screen fault");
                        return true;
                    }
                    var runTask = Task.Run(() => new ModeSessionDriver(okPolicy, [pA, pB], containsCredential: GatedScreen)
                        .RunAsync(room, [validBrief]));
                    try
                    {
                        await screenEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                        await Task.Delay(1100);
                        screenRelease.Set();
                        var tr = await runTask.WaitAsync(TimeSpan.FromSeconds(2));
                        Check(Volatile.Read(ref seatBCalls) == 0 &&
                              tr.Messages.All(m => m.SenderKind != SenderKind.Agent) &&
                              tr.SettledRecords.Length == 1 &&
                              tr.SettledRecords[0].Settled.Status == TurnStatus.TimedOut &&
                              tr.Termination.Status == ModeRoomStatus.Paused &&
                              tr.Termination.Reason == RoomReasons.TimedOut,
                            $"1s deadline during {mode} settles TimedOut / timedOut with zero published replies");
                    }
                    finally { screenRelease.Set(); }
                }

                // 14c. Uninterrupted refusal/fault -> Failed / reply.sensitive, Paused / turnFailed, 0 published
                {
                    var room = NewRoom(
                        $"Uninterrupted {mode}", StrategyRef.Roundtable,
                        [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                        new LimitsV2(1, 2, 4, 8, 32768));
                    int seatBCalls = 0;
                    var pA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                        Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "Reply A rejected", [])));
                    var pB = new FakeParticipant(AgentB, (_, _, _, _, _, _) =>
                    {
                        Interlocked.Increment(ref seatBCalls);
                        return Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "must not run", []));
                    });
                    bool Screen(string _) => throwOnScreen ? throw new InvalidOperationException("synthetic screen fault") : true;
                    var tr = await new ModeSessionDriver(okPolicy, [pA, pB], containsCredential: Screen)
                        .RunAsync(room, [validBrief]);
                    Check(Volatile.Read(ref seatBCalls) == 0 &&
                          tr.Messages.All(m => m.SenderKind != SenderKind.Agent) &&
                          tr.SettledRecords.Length == 1 &&
                          tr.SettledRecords[0].Settled.Status == TurnStatus.Failed &&
                          tr.SettledRecords[0].DiagnosticCode == "reply.sensitive" &&
                          tr.Termination.Status == ModeRoomStatus.Paused &&
                          tr.Termination.Reason == RoomReasons.TurnFailed,
                        $"uninterrupted {mode} settles Failed / reply.sensitive with zero published replies");
                }

                // 14d. Explicit Unknown under operator cancel with rejecting/throwing screen -> Unknown / provider.diagnostic, Paused / turnUnknown
                {
                    var room = NewRoom(
                        $"Unknown cancel with {mode}", StrategyRef.Roundtable,
                        [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                        new LimitsV2(1, 2, 4, 8, 32768));
                    var screenEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var screenRelease = new ManualResetEventSlim(false);
                    int seatBCalls = 0;
                    var pA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                        Task.FromResult(new ModeTurnOutcome(TurnStatus.Unknown, null, [], DiagnosticCode: "fixtureStopped")));
                    var pB = new FakeParticipant(AgentB, (_, _, _, _, _, _) =>
                    {
                        Interlocked.Increment(ref seatBCalls);
                        return Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "must not run", []));
                    });
                    bool GatedScreen(string _)
                    {
                        screenEntered.TrySetResult();
                        screenRelease.Wait();
                        if (throwOnScreen) throw new InvalidOperationException("synthetic screen fault");
                        return true;
                    }
                    using var opCts = new CancellationTokenSource();
                    var runTask = Task.Run(() => new ModeSessionDriver(okPolicy, [pA, pB], containsCredential: GatedScreen)
                        .RunAsync(room, [validBrief], cancellation: opCts.Token));
                    try
                    {
                        await screenEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                        opCts.Cancel();
                        screenRelease.Set();
                        var tr = await runTask.WaitAsync(TimeSpan.FromSeconds(2));
                        Check(Volatile.Read(ref seatBCalls) == 0 &&
                              tr.SettledRecords.Length == 1 &&
                              tr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                              tr.SettledRecords[0].DiagnosticCode == ModeLifecycle.ProviderDiagnosticFallback &&
                              tr.Termination.Status == ModeRoomStatus.Paused &&
                              tr.Termination.Reason == RoomReasons.TurnUnknown,
                            $"explicit Unknown preserves Unknown / provider.diagnostic and Paused / turnUnknown under operator cancel with {mode}");
                    }
                    finally { screenRelease.Set(); }
                }
            }
        }

        // 15. Codex review 6242506875 regressions:
        //     Mutually exclusive queued-start vs withdrawal on a saturated worker pool:
        //     (1) queued-but-unstarted turn expiring past 1s deadline + 100ms grace settles TimedOut / provider.timeout
        //         with 0 participant calls, 0 dispatches, 0 agent messages (even after pool release & queue drain),
        //     (2) queued-but-unstarted turn cancelled by operator settles Cancelled / operatorCancel with 0 calls/dispatches,
        //     (3) paired control where the participant DOES start and stalls past grace settles Unknown / runtime.cleanup_unverified
        //         with 1 participant call and 1 dispatch.
        {
            var okPolicy = new FakePolicy(_ => new(true, [], "ok"));
            var validBrief = BriefMsg(1, "Review 6242506875 brief");

            async Task<(ModeTranscript Transcript, bool ReturnedBeforeRelease, int ParticipantCalls)> RunSaturatedQueuedCase(bool cancelByOperator)
            {
                var room = NewRoom(
                    cancelByOperator ? "Queued cancel withdrawn" : "Queued deadline withdrawn",
                    StrategyRef.Roundtable,
                    [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                    new LimitsV2(1, 2, 1, 5, 32768));
                var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
                int calls = 0;
                var pA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "must never run", []));
                });
                var pB = new FakeParticipant(AgentB, (_, _, _, _, _, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "must never run", []));
                });

                ModeTranscript? result = null;
                bool returnedBeforeRelease = false;
                Exception? threadError = null;
                var blockers = new List<Task>();
                using var releasePool = new ManualResetEventSlim(false);
                var driverDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                // Run the entire pool-saturated phase on a dedicated OS thread with an inline SynchronizationContext.
                // RunAllAsync awaits driverDone asynchronously so it does NOT hold a ThreadPool worker itself.
                var driverThread = new Thread(() =>
                {
                    ThreadPool.GetMinThreads(out int origMinW, out int origMinIo);
                    ThreadPool.GetMaxThreads(out int origMaxW, out int origMaxIo);
                    int maxWorkers = Environment.ProcessorCount;
                    try
                    {
                        SynchronizationContext.SetSynchronizationContext(new InlineSyncContext());
                        ThreadPool.SetMinThreads(1, 1);
                        ThreadPool.SetMaxThreads(maxWorkers, Math.Max(maxWorkers, origMaxIo));

                        // Hold ThreadPool workers one-by-one until a newly queued probe cannot enter within 150 ms,
                        // proving the pool is saturated regardless of core count or previously created workers.
                        var satDeadline = Stopwatch.StartNew();
                        while (satDeadline.Elapsed < TimeSpan.FromSeconds(5))
                        {
                            var entered = new ManualResetEventSlim(false);
                            blockers.Add(Task.Run(() =>
                            {
                                entered.Set();
                                releasePool.Wait();
                            }));
                            if (!entered.Wait(150))
                                break;
                        }

                        using var opCts = new CancellationTokenSource();
                        var driver = new ModeSessionDriver(okPolicy, [pA, pB], clock: clock, cleanupGrace: TimeSpan.FromMilliseconds(100));
                        var runTask = driver.RunAsync(room, [validBrief], cancellation: opCts.Token);

                        // By the time RunAsync returns its pending Task, executionTask is queued on the saturated pool.
                        if (cancelByOperator)
                        {
                            opCts.Cancel();
                        }
                        else
                        {
                            clock.Advance(TimeSpan.FromMilliseconds(1000));
                            clock.Advance(TimeSpan.FromMilliseconds(150));
                        }

                        returnedBeforeRelease = runTask.IsCompleted && !releasePool.IsSet;
                        if (runTask.IsCompleted)
                            result = runTask.GetAwaiter().GetResult();
                        else
                        {
                            releasePool.Set();
                            result = runTask.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
                        }
                    }
                    catch (Exception ex) { threadError = ex; }
                    finally
                    {
                        releasePool.Set();
                        ThreadPool.SetMaxThreads(origMaxW, origMaxIo);
                        ThreadPool.SetMinThreads(origMinW, origMinIo);
                        driverDone.TrySetResult();
                    }
                }) { IsBackground = true };

                driverThread.Start();
                await driverDone.Task.WaitAsync(TimeSpan.FromSeconds(15));
                if (blockers.Count > 0)
                    await Task.WhenAll(blockers).WaitAsync(TimeSpan.FromSeconds(5));
                // Drain the queue after releasing the pool to prove the withdrawn turn never invokes the participant.
                await Task.Run(() => { }).WaitAsync(TimeSpan.FromSeconds(5));
                if (threadError is not null) throw threadError;
                return (result!, returnedBeforeRelease, Volatile.Read(ref calls));
            }

            // 15a. Queued-but-unstarted turn under 1s deadline + 100ms grace settles TimedOut / provider.timeout with 0 calls/dispatches
            {
                var (tr, beforeRelease, calls) = await RunSaturatedQueuedCase(cancelByOperator: false);
                Check(beforeRelease &&
                      calls == 0 &&
                      tr.DispatchedCapabilities.Length == 0 &&
                      tr.Messages.All(m => m.SenderKind != SenderKind.Agent) &&
                      tr.SettledRecords.Length == 1 &&
                      tr.SettledRecords[0].Settled.Status == TurnStatus.TimedOut &&
                      tr.SettledRecords[0].DiagnosticCode == "provider.timeout" &&
                      tr.Termination.Status == ModeRoomStatus.Paused &&
                      tr.Termination.Reason == RoomReasons.TimedOut,
                    "queued-but-unstarted turn withdrawn on 1s deadline settles TimedOut / provider.timeout with 0 calls, 0 dispatches after queue drain");
            }

            // 15b. Queued-but-unstarted turn withdrawn on operator cancel settles Cancelled / operatorCancel with 0 calls/dispatches
            {
                var (tr, beforeRelease, calls) = await RunSaturatedQueuedCase(cancelByOperator: true);
                Check(beforeRelease &&
                      calls == 0 &&
                      tr.DispatchedCapabilities.Length == 0 &&
                      tr.Messages.All(m => m.SenderKind != SenderKind.Agent) &&
                      tr.SettledRecords.Length == 1 &&
                      tr.SettledRecords[0].Settled.Status == TurnStatus.Cancelled &&
                      tr.Termination.Status == ModeRoomStatus.Cancelled &&
                      tr.Termination.Reason == RoomReasons.OperatorCancel,
                    "queued-but-unstarted turn withdrawn on operator cancel settles Cancelled / operatorCancel with 0 calls, 0 dispatches after queue drain");
            }

            // 15c. Paired control: participant actually starts and stays blocked past 1s deadline + 100ms grace -> Unknown / runtime.cleanup_unverified
            {
                var room = NewRoom(
                    "Started-but-stalled control", StrategyRef.Roundtable,
                    [new(AgentA, "a", 1), new(AgentB, "b", 1)],
                    new LimitsV2(1, 2, 1, 5, 32768));
                var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var stallGate = new TaskCompletionSource<ModeTurnOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                int calls = 0;
                var stalledA = new FakeParticipant(AgentA, (_, _, _, _, _, _) =>
                {
                    Interlocked.Increment(ref calls);
                    entered.TrySetResult();
                    return stallGate.Task;
                });
                var quickB = new FakeParticipant(AgentB, (_, _, _, _, _, _) =>
                    Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "B", [])));
                try
                {
                    var runTask = new ModeSessionDriver(okPolicy, [stalledA, quickB], clock: clock, cleanupGrace: TimeSpan.FromMilliseconds(100))
                        .RunAsync(room, [validBrief]);
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    clock.Advance(TimeSpan.FromMilliseconds(1000));
                    clock.Advance(TimeSpan.FromMilliseconds(150));
                    var tr = await runTask.WaitAsync(TimeSpan.FromSeconds(2));
                    Check(!stallGate.Task.IsCompleted &&
                          Volatile.Read(ref calls) == 1 &&
                          tr.DispatchedCapabilities.Length == 1 &&
                          tr.Messages.All(m => m.SenderKind != SenderKind.Agent) &&
                          tr.SettledRecords.Length == 1 &&
                          tr.SettledRecords[0].Settled.Status == TurnStatus.Unknown &&
                          tr.SettledRecords[0].DiagnosticCode == ModeLifecycle.CleanupUnverifiedDiagnostic &&
                          tr.Termination.Status == ModeRoomStatus.Paused &&
                          tr.Termination.Reason == RoomReasons.TurnUnknown,
                        "paired control: started-but-stalled participant past grace settles Unknown / runtime.cleanup_unverified with 1 call and 1 dispatch");
                }
                finally { stallGate.TrySetCanceled(); }
            }
        }

        Console.WriteLine($"ALL {checks} C18 mode checks passed.");
        return checks;
    }
}

#if MODE_TESTS_RUNNER
public static class ModeTestEntry
{
    public static async Task<int> Main()
    {
        await ModeChecks.RunAllAsync();
        return 0;
    }
}
#endif
