using System.Text;
using System.Text.Json.Nodes;
using Poe.Providers;

namespace Poe.Rooms.ProviderFixtures;

// #190: the attended login probe. Each refusal changes one thing in an output the reader accepts without it. Every value here
// is synthetic: no real account, organisation, e-mail or key.
internal static class AttendedLoginChecks
{
    const string Org = "00000000-0000-4000-8000-000000000190", Email = "operator@example.invalid", OrgName = "Example organisation";
    const string ClaudeAccepted =
        """{"loggedIn":true,"authMethod":"claude.ai","apiProvider":"firstParty","email":"operator@example.invalid","orgId":"00000000-0000-4000-8000-000000000190","orgName":"Example organisation","subscriptionType":"max","loginExpiresAt":"2026-12-18T09:30:00.000Z"}""";
    static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    static byte[] U(string text) => Encoding.UTF8.GetBytes(text);

    static string Claude(Action<JsonObject> change)
    {
        var row = JsonNode.Parse(ClaudeAccepted)!.AsObject();
        change(row);
        return row.ToJsonString();
    }

    static AttendedLogin ReadClaude(string stdout, int exit = 0, byte[]? secret = null, bool overflow = false) =>
        AttendedLoginProbe.Read(NativeFamily.Claude, exit, U(stdout), [], overflow, secret ?? Secret);

    static AttendedLogin ReadCodex(string stderr, int exit, string stdout = "", bool overflow = false) =>
        AttendedLoginProbe.Read(NativeFamily.Codex, exit, U(stdout), U(stderr), overflow, Secret);

    internal static void Run(Action<bool, string> check)
    {
        Arguments(check);
        ClaudeAccepts(check);
        ClaudeRefuses(check);
        CodexCases(check);
        Fuzz(check);
    }

    static void Arguments(Action<bool, string> check)
    {
        check(AttendedLoginProbe.Arguments(NativeFamily.Claude).SequenceEqual(["auth", "status", "--json"]) &&
            AttendedLoginProbe.Arguments(NativeFamily.Codex).SequenceEqual(["login", "status"]),
            "attended probe: the fixed, non-model status commands");
        bool threw = false;
        try { AttendedLoginProbe.Arguments((NativeFamily)9); } catch (ArgumentOutOfRangeException) { threw = true; }
        check(threw, "attended probe: an undefined family has no probe");
        check(AttendedLoginProbe.Read((NativeFamily)9, 0, U(ClaudeAccepted), [], false, Secret).State == AttendedLoginState.Unverified,
            "attended probe: an undefined family is never verified");
    }

    static void ClaudeAccepts(Action<bool, string> check)
    {
        // Pinned here so that dropping a field from the reader's list cannot silently drop its refusal cases below.
        check(AttendedLoginProbe.ClaudeRefusedFields.SequenceEqual(["apiKeySource", "consoleProfileSignInOffered", "gatewaySignInOffered",
            "hybridSignInOffered", "forcedLoginMethod", "allowedProviders"]), "attended probe claude: the refused fields are the reviewed list");
        var login = ReadClaude(ClaudeAccepted);
        check(login.State == AttendedLoginState.Subscription && login.Plan == "max" &&
            login.EndsUtc == new DateTimeOffset(2026, 12, 18, 9, 30, 0, TimeSpan.Zero) && login.EndsUtc.Value.Offset == TimeSpan.Zero,
            "attended probe claude: a first-party claude.ai subscription sign-in is verified with its plan and end");
        check(login.AccountKey is { Length: 64 } key && key.All(c => char.IsAsciiHexDigitLower(c) || char.IsAsciiDigit(c)),
            "attended probe claude: the account key is a lower-case SHA-256 digest");
        string kept = login.ToString();
        check(!kept.Contains(Org, StringComparison.OrdinalIgnoreCase) && !kept.Contains(Email, StringComparison.Ordinal) &&
            !kept.Contains(OrgName, StringComparison.Ordinal) && !kept.Contains("example", StringComparison.OrdinalIgnoreCase),
            "attended probe claude: no e-mail, organisation name or organisation ID is kept");
        check(ReadClaude(Claude(r => r["orgId"] = Org.ToUpperInvariant())).AccountKey == login.AccountKey,
            "attended probe claude: the account key ignores the organisation ID's letter case");
        check(ReadClaude(ClaudeAccepted, secret: [.. Secret.Reverse()]).AccountKey != login.AccountKey,
            "attended probe claude: the account key is keyed, so it links nothing across seats or host runs");
        check(ReadClaude(Claude(r => r["orgId"] = "00000000-0000-4000-8000-000000000191")).AccountKey != login.AccountKey,
            "attended probe claude: another organisation has another account key");
        check(ReadClaude(Claude(r => r["loginExpiresAt"] = "2026-12-18T10:30:00+01:00")).EndsUtc == login.EndsUtc,
            "attended probe claude: an offset end is normalised to UTC");
        check(ReadClaude(Claude(r => r["loginExpiresAt"] = "2026-12-18T09:30:00Z")).EndsUtc == login.EndsUtc,
            "attended probe claude: an end without fractions is read");
        check(ReadClaude(Claude(r => r["subscriptionType"] = "pro")).Plan == "pro", "attended probe claude: the plan is the vendor code");
        foreach (var field in AttendedLoginProbe.ClaudeRefusedFields)
        {
            check(ReadClaude(Claude(r => r[field] = false)).State == AttendedLoginState.Subscription,
                "attended probe claude: " + field + " false is accepted");
            check(ReadClaude(Claude(r => r[field] = null)).State == AttendedLoginState.Subscription,
                "attended probe claude: " + field + " null is accepted");
        }
        // The client reports the absence of an API key as the word "none"; only that word, in that case, stands for false.
        check(ReadClaude(Claude(r => r["apiKeySource"] = "none")).State == AttendedLoginState.Subscription,
            "attended probe claude: apiKeySource \"none\" is accepted as no key");
        check(ReadClaude(Claude(r => { r["planTier"] = "x"; r["storedClaudeAiLogin"] = true; r["future"] = new JsonObject { ["a"] = 1 }; }))
            .State == AttendedLoginState.Subscription, "attended probe claude: fields the reader does not use are ignored");
        check(ReadClaude("""{"loggedIn":false,"authMethod":"none","apiProvider":"firstParty"}""", exit: 1).State == AttendedLoginState.SignedOut,
            "attended probe claude: exit 1 with loggedIn false is signed out");
        check(ReadClaude(ClaudeAccepted + "\n").State == AttendedLoginState.Subscription, "attended probe claude: a trailing newline is accepted");
    }

    static void ClaudeRefuses(Action<bool, string> check)
    {
        var cases = new List<(string Name, string Stdout, int Exit, byte[]? Secret, bool Overflow)> {
            ("exit 2", ClaudeAccepted, 2, null, false),
            ("exit -1", ClaudeAccepted, -1, null, false),
            ("exit 1 while logged in", ClaudeAccepted, 1, null, false),
            ("exit 0 while signed out", Claude(r => r["loggedIn"] = false), 0, null, false),
            ("loggedIn missing", Claude(r => r.Remove("loggedIn")), 0, null, false),
            ("loggedIn as text", Claude(r => r["loggedIn"] = "true"), 0, null, false),
            ("loggedIn as a number", Claude(r => r["loggedIn"] = 1), 0, null, false),
            ("exit 1 with loggedIn missing", Claude(r => r.Remove("loggedIn")), 1, null, false),
            ("authMethod missing", Claude(r => r.Remove("authMethod")), 0, null, false),
            ("authMethod letter case", Claude(r => r["authMethod"] = "Claude.ai"), 0, null, false),
            ("apiProvider missing", Claude(r => r.Remove("apiProvider")), 0, null, false),
            ("subscriptionType missing", Claude(r => r.Remove("subscriptionType")), 0, null, false),
            ("subscriptionType null", Claude(r => r["subscriptionType"] = null), 0, null, false),
            ("subscriptionType empty", Claude(r => r["subscriptionType"] = ""), 0, null, false),
            ("subscriptionType upper case", Claude(r => r["subscriptionType"] = "Max"), 0, null, false),
            ("subscriptionType with a space", Claude(r => r["subscriptionType"] = "max 20x"), 0, null, false),
            ("subscriptionType too long", Claude(r => r["subscriptionType"] = "m" + new string('a', 32)), 0, null, false),
            ("subscriptionType as a number", Claude(r => r["subscriptionType"] = 20), 0, null, false),
            ("orgId missing", Claude(r => r.Remove("orgId")), 0, null, false),
            ("orgId not a UUID", Claude(r => r["orgId"] = "org-190"), 0, null, false),
            ("orgId braced", Claude(r => r["orgId"] = "{" + Org + "}"), 0, null, false),
            ("account secret too short", ClaudeAccepted, 0, new byte[15], false),
            ("loginExpiresAt null", Claude(r => r["loginExpiresAt"] = null), 0, null, false),
            ("loginExpiresAt missing", Claude(r => r.Remove("loginExpiresAt")), 0, null, false),
            ("loginExpiresAt as epoch", Claude(r => r["loginExpiresAt"] = 1797500000000), 0, null, false),
            ("loginExpiresAt without a zone", Claude(r => r["loginExpiresAt"] = "2026-12-18T09:30:00"), 0, null, false),
            ("loginExpiresAt as words", Claude(r => r["loginExpiresAt"] = "tomorrow"), 0, null, false),
            ("loginExpiresAt with a date only", Claude(r => r["loginExpiresAt"] = "2026-12-18"), 0, null, false),
            ("loginExpiresAt impossible", Claude(r => r["loginExpiresAt"] = "2026-13-40T25:61:00Z"), 0, null, false),
            ("duplicate loggedIn", ClaudeAccepted.Replace("{\"loggedIn\":true", "{\"loggedIn\":false,\"loggedIn\":true"), 0, null, false),
            ("duplicate authMethod", ClaudeAccepted.Replace("\"authMethod\":\"claude.ai\"", "\"authMethod\":\"api_key\",\"authMethod\":\"claude.ai\""), 0, null, false),
            ("array root", "[" + ClaudeAccepted + "]", 0, null, false),
            ("two documents", ClaudeAccepted + ClaudeAccepted, 0, null, false),
            ("trailing text", ClaudeAccepted + " ok", 0, null, false),
            ("comment", "/* c */" + ClaudeAccepted, 0, null, false),
            ("deep nesting", Claude(r => r["future"] = JsonNode.Parse(new string('[', 12) + new string(']', 12))), 0, null, false),
            ("empty output", "", 0, null, false),
            ("text output", "Logged in as operator", 0, null, false),
            ("overflow flag", ClaudeAccepted, 0, null, true),
            ("oversized output", ClaudeAccepted.Replace("\"max\"", "\"max\"" + ",\"pad\":\"" + new string('a', AttendedLoginProbe.MaxBytes) + "\""), 0, null, false)
        };
        foreach (var method in new[] { "api_key", "api_key_helper", "oauth_token", "third_party", "none" })
            cases.Add(("authMethod " + method, Claude(r => r["authMethod"] = method), 0, null, false));
        foreach (var provider in new[] { "bedrock", "vertex", "foundry", "anthropicAws", "gateway" })
            cases.Add(("apiProvider " + provider, Claude(r => r["apiProvider"] = provider), 0, null, false));
        foreach (var field in AttendedLoginProbe.ClaudeRefusedFields)
        {
            cases.Add((field + " true", Claude(r => r[field] = true), 0, null, false));
            cases.Add((field + " named", Claude(r => r[field] = "ANTHROPIC_API_KEY"), 0, null, false));
            cases.Add((field + " listed", Claude(r => r[field] = new JsonArray("firstParty", "bedrock")), 0, null, false));
            if (field != "apiKeySource") cases.Add((field + " none", Claude(r => r[field] = "none"), 0, null, false));
        }
        foreach (var source in new[] { "None", "NONE", " none", "none ", "", "/login managed key", "apiKeyHelper", "ANTHROPIC_AUTH_TOKEN" })
            cases.Add(("apiKeySource '" + source + "'", Claude(r => r["apiKeySource"] = source), 0, null, false));
        foreach (var (name, stdout, exit, secret, overflow) in cases)
            check(ReadClaude(stdout, exit, secret, overflow) is { State: AttendedLoginState.Unverified, Plan: null, EndsUtc: null, AccountKey: null },
                "attended probe claude: unverified with " + name);
        var invalid = U(ClaudeAccepted).Concat(new byte[] { 0xC3, 0x28 }).ToArray();
        check(AttendedLoginProbe.Read(NativeFamily.Claude, 0, invalid, [], false, Secret).State == AttendedLoginState.Unverified,
            "attended probe claude: output that is not UTF-8 is unverified");
        check(AttendedLoginProbe.Read(NativeFamily.Claude, 0, U(ClaudeAccepted), new byte[AttendedLoginProbe.MaxBytes + 1], false, Secret).State ==
            AttendedLoginState.Unverified, "attended probe claude: oversized stderr is unverified");
    }

    static void CodexCases(Action<bool, string> check)
    {
        var chatgpt = ReadCodex("Logged in using ChatGPT\n", 0);
        check(chatgpt == new AttendedLogin(AttendedLoginState.Subscription, "chatgpt", null, null),
            "attended probe codex: a ChatGPT sign-in is verified, with no end or account key");
        check(ReadCodex("Logged in using ChatGPT\r\n", 0).State == AttendedLoginState.Subscription &&
            ReadCodex("Logged in using ChatGPT", 0).State == AttendedLoginState.Subscription,
            "attended probe codex: CRLF and no line end are accepted");
        check(ReadCodex("Not logged in\n", 1).State == AttendedLoginState.SignedOut, "attended probe codex: exit 1 Not logged in is signed out");
        // codex-rs/cli/src/login.rs, run_login_status, rust-v0.173.0: an API key prints its masked form and a notice line.
        const string MaskedKey = "sk-proj-***C04x";
        var apiKey = ReadCodex("API key configured - " + MaskedKey + "\nsynthetic API-key notice\n", 0);
        check(apiKey == new AttendedLogin(AttendedLoginState.Unverified, null, null, null) && !apiKey.ToString().Contains("sk-", StringComparison.Ordinal),
            "attended probe codex: an API-key login is unverified and its masked key is not kept");
        check(ReadCodex("API key configured - " + MaskedKey + "\n", 0).State == AttendedLoginState.Unverified,
            "attended probe codex: an API-key line alone is unverified");
        foreach (var (name, stderr, exit, stdout, overflow) in new (string, string, int, string, bool)[] {
            ("ChatGPT with exit 1", "Logged in using ChatGPT\n", 1, "", false),
            ("ChatGPT with exit 2", "Logged in using ChatGPT\n", 2, "", false),
            ("Not logged in with exit 0", "Not logged in\n", 0, "", false),
            ("an access token", "Logged in using access token\n", 0, "", false),
            ("a personal access token", "Logged in using personal access token\n", 0, "", false),
            ("a Bedrock API key", "Logged in using Amazon Bedrock API key\n", 0, "", false),
            ("Bedrock access keys", "Logged in using Amazon Bedrock AWS access keys\n", 0, "", false),
            ("workload identity", "Logged in using workload identity\n", 0, "", false),
            ("a status error", "Error checking login status: synthetic\n", 1, "", false),
            ("unknown mode", "Logged in using something else\n", 0, "", false),
            ("letter case", "logged in using chatgpt\n", 0, "", false),
            ("trailing space", "Logged in using ChatGPT \n", 0, "", false),
            ("leading space", " Logged in using ChatGPT\n", 0, "", false),
            ("two lines", "Logged in using ChatGPT\nLogged in using ChatGPT\n", 0, "", false),
            ("a warning first", "WARNING: proceeding\nLogged in using ChatGPT\n", 0, "", false),
            ("bare carriage return", "Logged in using ChatGPT\r", 0, "", false),
            ("stdout as well", "Logged in using ChatGPT\n", 0, "Logged in using ChatGPT\n", false),
            ("on stdout only", "", 0, "Logged in using ChatGPT\n", false),
            ("empty", "", 0, "", false),
            ("overflow flag", "Logged in using ChatGPT\n", 0, "", true),
            ("oversized stderr", "Logged in using ChatGPT\n" + new string('a', AttendedLoginProbe.MaxBytes), 0, "", false),
            ("API key with exit 1", "API key configured - " + MaskedKey + "\n", 1, "", false) })
            check(ReadCodex(stderr, exit, stdout, overflow).State == AttendedLoginState.Unverified, "attended probe codex: unverified with " + name);
        check(AttendedLoginProbe.Read(NativeFamily.Codex, 0, [], [0x4C, 0xFF, 0x0A], false, Secret).State == AttendedLoginState.Unverified,
            "attended probe codex: stderr that is not UTF-8 is unverified");
    }

    // Arbitrary output never throws and never verifies.
    static void Fuzz(Action<bool, string> check)
    {
        var random = new Random(190);
        bool safe = true;
        var accepted = U(ClaudeAccepted);
        for (int i = 0; i < 2000 && safe; i++)
        {
            byte[] bytes;
            if (i % 2 == 0)
            {
                bytes = new byte[random.Next(0, 300)];
                random.NextBytes(bytes);
            }
            else
            {
                // Single-byte damage to the accepted output.
                bytes = (byte[])accepted.Clone();
                int at = random.Next(bytes.Length);
                bytes[at] = (byte)random.Next(256);
                if (bytes.SequenceEqual(accepted)) continue;
            }
            foreach (var family in new[] { NativeFamily.Claude, NativeFamily.Codex })
                try
                {
                    var login = AttendedLoginProbe.Read(family, random.Next(-1, 3), bytes, bytes, false, Secret);
                    // Damage to a value the reader ignores (e-mail, organisation name) can still verify a Claude output, always with
                    // a plan and an account key. Codex output also on stdout never verifies.
                    if (login.State == AttendedLoginState.Subscription && (family != NativeFamily.Claude || login.Plan is null || login.AccountKey is null))
                        safe = false;
                }
                catch (Exception) { safe = false; }
        }
        check(safe, "attended probe: 2,000 random and damaged outputs never throw or verify without a plan and account");
    }
}
