using System.Security.Cryptography;
using System.Text;
using Poe.Providers.Google;

namespace GoogleProviderChecks;

// Client pinning, the operator enrollment record and the per-launch plan for C27. No account, credential or CLI is used:
// the "executable" is a file of fixed bytes and the evidence is synthetic.
internal static class Enrollment
{
    static string Json(string? overrides = null, string? pilot = null) =>
        "{\"schemaVersion\":1,\"recordedUtc\":\"2026-12-07T18:00:00+00:00\"," +
        "\"permissionDecision\":\"https://github.com/saljoki/poe-win/issues/115#issuecomment-7000000001\"," +
        "\"plan\":\"google-ai-pro\",\"loginMethod\":\"google-account\",\"useG1Credits\":false,\"creditOverages\":\"never\"," +
        "\"clientVersion\":\"VERSION\",\"clientSha256\":\"SHA256\",\"clientManifestSha512\":\"SHA512\"," +
        "\"policyReview\":\"https://github.com/saljoki/poe-win/pull/136#pullrequestreview-6222226234\"," +
        "\"runtimeReview\":\"https://github.com/saljoki/poe-win/pull/126#pullrequestreview-7000000002\"," +
        "\"pilot\":" + (pilot ?? "null") + (overrides ?? "") + "}";

    internal static void Run(string root, Action<bool, string> check)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "enrollment")).FullName;
        string exe = Path.Combine(dir, "agy.exe");
        byte[] bytes = Encoding.ASCII.GetBytes("synthetic agy build 1.9.3");
        File.WriteAllBytes(exe, bytes);
        var pin = new AntigravityClientPin("1.9.3", Convert.ToHexStringLower(SHA256.HashData(bytes)), Convert.ToHexStringLower(SHA512.HashData(bytes)));
        string Fill(string json, AntigravityClientPin p) => json.Replace("VERSION", p.Version).Replace("SHA256", p.Sha256).Replace("SHA512", p.ManifestSha512);
        AntigravityEnrollment Eval(string json, AntigravityClientPin? against = null) => AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(Fill(json, pin))).Evaluate(against ?? pin);

        // ---- Pin ----
        check(AntigravityClientPin.Pinned is null && AntigravityAdapter.VerifiedClientVersion is null,
            "pin: no client is pinned until an operator verifies an install and the pin is reviewed");
        check(AntigravityClientPin.CheckExecutable(exe, pin) is null, "pin: the pinned build passes");
        check(AntigravityClientPin.CheckExecutable(exe, null) == "antigravity.client-not-verified", "pin: no pin refuses every executable");
        string updated = Path.Combine(dir, "agy-updated.exe");
        File.WriteAllBytes(updated, Encoding.ASCII.GetBytes("synthetic agy build 1.9.4"));
        check(AntigravityClientPin.CheckExecutable(updated, pin) == "antigravity.client-unrecognised",
            "pin: a self-updated or different build is refused until it is re-verified");
        check(AntigravityClientPin.CheckExecutable(exe, pin with { ManifestSha512 = new string('0', 128) }) == "antigravity.client-unrecognised",
            "pin: the SHA-256 alone is not enough; the manifest SHA-512 must match too");
        check(AntigravityClientPin.CheckExecutable(Path.Combine(dir, "missing.exe"), pin) == "antigravity.client-unreadable",
            "pin: a missing executable is refused");
        foreach (var bad in new[] { pin with { Version = "" }, pin with { Version = "1.9.3-beta" }, pin with { Sha256 = pin.Sha256.ToUpperInvariant() },
            pin with { Sha256 = pin.Sha256[..63] }, pin with { ManifestSha512 = "zz" + pin.ManifestSha512[2..] } })
            check(AntigravityClientPin.CheckExecutable(exe, bad) == "antigravity.client-not-verified", "pin: a malformed pin is refused (" + bad.Version + ")");
        if (!OperatingSystem.IsWindows())
        {
            string link = Path.Combine(dir, "agy-link.exe");
            File.CreateSymbolicLink(link, exe);
            check(AntigravityClientPin.CheckExecutable(link, pin) == "antigravity.client-unreadable", "pin: a linked executable is refused");
        }

        // ---- Enrollment record ----
        var full = Eval(Json());
        check(full is { PermissionEstablished: true, SubscriptionLoginVerified: true, NoPaidRouteVerified: true, ContainmentVerified: true } &&
              full.VerifiedClientVersion == "1.9.3", "enrollment: complete evidence establishes every item");
        check(Eval(Json()).VerifiedClientVersion is not null && Eval(Json(), pin with { Version = "1.9.4" }).VerifiedClientVersion is null &&
              AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(Fill(Json(), pin))).Evaluate(null).VerifiedClientVersion is null,
            "enrollment: the recorded client must equal the reviewed pin; with no pin nothing is verified");

        void Item(string field, string value, Func<AntigravityEnrollment, bool> off, string name)
        {
            string json = Fill(Json(), pin);
            int start = json.IndexOf("\"" + field + "\":", StringComparison.Ordinal) + field.Length + 3;
            int end = json.IndexOfAny([',', '}'], start);
            var result = AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(json[..start] + value + json[end..])).Evaluate(pin);
            check(off(result), "enrollment: " + name);
        }
        Item("permissionDecision", "\"https://github.com/saljoki/poe/issues/115#issuecomment-1\"", e => !e.PermissionEstablished, "a decision link outside poe-win #115 is not permission");
        Item("permissionDecision", "\"\"", e => !e.PermissionEstablished, "an empty decision link is not permission");
        foreach (var (tier, label) in new[] { ("\"google-ai-plus\"", "Plus"), ("\"free\"", "Free"), ("\"workspace\"", "Workspace") })
            Item("plan", tier, e => !e.SubscriptionLoginVerified && !e.NoPaidRouteVerified, "the " + label + " plan is not an Antigravity subscription");
        foreach (var login in new[] { "google-cloud-project", "gemini-api-key", "adc" })
            Item("loginMethod", "\"" + login + "\"", e => !e.SubscriptionLoginVerified && !e.NoPaidRouteVerified, "a " + login + " login bills outside the subscription and is refused");
        Item("useG1Credits", "true", e => !e.NoPaidRouteVerified && e.SubscriptionLoginVerified, "useG1Credits on is a paid route");
        Item("creditOverages", "\"ask\"", e => !e.NoPaidRouteVerified, "credit overages other than never are a paid route");
        Item("clientSha256", "\"" + new string('a', 64) + "\"", e => e.VerifiedClientVersion is null, "a recorded hash other than the pin is not a verified client");
        Item("policyReview", "null", e => !e.ContainmentVerified, "containment needs the C28 review link");
        Item("runtimeReview", "\"https://example.com/review\"", e => !e.ContainmentVerified, "containment needs a poe-win review link for the C27 runtime");

        // Pilot evidence: any credit spent turns the route back off.
        check(Eval(Json(pilot: "{\"runUtc\":\"2026-12-08T10:00:00+00:00\",\"reportedModel\":\"gemini-4-neon-high\",\"creditsBefore\":500,\"creditsAfter\":500}")).NoPaidRouteVerified,
            "enrollment: a pilot that spent no credits keeps the route verified");
        check(!Eval(Json(pilot: "{\"runUtc\":\"2026-12-08T10:00:00+00:00\",\"reportedModel\":\"gemini-4-neon-high\",\"creditsBefore\":500,\"creditsAfter\":499}")).NoPaidRouteVerified,
            "enrollment: a pilot that spent one credit turns the subscription route off");
        check(!Eval(Json(pilot: "{\"runUtc\":\"2026-12-08T10:00:00+00:00\",\"reportedModel\":\"gemini-4-neon-high\",\"creditsBefore\":-1,\"creditsAfter\":-1}")).NoPaidRouteVerified,
            "enrollment: an unreadable (negative) credit balance is not evidence of no spend");

        // Strict parsing.
        foreach (var (json, name) in new[] {
            (Json(",\"apiKey\":\"x\""), "an unknown member (such as a key)"),
            (Json().Replace("\"schemaVersion\":1", "\"schemaVersion\":2"), "a future schema version"),
            (Json().Replace("+00:00\",\"permission", "+05:00\",\"permission"), "a non-UTC timestamp"),
            (Json().Replace("\"plan\":\"google-ai-pro\",", ""), "a missing required member"),
            (Json().Replace("\"useG1Credits\":false", "\"useG1Credits\":false,\"useG1Credits\":true"), "a duplicate member"),
            ("{" + new string(' ', 5000) + "}", "a record over 4096 bytes") })
        {
            bool refused;
            try { AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(Fill(json, pin))); refused = false; }
            catch (InvalidDataException) { refused = true; }
            check(refused, "enrollment record: " + name + " is refused");
        }
        string recordFile = Path.Combine(dir, "antigravity-enrollment.json");
        File.WriteAllText(recordFile, Fill(Json(), pin));
        check(AntigravityEnrollmentRecord.Load(recordFile).Evaluate(pin).VerifiedClientVersion == "1.9.3", "enrollment: the operator file loads through the protected reader");

        // ---- Launch plan (the C27 seam) ----
        string home = Directory.CreateDirectory(Path.Combine(dir, "home")).FullName;
        string turn = Directory.CreateDirectory(Path.Combine(dir, "turn")).FullName;
        var plan = AntigravityLaunch.Prepare(exe, home, turn, "room prompt", pin, out var why);
        check(plan is not null && why is null && plan.Arguments.SequenceEqual(AntigravityInvocation.Arguments()) &&
              plan.StdinLine == AntigravityInvocation.StdinLine("room prompt") && plan.WorkingDirectory == turn,
            "launch: a pinned build, a clean profile and an empty turn directory give the fixed vector");
        var environment = new Dictionary<string, string?> { ["PATH"] = "p", ["GEMINI_API_KEY"] = "k", ["AGY_ADC_AUTH"] = "true", ["GOOGLE_GEMINI_BASE_URL"] = "u" };
        plan!.FilterEnvironment(environment);
        check(environment.Keys.SequenceEqual(["PATH"]), "launch: API-key, ADC and endpoint variables never reach the CLI");
        check(AntigravityLaunch.Prepare(updated, Path.Combine(dir, "no-such-home"), turn, "p", pin, out why) is null && why == "antigravity.client-unrecognised",
            "launch: an updated client is refused before the profile is even read");
        check(AntigravityLaunch.Prepare(exe, home, turn, "p", null, out why) is null && why == "antigravity.client-not-verified",
            "launch: with no reviewed pin nothing launches");
        File.WriteAllText(Path.Combine(turn, "left-over.txt"), "x");
        check(AntigravityLaunch.Prepare(exe, home, turn, "p", pin, out why) is null && why!.StartsWith("antigravity.workspace", StringComparison.Ordinal),
            "launch: a turn directory that is not fresh and empty is refused");
        string paidHome = Directory.CreateDirectory(Path.Combine(dir, "paid", ".gemini", "antigravity-cli")).FullName;
        File.WriteAllText(Path.Combine(paidHome, "settings.json"), "{\"useG1Credits\":true}");
        string fresh = Directory.CreateDirectory(Path.Combine(dir, "turn2")).FullName;
        check(AntigravityLaunch.Prepare(exe, Path.Combine(dir, "paid"), fresh, "p", pin, out why) is null && why!.StartsWith("antigravity.profile", StringComparison.Ordinal),
            "launch: a profile that turns credits on is refused");
    }
}
