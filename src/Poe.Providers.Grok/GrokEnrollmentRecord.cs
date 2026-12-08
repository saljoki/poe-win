using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Poe.Providers.Grok;

// The operator's enrollment evidence for the native Grok Build route, written once at enrollment and kept in a protected
// operator file. Nothing in it is a credential. EvaluatePilot and EvaluateRoutine turn it into enrollment items; every
// item it cannot establish stays false, so the adapter keeps the route off and names the first thing missing.
public sealed record GrokEnrollmentRecord(
    int SchemaVersion,
    DateTimeOffset RecordedUtc,
    // The owner's decision on issue #114: exactly GrokApprovals.OwnerDecision, not any other comment.
    string PermissionDecision,
    // The owner's own subscription that includes Grok Build: "supergrok" or "x-premium-plus".
    string Plan,
    // How the CLI is signed in. Only "grok-login" (`grok login`, the subscription) is accepted; an API key or any other
    // method bills outside the subscription and is refused.
    string LoginMethod,
    // Read on the account's usage page: both must be off, so a spent weekly pool stops turns instead of buying usage.
    bool ExtraUsageCredits,
    bool AutoTopUp,
    // Whether an API key (XAI_API_KEY or one in the CLI settings) is configured for the dedicated profile: must be false.
    bool ApiKeyConfigured,
    // The installed client, as `grok --version` reports it, and the SHA-256 of its executable (see GrokClientPin).
    string ClientVersion,
    string ClientSha256,
    // The approved independent reviews of the C28 policy and the C27 seat runtime that contain this provider: each must
    // equal the host-owned reference for its own role in GrokApprovals, so one review cannot stand in for both.
    string? PolicyReview,
    string? RuntimeReview,
    // After the operator pilot: the weekly pool before and after, and the model the client reported.
    GrokPilotEvidence? Pilot)
{
    public const int Version = 1, MaxBytes = 4096;

    static readonly JsonSerializerOptions Strict = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true };

    public static GrokEnrollmentRecord Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Grok enrollment record exceeds 4096 bytes.");
        GrokEnrollmentRecord? record;
        try { record = JsonSerializer.Deserialize<GrokEnrollmentRecord>(bytes, Strict); }
        catch (JsonException) { throw new InvalidDataException("Invalid Grok enrollment record."); }
        if (record is null || record.SchemaVersion != Version || record.RecordedUtc.Offset != TimeSpan.Zero ||
            record.Pilot is { } pilot && pilot.RunUtc.Offset != TimeSpan.Zero)
            throw new InvalidDataException("Invalid Grok enrollment record.");
        return record;
    }

    // The protected operator file, opened as the overnight adapter opens its operator files (regular file, no link).
    public static GrokEnrollmentRecord Load(string path)
    {
        using var stream = PoeWin.OperatorFile.OpenRead(path);
        var buffer = new byte[MaxBytes + 1];
        int total = 0, read;
        while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0) total += read;
        return Parse(buffer.AsSpan(0, total));
    }

    // Items every use needs. pin is GrokClientPin.Pinned and approvals GrokApprovals.Current in production.
    (bool Permission, bool Subscription, bool Settings, string? Client, bool Containment) Common(GrokClientPin? pin, GrokApprovals approvals, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(approvals);
        // The record must postdate the owner's decision and not lie in the future: a default or invented date proves nothing.
        bool dated = approvals.DecisionUtc is { } decided && RecordedUtc >= decided && RecordedUtc <= now;
        bool permission = dated && approvals.OwnerDecision is { } decision && PermissionDecision == decision;
        bool subscription = Plan is "supergrok" or "x-premium-plus" && LoginMethod == "grok-login" && !ApiKeyConfigured;
        bool settings = dated && subscription && !ExtraUsageCredits && !AutoTopUp;
        bool client = pin is not null && pin.WellFormed() && ClientVersion == pin.Version && string.Equals(ClientSha256, pin.Sha256, StringComparison.Ordinal);
        bool containment = approvals.PolicyReview is { } policy && approvals.RuntimeReview is { } runtime && policy != runtime &&
            PolicyReview == policy && RuntimeReview == runtime;
        return (permission, subscription, settings, client ? pin!.Version : null, containment);
    }

    // Routine use: the only result the routine seat factory (ForWindowsSeat) accepts. It needs a completed pilot that ran
    // between this record and now, reported the pinned model and stayed inside the included weekly pool.
    public GrokEnrollment EvaluateRoutine(GrokClientPin? pin, GrokApprovals approvals, DateTimeOffset now)
    {
        var c = Common(pin, approvals, now);
        // Percent of the weekly pool remaining. It may fall during the pilot but must not rise (a top-up or a reset makes the
        // readings incomparable) and must not reach zero (the pilot would have run past the included pool).
        bool pilotClean = Pilot is { } p && p.RunUtc >= RecordedUtc && p.RunUtc <= now &&
            p.WeeklyPoolBefore <= 100 && p.WeeklyPoolAfter > 0 && p.WeeklyPoolAfter <= p.WeeklyPoolBefore &&
            pin is not null && p.ReportedModel == pin.Model;
        return new(c.Permission, c.Subscription, c.Settings && pilotClean, c.Client, c.Containment);
    }

    // Pilot use: eligibility for the first operator-approved pilot only, while no pilot evidence exists. It is a distinct
    // type that the routine factory cannot take; the pilot seat factory binds it to one approved room, and C27 must record
    // the pilot grant durably and consume it once (grok.md, Integration requirements).
    public GrokPilotEligibility EvaluatePilot(GrokClientPin? pin, GrokApprovals approvals, DateTimeOffset now)
    {
        var c = Common(pin, approvals, now);
        return new(new(c.Permission, c.Subscription, c.Settings && Pilot is null, c.Client, c.Containment));
    }
}

// Eligibility to run the one-time operator pilot. Constructed only by EvaluatePilot; it is not a GrokEnrollment.
public sealed class GrokPilotEligibility
{
    internal GrokEnrollment Items { get; }
    internal GrokPilotEligibility(GrokEnrollment items) => Items = items;
    public bool Eligible => Items is { PermissionEstablished: true, SubscriptionLoginVerified: true, NoPaidRouteVerified: true, ContainmentVerified: true } &&
        Items.VerifiedClientVersion is not null;
    public override string ToString() => $"GrokPilotEligibility {{ Eligible = {Eligible} }}";
}

// WeeklyPoolBefore and WeeklyPoolAfter: the percentage of the included weekly pool remaining, as the account's usage page shows it.
public sealed record GrokPilotEvidence(DateTimeOffset RunUtc, string ReportedModel, int WeeklyPoolBefore, int WeeklyPoolAfter);

// The reviewed client pin: the version, executable SHA-256 and reported model an operator verified. None yet, so no
// record can establish a verified client and the native route stays off. Changed only by a reviewed commit.
public sealed partial record GrokClientPin(string Version, string Sha256, string Model)
{
    public static readonly GrokClientPin? Pinned = null;

    internal bool WellFormed() => VersionShape().IsMatch(Version) && Sha256Shape().IsMatch(Sha256) && ModelShape().IsMatch(Model);

    [GeneratedRegex(@"\A[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}\z")] private static partial Regex VersionShape();
    [GeneratedRegex(@"\A[0-9a-f]{64}\z")] private static partial Regex Sha256Shape();
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9.\-]{0,63}\z")] private static partial Regex ModelShape();
}

// Host-owned approval references, compiled in and changed only by a reviewed commit: the owner's exact decision and the
// approved independent review for each containment role. The operator record must repeat each one exactly.
public sealed record GrokApprovals(string? OwnerDecision, DateTimeOffset? DecisionUtc, string? PolicyReview, string? RuntimeReview)
{
    public static readonly GrokApprovals Current = new(
        // Owner decision, 2026-12-08: Grok Build through `grok agent stdio` on the owner's SuperGrok or X Premium+
        // subscription, Extra Usage Credits and Auto Top Up off (#114). The time is the comment's created_at.
        "https://github.com/saljoki/poe-win/issues/114#issuecomment-7508029456", new DateTimeOffset(2026, 12, 8, 6, 17, 32, TimeSpan.Zero),
        // C28 policy (#108), PR #136 approved at c676935.
        "https://github.com/saljoki/poe-win/pull/136#pullrequestreview-6222226234",
        // C27 seat runtime for Grok: no approved review yet, so containment cannot be established.
        null);
}
