using System.Security.Cryptography;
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
    // Read on grok.com/dashboard ("Additional usage credits"). xAI: once a seat's weekly pool is used, further first-party
    // usage is Additional Usage, paid from prepaid top-up credit; it stops when that balance is empty or a monthly
    // additional usage limit is reached, and Auto Top-up refills the balance from the saved payment method. So the
    // subscription-only route needs Extra Usage Credits off, Auto Top-up off and a prepaid balance of exactly zero; a monthly
    // limit, if set, must be zero (unset is recorded as null; a positive limit is refused).
    bool ExtraUsageCredits,
    bool AutoTopUp,
    long PrepaidCreditBalanceCents,
    long? AdditionalUsageLimitCents,
    // Whether an API key (XAI_API_KEY or one in the CLI settings) is configured for the dedicated profile: must be false.
    bool ApiKeyConfigured,
    // The reviewed client: the version and SHA-256 of the pin compiled in when the record was drafted. The installed file is
    // not examined then. Every launch checks it against the pin (see GrokClientPin).
    string ClientVersion,
    string ClientSha256,
    // The approved independent reviews of the C28 policy and the C27 seat runtime that contain this provider: each must
    // equal the host-owned reference for its own role in GrokApprovals, so one review cannot stand in for both.
    string? PolicyReview,
    string? RuntimeReview,
    // After the operator pilot: the weekly pool before and after, and the model the client reported.
    GrokPilotEvidence? Pilot)
{
    // Version 2 adds the prepaid balance and the monthly additional usage limit; version 1 records are refused.
    public const int Version = 2, MaxBytes = 4096;

    static readonly JsonSerializerOptions Strict = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true };

    // The exact bytes this record was parsed from. Copied by `with`, so the review check re-parses them and compares every
    // member: a record changed in code after parsing (or built in code) is never the reviewed attestation.
    byte[]? source;

    public static GrokEnrollmentRecord Parse(ReadOnlySpan<byte> bytes)
    {
        var record = Deserialize(bytes);
        record.source = bytes.ToArray();
        return record;
    }

    // SHA-256 (lowercase hex) of the bytes the record was parsed from, or null for a record built in code. This is the value
    // a reviewer binds as GrokApprovals.EnrollmentRecordSha256 after checking the record's attestations.
    [JsonIgnore]
    public string? Sha256 => source is null ? null : Convert.ToHexStringLower(SHA256.HashData(source));

    // The account's billing settings cannot be read by the client: they are the operator's attestation, and count only
    // once reviewed. The exact bytes parsed must hash to the host-owned reference, and nothing may have changed since.
    internal bool Reviewed(GrokApprovals approvals)
    {
        if (source is null || approvals.EnrollmentRecordSha256 is not { Length: 64 } reviewed || Sha256 != reviewed) return false;
        GrokEnrollmentRecord again;
        try { again = Deserialize(source); } catch (InvalidDataException) { return false; }
        again.source = source;
        return again.Equals(this);
    }

    static GrokEnrollmentRecord Deserialize(ReadOnlySpan<byte> bytes)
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
        using var stream = Reused.OperatorFile.OpenRead(path);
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
        bool settings = dated && subscription && !ExtraUsageCredits && !AutoTopUp && PrepaidCreditBalanceCents == 0 &&
            AdditionalUsageLimitCents is null or 0 && Reviewed(approvals);
        bool client = pin is not null && pin.WellFormed() && ClientVersion == pin.Version && string.Equals(ClientSha256, pin.Sha256, StringComparison.Ordinal);
        bool containment = approvals.PolicyReview is { } policy && approvals.RuntimeReview is { } runtime && policy != runtime &&
            PolicyReview == policy && RuntimeReview == runtime;
        return (permission, subscription, settings, client ? pin!.Version : null, containment);
    }

    // The calls C27 makes: always against the reviewed, compiled-in pin and approvals, never ones supplied at runtime.
    public GrokEnrollment EvaluateRoutine(DateTimeOffset now) => EvaluateRoutine(GrokClientPin.Pinned, GrokApprovals.Current, now);
    public GrokPilotEligibility EvaluatePilot(DateTimeOffset now) => EvaluatePilot(GrokClientPin.Pinned, GrokApprovals.Current, now);

    // Routine use: the only result the routine seat factory (ForWindowsSeat) accepts. It needs a completed pilot that ran
    // between this record and now, reported the pinned model and stayed inside the included weekly pool. The overloads
    // taking a pin and approvals are for the offline checks only.
    internal GrokEnrollment EvaluateRoutine(GrokClientPin? pin, GrokApprovals approvals, DateTimeOffset now) =>
        GrokEnrollment.Routine(this, pin, approvals, now);

    internal (bool Permission, bool Subscription, bool NoPaidRoute, string? Client, bool Containment) RoutineItems(GrokClientPin? pin, GrokApprovals approvals, DateTimeOffset now)
    {
        var c = Common(pin, approvals, now);
        // Percent of the weekly pool remaining. It may fall during the pilot but must not rise (a top-up or a reset makes the
        // readings incomparable) and must not reach zero (the pilot would have run past the included pool).
        bool pilotClean = Pilot is { } p && p.RunUtc >= RecordedUtc && p.RunUtc <= now &&
            p.WeeklyPoolBefore <= 100 && p.WeeklyPoolAfter > 0 && p.WeeklyPoolAfter <= p.WeeklyPoolBefore &&
            pin is not null && p.ReportedModel == pin.Model;
        return (c.Permission, c.Subscription, c.Settings && pilotClean, c.Client, c.Containment);
    }

    // Pilot use: eligibility for the first operator-approved pilot only, while no pilot evidence exists. It is a distinct
    // type that the routine factory cannot take; the pilot seat factory binds it to one approved room, and C27 must record
    // the pilot grant durably and consume it once (grok.md, Integration requirements).
    internal GrokPilotEligibility EvaluatePilot(GrokClientPin? pin, GrokApprovals approvals, DateTimeOffset now) =>
        GrokPilotEligibility.Evaluate(this, pin, approvals, now);

    internal (bool Permission, bool Subscription, bool NoPaidRoute, string? Client, bool Containment) PilotItems(GrokClientPin? pin, GrokApprovals approvals, DateTimeOffset now)
    {
        var c = Common(pin, approvals, now);
        return (c.Permission, c.Subscription, c.Settings && Pilot is null, c.Client, c.Containment);
    }
}

// Eligibility to run the one-time operator pilot. Its constructor is private: it comes only from pilot evaluation of an
// enrollment record, and it is not a GrokEnrollment, so the routine seat factory cannot take it.
public sealed class GrokPilotEligibility
{
    internal GrokSeatItems Items { get; }
    GrokPilotEligibility(GrokSeatItems items) => Items = items;
    internal static GrokPilotEligibility Evaluate(GrokEnrollmentRecord record, GrokClientPin? pin, GrokApprovals approvals, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(record);
        var i = record.PilotItems(pin, approvals, now);
        return new(new GrokSeatItems(i.Permission, i.Subscription, i.NoPaidRoute, i.Client, i.Containment));
    }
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

    // The executable is checked immediately before every launch: a build that no longer matches (the installer and
    // `grok update` replace it in place under the seat profile) refuses until an operator re-verifies and the pin is reviewed.
    public static string? CheckExecutable(string path) => CheckExecutable(path, Pinned);

    // Offline checks only, against a synthetic pin. C27 and operators use the overload above (the compiled-in pin).
    internal static string? CheckExecutable(string path, GrokClientPin? pin)
    {
        using var held = Hold(path, pin, out var refusal);
        return refusal;
    }

    // Opens the executable, checks it against the pin and returns the open handle, or null with a refusal code. The handle
    // denies write and delete sharing, which Windows enforces, so the checked file cannot be replaced while it is held.
    internal static FileStream? Hold(string path, GrokClientPin? pin, out string? refusal) => Hold(path, pin, out refusal, null);

    // afterOpen runs once the file is open and before the route to it is re-checked: an offline-check seam that changes the
    // path's ancestors at exactly that moment. Production callers pass null.
    internal static FileStream? Hold(string path, GrokClientPin? pin, out string? refusal, Action? afterOpen)
    {
        refusal = "grok.client-not-verified";
        if (pin is null || !pin.WellFormed()) return null;
        // The exact file to hash and launch: fully qualified, canonical and reached through no link.
        refusal = "grok.client-path";
        if (!CanonicalUnlinked(path)) return null;
        FileStream? stream = null;
        try
        {
            stream = Reused.OperatorFile.OpenRead(path, FileShare.Read);
            afterOpen?.Invoke();
            using var sha256 = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) sha256.AppendData(buffer, 0, read);
            if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Convert.FromHexString(pin.Sha256), sha256.GetHashAndReset()))
            { refusal = "grok.client-unrecognised"; stream.Dispose(); return null; }
            // The handle is open: re-check the route to it, so a link swapped in while the file was opened is caught.
            if (!CanonicalUnlinked(path)) { refusal = "grok.client-path"; stream.Dispose(); return null; }
            refusal = null;
            return stream;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            stream?.Dispose();
            refusal = "grok.client-unreadable";
            return null;
        }
    }

    // Fully qualified (a drive-letter path on Windows), equal to its canonical form, and every ancestor a plain directory:
    // no reparse point (junction, symlink, mount) anywhere above the file. The file itself is checked by OperatorFile.
    internal static bool CanonicalUnlinked(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path || Path.EndsInDirectorySeparator(path)) return false;
            if (OperatingSystem.IsWindows() && (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')) return false;
            for (var dir = new DirectoryInfo(Path.GetDirectoryName(path)!); dir != null; dir = dir.Parent)
                if ((File.GetAttributes(dir.FullName) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != FileAttributes.Directory)
                    return false;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    [GeneratedRegex(@"\A[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}\z")] private static partial Regex VersionShape();
    [GeneratedRegex(@"\A[0-9a-f]{64}\z")] private static partial Regex Sha256Shape();
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9.\-]{0,63}\z")] private static partial Regex ModelShape();
}

// Host-owned approval references, compiled in and changed only by a reviewed commit: the owner's exact decision and the
// approved independent review for each containment role. The operator record must repeat each one exactly.
// EnrollmentRecordSha256 is the SHA-256 of the one operator enrollment record a reviewer has checked (its billing
// attestation included): no record proves a paid route is excluded until it hashes to that value.
public sealed record GrokApprovals(string? OwnerDecision, DateTimeOffset? DecisionUtc, string? PolicyReview, string? RuntimeReview,
    string? EnrollmentRecordSha256 = null)
{
    public static readonly GrokApprovals Current = new(
        // Owner decision, 2026-12-08: Grok Build through `grok agent stdio` on the owner's SuperGrok or X Premium+
        // subscription, Extra Usage Credits and Auto Top Up off (#114). The time is the comment's created_at.
        "https://github.com/saljoki/poe-win/issues/114#issuecomment-7508029456", new DateTimeOffset(2026, 12, 8, 6, 17, 32, TimeSpan.Zero),
        // C28 policy (#108), PR #136 approved at c676935.
        "https://github.com/saljoki/poe-win/pull/136#pullrequestreview-6222226234",
        // C27 seat runtime for Grok: no approved review yet, so containment cannot be established.
        null,
        // Reviewed operator enrollment record (billing attestation): none yet, so no paid route can be ruled out.
        null);
}
