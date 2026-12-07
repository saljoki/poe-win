using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Contracts.Tests;

// The canonical v2 values. The frozen JSON in Fixtures/v2 was written from these once (--write-v2-fixtures) and is
// now the reference: the checks decode the files and require byte-identical re-encoding. All data is synthetic.
internal static class V2Fixtures
{
    static Guid G(string tail) => Guid.Parse("00000000-0000-4000-8000-" + tail);
    internal static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-07T09:00:00Z");
    internal static readonly Guid Room = G("000000000001"), Project = G("000000000002"), Turn = G("000000000003"), Operator = G("000000000004");
    internal static readonly Guid Claude = G("0000000000a1"), CodexA = G("0000000000a2"), CodexB = G("0000000000a3");
    internal static readonly Guid AnthropicProvider = G("0000000000b1"), OpenAiProvider = G("0000000000b2");
    internal static readonly Guid GrantId = G("0000000000c1"), Session = G("0000000000d1"), Request = G("0000000000e1"), Decision = G("0000000000f1");

    internal static AgentList Registry => new(12, [
        new(Claude, AnthropicProvider, "owner-personal", "claude-opus-5-5", "native.claude", [Capabilities.TurnStructured, Capabilities.TurnText], 3, true, Entitlement.Permitted),
        // Two agents on one provider and one account: distinct identities, enrollments and revisions.
        new(CodexA, OpenAiProvider, "owner-personal", "gpt-5.4-codex", "native.codex", [Capabilities.TurnStructured, Capabilities.TurnText], 5, true, Entitlement.Permitted),
        new(CodexB, OpenAiProvider, "owner-personal", "gpt-5.4-codex", "native.codex", [Capabilities.ToolsRead, Capabilities.TurnStructured, Capabilities.TurnText], 2, true, Entitlement.Permitted)]);

    internal static RoomSpec ThreeAgentRoom => new(Room, Project, "Choose a cache eviction policy", StrategyRef.Roundtable,
        [new(Claude, "architect", 3), new(CodexA, "implementer", 5), new(CodexB, "reviewer", 2)],
        new(3, 10, 720, 3600, 65536), Classification.NonSensitive, "pilot-v2", 12, []);

    internal static RoomSpec TwoAgentRoom => new(G("000000000011"), null, "Two-seat review", StrategyRef.Roundtable,
        [new(Claude, "author", 3), new(CodexA, "critic", 5)], new(2, 5, 600, 1800, 65536), Classification.NonSensitive, "pilot-v2", 12, []);

    internal static HostConfiguration Host => new(7,
        [new(Capabilities.TurnStructured, 1, true), new(Capabilities.TurnText, 1, true), new(Capabilities.ToolsRead, 1, true),
         new(Capabilities.SessionResume, 1, false), new(Capabilities.ParticipantsN, 1, true)],
        [new("host.rooms-v2", 1, true), new("host.memory-project", 1, false), new("host.preview-dashboard", 3, false)]);

    internal static HostConfiguration HostUnknownRequired => Host with { Revision = 8,
        Extensions = Host.Extensions.Add(new("host.future-store", 1, true)) };

    internal static CapabilityAdvertisement CodexBAdvertises => new("provider.codex-b", 4,
        [Capabilities.SessionResume, Capabilities.ToolsRead, Capabilities.TurnStructured, Capabilities.TurnText]);

    internal static Grant TurnGrant => new(GrantId, new(Room, Turn, CodexB), [Capabilities.ToolsRead, Capabilities.TurnStructured, Capabilities.TurnText],
        [new(ResourceKind.Tool, "repo.read-file", ResourceEffect.Read)], "pilot-v2", 9, Now.AddMinutes(30));

    internal static Message Brief => new(G("000000000101"), Room, 1, SenderKind.Operator, Operator, [], MessageKind.Question, null, null,
        Now.AddMinutes(-5), "Non-sensitive brief: compare LRU and LFU for the build cache.", [], "operator", Visibility.Room);

    internal static WorkRequest Work => new(Request, Room, Turn, CodexB, Registry.Agents[2].IdentityDigest(), 2, TurnPurpose.PeerReply, "reviewer",
        new([Brief], false, null), Now.AddMinutes(10), new(4096, 4, 600),
        [Capabilities.ToolsRead, Capabilities.TurnStructured, Capabilities.TurnText], [GrantId], null);

    internal static WorkResult Result => new(TurnStatus.Success, "LFU wins for the build cache; LRU is simpler to bound.",
        new(5120, 412, UsageEvidence.Reported), null, ["The architect prefers LRU for predictability."],
        new(MessageKind.Review, [Claude], null), [new(G("000000000201"), new string('a', 64), 2048, "text/markdown")]);

    internal static ApprovalSubject Subject => new(Room, Turn, Registry.Agents[2].IdentityDigest(), Work.ComputeDigest(), "pilot-v2", 9, 2, 14);
    internal static ApprovalV2 Approval => new(Decision, Subject.ComputeDigest(), Operator, Now.AddMinutes(15), PolicyDecision.Permitted);
    internal static AdmissionRequest Admit => new(Room, [Claude, CodexA, CodexB], 3);
    internal static AdmissionDecision Admitted => new(Room, AdmissionOutcome.Admitted, "capacity", 2);

    internal static readonly (string Name, Func<IContractV2> Value)[] All = [
        ("registry", () => Registry), ("room-three-agents", () => ThreeAgentRoom), ("room-two-agents", () => TwoAgentRoom),
        ("host-config", () => Host), ("host-config-unknown-required", () => HostUnknownRequired), ("advertisement", () => CodexBAdvertises),
        ("grant", () => TurnGrant), ("work-request", () => Work), ("work-result", () => Result), ("approval", () => Approval),
        ("admission-request", () => Admit), ("admission-decision", () => Admitted)];

    internal static void Write(string directory)
    {
        Directory.CreateDirectory(directory);
        foreach (var (name, value) in All)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(WireV2.Encode(value()))!;
            File.WriteAllText(Path.Combine(directory, name + ".json"), node.ToJsonString(new System.Text.Json.JsonSerializerOptions {
                WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
        }
        // A frame from a future writer: valid data, but it requires a capability no v2.0 reader implements.
        var future = System.Text.Json.Nodes.JsonNode.Parse(WireV2.Encode(TwoAgentRoom))!;
        future["data"]!["requires"] = new System.Text.Json.Nodes.JsonArray("rooms.quorum-votes");
        File.WriteAllText(Path.Combine(directory, "unsupported-required.json"), future.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
        File.WriteAllText(Path.Combine(directory, "subject-digest.txt"), Subject.ComputeDigest() + "\n");
    }
}
