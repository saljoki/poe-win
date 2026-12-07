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

    // Items every use needs. pin is AntigravityClientPin.Pinned and approvals AntigravityApprovals.Current in production.
    (bool Permission, bool Subscription, bool Settings, string? Client, bool Containment) Common(AntigravityClientPin? pin, AntigravityApprovals approvals, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(approvals);
        // The record must postdate the owner's decision and not lie in the future: a default or invented date proves nothing.
        bool dated = approvals.DecisionUtc is { } decided && RecordedUtc >= decided && RecordedUtc <= now;
        bool permission = dated && approvals.OwnerDecision is { } decision && PermissionDecision == decision;
        bool subscription = Plan is "google-ai-pro" or "google-ai-ultra" && LoginMethod == "google-account";
        bool settings = dated && subscription && !UseG1Credits && CreditOverages == "never";
        bool client = pin is not null && pin.WellFormed() && ClientVersion == pin.Version &&
            string.Equals(ClientSha256, pin.Sha256, StringComparison.Ordinal) && string.Equals(ClientManifestSha512, pin.ManifestSha512, StringComparison.Ordinal);
        bool containment = approvals.PolicyReview is { } policy && approvals.RuntimeReview is { } runtime && policy != runtime &&
            PolicyReview == policy && RuntimeReview == runtime;
        return (permission, subscription, settings, client ? pin!.Version : null, containment);
    }

    // Routine use: the only result the routine seat factory (ForWindowsSeat) accepts. It needs a completed pilot that
    // reported the pinned model, ran between this record and now, and spent no credits; until then no-paid-route is off.
    public AntigravityEnrollment EvaluateRoutine(AntigravityClientPin? pin, AntigravityApprovals approvals, DateTimeOffset now)
    {
        var c = Common(pin, approvals, now);
        bool pilotClean = Pilot is { } p && p.CreditsBefore >= 0 && p.CreditsAfter == p.CreditsBefore &&
            AntigravityInvocation.InitModels.Contains(p.ReportedModel) && p.RunUtc.Offset == TimeSpan.Zero && p.RunUtc >= RecordedUtc && p.RunUtc <= now;
        return new(c.Permission, c.Subscription, c.Settings && pilotClean, c.Client, c.Containment);
    }

    // Pilot use: eligibility for the first operator-approved pilot only, while no pilot evidence exists. It is a distinct
    // type that the routine factory cannot take; the pilot seat factory binds it to one approved room, and C27 must record
    // the pilot grant durably and consume it once (google.md, Integration requirements).
    public AntigravityPilotEligibility EvaluatePilot(AntigravityClientPin? pin, AntigravityApprovals approvals, DateTimeOffset now)
    {
        var c = Common(pin, approvals, now);
        return new(new(c.Permission, c.Subscription, c.Settings && Pilot is null, c.Client, c.Containment));
    }
}

// Eligibility to run the one-time operator pilot. Constructed only by EvaluatePilot; it is not an AntigravityEnrollment.
public sealed class AntigravityPilotEligibility
{
    internal AntigravityEnrollment Items { get; }
    internal AntigravityPilotEligibility(AntigravityEnrollment items) => Items = items;
    public bool Eligible => Items is { PermissionEstablished: true, SubscriptionLoginVerified: true, NoPaidRouteVerified: true, ContainmentVerified: true } &&
        Items.VerifiedClientVersion is not null;
    public override string ToString() => $"AntigravityPilotEligibility {{ Eligible = {Eligible} }}";
}

public sealed record AntigravityPilotEvidence(DateTimeOffset RunUtc, string ReportedModel, long CreditsBefore, long CreditsAfter);

// Host-owned approval references, compiled in and changed only by a reviewed commit: the owner's exact decision and the
// approved independent review for each containment role. The operator record must repeat each one exactly.
public sealed record AntigravityApprovals(string? OwnerDecision, DateTimeOffset? DecisionUtc, string? PolicyReview, string? RuntimeReview)
{
    public static readonly AntigravityApprovals Current = new(
        // Owner decision, 2026-12-07: permitted for personal use (#115).
        "https://github.com/saljoki/poe-win/issues/115#issuecomment-7473403159", new DateTimeOffset(2026, 12, 7, 6, 4, 6, TimeSpan.Zero),
        // C28 policy (#108), PR #136 approved at c676935.
        "https://github.com/saljoki/poe-win/pull/136#pullrequestreview-6222226234",
        // C27 seat runtime for Antigravity: no approved review yet, so containment cannot be established.
        null);
}
