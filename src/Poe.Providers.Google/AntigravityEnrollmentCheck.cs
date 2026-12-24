using System.Collections.Immutable;
using System.Text.Json;

namespace Poe.Providers.Google;

// One finding of the enrollment check. State is "pass", "fail" or "attest": attest means the client cannot prove the item
// offline, so it stays unproven until the operator states it in the enrollment record and a reviewer binds that record
// (AntigravityApprovals.EnrollmentRecordSha256). Code is a fixed string; Detail names only fixed entries or variable names.
public sealed record EnrollmentFinding(string Item, string State, string Code, string Detail);

// Produced only by AntigravityEnrollmentCheck.Inspect: the constructor is private and the type is not a record, so a report
// cannot be built or edited by hand, and DraftRecord drafts only from a real check.
public sealed class AntigravityEnrollmentReport
{
    public ImmutableArray<EnrollmentFinding> Findings { get; }
    // The reviewed pin version the check passed against, or null if it found none.
    internal string? PinVersion { get; }
    AntigravityEnrollmentReport(ImmutableArray<EnrollmentFinding> findings, string? pinVersion) { Findings = findings; PinVersion = pinVersion; }
    internal static AntigravityEnrollmentReport FromCheck(ImmutableArray<EnrollmentFinding> findings, string? pinVersion) => new(findings, pinVersion);

    // No item failed. Attested items are still unproven; the route stays off until the record is reviewed.
    public bool NoFailures => Findings.All(f => f.State != "fail");

    static readonly JsonSerializerOptions Output = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    public string ToJson() => JsonSerializer.Serialize(new { kind = "antigravity-enrollment-check", NoFailures, Findings }, Output);
}

// Enrollment tooling for the dedicated Antigravity seat profile. Read-only and offline: it never starts the CLI, never
// reads the keyring (Windows Credential Manager) or any credential, and reports environment variable names, never values.
// The sign-in itself is the official interactive `agy` sign-in with the personal Google account, done by the operator.
public static class AntigravityEnrollmentCheck
{
    // Variables that select a billing route other than the personal subscription, or move the CLI's configuration, if they
    // are set in the seat account's own environment. The launch filter drops them anyway; enrollment requires them absent,
    // so the operator's own interactive sign-in under the account cannot take one of those routes either.
    public static readonly ImmutableArray<string> ForbiddenVariables = ["GEMINI_API_KEY", "GOOGLE_API_KEY", "AGY_ADC_AUTH",
        "GOOGLE_APPLICATION_CREDENTIALS", "GOOGLE_CLOUD_PROJECT", "GOOGLE_CLOUD_QUOTA_PROJECT", "GOOGLE_CLOUD_LOCATION",
        "GOOGLE_GENAI_USE_VERTEXAI", "GOOGLE_GENAI_USE_ENTERPRISE", "GOOGLE_GEMINI_BASE_URL", "GEMINI_HOME",
        "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY"];
    // Any other variable with these prefixes is refused too: an undocumented override is not assumed harmless.
    static readonly string[] Items = ["billing.login-method", "billing.overages", "billing.plan", "client.pin", "environment", "managed-config",
        "profile.settings", "settings.credits", "tools"];
    public static readonly ImmutableArray<string> ForbiddenPrefixes = ["GEMINI_", "GOOGLE_", "AGY_", "ANTIGRAVITY_"];

    public static AntigravityEnrollmentReport Inspect(string home, IReadOnlyDictionary<string, string?> accountEnvironment) =>
        Inspect(home, accountEnvironment, AntigravityClientPin.Pinned);

    internal static AntigravityEnrollmentReport Inspect(string home, IReadOnlyDictionary<string, string?> accountEnvironment, AntigravityClientPin? pin)
    {
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(accountEnvironment);
        var findings = ImmutableArray.CreateBuilder<EnrollmentFinding>();

        findings.Add(pin is not null && pin.WellFormed()
            ? new("client.pin", "pass", "antigravity.client-pinned", $"reviewed pin {pin.Version} is compiled in; the installed file is not examined here")
            : new("client.pin", "fail", "antigravity.client-not-verified", "no reviewed pin; run the pin candidate and have it reviewed"));

        // The overnight profile rules, deny by default: no MCP, hooks, plugins, skills, rules, legacy settings, model
        // provider, Cloud project (gcp), custom models, ADC (enableAdc) or credits; links and devices refused.
        string? profile = null;
        try { Reused.AntigravityProfile.Check(home); }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        { profile = Reused.AntigravityProfile.RefusedEntry(e) is { Length: > 0 and <= 64 } entry && entry.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '/') ? entry : "profile"; }
        findings.Add(profile is null
            ? new("profile.settings", "pass", "antigravity.profile-clean", "settings, shared config and customisation directories pass the deny-by-default check")
            : new("profile.settings", "fail", "antigravity.profile", "refused entry: " + profile));

        // Effective CLI credit and route settings, read from the same files (names of members only).
        findings.Add(Settings(home));

        var present = accountEnvironment.Keys.Where(name => ForbiddenVariables.Contains(name, StringComparer.OrdinalIgnoreCase) ||
            ForbiddenPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))).Order(StringComparer.Ordinal).ToArray();
        findings.Add(present.Length == 0
            ? new("environment", "pass", "antigravity.environment-clean", "no API-key, ADC, Cloud project, endpoint, proxy or configuration override")
            : new("environment", "fail", "antigravity.environment", "remove: " + string.Join(", ", present)));

        // Tool restrictions are fixed per turn by the command line, and every turn must report an empty tool list.
        bool toolsDenied;
        using (var settings = JsonDocument.Parse(AntigravityInvocation.Settings))
        {
            var s = settings.RootElement;
            toolsDenied = s.GetProperty("toolPermission").GetString() == "strict" && s.GetProperty("agentMode").GetString() == "" &&
                s.GetProperty("permissions").GetProperty("deny").EnumerateArray().Select(x => x.GetString()).Order(StringComparer.Ordinal)
                    .SequenceEqual(["command(*)", "execute_url(*)", "mcp(*)", "read_file(*)", "read_url(*)", "unsandboxed(*)", "write_file(*)"]);
        }
        findings.Add(toolsDenied
            ? new("tools", "pass", "antigravity.tools-denied", "strict permissions, every tool family denied per turn; init must list no tools")
            : new("tools", "fail", "antigravity.tools-open", "the per-turn settings do not deny every tool family"));

        // What the client cannot show offline. Each becomes a member of the enrollment record and is reviewed.
        findings.Add(new("billing.plan", "attest", "antigravity.attest-plan", "plan: google-ai-pro (paid) or google-ai-ultra; personal account, not Workspace"));
        findings.Add(new("billing.login-method", "attest", "antigravity.attest-login",
            "loginMethod: google-account (browser sign-in with the personal Google account), not 'Use a Google Cloud project', API key or ADC"));
        findings.Add(new("billing.overages", "attest", "antigravity.attest-overages",
            "creditOverages: never (account Settings > Models > AI Credit Overages)"));
        findings.Add(new("managed-config", "attest", "antigravity.attest-managed",
            "Google documents no managed or system settings file for the CLI; business accounts use an administrator's settings and are refused"));
        return AntigravityEnrollmentReport.FromCheck(findings.ToImmutable(), pin is not null && pin.WellFormed() ? pin.Version : null);
    }

    static EnrollmentFinding Settings(string home)
    {
        string path = Path.Combine(home, ".gemini", "antigravity-cli", "settings.json");
        try
        {
            if (!File.Exists(path)) return new("settings.credits", "pass", "antigravity.credits-default-off", "no settings.json: useG1Credits is off by default");
            using var stream = Reused.OperatorFile.OpenRead(path);
            if (stream.Length is 0 or > 65536) return new("settings.credits", "fail", "antigravity.settings-unreadable", "settings.json");
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return new("settings.credits", "fail", "antigravity.settings-unreadable", "settings.json");
            var root = document.RootElement;
            foreach (var route in new[] { "gcp", "modelProvider", "customModelsConfig" })
                if (root.TryGetProperty(route, out _))
                    return new("settings.credits", "fail", "antigravity.paid-route-configured", "settings.json member: " + route);
            if (!root.TryGetProperty("useG1Credits", out var credits))
                return new("settings.credits", "pass", "antigravity.credits-default-off", "useG1Credits absent: off by default");
            return credits.ValueKind == JsonValueKind.False
                ? new("settings.credits", "pass", "antigravity.credits-off", "useG1Credits: false")
                : new("settings.credits", "fail", "antigravity.credits-on", "settings.json member: useG1Credits");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return new("settings.credits", "fail", "antigravity.settings-unreadable", "settings.json");
        }
    }

    // The enrollment record to save in the protected operator directory, for review, from a report with no failures and the
    // operator's own attestations. Returns null if anything failed, no pin is reviewed, either review is not bound yet
    // (containment would never match the record) or an attestation is not the subscription value: the tool never writes a
    // record that could not establish the route.
    public static string? DraftRecord(AntigravityEnrollmentReport report, string plan, string loginMethod, string creditOverages, DateTimeOffset recordedUtc) =>
        DraftRecord(report, plan, loginMethod, creditOverages, recordedUtc, AntigravityClientPin.Pinned, AntigravityApprovals.Current);

    internal static string? DraftRecord(AntigravityEnrollmentReport report, string plan, string loginMethod, string creditOverages, DateTimeOffset recordedUtc,
        AntigravityClientPin? pin, AntigravityApprovals approvals)
    {
        ArgumentNullException.ThrowIfNull(report);
        // Drafts only from a full check with no failure that passed against this very pin.
        if (!report.NoFailures || pin is null || !pin.WellFormed() || report.PinVersion != pin.Version ||
            !report.Findings.Select(f => f.Item).Order(StringComparer.Ordinal).SequenceEqual(Items, StringComparer.Ordinal) ||
            approvals.OwnerDecision is null || approvals.PolicyReview is null || approvals.RuntimeReview is null || recordedUtc.Offset != TimeSpan.Zero ||
            plan is not ("google-ai-pro" or "google-ai-ultra") || loginMethod != "google-account" || creditOverages != "never")
            return null;
        return JsonSerializer.Serialize(new AntigravityEnrollmentRecord(AntigravityEnrollmentRecord.Version, recordedUtc, approvals.OwnerDecision, plan,
            loginMethod, false, creditOverages, pin.Version, pin.Sha256, pin.ManifestSha512, approvals.PolicyReview, approvals.RuntimeReview, null),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }
}
