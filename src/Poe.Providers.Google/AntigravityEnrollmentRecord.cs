using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Poe.Providers.Google;

// The operator's enrollment evidence for the native subscription route, written once by the operator at enrollment and
// kept in a protected operator file. Nothing in it is a credential. Evaluate turns it into AntigravityEnrollment; every
// item it cannot establish stays false, so the adapter keeps the route off and names the first thing missing.
public sealed record AntigravityEnrollmentRecord(
    int SchemaVersion,
    DateTimeOffset RecordedUtc,
    // A link to the owner's decision on issue #115 (permission for personal use under the owner's subscription).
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
    // Links to the approved reviews of the C28 policy and the C27 seat runtime that contain this provider.
    string? PolicyReview,
    string? RuntimeReview,
    // After the operator pilot: the AI credit balance (/credits) before and after. Any decrease turns the route off.
    AntigravityPilotEvidence? Pilot)
{
    public const int Version = 1, MaxBytes = 4096;

    static readonly JsonSerializerOptions Strict = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true };

    static readonly Regex DecisionLink = new(@"\Ahttps://github\.com/saljoki/poe-win/issues/115#issuecomment-[0-9]{1,20}\z", RegexOptions.CultureInvariant);
    static readonly Regex ReviewLink = new(@"\Ahttps://github\.com/saljoki/poe-win/pull/[0-9]{1,9}#pullrequestreview-[0-9]{1,20}\z", RegexOptions.CultureInvariant);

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

    // pin is AntigravityClientPin.Pinned in production; tests pass their own.
    public AntigravityEnrollment Evaluate(AntigravityClientPin? pin)
    {
        bool permission = PermissionDecision is not null && DecisionLink.IsMatch(PermissionDecision);
        bool subscription = Plan is "google-ai-pro" or "google-ai-ultra" && LoginMethod == "google-account";
        bool creditsSpent = Pilot is { } p && (p.CreditsAfter < p.CreditsBefore || p.CreditsBefore < 0);
        bool noPaidRoute = subscription && !UseG1Credits && CreditOverages == "never" && !creditsSpent;
        bool client = pin is not null && pin.WellFormed() && ClientVersion == pin.Version &&
            string.Equals(ClientSha256, pin.Sha256, StringComparison.Ordinal) && string.Equals(ClientManifestSha512, pin.ManifestSha512, StringComparison.Ordinal);
        bool containment = PolicyReview is not null && ReviewLink.IsMatch(PolicyReview) && RuntimeReview is not null && ReviewLink.IsMatch(RuntimeReview);
        return new(permission, subscription, noPaidRoute, client ? pin!.Version : null, containment);
    }
}

public sealed record AntigravityPilotEvidence(DateTimeOffset RunUtc, string ReportedModel, long CreditsBefore, long CreditsAfter);
