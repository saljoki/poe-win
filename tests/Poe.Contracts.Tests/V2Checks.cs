using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Nodes;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Contracts.Tests;

// A v2 fake: advertises fixed capabilities and refuses any work whose requirements lie outside the negotiated set.
public sealed class FixtureProviderV2(CapabilityAdvertisement advertised, Func<WorkRequest, WorkResult> respond) : IProviderAdapterV2
{
    public Task<CapabilityAdvertisement> DescribeAsync(CancellationToken cancellation) { cancellation.ThrowIfCancellationRequested(); return Task.FromResult(advertised); }
    public Task<ProviderHealth> HealthAsync(CancellationToken cancellation) { cancellation.ThrowIfCancellationRequested(); return Task.FromResult(ProviderHealth.Ready); }
    public Task<WorkResult> InvokeAsync(WorkRequest request, NegotiatedCapabilities effective, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        request.Validate(); effective.Validate();
        if (!Negotiation.Missing(effective.Effective, request.Required).IsEmpty)
            return Task.FromResult(new WorkResult(TurnStatus.Denied, null, new(null, null, UsageEvidence.Unavailable), "fixture.capability", [], null, []));
        return Task.FromResult(respond(request));
    }
}

internal static class V2Checks
{
    internal static void Run(string root, Action<bool, string> check, Action<ErrorCode, Action, string> reject)
    {
        string v2 = Path.Combine(root, "v2");
        var all = WireV2.AllDefined;
        T Golden<T>(string name) where T : IContractV2
        {
            byte[] bytes = File.ReadAllBytes(Path.Combine(v2, name + ".json"));
            T value = WireV2.Decode<T>(bytes, all);
            check(JsonNode.DeepEquals(JsonNode.Parse(bytes), JsonNode.Parse(WireV2.Encode(value))), "v2 golden " + name);
            return value;
        }
        byte[] Edited(string name, Action<JsonNode> edit)
        {
            var node = JsonNode.Parse(File.ReadAllBytes(Path.Combine(v2, name + ".json")))!;
            edit(node);
            return Encoding.UTF8.GetBytes(node.ToJsonString());
        }

        // ---- Golden round trips ----
        var registry = Golden<AgentList>("registry");
        var three = Golden<RoomSpec>("room-three-agents");
        var two = Golden<RoomSpec>("room-two-agents");
        var host = Golden<HostConfiguration>("host-config");
        var hostFuture = Golden<HostConfiguration>("host-config-unknown-required");
        var advert = Golden<CapabilityAdvertisement>("advertisement");
        var grant = Golden<Grant>("grant");
        var work = Golden<WorkRequest>("work-request");
        var result = Golden<WorkResult>("work-result");
        var approval = Golden<ApprovalV2>("approval");
        Golden<AdmissionRequest>("admission-request");
        Golden<AdmissionDecision>("admission-decision");
        // Records compare arrays by reference, so compare canonical bytes.
        bool Same(IContractV2 x, IContractV2 y) => WireV2.Encode(x).AsSpan().SequenceEqual(WireV2.Encode(y));
        check(Same(registry, V2Fixtures.Registry) && Same(three, V2Fixtures.ThreeAgentRoom) && Same(two, V2Fixtures.TwoAgentRoom) &&
              Same(host, V2Fixtures.Host) && Same(advert, V2Fixtures.CodexBAdvertises) && Same(grant, V2Fixtures.TurnGrant) &&
              Same(work, V2Fixtures.Work) && Same(result, V2Fixtures.Result) && Same(approval, V2Fixtures.Approval),
            "the frozen v2 fixtures equal the canonical values");

        // ---- Versions: v1 history stays v1; v1 and v2 readers refuse each other's frames ----
        string v1Root = root;
        foreach (string name in new[] { "room", "events", "messages", "turn-request", "turn-result", "tool", "decision" })
            check(WireVersion.Peek(File.ReadAllBytes(Path.Combine(v1Root, name + ".json"))) == 1, "v1 history fixture " + name + " is still schemaVersion 1");
        var v1Room = Wire.Decode<Room>(File.ReadAllBytes(Path.Combine(v1Root, "room.json")));
        Wire.Decode<Page<RoomEvent>>(File.ReadAllBytes(Path.Combine(v1Root, "events.json")));
        check(true, "a v1-only reader still decodes existing room and event history");
        // The v2 envelope keeps v1's top level ({ schemaVersion, data }), so the unchanged v1 reader reaches its version
        // check and reports UnsupportedVersion for every v2 frame, with empty and non-empty requirements alike.
        foreach (var (name, _) in V2Fixtures.All)
            reject(ErrorCode.UnsupportedVersion, () => Wire.Decode<Room>(File.ReadAllBytes(Path.Combine(v2, name + ".json"))),
                "a v1-only reader refuses the v2 frame " + name + " as UnsupportedVersion");
        check(V2Fixtures.TwoAgentRoom.Requires.IsEmpty && !V2Fixtures.ThreeAgentRoom.Requires.IsEmpty, "the v1-reader cases include empty and non-empty requirements");
        reject(ErrorCode.UnsupportedVersion, () => Wire.Decode<Room>(File.ReadAllBytes(Path.Combine(v2, "unsupported-required.json"))),
            "a v1-only reader refuses a frame requiring an unknown capability as UnsupportedVersion");
        foreach (var (name, _) in V2Fixtures.All)
        {
            var top = JsonNode.Parse(File.ReadAllBytes(Path.Combine(v2, name + ".json")))!.AsObject();
            check(top.Select(m => m.Key).Order(StringComparer.Ordinal).SequenceEqual(["data", "schemaVersion"]), "v2 frame " + name + " has only v1's top-level members");
        }
        reject(ErrorCode.UnsupportedVersion, () => WireV2.Decode<RoomSpec>(File.ReadAllBytes(Path.Combine(v1Root, "room.json")), all),
            "the v2 reader refuses a v1 frame (lift v1 with RoomProjection)");
        reject(ErrorCode.UnsupportedVersion, () => WireV2.Decode<RoomSpec>(Edited("room-two-agents", n => n["schemaVersion"] = 3), all),
            "an unknown future schema version is refused");
        check(WireVersion.Peek(File.ReadAllBytes(Path.Combine(v2, "room-two-agents.json"))) == 2, "a mixed reader can dispatch by version");
        reject(ErrorCode.InvalidInput, () => WireVersion.Peek("[]"u8), "a frame without a version is refused");
        // Malformed versions stay inside the typed error boundary; well-formed future versions are UnsupportedVersion.
        foreach (string bad in new[] { "null", "true", "\"2\"", "{}", "[]", "0", "-1", "2.5", "1e400" })
        {
            byte[] frame = Encoding.UTF8.GetBytes("{\"schemaVersion\":" + bad + ",\"data\":{}}");
            reject(ErrorCode.InvalidInput, () => WireVersion.Peek(frame), "schemaVersion " + bad + " is malformed for the version peek");
            reject(ErrorCode.InvalidInput, () => WireV2.Decode<RoomSpec>(frame, all), "schemaVersion " + bad + " is malformed for the v2 reader");
        }
        foreach (string fractional in new[] { "2147483648.000000000000000000000000000000001", "2.0", "2e0", "02", "3.5e1" })
            reject(ErrorCode.InvalidInput, () => WireV2.Decode<RoomSpec>(Encoding.UTF8.GetBytes("{\"schemaVersion\":" + fractional + ",\"data\":{}}"), all),
                "schemaVersion " + fractional + " is not an integer token and is malformed");
        foreach (string future in new[] { "3", "99", "2147483647", "4294967296", "79228162514264337593543950336", "1" + new string('0', 400) })
            reject(ErrorCode.UnsupportedVersion, () => WireV2.Decode<RoomSpec>(Encoding.UTF8.GetBytes("{\"schemaVersion\":" + future + ",\"data\":{}}"), all),
                "future schemaVersion " + future + " is UnsupportedVersion");
        reject(ErrorCode.InvalidInput, () => WireV2.Decode<RoomSpec>("{\"schemaVersion\":2,\"data\":{\"requires\":[]}}"u8, all), "a v2 frame without a value is refused");
        reject(ErrorCode.InvalidInput, () => WireV2.Decode<RoomSpec>(Edited("room-two-agents", n => n["requires"] = new JsonArray()), all),
            "requires belongs inside data, not at the top level");

        // ---- Required capabilities ----
        check(three.Requires.SequenceEqual([Capabilities.ParticipantsN]) && two.Requires.IsEmpty, "a 3-agent room requires rooms.participants.n; a 2-agent room requires nothing");
        reject(ErrorCode.UnsupportedCapability, () => WireV2.Decode<RoomSpec>(File.ReadAllBytes(Path.Combine(v2, "room-three-agents.json")),
            new HashSet<string>(StringComparer.Ordinal) { Capabilities.TurnText }), "a reader without rooms.participants.n refuses a 3-agent room");
        WireV2.Decode<RoomSpec>(File.ReadAllBytes(Path.Combine(v2, "room-two-agents.json")), new HashSet<string>(StringComparer.Ordinal));
        check(true, "the same reader still reads a 2-agent room");
        reject(ErrorCode.UnsupportedCapability, () => WireV2.Decode<RoomSpec>(File.ReadAllBytes(Path.Combine(v2, "unsupported-required.json")), all),
            "a frame requiring a capability no v2.0 reader implements is refused before its data is read");
        reject(ErrorCode.InvalidInput, () => WireV2.Decode<RoomSpec>(Edited("room-three-agents", n => n["data"]!["requires"] = new JsonArray()), all),
            "a writer cannot hide a requirement the data needs");
        reject(ErrorCode.InvalidInput, () => WireV2.Decode<RoomSpec>(Edited("room-three-agents", n => n["data"]!["requires"] = new JsonArray(Capabilities.ParticipantsN, Capabilities.ParticipantsN)), all),
            "requires must be a canonical set");
        reject(ErrorCode.InvalidInput, () => WireV2.Decode<RoomSpec>(Edited("room-two-agents", n => n["data"]!["value"]!["hidden"] = 1), all),
            "unknown members are refused, as in v1");
        reject(ErrorCode.InvalidInput, () => WireV2.Decode<RoomSpec>(Edited("room-two-agents", n => n["data"]!["hidden"] = 1), all),
            "unknown members of the body are refused");

        // ---- Identity: two agents sharing a provider and account ----
        var a = registry.Agents[1]; var b = registry.Agents[2];
        check(a.ProviderId == b.ProviderId && a.ProviderAccountRef == b.ProviderAccountRef && a.IdentityDigest() != b.IdentityDigest(),
            "two agents on one provider account have distinct identity digests");
        check(a.IdentityDigest() == (a with { Enabled = false, Entitlement = Entitlement.Unknown }).IdentityDigest(),
            "enable state and entitlement are status, not identity");
        check(a.IdentityDigest() != (a with { EnrollmentRevision = a.EnrollmentRevision + 1 }).IdentityDigest() &&
              a.IdentityDigest() != (a with { ModelId = "gpt-5.5-codex" }).IdentityDigest(), "a new enrollment revision or model changes the identity digest");
        check(a.IdentityDigest() == V2Fixtures.Registry.Agents[1].IdentityDigest() && a.IdentityDigest().Length == 64, "identity digests are deterministic");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(registry with { Agents = [a, a] }), "an agent cannot be listed twice");

        // ---- Rooms: 2..8 seats, bounded limits, no silent loosening ----
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(three with { Seats = [three.Seats[0]] }), "a room needs at least two agents");
        reject(ErrorCode.TooLarge, () => WireV2.Encode(three with { Seats = [.. Enumerable.Range(1, 9).Select(i => new Seat(Guid.NewGuid(), "r", 1))] }), "at most eight seats");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(three with { Seats = [three.Seats[0], three.Seats[0] with { Role = "other" }, three.Seats[2]] }), "an agent holds one seat");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(three with { Limits = three.Limits with { MaxRounds = 4 } }), "a fourth round needs rooms.limits.extended");
        var extended = three with { Limits = three.Limits with { MaxRounds = 4, MaxTurns = 13 }, Capabilities = [Capabilities.LimitsExtended] };
        check(WireV2.Decode<RoomSpec>(WireV2.Encode(extended), all).Requires.SequenceEqual([Capabilities.LimitsExtended, Capabilities.ParticipantsN]),
            "extended limits are allowed only under, and required as, rooms.limits.extended");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(three with { Limits = three.Limits with { MaxTurns = 11 } }), "turns are bounded by seats × rounds + 1");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(three with { Limits = three.Limits with { ContextBytes = 70000 } }), "context stays at 64 KiB without extension");
        check((three with { Strategy = new("quorum", 1) }).Requires.Contains(Capabilities.StrategiesV2), "a non-v1 strategy requires rooms.strategies");

        // ---- Configured, advertised and granted capabilities ----
        var target = new GrantScope(V2Fixtures.Room, V2Fixtures.Turn, V2Fixtures.CodexB);
        var negotiated = Negotiation.Negotiate(host, advert, [grant], target, V2Fixtures.Now, work.Required);
        check(negotiated.Effective.SequenceEqual([Capabilities.ToolsRead, Capabilities.TurnStructured, Capabilities.TurnText]) && negotiated.GrantIds.SequenceEqual([grant.GrantId]),
            "negotiation: configured ∩ advertised ∩ granted");
        reject(ErrorCode.UnsupportedCapability, () => Negotiation.Negotiate(host, advert, [grant], target, V2Fixtures.Now, [Capabilities.SessionResume]),
            "advertised but not configured (session.resume is configured off) is refused");
        reject(ErrorCode.UnsupportedCapability, () => Negotiation.Negotiate(host, advert with { Capabilities = [Capabilities.TurnText] }, [grant], target, V2Fixtures.Now, work.Required),
            "configured and granted but not advertised is refused");
        reject(ErrorCode.UnsupportedCapability, () => Negotiation.Negotiate(host, advert, [], target, V2Fixtures.Now, work.Required),
            "configured and advertised but not granted is refused");
        reject(ErrorCode.UnsupportedCapability, () => Negotiation.Negotiate(host, advert, [grant], target with { RoomId = Guid.NewGuid() }, V2Fixtures.Now, work.Required),
            "a grant never covers another room");
        reject(ErrorCode.UnsupportedCapability, () => Negotiation.Negotiate(host, advert, [grant], target with { AgentId = V2Fixtures.CodexA }, V2Fixtures.Now, work.Required),
            "a grant for one agent does not cover its provider sibling");
        reject(ErrorCode.UnsupportedCapability, () => Negotiation.Negotiate(host, advert, [grant], target, grant.ExpiresUtc, work.Required),
            "an expired grant authorizes nothing");
        check(Negotiation.Missing([Capabilities.TurnText], work.Required).SequenceEqual([Capabilities.ToolsRead, Capabilities.TurnStructured]),
            "the missing capabilities are reported for diagnostics");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(grant with { Capabilities = [Capabilities.TurnText] }), "a tool resource needs the tool capability in its grant");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(grant with { Resources = [new(ResourceKind.MemoryProject, "project.notes", ResourceEffect.Write)], Capabilities = [Capabilities.MemoryProjectRead] }),
            "v2.0 grants memory read only");
        // Resource bindings agreed with C28 (#136): export, egress and memory each need their own capability and binding.
        Grant With(ResourceScope r, params string[] caps) => grant with { Resources = [r], Capabilities = Capabilities.Canonical(caps) };
        var artifact = new ResourceScope(ResourceKind.Artifact, "artifact.report-1", ResourceEffect.Export, V2Fixtures.Project);
        WireV2.Encode(With(artifact, Capabilities.ArtifactsExport));
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(With(artifact, Capabilities.ArtifactsRead)), "exporting an artifact needs artifacts.export, not artifacts.read");
        var destination = new ResourceScope(ResourceKind.Destination, "provider.egress-filtered", ResourceEffect.Export);
        WireV2.Encode(With(destination, Capabilities.NetworkEgress));
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(With(destination, Capabilities.ToolsRead)), "egress to a destination needs network.egress");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(With(destination with { Effect = ResourceEffect.Read }, Capabilities.NetworkEgress)), "a destination is only an egress target");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(With(new(ResourceKind.MemoryProject, "project.notes", ResourceEffect.Read), Capabilities.MemoryProjectRead)),
            "project memory is bound to a project");
        var personal = new ResourceScope(ResourceKind.MemoryPersonal, "personal.notes", ResourceEffect.Read, null, V2Fixtures.CodexB);
        WireV2.Encode(With(personal, Capabilities.MemoryPersonalRead));
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(With(personal with { OwnerAgentId = V2Fixtures.CodexA }, Capabilities.MemoryPersonalRead)),
            "personal memory is granted only to its owner");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(With(personal, Capabilities.MemoryPersonalRead) with { Scope = new(V2Fixtures.Room, null, null) }),
            "personal memory is never granted room-wide");
        check(new[] { Capabilities.ArtifactsExport, Capabilities.Delegation, Capabilities.NetworkEgress }.All(Capabilities.Defined.Contains) &&
              Capabilities.Defined.SequenceEqual(Capabilities.Canonical(Capabilities.Defined)), "v2.0 defines export, delegation and egress, as a canonical set");
        check(true, "valid export, egress and personal-memory grants encode");
        reject(ErrorCode.UnsupportedCapability, () => hostFuture.CheckExtensions(new Dictionary<string, int> { ["host.rooms-v2"] = 1 }),
            "an unknown required host extension refuses startup");
        host.CheckExtensions(new Dictionary<string, int> { ["host.rooms-v2"] = 1 });
        check(true, "unknown optional extensions are ignored");
        reject(ErrorCode.UnsupportedCapability, () => host.CheckExtensions(new Dictionary<string, int> { ["host.rooms-v2"] = 0 }), "a required extension newer than the host is refused");

        // ---- Bounded work requests ----
        check(work.ComputeDigest() == V2Fixtures.Work.ComputeDigest() && work.ComputeDigest() != (work with { Role = "critic" }).ComputeDigest(),
            "the work request digest is deterministic and binds its fields");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(work with { Budget = work.Budget with { MaxOutputTokens = 40000 } }), "output budget is bounded");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(work with { Budget = work.Budget with { MaxWallSeconds = 721 } }), "wall time is bounded");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(work with { Required = [Capabilities.TurnStructured, Capabilities.TurnText] }), "tool calls need a tool capability");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(work with { GrantIds = [] }), "non-text capabilities need a grant");
        var session = new SessionHandle(V2Fixtures.Session, V2Fixtures.Room, V2Fixtures.CodexB, 1, V2Fixtures.Now.AddHours(1));
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(work with { Session = session }), "a session handle needs session.resume");
        var resumed = work with { Session = session, Required = [Capabilities.SessionResume, Capabilities.ToolsRead, Capabilities.TurnStructured, Capabilities.TurnText] };
        check(WireV2.Decode<WorkRequest>(WireV2.Encode(resumed), all).Session == session, "a resumed session round-trips under session.resume");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(resumed with { Session = session with { AgentId = V2Fixtures.CodexA } }), "a session belongs to one agent");
        reject(ErrorCode.UnsupportedCapability, () => WireV2.Decode<WorkRequest>(WireV2.Encode(resumed), new HashSet<string>(Capabilities.Defined.Where(c => c != Capabilities.SessionResume))),
            "a reader without session.resume refuses a resumed request");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(work with { Context = new([V2Fixtures.Brief with { RoomId = Guid.NewGuid() }], false, null) }), "cross-room context is refused");
        reject(ErrorCode.TooLarge, () => WireV2.Encode(work with { Context = new([.. Enumerable.Range(1, 5).Select(i => V2Fixtures.Brief with { Sequence = i, Content = new string('x', 16000) })], false, null) }),
            "context stays within its byte budget");

        // ---- Results, usage and artifacts ----
        check(result.Requires.SequenceEqual([Capabilities.ArtifactsRead]), "a result carrying artifacts requires artifacts.read");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(result with { Usage = new(10, null, UsageEvidence.Unavailable) }), "unavailable usage carries no counts");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(result with { Usage = new(null, null, UsageEvidence.Reported) }), "reported usage carries a count");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(result with { Status = TurnStatus.Failed, Answer = null, Reply = null }), "a failed turn carries no artifacts");

        // ---- Approvals: deterministic subject digest, stale revisions refused ----
        var subject = V2Fixtures.Subject;
        check(approval.SubjectDigest == subject.ComputeDigest() && File.ReadAllText(Path.Combine(v2, "subject-digest.txt")).Trim() == subject.ComputeDigest(),
            "the approval binds the frozen subject digest");
        Approvals.Check(approval, subject, V2Fixtures.Now);
        check(true, "a current approval passes");
        foreach (var (stale, name) in new (ApprovalSubject, string)[] {
            (subject with { EnrollmentRevision = 3 }, "a new enrollment revision"), (subject with { GrantRevision = 10 }, "a new grant revision"),
            (subject with { PolicyVersion = "pilot-v3" }, "a new policy version"), (subject with { ExpectedRoomVersion = 15 }, "a moved room version"),
            (subject with { AgentIdentityDigest = registry.Agents[1].IdentityDigest() }, "the sibling agent on the same provider"),
            (subject with { RequestDigest = (work with { Role = "critic" }).ComputeDigest() }, "a changed request") })
            reject(ErrorCode.StaleRevision, () => Approvals.Check(approval, stale, V2Fixtures.Now), "a stale approval is refused: " + name);
        reject(ErrorCode.Denied, () => Approvals.Check(approval, subject, approval.ExpiresUtc), "an expired approval is refused");
        reject(ErrorCode.Denied, () => Approvals.Check(approval with { Decision = PolicyDecision.WaitingApproval }, subject, V2Fixtures.Now), "only Permitted authorizes");

        // ---- Admission ----
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(new AdmissionDecision(V2Fixtures.Room, AdmissionOutcome.Refused, "capacity", 1)), "a refusal grants no slots");
        check(V2Fixtures.Admit.Requires.SequenceEqual([Capabilities.ParticipantsN]), "admitting three agents requires rooms.participants.n");

        // ---- Migration: v1 → v2 → wire → v2 → v1 ----
        // Every historical shape: each mode, each state, every v1-valid rounds/turns pair for two seats. The comparison is
        // the complete v1 encoding of the reconstructed room against the original, after a standalone v2 wire trip.
        bool RoundTrips(Room original)
        {
            var spec = RoomProjection.ToV2(original);
            var decoded = WireV2.Decode<RoomSpec>(WireV2.Encode(spec), new HashSet<string>(StringComparer.Ordinal));
            return decoded.Requires.IsEmpty && RoomProjection.TryToV1(decoded, out var back) && Wire.Encode(back).AsSpan().SequenceEqual(Wire.Encode(original));
        }
        int combinations = 0, failures = 0;
        foreach (RoomMode m in Enum.GetValues<RoomMode>())
            foreach (RoomState st in Enum.GetValues<RoomState>())
                for (int rounds = 1; rounds <= 3; rounds++)
                    for (int turns = 2; turns <= 7; turns++)
                    {
                        combinations++;
                        var historical = v1Room with { Mode = m, State = st, Limits = v1Room.Limits with { MaxRounds = rounds, MaxTurns = turns } };
                        if (!RoundTrips(historical)) failures++;
                    }
        check(combinations == 3 * 7 * 18 && failures == 0, "every v1-valid mode, state and limit combination round-trips losslessly through the v2 wire");
        var altered = v1Room with { Version = v1Room.Version + 41, State = RoomState.Paused, CreatedUtc = v1Room.CreatedUtc.AddDays(-3),
            AllowedProviderIds = [Guid.Parse("00000000-0000-4000-8000-00000000abcd")] };
        check(RoundTrips(altered) && !WireV2.Encode(RoomProjection.ToV2(altered)).AsSpan().SequenceEqual(WireV2.Encode(RoomProjection.ToV2(v1Room))),
            "rooms differing in revision, state, creation time or providers project to different v2 bytes");
        var lifted = RoomProjection.ToV2(v1Room);
        check(lifted.Requires.IsEmpty && lifted.Strategy == StrategyRef.Roundtable && lifted.Seats.All(s => s.ExpectedEnrollmentRevision == 0) && lifted.Origin is not null,
            "a v1 room lifts to v2 without requirements and keeps its origin");
        check(!RoomProjection.TryToV1(three, out _) && !RoomProjection.TryToV1(two, out _) && !RoomProjection.TryToV1(lifted with { Origin = null }, out _),
            "reverse projection refuses a fresh v2 room (no origin), whatever its shape");
        foreach (var (name, impossible) in new (string, Func<RoomSpec>)[] {
            ("a new strategy", () => lifted with { Strategy = new("quorum", 1) }),
            ("a registry revision", () => lifted with { RegistryRevision = 42 }),
            ("a pinned enrollment", () => lifted with { Seats = [lifted.Seats[0] with { ExpectedEnrollmentRevision = 3 }, lifted.Seats[1]] }),
            ("a room capability", () => lifted with { Capabilities = [Capabilities.TurnStream] }) })
            reject(ErrorCode.InvalidInput, () => RoomProjection.TryToV1(impossible(), out _), "a lifted room with " + name + " is impossible history and is refused, not silently dropped");
        var freshTwo = two with { Limits = new(1, 4, 720, 3600, 65536) };
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(freshTwo), "a fresh v2 room keeps the seats × rounds + 1 budget");
        var historicalShort = lifted with { Limits = new(1, 7, 720, 3600, 65536) };
        check(RoomProjection.TryToV1(historicalShort, out var shortRoom) && shortRoom.Limits == new RoomLimits(1, 7, 720, 3600, 65536),
            "one round with seven turns is accepted on a room lifted from v1 history");
        // An origin cannot buy a fresh or pinned room a larger budget: copying one onto a v2 shape is impossible history.
        foreach (var (name, shape) in new[] { ("two-seat pinned", two), ("three-seat", three) })
        {
            reject(ErrorCode.InvalidInput, () => WireV2.Encode(shape with { Limits = shape.Limits with { MaxRounds = 1, MaxTurns = 7 }, Origin = lifted.Origin }),
                "an origin copied onto the " + name + " fixture is refused on encode");
            var smuggled = System.Text.Json.Nodes.JsonNode.Parse(WireV2.Encode(shape))!;
            smuggled["data"]!["value"]!["limits"]!["maxRounds"] = 1; smuggled["data"]!["value"]!["limits"]!["maxTurns"] = 7;
            smuggled["data"]!["value"]!["origin"] = System.Text.Json.Nodes.JsonNode.Parse(WireV2.Encode(lifted))!["data"]!["value"]!["origin"]!.DeepClone();
            reject(ErrorCode.InvalidInput, () => WireV2.Decode<RoomSpec>(Encoding.UTF8.GetBytes(smuggled.ToJsonString()), all),
                "an origin smuggled into the " + name + " frame is refused on decode");
        }
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(lifted with { RegistryRevision = 42 }), "an origin with a registry revision is impossible history");
        reject(ErrorCode.InvalidInput, () => lifted.ValidateNew(), "admission of a new room refuses any origin");
        two.ValidateNew(); three.ValidateNew();
        check(true, "admission accepts fresh rooms within the v2 budget");
        reject(ErrorCode.InvalidInput, () => WireV2.Encode(lifted with { Origin = lifted.Origin! with { AllowedProviderIds = [] } }), "an origin must name its providers");
        check(RoomProjection.Code(Capability.NativeSessionResume) == Capabilities.SessionResume && RoomProjection.Code(Capability.ReadOnlyTools) == Capabilities.ToolsRead,
            "v1 capabilities map to v2 codes");

        // ---- v1 error codes stay v1 ----
        reject(ErrorCode.InvalidInput, () => Wire.Encode(new ApiError(ErrorCode.UnsupportedCapability, "detail")), "a v1 ApiError cannot carry a v2-only code");
        reject(ErrorCode.InvalidInput, () => Wire.Decode<ApiError>(Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"data\":{\"code\":\"staleRevision\",\"detail\":\"x\"}}")),
            "a v1 reader refuses a v2-only error code");

        // ---- Fake provider honours the negotiated set ----
        var fake = new FixtureProviderV2(advert, _ => result);
        check(fake.InvokeAsync(work, negotiated, default).GetAwaiter().GetResult() == result, "the v2 fake answers within the negotiated set");
        check(fake.InvokeAsync(work, negotiated with { Effective = [Capabilities.TurnText] }, default).GetAwaiter().GetResult().Status == TurnStatus.Denied,
            "the v2 fake refuses work outside the negotiated set");
    }
}
