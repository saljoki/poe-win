using System.Text.Json;
using System.Text.Json.Serialization;

namespace Poe.Providers.Google;

// The operator's enrollment evidence for the native subscription route, written once by the operator at enrollment and
// kept in a protected operator file. Nothing in it is a credential. Evaluate turns it into AntigravityEnrollment; every
// item it cannot establish stays false, so the adapter keeps the route off and names the first thing missing.
public sealed record AntigravityEnrollmentRecord(
    int SchemaVersion,
    DateTimeOffset RecordedUtc,
    // The owner's decision on issue #115 (permission for personal use under the owner's subscription): exactly
    // AntigravityApprovals.OwnerDecision, not any other comment.
    string PermissionDecision,
    // The personal Google AI plan the dedicated account holds: "google-ai-pro" or "google-ai-ultra".
    string Plan,
    // How the CLI is signed in. Only "google-account" (Google OAuth, personal) is the subscription route; a Cloud project,
    // an API key or Application Default Credentials bill outside the subscription and are refused.
    string LoginMethod,
    // Observed on the dedicated profile: useG1Credits is false or absent. The profile check re-enforces it per turn.
    bool UseG1Credits,
    // The account's AI Credit Overages setting, read on the account page: must be "never".
    string CreditOverages,
    // The installed client, as `agy --version` reports it, and its executable hashes (see AntigravityClientPin).
    string ClientVersion,
    string ClientSha256,
    string ClientManifestSha512,
    // The approved independent reviews of the C28 policy and the C27 seat runtime that contain this provider: each must
    // equal the host-owned reference for its own role in AntigravityApprovals, so one review cannot stand in for both.
    string? PolicyReview,
    string? RuntimeReview,
    // After the operator pilot: the AI credit balance (/credits) before and after. Any decrease turns the route off.
    AntigravityPilotEvidence? Pilot)
{
    public const int Version = 1, MaxBytes = 4096;

    static readonly JsonSerializerOptions Strict = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true };


    public static AntigravityEnrollmentRecord Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Antigravity enrollment record exceeds 4096 bytes.");
        AntigravityEnrollmentRecord? record;
        try { record = JsonSerializer.Deserialize<AntigravityEnrollmentRecord>(bytes, Strict); }
        catch (JsonException) { throw new InvalidDataException("Invalid Antigravity enrollment record."); }
        if (record is null || record.SchemaVersion != Version || record.RecordedUtc.Offset != TimeSpan.Zero)
            throw new InvalidDataException("Invalid Antigravity enrollment record.");
        return record;
    }

    // The protected operator file, opened as the overnight adapter opens its operator files (regular file, no link).
    public static AntigravityEnrollmentRecord Load(string path)
    {
        using var stream = PoeWin.OperatorFile.OpenRead(path);
        var buffer = new byte[MaxBytes + 1];
        int total = 0, read;
        while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0) total += read;
        return Parse(buffer.AsSpan(0, total));
    }

    // pin is AntigravityClientPin.Pinned and approvals AntigravityApprovals.Current in production; tests pass their own.
    // Use.Pilot admits only the first operator-approved pilot, before any pilot evidence exists. Use.Routine requires a
    // completed pilot that reported the pinned model, ran after this record and no later than now, and spent no credits.
    public AntigravityEnrollment Evaluate(AntigravityClientPin? pin, AntigravityApprovals approvals, AntigravityUse use, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(approvals);
        bool permission = approvals.OwnerDecision is { } decision && PermissionDecision == decision;
        bool subscription = Plan is "google-ai-pro" or "google-ai-ultra" && LoginMethod == "google-account";
        bool settings = subscription && !UseG1Credits && CreditOverages == "never";
        bool pilotOk = use switch {
            AntigravityUse.Pilot => Pilot is null,
            AntigravityUse.Routine => Pilot is { } p && p.CreditsBefore >= 0 && p.CreditsAfter == p.CreditsBefore &&
                AntigravityInvocation.InitModels.Contains(p.ReportedModel) && p.RunUtc.Offset == TimeSpan.Zero &&
                p.RunUtc >= RecordedUtc && p.RunUtc <= now,
            _ => false };
        bool client = pin is not null && pin.WellFormed() && ClientVersion == pin.Version &&
            string.Equals(ClientSha256, pin.Sha256, StringComparison.Ordinal) && string.Equals(ClientManifestSha512, pin.ManifestSha512, StringComparison.Ordinal);
        bool containment = approvals.PolicyReview is { } policy && approvals.RuntimeReview is { } runtime && policy != runtime &&
            PolicyReview == policy && RuntimeReview == runtime;
        return new(permission, subscription, settings && pilotOk, client ? pin!.Version : null, containment);
    }
}

public sealed record AntigravityPilotEvidence(DateTimeOffset RunUtc, string ReportedModel, long CreditsBefore, long CreditsAfter);

public enum AntigravityUse { Pilot, Routine }

// Host-owned approval references, compiled in and changed only by a reviewed commit: the owner's exact decision and the
// approved independent review for each containment role. The operator record must repeat each one exactly.
public sealed record AntigravityApprovals(string? OwnerDecision, string? PolicyReview, string? RuntimeReview)
{
    public static readonly AntigravityApprovals Current = new(
        // Owner decision, 2026-12-07: permitted for personal use (#115).
        "https://github.com/saljoki/poe-win/issues/115#issuecomment-7473403159",
        // C28 policy (#108), PR #136 approved at c676935.
        "https://github.com/saljoki/poe-win/pull/136#pullrequestreview-6222226234",
        // C27 seat runtime for Antigravity: no approved review yet, so containment cannot be established.
        null);
}
