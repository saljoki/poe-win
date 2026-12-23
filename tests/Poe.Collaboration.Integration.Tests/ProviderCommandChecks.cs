using System.Security.Cryptography;
using System.Text;
using PoeWin;

// PoeWin.exe rooms-provider (#114, #115), with the pin, approvals and account that the exe itself uses. Both providers are
// held to one table, so neither can drift from the other. The good paths that need a reviewed pin or a real signature run
// against synthetic ones in each provider's own checks.
internal static class ProviderCommandChecks
{
    const string Canary = "CANARY-31f7";
    static string said = "";

    static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("FAIL provider commands: " + name);
        Console.WriteLine("PASS provider commands: " + name);
    }

    static (int Exit, string Out, string Error) Run(params string[] args)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        int exit = ProviderCommands.Run(args, output, error);
        said += output + "\n" + error + "\n";
        return (exit, output.ToString(), error.ToString());
    }

    internal static void Run()
    {
        string root = Integration.PrivateDirectory();
        try { Commands(root); }
        finally { Directory.Delete(root, true); }
    }

    static void Commands(string root)
    {
        foreach (string[] args in new string[][] { [], ["claude", "enrollment-check", root], ["Grok", "record-sha256", root], ["record-sha256", root] })
            Check(Run(args) is { Exit: 2, Out: "" } usage && usage.Error.Contains("rooms-provider grok pin-candidate", StringComparison.Ordinal) &&
                usage.Error.Contains("rooms-provider antigravity pin-candidate", StringComparison.Ordinal), $"both usages and exit 2 without a known provider ({string.Join(' ', args.Take(1))})");
        const string Reviews = "\"policyReview\":null,\"runtimeReview\":null,\"pilot\":null}";
        Provider(root, "grok", "XAI_API_KEY", [], ["supergrok", "grok-login", "false", "false", "0", "unset"],
            "{\"schemaVersion\":2,\"recordedUtc\":\"2026-12-08T12:00:00+00:00\",\"permissionDecision\":\"x\",\"plan\":\"supergrok\",\"loginMethod\":\"grok-login\",\"extraUsageCredits\":false," +
            "\"autoTopUp\":false,\"prepaidCreditBalanceCents\":0,\"additionalUsageLimitCents\":null,\"apiKeyConfigured\":false,\"clientVersion\":\"1.2.3\",\"clientSha256\":\"x\"," + Reviews);
        Provider(root, "antigravity", "GEMINI_API_KEY", ["manifest.json"], ["google-ai-pro", "google-account", "never"],
            "{\"schemaVersion\":1,\"recordedUtc\":\"2026-12-08T12:00:00+00:00\",\"permissionDecision\":\"x\",\"plan\":\"google-ai-pro\",\"loginMethod\":\"google-account\",\"useG1Credits\":false," +
            "\"creditOverages\":\"never\",\"clientVersion\":\"1.2.3\",\"clientSha256\":\"x\",\"clientManifestSha512\":\"x\"," + Reviews);
        Check(!said.Contains(Canary, StringComparison.Ordinal) && !said.Contains("   at ", StringComparison.Ordinal), "no variable's value, credential, record content or stack trace is printed");
    }

    static void Provider(string root, string provider, string variable, string[] manifest, string[] answers, string valid)
    {
        string home = Directory.CreateDirectory(Path.Combine(root, provider + "-seat")).FullName;
        string Put(string name, string text) { string path = Path.Combine(root, provider + "-" + name); File.WriteAllText(path, text); return path; }
        Directory.CreateDirectory(Path.Combine(home, ".grok"));
        File.WriteAllText(Path.Combine(home, ".grok", "auth.json"), "{\"token\":\"" + Canary + "-session\"}");
        string exe = Put("client.exe", "unsigned"), version = Put("version.txt", "client 1.2.3"), record = Put("record.json", valid), malformed = Put("malformed.json", "{\"" + Canary + "\":1}");
        string missing = Path.Combine(root, "missing");
        string[] last = provider == "grok" ? ["model-1"] : [Put(manifest[0], "{\"version\":\"1.2.3\",\"sha512\":\"" + Convert.ToHexStringLower(SHA512.HashData("unsigned"u8)) + "\"}")];

        foreach (string[] args in new string[][] { [], ["pin-candidate", missing], ["enrollment-check"], ["draft-record", home, .. answers[..^1]], ["record-sha256", missing, missing] })
            Check(Run([provider, .. args]) is { Exit: 2, Out: "" } wrong && wrong.Error.StartsWith($"Usage: PoeWin rooms-provider {provider} ", StringComparison.Ordinal), $"{provider} {args.FirstOrDefault()}: wrong arguments give the usage and exit 2");
        Check(Run(provider, "record-sha256", record) is { Exit: 0, Error: "" } digest && digest.Out == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(valid))) + Environment.NewLine,
            $"{provider} record-sha256: the digest of a valid record");
        Check(Run(provider, "record-sha256", malformed) is { Exit: 1, Out: "" } bad && bad.Error == "Invalid enrollment record." + Environment.NewLine &&
            Run(provider, "record-sha256", missing) is { Exit: 1, Out: "" } none && none.Error == "Cannot read the enrollment record: it is missing, in use, a link, not a regular file or closed to this account." + Environment.NewLine,
            $"{provider} record-sha256: a malformed or missing record is one short line and exit 1");
        string signature = OperatingSystem.IsWindows() ? "candidate.signature-unsigned" : "candidate.signature-not-available";
        Check(Run([provider, "pin-candidate", exe, version, .. last]) is { Exit: 1, Error: "" } candidate && candidate.Out.Contains(signature, StringComparison.Ordinal),
            $"{provider} pin-candidate: a build with no signature exits 1");
        Check(new[] { Run(provider, "enrollment-check", home), Run([provider, "draft-record", home, .. answers]) }
            .All(r => r is { Exit: 1, Out: "" } && r.Error == "Run this as the seat account, with that account's own profile directory." + Environment.NewLine),
            $"{provider}: another account's profile is refused");
        var saved = new[] { "HOME", "USERPROFILE", variable }.Select(name => (name, Environment.GetEnvironmentVariable(name))).ToArray();
        try
        {
            // On Windows this also shows that the profile comes from the account's token: one that came from the variable would
            // give the line above instead. Refused before anything in the real profile is read.
            string own = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Environment.SetEnvironmentVariable("USERPROFILE", home);
            Check(new[] { Run(provider, "enrollment-check", own), Run([provider, "draft-record", own, .. answers]) }
                .All(r => r is { Exit: 1, Out: "" } && r.Error == "These are another account's variables. Open the seat account's window without its caller's environment." + Environment.NewLine),
                $"{provider}: another account's variables are refused");
            if (OperatingSystem.IsWindows()) { Console.WriteLine($"SKIP provider commands: {provider} enrollment-check on a fixture profile needs HOME"); return; }
            Environment.SetEnvironmentVariable("USERPROFILE", null);
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable(variable, Canary + "-key");
            Check(Run(provider, "enrollment-check", home) is { Exit: 1 } report && report.Error == $"Examining {home}. This must be the seat account's profile." + Environment.NewLine && report.Out.Contains("client-not-verified", StringComparison.Ordinal) && report.Out.Contains(variable, StringComparison.Ordinal) &&
                report.Out.Contains("profile-clean", StringComparison.Ordinal), $"{provider} enrollment-check: this account's variables are named, and with no reviewed pin it exits 1");
            Check(Run([provider, "draft-record", home, .. answers]) is { Exit: 1, Out: "" } draft && draft.Error.Contains("No record: the enrollment check failed.", StringComparison.Ordinal),
                $"{provider} draft-record: with no reviewed pin nothing is drafted");
        }
        finally { foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value); }
    }
}
