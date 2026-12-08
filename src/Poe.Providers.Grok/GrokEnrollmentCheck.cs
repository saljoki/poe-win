using System.Collections.Immutable;
using System.Text.Json;

namespace Poe.Providers.Grok;

// One finding of the enrollment check. State is "pass", "fail" or "attest": attest means the client cannot prove the item
// offline, so it stays unproven until the operator states it in the enrollment record and a reviewer binds that record
// (GrokApprovals.EnrollmentRecordSha256). Code is a fixed string; Detail names only fixed entries or variable names.
public sealed record GrokEnrollmentFinding(string Item, string State, string Code, string Detail);

public sealed record GrokEnrollmentReport(ImmutableArray<GrokEnrollmentFinding> Findings)
{
    public bool NoFailures => Findings.All(f => f.State != "fail");

    static readonly JsonSerializerOptions Output = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    public string ToJson() => JsonSerializer.Serialize(new { kind = "grok-enrollment-check", NoFailures, Findings }, Output);
}

// Enrollment tooling for the dedicated Grok seat profile. Read-only and offline: it never starts the CLI, never opens
// auth.json or any credential, and reports environment variable names, never values. The sign-in itself is the official
// `grok login` (browser, or `--device-auth`) with the owner's SuperGrok or X Premium+ account, done by the operator.
public static class GrokEnrollmentCheck
{
    // XAI_API_KEY switches to pay-per-token API billing; GROK_HOME moves config and auth; the base URLs and model variables
    // move inference elsewhere; proxies reroute traffic. The launch filter drops all of them; enrollment requires them
    // absent from the seat account so the operator's own `grok login` session there cannot take another route either.
    public static readonly ImmutableArray<string> ForbiddenVariables = ["XAI_API_KEY", "GROK_HOME", "GROK_XAI_API_BASE_URL", "GROK_MODELS_BASE_URL",
        "GROK_MODELS_LIST_URL", "GROK_DEFAULT_MODEL", "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY"];
    // Any other variable with these prefixes is refused too: an undocumented override is not assumed harmless.
    public static readonly ImmutableArray<string> ForbiddenPrefixes = ["XAI_", "GROK_"];

    public static GrokEnrollmentReport Inspect(string home, IReadOnlyDictionary<string, string?> accountEnvironment) =>
        Inspect(home, accountEnvironment, GrokClientPin.Pinned);

    internal static GrokEnrollmentReport Inspect(string home, IReadOnlyDictionary<string, string?> accountEnvironment, GrokClientPin? pin)
    {
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(accountEnvironment);
        var findings = ImmutableArray.CreateBuilder<GrokEnrollmentFinding>();

        findings.Add(pin is not null && pin.WellFormed()
            ? new("client.pin", "pass", "grok.client-pinned", "reviewed pin " + pin.Version)
            : new("client.pin", "fail", "grok.client-not-verified", "no reviewed pin; run the pin candidate and have it reviewed"));

        string? profile;
        try { GrokProfile.CheckHome(home); profile = null; }
        catch (GrokProfile.Refusal r) { profile = r.Code; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { profile = "grok.profile.unreadable"; }
        findings.Add(profile is null
            ? new("profile.settings", "pass", "grok.profile-clean", "config.toml, customisation directories and compatibility files pass the deny-by-default check")
            : new("profile.settings", "fail", profile, "refused by the deny-by-default profile check"));
        findings.Add(File.Exists(Path.Combine(home, ".grok", "auth.json"))
            ? new("sign-in", "pass", "grok.session-present", "a `grok login` session file exists (not read)")
            : new("sign-in", "fail", "grok.session-missing", "run `grok login` as the seat account"));

        var present = accountEnvironment.Keys.Where(name => ForbiddenVariables.Contains(name, StringComparer.OrdinalIgnoreCase) ||
            ForbiddenPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))).Order(StringComparer.Ordinal).ToArray();
        findings.Add(present.Length == 0
            ? new("environment", "pass", "grok.environment-clean", "no API key, home override, endpoint, model or proxy variable")
            : new("environment", "fail", "grok.environment", "remove: " + string.Join(", ", present)));

        bool toolsDenied = !GrokAcp.Arguments().Any(a => a is "--always-approve" or "--yolo" or "--dangerously-skip-permissions") &&
            GrokAcp.Arguments().Contains("--no-auto-update");
        findings.Add(toolsDenied
            ? new("tools", "pass", "grok.tools-denied", "no always-approve; no MCP servers per session; every permission request rejected once; any tool call fails the turn")
            : new("tools", "fail", "grok.tools-open", "the launch vector can approve tools"));

        findings.Add(new("billing.plan", "attest", "grok.attest-plan", "plan: supergrok or x-premium-plus, the owner's own account"));
        findings.Add(new("billing.login-method", "attest", "grok.attest-login", "loginMethod: grok-login; apiKeyConfigured: false"));
        findings.Add(new("billing.additional-usage", "attest", "grok.attest-additional-usage",
            "grok.com/dashboard, Additional usage credits: extraUsageCredits false, autoTopUp false, prepaidCreditBalanceCents 0, additionalUsageLimitCents 0 or null"));
        findings.Add(new("managed-config", "attest", "grok.attest-managed",
            "xAI documents managed_config.toml and requirements.toml only at Unix paths; on Windows the operator attests none is deployed"));
        return new(findings.ToImmutable());
    }

    // The enrollment record to save in the protected operator directory, for review. Returns null if anything failed, no pin
    // is reviewed, or an attestation is not the subscription-only value.
    public static string? DraftRecord(GrokEnrollmentReport report, string plan, string loginMethod, bool extraUsageCredits, bool autoTopUp,
        long prepaidCreditBalanceCents, long? additionalUsageLimitCents, DateTimeOffset recordedUtc) =>
        DraftRecord(report, plan, loginMethod, extraUsageCredits, autoTopUp, prepaidCreditBalanceCents, additionalUsageLimitCents, recordedUtc,
            GrokClientPin.Pinned, GrokApprovals.Current);

    internal static string? DraftRecord(GrokEnrollmentReport report, string plan, string loginMethod, bool extraUsageCredits, bool autoTopUp,
        long prepaidCreditBalanceCents, long? additionalUsageLimitCents, DateTimeOffset recordedUtc, GrokClientPin? pin, GrokApprovals approvals)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!report.NoFailures || pin is null || !pin.WellFormed() || approvals.OwnerDecision is null || recordedUtc.Offset != TimeSpan.Zero ||
            plan is not ("supergrok" or "x-premium-plus") || loginMethod != "grok-login" || extraUsageCredits || autoTopUp ||
            prepaidCreditBalanceCents != 0 || additionalUsageLimitCents is not (null or 0))
            return null;
        return JsonSerializer.Serialize(new GrokEnrollmentRecord(GrokEnrollmentRecord.Version, recordedUtc, approvals.OwnerDecision, plan, loginMethod,
            false, false, 0, additionalUsageLimitCents, false, pin.Version, pin.Sha256, approvals.PolicyReview, approvals.RuntimeReview, null),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }
}
