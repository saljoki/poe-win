using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Policy;
using Poe.Providers;
using Poe.Providers.Additional;
using Poe.Usage;

namespace PoeWin;

// Independent protected C27 inputs. Only the host reads these records; they are never HTTP DTOs.
internal sealed record OllamaEnrollmentRecord(int Version, OllamaInstallation Installation, AgentPolicyPin PolicyPin);
internal sealed record OllamaTurnConsent(int Version, long RoomVersion, int OutputTokens, ApprovalRecord Decision);
// Consent pins the operator's exact decision and room version. Another valid approval cannot carry the same admission.
internal sealed record OllamaAdmission(OllamaInstallation Installation, OllamaPermit Permit, UsageScope Scope,
    long GrantRevision, int Ceiling, OllamaTurnConsent Consent, PolicyEvaluation Egress, PolicyEvaluation Approval);

// One instance per dispatch. The canonical engine request is checked against the stored C02 claim.
internal sealed class OllamaTurnAdmission(SqliteRoomStore rooms, RecordedPolicyEngine policy, UsageLedger usage,
    string recordsDirectory, Caller coordinator, Guid approver, TurnRequest engineTurn,
    RuntimeCapabilityAdvertisement runtime, ImmutableArray<string> configuredCapabilities, bool enableSyntheticExercise, TimeProvider clock)
{
    internal RoomPrompt Prompt { get; } = new(SecretScan.Matches);
    internal const string Destination = "local.ollama-coordinator-gateway";
    internal static readonly JsonSerializerOptions RecordFormat = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, MaxDepth = 16
    };

    // The host supplies a private root below a protected parent. File names are derived solely from validated IDs.
    T Read<T>(string name)
    {
        if (!Path.IsPathFullyQualified(recordsDirectory) || (OperatingSystem.IsWindows() &&
            (!char.IsAsciiLetter(recordsDirectory[0]) || recordsDirectory[1] != ':' || recordsDirectory.AsSpan(2).Contains(':') ||
             new DriveInfo(recordsDirectory[..2]).DriveType != DriveType.Fixed)))
            throw new InvalidDataException("Local Ollama control directory required.");
        var root = new DirectoryInfo(recordsDirectory);
        RoomsPilot.CheckPrivate(root);
        var path = Path.Combine(root.FullName, name);
        // The private parent restricts replacement to trusted writers. OpenRead also checks the Windows handle.
        RoomsPilot.CheckPrivate(new FileInfo(path));
        using var file = OperatorFile.OpenRead(path);
        long length = file.Length;
        if (length is < 2 or > 32768) throw new InvalidDataException("Invalid Ollama control record length.");
        byte[] bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new InvalidDataException("Ollama control record changed.");
        return JsonSerializer.Deserialize<T>(bytes, RecordFormat) ?? throw new InvalidDataException("Missing Ollama control record.");
    }

    internal static ApprovalSubject Subject(OllamaEnrollmentRecord enrollment, Room room, string turnSha256,
        Guid turn, int outputTokens, long grantRevision) => new(room.RoomId, turn, enrollment.PolicyPin.ComputeIdentityDigest(),
            PolicyDigest.Of("ollama-turn-export", new { Destination, room.ProjectId, turnSha256, outputTokens, enrollment.Installation }),
            room.PolicyVersion, grantRevision, enrollment.Installation.Revision, room.Version);

    // running is the admission of a turn whose lease is only being checked again. Its policy answers are already recorded.
    internal OllamaAdmission? Inspect(Guid agentId, Guid turnId, string requestSha256, OllamaAdmission? running = null)
    {
        if (!enableSyntheticExercise || runtime is null) return null;
        try
        {
            engineTurn.Validate();
            if (agentId != engineTurn.AgentId || turnId != engineTurn.TurnId || engineTurn.Mode != RoomMode.Roundtable ||
                !engineTurn.AllowedCapabilities.IsEmpty ||
                engineTurn.Context.Messages.Any(m => m.Visibility != Visibility.Room || !m.RecipientIds.IsEmpty) ||
                OllamaPermit.Digest(engineTurn) != requestSha256) return null;
            var enrollment = Read<OllamaEnrollmentRecord>(agentId.ToString("N") + ".enrollment.json");
            var pin = enrollment.Installation;
            var policyPin = enrollment.PolicyPin;
            pin.Agent.Validate();
            if (enrollment.Version != 1 || !pin.Allows(pin.Agent) || agentId != pin.Agent.AgentId ||
                policyPin.AgentId != agentId || policyPin.ProviderId != pin.Agent.ProviderId || policyPin.ModelId != pin.Agent.ModelId ||
                policyPin.ExecutionProfile != pin.Agent.ExecutionProfile || policyPin.EnrollmentRevision != pin.Revision ||
                policyPin.Isolation != IsolationTier.PerPairEgressFiltered || policyPin.PaidApiExplicitOptIn) return null;
            // This exercise accepts fixture billing only. Only the published
            // synthetic model can exercise this enrollment. No subscription or paid route is substituted.
            if (policyPin.Billing != BillingMode.Fixture || pin.Agent.ModelId != LocalProvider.Model) return null;
            var consent = Read<OllamaTurnConsent>(turnId.ToString("N") + ".approval.json");
            if (consent.Version != 1 || consent.OutputTokens is < 1 or > LocalProvider.MaxOutputTokens) return null;
            var room = rooms.FindActiveTurnAsync(engineTurn.RoomId, consent.RoomVersion, turnId, agentId, requestSha256, default).GetAwaiter().GetResult();
            if (room?.ProjectId is not Guid project || room.Classification != Classification.NonSensitive ||
                room.Mode != RoomMode.Roundtable || !room.AllowedProviderIds.Contains(pin.Agent.ProviderId)) return null;
            PolicyEvaluation Egress() => policy.AuthorizeEgress(new(coordinator, project, room.RoomId, turnId, room.PolicyVersion, room.Classification,
                policyPin, policyPin.ComputeIdentityDigest(), pin.Revision, configuredCapabilities, Destination,
                FromProviderProcess: false, RuntimeAdvertisement: runtime), running?.Egress);
            var egress = Egress();
            // C02's one_host_slot and one_live_turn indexes bound this scheduler to one running room/turn.
            if (!egress.IsPermitted || egress.GrantIds.IsEmpty) return null;
            var subject = Subject(enrollment, room, requestSha256, turnId, consent.OutputTokens, egress.GrantRevision);
            var approval = policy.VerifyApproval(coordinator, agentId, consent.Decision, subject, approver, egress.GrantRevision, running?.Approval);
            if (!approval.IsPermitted) return null;
            // Recording the approval can wait for the log, so ask again whether the grant it names still stands.
            if (Egress() is not { IsPermitted: true } current || current.GrantRevision != egress.GrantRevision) return null;
            if (!pin.AcceptsPrompt(engineTurn, consent.OutputTokens, Prompt.Render, Prompt.ContainsCredential)) return null;
            var expiry = engineTurn.DeadlineUtc < consent.Decision.ExpiresUtc ? engineTurn.DeadlineUtc : consent.Decision.ExpiresUtc;
            if (expiry <= clock.GetUtcNow()) return null;
            var permit = new OllamaPermit(pin.EnrollmentId, pin.Revision, room.RoomId, turnId, agentId, pin.Agent.ProviderId,
                requestSha256, room.Classification, consent.OutputTokens, expiry);
            // C30 counts input and output. The adapter enforces the pin's whole-context upper bound before reservation.
            // It also passes on counts that are not final only if they reach that bound, so the reservation must equal it.
            return new(pin, permit, new(project, room.RoomId, pin.Agent.ProviderId), egress.GrantRevision, pin.ContextTokens, consent, egress, approval);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    internal bool IsCurrent(OllamaAdmission expected, bool running = false)
    {
        var permit = expected.Permit;
        var current = Inspect(permit.AgentId, permit.TurnId, permit.RequestSha256, running ? expected : null);
        return current != null && current.Permit == permit && current.Scope == expected.Scope &&
            current.GrantRevision == expected.GrantRevision && current.Ceiling == expected.Ceiling && current.Consent == expected.Consent &&
            PolicyDigest.Of("ollama-installation", current.Installation) == PolicyDigest.Of("ollama-installation", expected.Installation);
    }

    // Admission alone never opens a transport. All uncertain outcomes retain the durable charge.
    internal bool ReserveFixtureDispatch(OllamaAdmission expected)
    {
        if (!IsCurrent(expected)) return false;
        try
        {
            return usage.Reserve(expected.Permit.TurnId, expected.Scope, expected.Ceiling) == Admission.Granted && IsCurrent(expected);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    // A complete report releases what the turn did not use. Without one at least the whole ceiling stays charged.
    internal void SettleFixtureDispatch(OllamaAdmission admitted, TokenUsage? reported)
    {
        try { usage.SettleVendorUsage(admitted.Permit.TurnId, admitted.Scope, reported); }
        // The reservation then stays open at its whole ceiling, so the turn's outcome can stand.
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }
}
