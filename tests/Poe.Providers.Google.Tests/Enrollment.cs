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
        var approvals = new AntigravityApprovals("https://github.com/saljoki/poe-win/issues/115#issuecomment-7000000001",
            "https://github.com/saljoki/poe-win/pull/136#pullrequestreview-6222226234", "https://github.com/saljoki/poe-win/pull/126#pullrequestreview-7000000002");
        var now = DateTimeOffset.Parse("2026-12-09T00:00:00Z");
        AntigravityEnrollment Eval(string json, AntigravityClientPin? against = null, AntigravityUse use = AntigravityUse.Pilot, AntigravityApprovals? with = null) =>
            AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(Fill(json, pin))).Evaluate(against ?? pin, with ?? approvals, use, now);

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
              AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(Fill(Json(), pin))).Evaluate(null, approvals, AntigravityUse.Pilot, now).VerifiedClientVersion is null,
            "enrollment: the recorded client must equal the reviewed pin; with no pin nothing is verified");

        void Item(string field, string value, Func<AntigravityEnrollment, bool> off, string name)
        {
            string json = Fill(Json(), pin);
            int start = json.IndexOf("\"" + field + "\":", StringComparison.Ordinal) + field.Length + 3;
            int end = json.IndexOfAny([',', '}'], start);
            var result = AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(json[..start] + value + json[end..])).Evaluate(pin, approvals, AntigravityUse.Pilot, now);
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
        Item("runtimeReview", "\"https://example.com/review\"", e => !e.ContainmentVerified, "containment needs the C27 runtime's own approved review");
        Item("permissionDecision", "\"https://github.com/saljoki/poe-win/issues/115#issuecomment-7491039505\"", e => !e.PermissionEstablished,
            "an ordinary comment on #115 is not the owner's decision");
        Item("policyReview", "\"https://github.com/saljoki/poe-win/pull/135#pullrequestreview-6221553963\"", e => !e.ContainmentVerified,
            "an unrelated review (C26 REQUEST CHANGES) is not the C28 approval");
        Item("runtimeReview", "\"https://github.com/saljoki/poe-win/pull/136#pullrequestreview-6222226234\"", e => !e.ContainmentVerified,
            "the C28 review cannot stand in for the C27 runtime approval");
        string both = Fill(Json(), pin).Replace("https://github.com/saljoki/poe-win/pull/126#pullrequestreview-7000000002", approvals.PolicyReview!);
        check(!AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(both)).Evaluate(pin, approvals with { RuntimeReview = approvals.PolicyReview }, AntigravityUse.Pilot, now).ContainmentVerified,
            "one review is never accepted for both roles, even if the host references were misconfigured that way");
        check(AntigravityApprovals.Current.OwnerDecision == "https://github.com/saljoki/poe-win/issues/115#issuecomment-7473403159" &&
              AntigravityApprovals.Current.RuntimeReview is null &&
              !AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(Fill(Json(), pin))).Evaluate(pin, AntigravityApprovals.Current, AntigravityUse.Pilot, now).ContainmentVerified,
            "the host-owned approvals bind the exact owner decision; with no C27 runtime approval yet, containment stays off");

        // Pilot versus routine use.
        string P(string run, string model, long before, long after) =>
            "{\"runUtc\":\"" + run + "\",\"reportedModel\":\"" + model + "\",\"creditsBefore\":" + before + ",\"creditsAfter\":" + after + "}";
        string good = P("2026-12-08T10:00:00+00:00", "gemini-4-neon-high", 500, 500);
        check(Eval(Json()).NoPaidRouteVerified && !Eval(Json(), use: AntigravityUse.Routine).NoPaidRouteVerified,
            "enrollment: with no pilot evidence only the first pilot is admitted, never routine use");
        check(Eval(Json(pilot: good), use: AntigravityUse.Routine).NoPaidRouteVerified && !Eval(Json(pilot: good)).NoPaidRouteVerified,
            "enrollment: a clean pilot admits routine use and closes the one-off pilot admission");
        foreach (var (pilotJson, name) in new[] {
            (P("2026-12-08T10:00:00+00:00", "gemini-4-neon-high", 500, 499), "one credit spent"),
            (P("2026-12-08T10:00:00+00:00", "gemini-4-neon-high", 500, 501), "a balance that rose (not comparable)"),
            (P("2026-12-08T10:00:00+00:00", "gemini-4-neon-high", -1, -1), "an unreadable (negative) balance"),
            (P("2026-12-08T10:00:00+00:00", "grok-4.3", 500, 500), "an unrelated reported model"),
            (P("0001-01-01T00:00:00+00:00", "gemini-4-neon-high", 500, 500), "a run before the record (year 1)"),
            (P("2027-06-01T00:00:00+00:00", "gemini-4-neon-high", 500, 500), "a run in the future") })
            check(!Eval(Json(pilot: pilotJson), use: AntigravityUse.Routine).NoPaidRouteVerified, "enrollment: routine use refused for " + name);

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
        check(AntigravityEnrollmentRecord.Load(recordFile).Evaluate(pin, approvals, AntigravityUse.Pilot, now).VerifiedClientVersion == "1.9.3", "enrollment: the operator file loads through the protected reader");

        // ---- Launch plan (the C27 seam) ----
        string home = Directory.CreateDirectory(Path.Combine(dir, "home")).FullName;
        string turn = Directory.CreateDirectory(Path.Combine(dir, "turn")).FullName;
        var plan = AntigravityLaunch.Prepare(exe, home, turn, "room prompt", pin, out var why);
        check(plan is not null && why is null && plan.Arguments.SequenceEqual(AntigravityInvocation.Arguments()) &&
              plan.StdinLine == AntigravityInvocation.StdinLine("room prompt") && plan.WorkingDirectory == turn,
            "launch: a pinned build, a clean profile and an empty turn directory give the fixed vector");
        string other = Directory.CreateDirectory(Path.Combine(dir, "other-profile")).FullName;
        var environment = new Dictionary<string, string?> { ["PATH"] = "p", ["GEMINI_API_KEY"] = "k", ["AGY_ADC_AUTH"] = "true", ["GOOGLE_GEMINI_BASE_URL"] = "u",
            ["USERPROFILE"] = other, ["HOME"] = other, ["APPDATA"] = Path.Combine(other, "AppData", "Roaming"), ["LOCALAPPDATA"] = Path.Combine(other, "x"),
            ["HOMEDRIVE"] = "D:", ["HOMEPATH"] = "\\elsewhere" };
        plan!.ApplyEnvironment(environment);
        check(!environment.ContainsKey("GEMINI_API_KEY") && !environment.ContainsKey("AGY_ADC_AUTH") && !environment.ContainsKey("GOOGLE_GEMINI_BASE_URL"),
            "launch: API-key, ADC and endpoint variables never reach the CLI");
        check(environment["USERPROFILE"] == home && environment["HOME"] == home && environment["APPDATA"]!.StartsWith(home, StringComparison.Ordinal) &&
              environment["LOCALAPPDATA"]!.StartsWith(home, StringComparison.Ordinal) && !environment.ContainsKey("HOMEDRIVE") && !environment.ContainsKey("HOMEPATH"),
            "launch: the child runs under the profile that passed the check, whatever profile the inherited environment named");
        check(plan.Confirm() is null, "launch: the held build still matches just before process creation");
        File.WriteAllBytes(Path.Combine(dir, "replacement.tmp"), Encoding.ASCII.GetBytes("synthetic agy build 1.9.4"));
        bool replaced;
        try { File.Move(Path.Combine(dir, "replacement.tmp"), exe, overwrite: true); replaced = true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { replaced = false; }
        if (OperatingSystem.IsWindows())
            check(!replaced && plan.Confirm() is null, "launch: on Windows the held executable cannot be replaced by the updater before launch");
        else
            check(replaced && plan.Confirm() == "antigravity.client-unrecognised",
                "launch: where the OS does not enforce the held handle, a replacement is caught by Confirm before process creation");
        plan.Dispose();
        File.WriteAllBytes(exe, bytes);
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
