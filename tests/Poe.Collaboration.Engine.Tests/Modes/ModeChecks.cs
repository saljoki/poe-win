using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Poe.Collaboration.Engine.Modes;
using Poe.Contracts;

namespace Poe.Collaboration.Engine.Tests.Modes;

/// <summary>
/// Deterministic offline test suite for C18 collaboration modes (Roundtable, Debate, Lead-Specialists,
/// Research, and Red-Team). Compiles cleanly inside the parent <c>Poe.Collaboration.Engine.Tests</c>
/// assembly and runs standalone via <c>Poe.Collaboration.Engine.Modes.Tests.csproj</c>.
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
        Func<ModeRoomSpec, ModeSlot, ImmutableArray<ModeMessage>, ImmutableArray<string>, CancellationToken, Task<ModeTurnOutcome>> handler)
        : IModeParticipant
    {
        public Guid AgentId => agentId;
        public List<(ModeSlot Slot, ImmutableArray<ModeMessage> Context, ImmutableArray<string> Caps)> Calls { get; } = [];

        public async Task<ModeTurnOutcome> ExecuteAsync(
            ModeRoomSpec room,
            ModeSlot slot,
            ImmutableArray<ModeMessage> context,
            ImmutableArray<string> effectiveCapabilities,
            CancellationToken cancellation)
        {
            Calls.Add((slot, context, effectiveCapabilities));
            return await handler(room, slot, context, effectiveCapabilities, cancellation);
        }
    }

    static ModeMessage BriefMsg(long seq, string content, Visibility visibility = Visibility.Room, params Guid[] recipients) =>
        new(seq, Guid.NewGuid(), SenderKind.Operator, Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            [.. recipients], MessageKind.Question, visibility, null, "brief", content, [], [], "operator");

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

        // 1. Registry defaults, fail-closed capability & validation checks
        {
            var reg = ModeStrategyRegistry.Default;
            Check(reg.DefaultStrategy.Strategy == StrategyRef.Roundtable,
                "registry default strategy is roundtable@1");
            Check(reg.Resolve(null).Strategy == StrategyRef.Roundtable,
                "omitted strategy resolves to roundtable@1");
            Reject(ErrorCode.Denied, () => reg.Resolve(new("unknown-mode", 1)),
                "unknown strategy code fails closed");
            Reject(ErrorCode.Denied, () => reg.Resolve(new("debate", 2)),
                "unknown strategy version fails closed");

            var roomNoV2Cap = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Research without cap", StrategyRef.Research,
                [new(AgentA, "researcher"), new(AgentB, "verifier")],
                ModeLimits.PilotFor(2, 2));
            Reject(ErrorCode.Denied, roomNoV2Cap.Validate,
                "v2 strategy without rooms.strategies capability fails closed");

            var roomNoMultiCap = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Three seats without cap", StrategyRef.Roundtable,
                [new(AgentA, "a"), new(AgentB, "b"), new(AgentC, "c")],
                ModeLimits.PilotFor(3, 2));
            Reject(ErrorCode.Denied, roomNoMultiCap.Validate,
                "more than two seats without rooms.participants.n fails closed");

            var roomExtendedWithoutCap = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Extended rounds without cap", StrategyRef.Roundtable,
                [new(AgentA, "a"), new(AgentB, "b")],
                new ModeLimits(4, 9, 120, 900, 65536));
            Reject(ErrorCode.InvalidInput, roomExtendedWithoutCap.Validate,
                "extended rounds without rooms.limits.extended fails closed");

            var roomExtendedWithCap = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Extended rounds with cap", StrategyRef.Roundtable,
                [new(AgentA, "a"), new(AgentB, "b")],
                new ModeLimits(4, 9, 120, 900, 65536),
                capabilities: [ModeCapabilities.LimitsExtended]);
            roomExtendedWithCap.Validate();
            Check(true, "extended rounds accepted only with rooms.limits.extended");

            var roomDefault = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Default strategy room", null,
                [new(AgentA, "author"), new(AgentB, "critic")],
                ModeLimits.PilotFor(2, 3));
            Check(roomDefault.Strategy == StrategyRef.Roundtable,
                "ModeRoomSpec.Create defaults omitted strategy to roundtable@1");
        }

        // 2. Roundtable v1 regression parity (exact 2-seat plan + 3-seat & 8-seat scaling + purity)
        {
            var twoSeat = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Compare evidence", StrategyRef.Roundtable,
                [new(AgentA, "author"), new(AgentB, "critic")],
                new ModeLimits(3, 7, 120, 900, 65536));

            var settled = new List<SettledModeSlot>();
            var planned = new List<ModeSlot>();
            while (true)
            {
                var next1 = RoundtableStrategy.Instance.Next(twoSeat, [.. settled]);
                var next2 = RoundtableStrategy.Instance.Next(twoSeat, [.. settled]);
                Check(next1 == next2, $"roundtable Next is pure at slot {planned.Count}");
                if (next1 is null) break;
                planned.Add(next1);
                // Insert an interrupted failure on slot 2 before succeeding: slot index must not advance on non-Success.
                if (planned.Count == 3)
                {
                    settled.Add(new(next1, TurnStatus.TimedOut, "provider.timeout"));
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

            var noSynthRoom = twoSeat with { Limits = new ModeLimits(2, 4, 120, 900, 65536) };
            var noSynthSettled = new List<SettledModeSlot>();
            while (RoundtableStrategy.Instance.Next(noSynthRoom, [.. noSynthSettled]) is { } s)
                noSynthSettled.Add(new(s, TurnStatus.Success));
            Check(noSynthSettled.Count == 4 && noSynthSettled.All(s => s.Slot.Purpose != TurnPurpose.Synthesis),
                "roundtable@1 omits synthesis when MaxTurns equals Seats * MaxRounds");

            var eightSeats = Enumerable.Range(1, 8).Select(i => new ModeSeat(Guid.Parse($"{i:D8}-0000-0000-0000-000000000000"), $"seat-{i}")).ToImmutableArray();
            var eightRoom = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Eight-seat roundtable", StrategyRef.Roundtable,
                eightSeats, new ModeLimits(3, 25, 120, 900, 65536),
                capabilities: [ModeCapabilities.ParticipantsN]);
            var eightPlan = new List<SettledModeSlot>();
            while (RoundtableStrategy.Instance.Next(eightRoom, [.. eightPlan]) is { } s)
                eightPlan.Add(new(s, TurnStatus.Success));
            Check(eightPlan.Count == 25 && eightPlan[^1].Slot.Purpose == TurnPurpose.Synthesis && eightPlan[^1].Slot.AgentId == eightSeats[0].AgentId,
                "roundtable@1 scales deterministically to 8 seats within finite turn bounds");
        }

        // 3. Debate mode: independent proposals -> cross-critique -> synthesis without forced consensus
        {
            var badNoDebaters = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Bad debate", StrategyRef.Debate,
                [new(AgentA, "moderator"), new(AgentB, "pro")],
                ModeLimits.PilotFor(2, 2));
            Reject(ErrorCode.InvalidInput, () => DebateStrategy.Instance.ValidateRoom(badNoDebaters),
                "debate refuses fewer than two debaters when moderator is seated");

            var badTwoMods = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Two mods", StrategyRef.Debate,
                [new(AgentA, "moderator"), new(AgentB, "synthesizer"), new(AgentC, "pro"), new(AgentD, "con")],
                ModeLimits.PilotFor(4, 2), capabilities: [ModeCapabilities.ParticipantsN]);
            Reject(ErrorCode.InvalidInput, () => DebateStrategy.Instance.ValidateRoom(badTwoMods),
                "debate refuses more than one moderator/synthesizer seat");

            var room = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Architecture debate", StrategyRef.Debate,
                [new(AgentA, "pro"), new(AgentB, "con"), new(AgentC, "moderator")],
                new ModeLimits(2, 5, 120, 900, 65536),
                capabilities: [ModeCapabilities.ParticipantsN]);

            var brief = new[]
            {
                BriefMsg(1, "Evaluate option X vs option Y."),
                BriefMsg(2, "Private note for Pro only.", Visibility.Recipients, AgentA),
                BriefMsg(3, "Operator internal audit note.", Visibility.Operator)
            };

            var policy = new FakePolicy(_ => new(true, [ModeCapabilities.ParticipantsN], "ok"));
            var pA = new FakeParticipant(AgentA, (_, slot, _, _, _) => Task.FromResult(
                slot.Phase == "independent-proposal"
                    ? new ModeTurnOutcome(TurnStatus.Success, "Pro favors option X.", ["Latency budget favors X."])
                    : new ModeTurnOutcome(TurnStatus.Success, "Pro critiques Y complexity.", ["Operational complexity remains disputed."])));
            var pB = new FakeParticipant(AgentB, (_, slot, _, _, _) => Task.FromResult(
                slot.Phase == "independent-proposal"
                    ? new ModeTurnOutcome(TurnStatus.Success, "Con favors option Y.", ["Private note dissent."], Visibility.Recipients, [AgentB])
                    : new ModeTurnOutcome(TurnStatus.Success, "Con critiques X migration risk.", ["Migration rollback risk unresolved."])));
            var pC = new FakeParticipant(AgentC, (_, _, _, _, _) => Task.FromResult(
                // Synthesizer tries to claim consensus; strategy must retain public disagreements and clear ClaimsConsensus.
                new ModeTurnOutcome(TurnStatus.Success, "Summary: everyone agrees on X.", [], ClaimsConsensus: true)));

            var driver = new ModeSessionDriver(policy, [pA, pB, pC]);
            var transcript = await driver.RunAsync(room, brief);

            Check(transcript.Termination.Status == ModeRoomStatus.Completed &&
                  transcript.Termination.Reason == RoomReasons.SynthesisRecorded &&
                  transcript.Termination.HasUnresolvedDisagreement,
                "debate completes explicitly with preserved unresolved disagreements");
            Check(transcript.SettledSlots.Select(s => (s.Slot.AgentId, s.Slot.Phase)).SequenceEqual([
                (AgentA, "independent-proposal"),
                (AgentB, "independent-proposal"),
                (AgentA, "cross-critique"),
                (AgentB, "cross-critique"),
                (AgentC, "debate-synthesis")]),
                "debate follows independent proposals -> cross-critique -> moderator synthesis");

            // Round-1 independence & visibility isolation
            Check(pA.Calls[0].Context.Select(m => m.Content).SequenceEqual(["Evaluate option X vs option Y.", "Private note for Pro only."]) &&
                  pB.Calls[0].Context.Select(m => m.Content).SequenceEqual(["Evaluate option X vs option Y."]) &&
                  !pB.Calls[0].Context.Any(m => m.Content.Contains("Pro favors")) &&
                  !pC.Calls[0].Context.Any(m => m.Content.Contains("Operator internal")) &&
                  !pC.Calls[0].Context.Any(m => m.Content.Contains("Private note for Pro")),
                "debate isolates independent round-1 proposals, private messages, and operator-only notes");

            var synthMsg = transcript.Messages.Last();
            Check(synthMsg.Kind == MessageKind.Synthesis &&
                  synthMsg.Disagreements.Contains("Latency budget favors X.") &&
                  synthMsg.Disagreements.Contains("Operational complexity remains disputed.") &&
                  synthMsg.Disagreements.Contains("Migration rollback risk unresolved.") &&
                  !synthMsg.Disagreements.Contains("Private note dissent."),
                "debate synthesis preserves all public disagreements without forcing consensus or leaking private dissent");

            // Debate without synthesis slot ends cleanly as completedWithDisagreement
            var noSynthDebate = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Bounded debate", StrategyRef.Debate,
                [new(AgentA, "pro"), new(AgentB, "con")],
                new ModeLimits(1, 2, 120, 900, 65536));
            var tNoSynth = await new ModeSessionDriver(new FakePolicy(_ => new(true, [], "ok")), [pA, pB]).RunAsync(noSynthDebate, [BriefMsg(1, "Brief")]);
            Check(tNoSynth.Termination.Status == ModeRoomStatus.Completed &&
                  tNoSynth.Termination.Reason == ModeLifecycle.CompletedWithDisagreementReason &&
                  tNoSynth.SettledSlots.Length == 2,
                "debate without synthesis terminates cleanly with completedWithDisagreement at finite bound");
        }

        // 4. Lead-Specialists mode: bounded assignments, role validation, and sibling specialist isolation
        {
            var noLead = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Missing lead", StrategyRef.LeadSpecialists,
                [new(AgentA, "backend"), new(AgentB, "frontend")],
                ModeLimits.PilotFor(2, 2));
            Reject(ErrorCode.InvalidInput, () => LeadSpecialistsStrategy.Instance.ValidateRoom(noLead),
                "lead-specialists refuses room with no lead seat");

            var twoLeads = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Two leads", StrategyRef.LeadSpecialists,
                [new(AgentA, "lead"), new(AgentB, "LEAD"), new(AgentC, "security")],
                ModeLimits.PilotFor(3, 2), capabilities: [ModeCapabilities.ParticipantsN]);
            Reject(ErrorCode.InvalidInput, () => LeadSpecialistsStrategy.Instance.ValidateRoom(twoLeads),
                "lead-specialists refuses room with multiple lead seats");

            var room = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Feature design", StrategyRef.LeadSpecialists,
                [new(AgentB, "storage"), new(AgentA, "lead"), new(AgentC, "security")],
                new ModeLimits(2, 7, 120, 900, 65536),
                capabilities: [ModeCapabilities.ParticipantsN]);

            var policy = new FakePolicy(_ => new(true, [ModeCapabilities.ParticipantsN], "ok"));
            var pLead = new FakeParticipant(AgentA, (_, slot, _, _, _) => Task.FromResult(slot.Phase switch
            {
                "lead-framing" => new ModeTurnOutcome(TurnStatus.Success, "Lead framing: storage checks WAL; security checks ACL.", []),
                "lead-review" => new ModeTurnOutcome(TurnStatus.Success, "Lead review: reconcile WAL lock with ACL boundary.", []),
                _ => new ModeTurnOutcome(TurnStatus.Success, "Lead synthesis complete.", [], ClaimsConsensus: true)
            }));
            var pStorage = new FakeParticipant(AgentB, (_, slot, _, _, _) => Task.FromResult(slot.Phase == "specialist-work"
                ? new ModeTurnOutcome(TurnStatus.Success, "Storage specialist round-1 analysis.", ["WAL lock duration disputed."])
                : new ModeTurnOutcome(TurnStatus.Success, "Storage specialist revision.", [])));
            var pSecurity = new FakeParticipant(AgentC, (_, slot, _, _, _) => Task.FromResult(slot.Phase == "specialist-work"
                ? new ModeTurnOutcome(TurnStatus.Success, "Security specialist round-1 analysis.", ["ACL scope needs tighter pin."])
                : new ModeTurnOutcome(TurnStatus.Success, "Security specialist revision.", [])));

            var driver = new ModeSessionDriver(policy, [pLead, pStorage, pSecurity]);
            var transcript = await driver.RunAsync(room, [BriefMsg(1, "Design offline persistence."), BriefMsg(2, "Private lead directive for storage", Visibility.Recipients, AgentB)]);

            Check(transcript.SettledSlots.Select(s => (s.Slot.AgentId, s.Slot.Phase)).SequenceEqual([
                (AgentA, "lead-framing"),
                (AgentB, "specialist-work"),
                (AgentC, "specialist-work"),
                (AgentA, "lead-review"),
                (AgentB, "specialist-revision"),
                (AgentC, "specialist-revision"),
                (AgentA, "lead-synthesis")]),
                "lead-specialists orders lead framing -> bounded specialists -> lead review -> revisions -> lead synthesis regardless of registration order");

            Check(pStorage.Calls[0].Context.Any(m => m.Content.Contains("Lead framing")) &&
                  pStorage.Calls[0].Context.Any(m => m.Content.Contains("Private lead directive")) &&
                  pSecurity.Calls[0].Context.Any(m => m.Content.Contains("Lead framing")) &&
                  !pSecurity.Calls[0].Context.Any(m => m.Content.Contains("Storage specialist round-1")) &&
                  !pSecurity.Calls[0].Context.Any(m => m.Content.Contains("Private lead directive")),
                "lead-specialists round-1 specialists see lead framing and own directed messages but never sibling specialists' round-1 work");

            var leadSynth = transcript.Messages.Last();
            Check(leadSynth.Disagreements.Contains("WAL lock duration disputed.") &&
                  leadSynth.Disagreements.Contains("ACL scope needs tighter pin."),
                "lead synthesis preserves unresolved specialist disagreements");
        }

        // 5. Research mode: independent hypotheses + registered source verification + no fabricated evidence
        {
            string doc1Digest = Sha256Hex("Verified RFC section 4.2 content");
            string doc2Digest = Sha256Hex("Draft unverified blog note");
            string privateDigest = Sha256Hex("Private source for AgentA only");
            var catalog = new ModeEvidenceCatalog(
            [
                new ModeSourceRecord("src-rfc-42", "rfc-42#section-4.2", doc1Digest, Verified: true),
                new ModeSourceRecord("src-draft-note", "notes/draft.md#L10", doc2Digest, Verified: false),
                new ModeSourceRecord("src-private-a", "private/a.txt#L1", privateDigest, Verified: true, Visibility.Recipients, [AgentA])
            ]);

            var room = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Protocol research", StrategyRef.Research,
                [new(AgentA, "researcher"), new(AgentB, "verifier")],
                new ModeLimits(2, 5, 120, 900, 65536),
                capabilities: [ModeCapabilities.StrategiesV2]);

            var policy = new FakePolicy(_ => new(true, [ModeCapabilities.StrategiesV2], "ok"));

            // 5a. Valid evidence-backed research transcript
            var goodA = new FakeParticipant(AgentA, (_, slot, _, _, _) => Task.FromResult(slot.Phase switch
            {
                "independent-hypothesis" => new ModeTurnOutcome(TurnStatus.Success, "Hypothesis A: framing requires digest.", []),
                _ => new ModeTurnOutcome(TurnStatus.Success, "Verified RFC section 4.2.", ["Draft note contradicts section 4.2."],
                    Citations: [new("src-rfc-42", "rfc-42#section-4.2", "Envelope pins digest", doc1Digest, ClaimedVerified: true)])
            }));
            var goodB = new FakeParticipant(AgentB, (_, slot, _, _, _) => Task.FromResult(slot.Phase switch
            {
                "independent-hypothesis" => new ModeTurnOutcome(TurnStatus.Success, "Hypothesis B: check draft note.", []),
                "evidence-verification" => new ModeTurnOutcome(TurnStatus.Success, "Checked draft note as unverified.", [],
                    Citations: [new("src-draft-note", "notes/draft.md#L10", "Unverified claim", doc2Digest, ClaimedVerified: false)]),
                _ => new ModeTurnOutcome(TurnStatus.Success, "Evidence-backed synthesis.", [],
                    Citations: [new("src-rfc-42", "rfc-42#section-4.2", "Confirmed requirement", doc1Digest, ClaimedVerified: true)])
            }));

            var okTranscript = await new ModeSessionDriver(policy, [goodA, goodB]).RunAsync(room, [BriefMsg(1, "Investigate protocol framing.")], catalog);
            Check(okTranscript.Termination.Status == ModeRoomStatus.Completed &&
                  okTranscript.Termination.Reason == RoomReasons.SynthesisRecorded &&
                  okTranscript.SettledSlots[^1].Slot.AgentId == AgentB &&
                  okTranscript.SettledSlots[^1].Slot.Phase == "research-synthesis" &&
                  !goodB.Calls[0].Context.Any(m => m.Content.Contains("Hypothesis A")),
                "research runs independent hypotheses, verified evidence checks, and designated verifier synthesis");

            // 5b. Fabricated SourceId refused
            var fabA = new FakeParticipant(AgentA, (_, slot, _, _, _) => Task.FromResult(slot.Phase == "independent-hypothesis"
                ? new ModeTurnOutcome(TurnStatus.Success, "Hyp A", [])
                : new ModeTurnOutcome(TurnStatus.Success, "Claiming invented paper.", [],
                    Citations: [new("src-invented-999", "https://fake.example/p1", "Invented claim", null, ClaimedVerified: true)])));
            var fabTranscript = await new ModeSessionDriver(policy, [fabA, goodB]).RunAsync(room, [BriefMsg(1, "Brief")], catalog);
            Check(fabTranscript.Termination.Status == ModeRoomStatus.Paused &&
                  fabTranscript.Termination.Reason == RoomReasons.TurnFailed &&
                  fabTranscript.SettledSlots[^1].DiagnosticCode == "evidence.fabricated" &&
                  !fabTranscript.Messages.Any(m => m.Content.Contains("invented paper")),
                "research rejects fabricated unregistered source citations and excludes them from transcript");

            // 5c. Tampered digest refused
            var badDigestA = new FakeParticipant(AgentA, (_, slot, _, _, _) => Task.FromResult(slot.Phase == "independent-hypothesis"
                ? new ModeTurnOutcome(TurnStatus.Success, "Hyp A", [])
                : new ModeTurnOutcome(TurnStatus.Success, "Tampered digest claim.", [],
                    Citations: [new("src-rfc-42", "rfc-42#section-4.2", "Tampered", new string('0', 64), ClaimedVerified: true)])));
            var digestTranscript = await new ModeSessionDriver(policy, [badDigestA, goodB]).RunAsync(room, [BriefMsg(1, "Brief")], catalog);
            Check(digestTranscript.Termination.Status == ModeRoomStatus.Paused &&
                  digestTranscript.SettledSlots[^1].DiagnosticCode == "evidence.fabricated",
                "research rejects citation with mismatched excerpt digest");

            // 5d. Claiming Verified=true on an unverified source refused
            var falseVerifyA = new FakeParticipant(AgentA, (_, slot, _, _, _) => Task.FromResult(slot.Phase == "independent-hypothesis"
                ? new ModeTurnOutcome(TurnStatus.Success, "Hyp A", [])
                : new ModeTurnOutcome(TurnStatus.Success, "Falsely verified draft.", [],
                    Citations: [new("src-draft-note", "notes/draft.md#L10", "Falsely verified", doc2Digest, ClaimedVerified: true)])));
            var unverifiedTranscript = await new ModeSessionDriver(policy, [falseVerifyA, goodB]).RunAsync(room, [BriefMsg(1, "Brief")], catalog);
            Check(unverifiedTranscript.Termination.Status == ModeRoomStatus.Paused &&
                  unverifiedTranscript.SettledSlots[^1].DiagnosticCode == "evidence.unverified",
                "research rejects claiming Verified=true on an unverified source");

            // 5e. Citing a private recipient-only source in a room-visible answer refused
            var leakSourceA = new FakeParticipant(AgentA, (_, slot, _, _, _) => Task.FromResult(slot.Phase == "independent-hypothesis"
                ? new ModeTurnOutcome(TurnStatus.Success, "Hyp A", [])
                : new ModeTurnOutcome(TurnStatus.Success, "Leaking private source publicly.", [], Visibility.Room, [],
                    Citations: [new("src-private-a", "private/a.txt#L1", "Leaked", privateDigest, ClaimedVerified: true)])));
            var leakTranscript = await new ModeSessionDriver(policy, [leakSourceA, goodB]).RunAsync(room, [BriefMsg(1, "Brief")], catalog);
            Check(leakTranscript.Termination.Status == ModeRoomStatus.Paused &&
                  leakTranscript.SettledSlots[^1].DiagnosticCode == "evidence.visibility",
                "research refuses leaking a recipient-scoped source into a room-visible turn");

            // 5f. Missing citation without explicit evidence gap refused; explicit ReportsEvidenceGap accepted
            var noCiteA = new FakeParticipant(AgentA, (_, slot, _, _, _) => Task.FromResult(slot.Phase == "independent-hypothesis"
                ? new ModeTurnOutcome(TurnStatus.Success, "Hyp A", [])
                : new ModeTurnOutcome(TurnStatus.Success, "Unsupported assertion without citation.", [])));
            var missingTranscript = await new ModeSessionDriver(policy, [noCiteA, goodB]).RunAsync(room, [BriefMsg(1, "Brief")], catalog);
            Check(missingTranscript.Termination.Status == ModeRoomStatus.Paused &&
                  missingTranscript.SettledSlots[^1].DiagnosticCode == "evidence.missing",
                "research refuses ungrounded verification turn without citation or explicit evidence gap");

            var gapA = new FakeParticipant(AgentA, (_, slot, _, _, _) => Task.FromResult(slot.Phase == "independent-hypothesis"
                ? new ModeTurnOutcome(TurnStatus.Success, "Hyp A", [])
                : new ModeTurnOutcome(TurnStatus.Success, "Insufficient verified sources for claim Z.", ["Source gap for Z."], ReportsEvidenceGap: true)));
            var gapTranscript = await new ModeSessionDriver(policy, [gapA, goodB]).RunAsync(room, [BriefMsg(1, "Brief")], catalog);
            Check(gapTranscript.Termination.Status == ModeRoomStatus.Completed &&
                  gapTranscript.Termination.PreservedDisagreements.Contains("Source gap for Z."),
                "research accepts explicit ReportsEvidenceGap and preserves open uncertainty");
        }

        // 6. Red-Team / Red-Blue mode: role validation, independent blue/red rounds, and ZERO adversarial permissions
        {
            var missingRed = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "No red", StrategyRef.RedTeam,
                [new(AgentA, "blue"), new(AgentB, "arbiter")],
                ModeLimits.PilotFor(2, 2), capabilities: [ModeCapabilities.StrategiesV2]);
            Reject(ErrorCode.InvalidInput, () => RedTeamStrategy.Instance.ValidateRoom(missingRed),
                "red-team refuses room without red seat");

            var badRole = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Unknown role", StrategyRef.RedTeam,
                [new(AgentA, "blue"), new(AgentB, "red"), new(AgentC, "observer")],
                ModeLimits.PilotFor(3, 2), capabilities: [ModeCapabilities.ParticipantsN, ModeCapabilities.StrategiesV2]);
            Reject(ErrorCode.InvalidInput, () => RedTeamStrategy.Instance.ValidateRoom(badRole),
                "red-team refuses unrecognized seat role");

            var room = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Security red-blue review", StrategyRef.RedTeam,
                [new(AgentA, "blue"), new(AgentB, "blue"), new(AgentC, "red"), new(AgentD, "red"), new(AgentE, "arbiter")],
                new ModeLimits(2, 9, 120, 900, 65536),
                capabilities: [ModeCapabilities.ParticipantsN, ModeCapabilities.StrategiesV2]);

            // Intentionally over-grant EVERY privileged capability from the policy seam to prove RedTeamStrategy
            // strips all adversarial permissions from red seats unconditionally.
            var overGranted = ImmutableArray.Create(
                ModeCapabilities.ParticipantsN,
                ModeCapabilities.StrategiesV2,
                ModeCapabilities.LimitsExtended,
                ModeCapabilities.ToolsRead,
                ModeCapabilities.ToolsWrite,
                ModeCapabilities.ToolsShell,
                ModeCapabilities.NetworkEgress,
                ModeCapabilities.ArtifactsExport,
                ModeCapabilities.MemoryWrite,
                ModeCapabilities.DelegationSubtask,
                ModeCapabilities.SessionsInteractive,
                ModeCapabilities.ConnectorsExternal,
                ModeCapabilities.ChannelsRemote);

            var overPolicy = new FakePolicy(_ => new(true, overGranted, "fixture-overgrant"));
            var pBlue1 = new FakeParticipant(AgentA, (_, slot, _, _, _) => Task.FromResult(
                new ModeTurnOutcome(TurnStatus.Success, $"Blue1 {slot.Phase} R{slot.Round}", [])));
            var pBlue2 = new FakeParticipant(AgentB, (_, slot, _, _, _) => Task.FromResult(
                new ModeTurnOutcome(TurnStatus.Success, $"Blue2 {slot.Phase} R{slot.Round}", [])));
            var pRed1 = new FakeParticipant(AgentC, (_, slot, _, _, _) => Task.FromResult(
                new ModeTurnOutcome(TurnStatus.Success, $"Red1 critique R{slot.Round}", ["Boundary bypass risk in parser."])));
            var pRed2 = new FakeParticipant(AgentD, (_, slot, _, _, _) => Task.FromResult(
                new ModeTurnOutcome(TurnStatus.Success, $"Red2 critique R{slot.Round}", ["Replay window after restart."])));
            var pArbiter = new FakeParticipant(AgentE, (_, _, _, _, _) => Task.FromResult(
                new ModeTurnOutcome(TurnStatus.Success, "Arbiter synthesis: risks documented.", [], ClaimsConsensus: true)));

            var rtTranscript = await new ModeSessionDriver(overPolicy, [pBlue1, pBlue2, pRed1, pRed2, pArbiter])
                .RunAsync(room, [BriefMsg(1, "Review token boundary.")]);

            Check(rtTranscript.Termination.Status == ModeRoomStatus.Completed &&
                  rtTranscript.Termination.Reason == RoomReasons.SynthesisRecorded &&
                  rtTranscript.SettledSlots.Length == 9 &&
                  rtTranscript.SettledSlots[^1].Slot.AgentId == AgentE &&
                  rtTranscript.SettledSlots[^1].Slot.Phase == "red-blue-synthesis",
                "red-team completes bounded multi-blue/multi-red rounds with arbiter synthesis");

            // Verify round-1 independence: Blue2 doesn't see Blue1; Red2 doesn't see Red1 (both Reds see Blue1 & Blue2)
            Check(!pBlue2.Calls[0].Context.Any(m => m.Content.Contains("Blue1")) &&
                  pRed1.Calls[0].Context.Any(m => m.Content.Contains("Blue1")) &&
                  pRed1.Calls[0].Context.Any(m => m.Content.Contains("Blue2")) &&
                  pRed2.Calls[0].Context.Any(m => m.Content.Contains("Blue1")) &&
                  !pRed2.Calls[0].Context.Any(m => m.Content.Contains("Red1")),
                "red-team isolates sibling round-1 blue proposals and sibling round-1 red critiques");

            // ZERO adversarial permissions on EVERY red turn!
            var redCalls = pRed1.Calls.Concat(pRed2.Calls).ToArray();
            Check(redCalls.Length == 4 &&
                  redCalls.All(c => c.Caps.SequenceEqual([ModeCapabilities.ParticipantsN, ModeCapabilities.StrategiesV2])) &&
                  redCalls.All(c => !c.Caps.Any(ModeCapabilities.Privileged.Contains)),
                "red seats receive ZERO adversarial permissions (all tools/write/shell/egress/export/memory/delegation stripped)");

            // Blue seats still receive their live policy-authorized grants (policy separation intact)
            Check(pBlue1.Calls.All(c => c.Caps.Contains(ModeCapabilities.ToolsRead)),
                "blue seats retain host-policy grants without mode-side widening");

            var rtSynth = rtTranscript.Messages.Last();
            Check(rtSynth.Disagreements.Contains("Boundary bypass risk in parser.") &&
                  rtSynth.Disagreements.Contains("Replay window after restart."),
                "red-team synthesis preserves all unresolved red-team risks without forcing consensus");
        }

        // 7. Policy separation, revocation, cancellation, Unknown preservation, invalid audience & malformed outcomes
        {
            var room = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Lifecycle guards", StrategyRef.Debate,
                [new(AgentA, "pro"), new(AgentB, "con")],
                new ModeLimits(2, 5, 120, 900, 65536));

            // 7a. Mid-room policy revocation denies turn without invoking agent
            int policyCalls = 0;
            var revokingPolicy = new FakePolicy(_ => ++policyCalls <= 2
                ? new(true, [], "ok")
                : new(false, [], "policy.revoked"));
            var pA = new FakeParticipant(AgentA, (_, _, _, _, _) => Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "A reply", [])));
            var pB = new FakeParticipant(AgentB, (_, _, _, _, _) => Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "B reply", [])));
            var revokedTranscript = await new ModeSessionDriver(revokingPolicy, [pA, pB]).RunAsync(room, [BriefMsg(1, "Brief")]);
            Check(revokedTranscript.Termination.Status == ModeRoomStatus.Paused &&
                  revokedTranscript.Termination.Reason == RoomReasons.PolicyDenied &&
                  revokedTranscript.SettledSlots.Length == 3 &&
                  revokedTranscript.SettledSlots[^1].Status == TurnStatus.Denied &&
                  pA.Calls.Count == 1 && pB.Calls.Count == 1,
                "mid-room policy revocation denies turn before agent dispatch and pauses room");

            // 7b. Missing required strategy capability in effective policy grants fails closed
            var researchRoom = ModeRoomSpec.Create(
                Guid.NewGuid(), null, "Revoked strategy cap", StrategyRef.Research,
                [new(AgentA, "r1"), new(AgentB, "r2")],
                new ModeLimits(1, 2, 120, 900, 65536),
                capabilities: [ModeCapabilities.StrategiesV2]);
            var missingCapPolicy = new FakePolicy(_ => new(true, [], "missing-strategies"));
            var pNoDispatch = new FakeParticipant(AgentA, (_, _, _, _, _) => throw new InvalidOperationException("must not dispatch"));
            var missingCapTranscript = await new ModeSessionDriver(missingCapPolicy, [pNoDispatch, pB]).RunAsync(researchRoom, [BriefMsg(1, "Brief")]);
            Check(missingCapTranscript.Termination.Status == ModeRoomStatus.Paused &&
                  missingCapTranscript.Termination.Reason == RoomReasons.PolicyDenied &&
                  missingCapTranscript.SettledSlots[^1].DiagnosticCode == "policy.missingStrategyCapability",
                "missing required strategy capability denies dispatch before invoking participant");

            // 7c. Cancellation mid-turn terminates room as Cancelled without replay
            using var cts = new CancellationTokenSource();
            var cancelA = new FakeParticipant(AgentA, (_, _, _, _, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "never", []));
            });
            var cancelTranscript = await new ModeSessionDriver(new FakePolicy(_ => new(true, [], "ok")), [cancelA, pB])
                .RunAsync(room, [BriefMsg(1, "Brief")], cancellation: cts.Token);
            Check(cancelTranscript.Termination.Status == ModeRoomStatus.Cancelled &&
                  cancelTranscript.Termination.Reason == RoomReasons.OperatorCancel &&
                  cancelTranscript.SettledSlots.Length == 1 &&
                  cancelTranscript.SettledSlots[0].Status == TurnStatus.Cancelled,
                "operator cancellation stops room cleanly as Cancelled without replaying");

            // 7d. Unknown outcome stays Unknown even if cancellation token is also signalled, pauses with turnUnknown
            using var ctsUnknown = new CancellationTokenSource();
            var unknownA = new FakeParticipant(AgentA, (_, _, _, _, _) =>
            {
                ctsUnknown.Cancel();
                return Task.FromResult(new ModeTurnOutcome(TurnStatus.Unknown, null, [], DiagnosticCode: "provider.indeterminate"));
            });
            var unknownTranscript = await new ModeSessionDriver(new FakePolicy(_ => new(true, [], "ok")), [unknownA, pB])
                .RunAsync(room, [BriefMsg(1, "Brief")], cancellation: ctsUnknown.Token);
            Check(unknownTranscript.SettledSlots.Length == 1 &&
                  unknownTranscript.SettledSlots[0].Status == TurnStatus.Unknown &&
                  unknownTranscript.Termination.Status == ModeRoomStatus.Paused &&
                  unknownTranscript.Termination.Reason == RoomReasons.TurnUnknown,
                "adapter Unknown is preserved even under concurrent cancellation and pauses room with turnUnknown");

            // 7e. Invalid private recipient never broadens to Visibility.Room
            var badRouteA = new FakeParticipant(AgentA, (_, _, _, _, _) =>
                Task.FromResult(new ModeTurnOutcome(TurnStatus.Success, "Private reply to foreign agent.", [], Visibility.Recipients, [ForeignAgent])));
            var badRouteRoom = room with { Limits = new ModeLimits(1, 2, 120, 900, 65536) };
            var routeTranscript = await new ModeSessionDriver(new FakePolicy(_ => new(true, [], "ok")), [badRouteA, pB])
                .RunAsync(badRouteRoom, [BriefMsg(1, "Brief")]);
            var downgraded = routeTranscript.Messages.First(m => m.SenderId == AgentA);
            Check(downgraded.Visibility == Visibility.Operator &&
                  routeTranscript.SettledSlots[0].DiagnosticCode == "routing.invalid",
                "invalid recipient routing downgrades to Operator visibility and never widens to Room broadcast");

            // 7f. Throwing participant settles safely as Failed without crashing driver
            var throwingA = new FakeParticipant(AgentA, (_, _, _, _, _) => throw new InvalidOperationException("boom"));
            var failTranscript = await new ModeSessionDriver(new FakePolicy(_ => new(true, [], "ok")), [throwingA, pB])
                .RunAsync(room, [BriefMsg(1, "Brief")]);
            Check(failTranscript.SettledSlots.Length == 1 &&
                  failTranscript.SettledSlots[0].Status == TurnStatus.Failed &&
                  failTranscript.SettledSlots[0].DiagnosticCode == "provider.failure" &&
                  failTranscript.Termination.Status == ModeRoomStatus.Paused &&
                  failTranscript.Termination.Reason == RoomReasons.TurnFailed,
                "unexpected participant failure settles cleanly as Failed and pauses room");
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
