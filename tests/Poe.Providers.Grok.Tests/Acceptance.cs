using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Poe.Providers.Grok;

// Operational acceptance tooling (#114): the reviewed-pin mechanism and the per-launch seam, the seat profile check, the
// operator's pin candidate, the enrollment check and draft record, and the reviewed billing attestation. Synthetic only.
internal static class Acceptance
{
    static readonly byte[] Build = Encoding.ASCII.GetBytes("synthetic grok build 1.2.3");
    static readonly GrokAuthenticodeResult XCorp = new("valid", "X Corp.", new string('B', 40), GrokPinCandidate.ExpectedSigner, true);
    const string Model = "grok-build-test";
    static GrokClientPin Pin => new("1.2.3", Convert.ToHexStringLower(SHA256.HashData(Build)), Model);
    static GrokApprovals Approvals => GrokApprovals.Current with { RuntimeReview = "https://github.com/saljoki/poe-win/pull/126#pullrequestreview-7000000002" };

    internal static void Run(Action<bool, string> check)
    {
        string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "poe-grok-acceptance-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            ReviewedPin(root, check);
            Profile(root, check);
            Launch(root, check);
            Candidate(root, check);
            RealSignature(root, check);
            EnrollmentTooling(root, check);
            ReviewedAttestation(check);
            Commands(root, check);
            Round2(root, check);
            Round3(root, check);
            check(typeof(GrokAdapter).Assembly.GetTypes().All(t => t.Namespace != "PoeWin") &&
                  typeof(GrokAdapter).Assembly.GetType("Poe.Providers.Grok.Reused.OperatorFile") is not null &&
                  typeof(GrokAdapter).Assembly.GetExportedTypes().All(t => t.Name.StartsWith("Grok", StringComparison.Ordinal) || t.Name.StartsWith("IGrok", StringComparison.Ordinal)),
                "namespaces: this package defines no PoeWin type, and every public type is Grok-named, so C27 can import it beside Antigravity's");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    static string Home(string root, string name, Action<string>? populate = null)
    {
        string home = Directory.CreateDirectory(Path.Combine(root, "seat-" + name)).FullName;
        Directory.CreateDirectory(Path.Combine(home, ".grok", "bin"));
        File.WriteAllText(Path.Combine(home, ".grok", "auth.json"), "{\"synthetic\":true}");
        populate?.Invoke(home);
        Directory.CreateDirectory(Path.Combine(home, "turns", "t1"));
        return home;
    }
    static string Turn(string home) => Path.Combine(home, "turns", "t1");

    // ---- The pin only takes effect through a reviewed source change ----
    static void ReviewedPin(string root, Action<bool, string> check)
    {
        string home = Home(root, "pin");
        string exe = Path.Combine(home, ".grok", "bin", "grok.exe");
        File.WriteAllBytes(exe, Build);
        check(GrokLaunch.Prepare(exe, home, Turn(home), out var why) is null && why == "grok.client-not-verified",
            "reviewed pin: the C27 launch call takes no pin and uses the compiled-in one, so with none reviewed nothing launches");
        var record = GrokEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(Draft()));
        var now = DateTimeOffset.Parse("2026-12-09T00:00:00Z");
        check(!record.EvaluatePilot(now).Eligible && !record.EvaluateRoutine(now).NoPaidRouteVerified && record.EvaluatePilot(now).Items.VerifiedClientVersion is null,
            "reviewed pin: the C27 evaluation calls take no pin or approvals and use the compiled-in references");
        // Every exported type, the pin's and approvals' own included; only their record equality members are exempt.
        var takers = typeof(GrokAdapter).Assembly.GetExportedTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(m => m.Name is not ("Equals" or "op_Equality" or "op_Inequality"))
            .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(GrokClientPin) || p.ParameterType == typeof(GrokApprovals)))
            .Select(m => m.DeclaringType!.Name + "." + m.Name).ToArray();
        check(takers.Length == 0, "reviewed pin: no public call accepts a pin or approval references from its caller (" + string.Join(",", takers) + ")");
        check(typeof(GrokPinCandidate).GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .All(m => m switch { MethodInfo x => x.ReturnType != typeof(GrokClientPin), PropertyInfo p => p.PropertyType != typeof(GrokClientPin),
                    FieldInfo f => f.FieldType != typeof(GrokClientPin), _ => true }) &&
              typeof(GrokClientPin).GetField("Pinned")!.IsInitOnly && GrokClientPin.Pinned is null,
            "reviewed pin: a candidate yields no pin; the pin is a read-only compiled-in field, still null");

        check(GrokClientPin.CheckExecutable(exe, Pin) is null && GrokClientPin.CheckExecutable(exe, null) == "grok.client-not-verified" &&
              GrokClientPin.CheckExecutable(exe, Pin with { Sha256 = new string('0', 64) }) == "grok.client-unrecognised" &&
              GrokClientPin.CheckExecutable(exe + ".missing", Pin) == "grok.client-unreadable" &&
              GrokClientPin.CheckExecutable(exe, Pin with { Version = "1.2" }) == "grok.client-not-verified",
            "pin: the pinned build passes; no pin, another build, a missing file or a malformed pin is refused");
        if (!OperatingSystem.IsWindows())
        {
            string link = Path.Combine(home, ".grok", "bin", "grok-link");
            File.CreateSymbolicLink(link, exe);
            check(GrokClientPin.CheckExecutable(link, Pin) == "grok.client-unreadable", "pin: a linked executable is refused");
            File.Delete(link);
        }
    }

    // ---- The seat profile and turn directory ----
    static void Profile(string root, Action<bool, string> check)
    {
        string? P(string home) => GrokProfile.Check(home, Turn(home));
        void Config(string h, string text) => File.WriteAllText(Path.Combine(h, ".grok", "config.toml"), text);
        check(P(Home(root, "clean")) is null, "profile: a fresh `grok login` profile (bin, auth.json) passes");
        check(P(Home(root, "installed", h => {
                Config(h, "# written by the installer\r\n[cli]\r\nchannel = \"stable\"\r\nauto_update = false   \n\n");
                File.WriteAllText(Path.Combine(h, ".grok", "channel-switch.json"), "{}");
                Directory.CreateDirectory(Path.Combine(h, ".grok", "sessions"));
                Directory.CreateDirectory(Path.Combine(h, ".grok", "logs"));
                Directory.CreateDirectory(Path.Combine(h, ".grok", "skills")); })) is null,
            "profile: the installer's channel record, a [cli] channel, auto-update off, session and log directories and empty customisation directories pass");
        check(P(Home(root, "no-grok", h => { Directory.Delete(Path.Combine(h, ".grok"), true); })) is null, "profile: a profile without .grok passes the profile check");
        foreach (var (name, text) in new[] {
            ("api-key", "[model.grok-4]\napi_key = \"xai-FIXTURE\"\n"), ("base-url", "[model.x]\nbase_url = \"https://example.invalid\"\n"),
            ("mcp", "[mcp_servers.files]\ncommand = \"npx\"\n"), ("permission", "[permission]\nallow = [\"Bash(*)\"]\n"),
            ("auto-update-on", "[cli]\nauto_update = true\n"), ("alpha", "[cli]\nchannel = \"alpha\"\n"), ("top-level", "remember_tool_approvals = true\n"), ("cli-key-outside-table", "auto_update = false\n"),
            ("duplicate", "[cli]\nchannel = \"stable\"\nchannel = \"stable\"\n"), ("two-tables", "[cli]\n[cli]\n"), ("inline", "cli = { channel = \"stable\" }\n"),
            ("ui", "[ui]\ndisable_bypass_permissions_mode = false\n") })
            check(P(Home(root, "config-" + name, h => Config(h, text))) == "grok.profile.config.toml", "profile: config.toml with " + name + " is refused");
        check(P(Home(root, "config-utf8", h => File.WriteAllBytes(Path.Combine(h, ".grok", "config.toml"), [.. Encoding.ASCII.GetBytes("[cli]\nchannel = \"stable\"\n# "), 0xFF, 0x0A]))) == "grok.profile.config.toml",
            "profile: a config.toml that is not UTF-8 is refused, even where the bad byte sits in a comment");
        foreach (var (entry, code) in new[] { ("mcp_credentials.json", "grok.profile.mcp_credentials.json"), ("managed_config.toml", "grok.profile.managed_config.toml"),
            ("requirements.toml", "grok.profile.requirements.toml"), ("something-new", "grok.profile.something-new") })
            check(P(Home(root, "entry-" + entry, h => File.WriteAllText(Path.Combine(h, ".grok", entry), "x"))) == code, "profile: " + entry + " in .grok is refused and named");
        check(P(Home(root, "skills", h => { Directory.CreateDirectory(Path.Combine(h, ".grok", "skills", "s")); })) == "grok.profile.skills" &&
              P(Home(root, "auth-dir", h => { File.Delete(Path.Combine(h, ".grok", "auth.json")); Directory.CreateDirectory(Path.Combine(h, ".grok", "auth.json")); })) == "grok.profile.auth.json",
            "profile: a populated customisation directory or an auth.json that is not a file is refused");
        foreach (string foreign in new[] { ".claude", ".claude.json", ".cursor", ".agents", ".mcp.json", "AGENTS.md", "CLAUDE.md", "GROK.md" })
            check(P(Home(root, "foreign" + foreign, h => File.WriteAllText(Path.Combine(h, foreign), "x"))) == "grok.profile." + foreign,
                "profile: " + foreign + " in the seat profile (read by Grok's compatibility scanners) is refused");
        string busy = Home(root, "busy");
        File.WriteAllText(Path.Combine(Turn(busy), "left.txt"), "x");
        check(P(busy) == "grok.workspace.not-empty", "workspace: a turn directory that is not empty is refused");
        foreach (string marker in new[] { ".git", ".grok", "AGENTS.md" })
        {
            string home = Home(root, "ancestor" + marker);
            Directory.CreateDirectory(Path.Combine(home, "turns", marker == "AGENTS.md" ? "x" : marker));
            if (marker == "AGENTS.md") { Directory.Delete(Path.Combine(home, "turns", "x")); File.WriteAllText(Path.Combine(home, "turns", marker), "x"); }
            check(P(home) == "grok.workspace." + marker, "workspace: " + marker + " above the turn directory is refused");
        }
        check(GrokProfile.Check("relative/home", "relative/turn") == "grok.profile.path", "profile: a relative profile path is refused");
        if (!OperatingSystem.IsWindows())
        {
            string target = Directory.CreateDirectory(Path.Combine(root, "elsewhere")).FullName;
            string linked = Home(root, "linked-grok", h => { Directory.Delete(Path.Combine(h, ".grok"), true); Directory.CreateSymbolicLink(Path.Combine(h, ".grok"), target); });
            check(P(linked) == "grok.profile..grok", "profile: a linked .grok is refused");
        }
    }

    // ---- The per-launch seam for C27 ----
    static void Launch(string root, Action<bool, string> check)
    {
        string home = Home(root, "launch");
        string exe = Path.Combine(home, ".grok", "bin", "grok.exe");
        File.WriteAllBytes(exe, Build);
        var plan = GrokLaunch.Prepare(exe, home, Turn(home), Pin, out var why);
        check(plan is not null && why is null && plan.Arguments.SequenceEqual(["--no-auto-update", "agent", "stdio"]) && plan.WorkingDirectory == Turn(home),
            "launch: a pinned build, a clean profile and an empty turn directory give the fixed ACP vector");
        string other = Path.Combine(root, "other-profile");
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["PATH"] = "p", ["XAI_API_KEY"] = "xai-FIXTURE", ["GROK_HOME"] = other,
            ["GROK_XAI_API_BASE_URL"] = "u", ["HTTPS_PROXY"] = "http://127.0.0.1:9", ["USERPROFILE"] = other, ["HOME"] = other, ["APPDATA"] = other };
        plan!.ApplyEnvironment(environment);
        check(!environment.ContainsKey("XAI_API_KEY") && !environment.ContainsKey("GROK_HOME") && !environment.ContainsKey("GROK_XAI_API_BASE_URL") &&
              !environment.ContainsKey("HTTPS_PROXY") && environment["USERPROFILE"] == home && environment["HOME"] == home &&
              environment["APPDATA"]!.StartsWith(home, StringComparison.Ordinal) && environment["GROK_DISABLE_AUTOUPDATER"] == "1",
            "launch: no API key, home override, endpoint or proxy reaches the CLI; it runs under the checked profile with the updater off");
        check(plan.Confirm() is null, "launch: the held build still matches just before process creation");
        File.WriteAllText(Path.Combine(home, ".grok", "config.toml"), "[model.x]\napi_key = \"k\"\n");
        check(plan.Confirm() == "grok.profile.config.toml", "launch: a profile changed after Prepare (an API key added) is caught by Confirm");
        File.Delete(Path.Combine(home, ".grok", "config.toml"));
        File.WriteAllText(Path.Combine(Turn(home), "dropped"), "x");
        check(plan.Confirm() == "grok.workspace.not-empty", "launch: a turn directory dirtied after Prepare is caught by Confirm");
        File.Delete(Path.Combine(Turn(home), "dropped"));
        string replacement = Path.Combine(home, ".grok", "bin", "new.tmp");
        File.WriteAllBytes(replacement, Encoding.ASCII.GetBytes("synthetic grok build 1.2.4"));
        bool replaced;
        try { File.Move(replacement, exe, overwrite: true); replaced = true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { replaced = false; File.Delete(replacement); }
        if (OperatingSystem.IsWindows())
            check(!replaced && plan.Confirm() is null, "launch: on Windows the held executable cannot be replaced by `grok update` before launch");
        else
            check(replaced && plan.Confirm() == "grok.client-unrecognised", "launch: where the OS does not enforce the held handle, a replacement is caught by Confirm");
        plan.Dispose();
        File.WriteAllBytes(exe, Build);
        bool refusedApply;
        try { plan.ApplyEnvironment(new Dictionary<string, string?>()); refusedApply = false; } catch (ObjectDisposedException) { refusedApply = true; }
        check(plan.Confirm() == "grok.plan-disposed" && refusedApply, "launch: a disposed plan never confirms and cannot shape a child environment");
        check(GrokLaunch.Prepare(exe, Home(root, "launch-dirty", h => File.WriteAllText(Path.Combine(h, ".grok", "mcp_credentials.json"), "x")), Turn(Path.Combine(root, "seat-launch-dirty")), Pin, out why) is null &&
              why == "grok.profile.mcp_credentials.json", "launch: an unclean profile is refused and nothing is planned");
        File.WriteAllBytes(exe, Encoding.ASCII.GetBytes("synthetic grok build 1.2.4"));
        check(GrokLaunch.Prepare(exe, Path.Combine(root, "no-such-home"), Turn(home), Pin, out why) is null && why == "grok.client-unrecognised",
            "launch: an updated client is refused before the profile is even read");
    }

    // ---- Operator pin candidate ----
    static void Candidate(string root, Action<bool, string> check)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "candidate")).FullName;
        string exe = Path.Combine(dir, "grok.exe");
        File.WriteAllBytes(exe, Build);
        string sha = Convert.ToHexStringLower(SHA256.HashData(Build));
        var now = DateTimeOffset.Parse("2026-12-08T12:00:00Z");
        bool seenOpen = false;
        GrokPinCandidate Inspect(string path, string version = "grok 1.2.3 (stable)\n", string model = Model, string? published = null, GrokAuthenticodeResult? signature = null) =>
            GrokPinCandidate.Inspect(path, version, model, published is null ? null : Encoding.UTF8.GetBytes(published), now,
                (held, _) => { seenOpen = held.CanRead && held.Position == held.Length; return signature ?? XCorp; });
        var good = Inspect(exe, published: sha + "  agent-host-1.2.3-windows-x64.exe\n");
        check(good.ReadyForReview && good.Version == "1.2.3" && good.Model == Model && good.Sha256 == sha && good.PublishedSha256 == "matched" && seenOpen &&
              good.PinSource() == $"public static readonly GrokClientPin? Pinned = new(\"1.2.3\", \"{sha}\", \"{Model}\");",
            "candidate: an X Corp.-signed build matching xAI's published SHA-256 is ready for review, with the exact pin line");
        check(Inspect(exe).ReadyForReview && Inspect(exe).PublishedSha256 == "not-supplied", "candidate: the published SHA-256 is optional (it may cover the compressed download)");
        using (var json = JsonDocument.Parse(good.ToJson()))
            check(json.RootElement.GetProperty("kind").GetString() == "grok-pin-candidate" && json.RootElement.GetProperty("signature").GetProperty("publisher").GetString() == "X Corp.",
                "candidate: the review document records path, hash, version, model and signer");
        void Refused(GrokPinCandidate c, string code, string name) =>
            check(!c.ReadyForReview && c.Refusals.Contains(code) && c.PinSource() is null, "candidate: " + name + " is refused (" + code + ")");
        Refused(Inspect("grok.exe"), "candidate.path-not-absolute", "a relative path");
        Refused(Inspect(Path.Combine(dir, "missing.exe")), "candidate.unreadable", "a missing file");
        string empty = Path.Combine(dir, "empty.exe");
        File.WriteAllBytes(empty, []);
        Refused(Inspect(empty), "candidate.empty", "an empty file");
        foreach (var (output, name) in new[] { ("grok dev", "no version"), ("grok 1.2.3 (from 1.2.2)", "two versions"), ("1.2", "a two-part version"), (new string('1', 300), "over-long output") })
            Refused(Inspect(exe, version: output), "candidate.version-unreadable", name);
        foreach (var (model, name) in new[] { ("", "an empty model"), ("Grok 4", "a display label"), ("grok/../x", "a path-like model") })
            Refused(Inspect(exe, model: model), "candidate.model-unreadable", name);
        Refused(Inspect(exe, published: new string('0', 64)), "candidate.published-hash-mismatch", "a build whose SHA-256 differs from the published one");
        foreach (var (published, name) in new[] { ("", "an empty .sha256"), ("zz", "a malformed .sha256"), (sha[..63], "a truncated digest"), (new string('g', 64), "a non-hex digest"), (new string(' ', 2000), "an over-long .sha256") })
            Refused(Inspect(exe, published: published), "candidate.published-invalid", name);
        Refused(Inspect(exe, signature: new("unsigned", null, null)), "candidate.signature-unsigned", "an unsigned build");
        Refused(Inspect(exe, signature: new("invalid", null, null)), "candidate.signature-invalid", "a build whose signature does not verify");
        Refused(Inspect(exe, signature: GrokAuthenticodeResult.NotAvailable), "candidate.signature-not-available", "a candidate inspected where no signature can be checked");
        Refused(Inspect(exe, signature: new("valid", "X Corp. Holdings", "C")), "candidate.publisher-unexpected", "a signer other than X Corp.");
        Refused(Inspect(exe, signature: XCorp with { Timestamped = false }), "candidate.signature-not-timestamped", "an untimestamped signature (the installer requires a timestamp)");
        Refused(Inspect(exe, signature: XCorp with { Subject = "C=US, CN=X Corp., L=Austin, O=X Corp., ST=Texas" }), "candidate.signer-unexpected",
            "a signer named X Corp. whose full distinguished name differs from the installer's accepted signer");
        Refused(Inspect(exe, signature: XCorp with { Subject = null }), "candidate.signer-unexpected", "a signer whose distinguished name could not be read");
    }

    static void RealSignature(string root, Action<bool, string> check)
    {
        string unsigned = Path.Combine(root, "unsigned.exe");
        File.WriteAllBytes(unsigned, Build);
        GrokAuthenticodeResult Verify(string path)
        {
            using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return GrokAuthenticode.Verify(held, path);
        }
        check(GrokAuthenticode.RdnSet(new System.Security.Cryptography.X509Certificates.X500DistinguishedName("CN=X Corp., O=X Corp., L=Bastrop, S=Texas, C=US")) ==
                  "C=US, CN=X Corp., L=Bastrop, O=X Corp., ST=Texas",
            "signature: a signer's distinguished name is compared as a set of parts, as xAI's installer compares it");
        var smuggled = new System.Security.Cryptography.X509Certificates.X500DistinguishedNameBuilder();
        smuggled.AddCountryOrRegion("US"); smuggled.AddCommonName("X Corp."); smuggled.AddLocalityName("Bastrop"); smuggled.AddOrganizationName("X Corp., ST=Texas");
        check(GrokAuthenticode.RdnSet(smuggled.Build()) is { } flattened && flattened != GrokPinCandidate.ExpectedSigner && flattened.Contains("O=X Corp.\\, ST\\=Texas", StringComparison.Ordinal),
            "signature: a value holding a separator (O=\"X Corp., ST=Texas\", no state) never reads as the accepted signer's separate parts");
        if (!OperatingSystem.IsWindows())
        {
            check(Verify(unsigned) == GrokAuthenticodeResult.NotAvailable, "signature: outside Windows nothing is claimed, so no candidate is ready for review");
            return;
        }
        // Microsoft-signed files with embedded Authenticode on the runner: the runtime's CoreLib, the dotnet host and PowerShell 7.
        // At least one must verify offline as valid with a Microsoft signer (the .NET files are signed by ".NET"); each raw result is printed.
        string runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var candidates = new[] { typeof(object).Assembly.Location, Path.GetFullPath(Path.Combine(runtime, "..", "..", "..", "dotnet.exe")),
            Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles") ?? "C:\\Program Files", "PowerShell", "7", "pwsh.exe") }.Where(File.Exists).ToArray();
        string? signedPath = null;
        GrokAuthenticodeResult? signed = null;
        foreach (string path in candidates)
        {
            int raw;
            using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) raw = GrokAuthenticode.WinVerify(held, path);
            var result = Verify(path);
            Console.WriteLine($"NOTE signature probe {Path.GetFileName(path)}: WinVerifyTrust 0x{raw:X8}, {result.Status}, {result.Publisher}");
            if (signedPath is null && result is { Status: "valid", Publisher: { } who } && who.Contains("Microsoft", StringComparison.Ordinal)) { signedPath = path; signed = result; }
        }
        check(signed is { Status: "valid" } && signed.Publisher is { } publisher && publisher.Contains("Microsoft", StringComparison.Ordinal) && signed.Thumbprint is { Length: 40 },
            "signature: a Microsoft-signed file on the runner verifies offline on Windows, with its signer");
#pragma warning disable SYSLIB0057 // Test-only cross-check against the certificate embedded in the file.
        using (var embedded = new System.Security.Cryptography.X509Certificates.X509Certificate2(
            System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(signedPath ?? candidates[0])))
#pragma warning restore SYSLIB0057
            check(signed is { Timestamped: true, Subject: { } subject } && subject.Contains("CN=Microsoft Corporation", StringComparison.Ordinal) &&
                  signed.Thumbprint == embedded.Thumbprint && subject == GrokAuthenticode.RdnSet(embedded.SubjectName),
                "signature: the signer, its thumbprint, subject and timestamp come from the same verification of the held file");
        signedPath ??= candidates[0];
        check(Verify(unsigned).Status == "unsigned", "signature: an unsigned file is reported unsigned");
        string tampered = Path.Combine(root, "tampered.dll");
        byte[] bytes = File.ReadAllBytes(signedPath);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(tampered, bytes);
        check(Verify(tampered).Status == "invalid", "signature: a signed file changed after signing is reported invalid");
        check(GrokPinCandidate.Inspect(signedPath, "1.2.3", Model, null, DateTimeOffset.UtcNow).Refusals.Contains("candidate.publisher-unexpected"),
            "signature: a validly signed build from another publisher is not an xAI candidate");
    }

    static string Draft(string? extra = null) =>
        "{\"schemaVersion\":2,\"recordedUtc\":\"2026-12-08T12:00:00+00:00\",\"permissionDecision\":\"https://github.com/saljoki/poe-win/issues/114#issuecomment-7508029456\"," +
        "\"plan\":\"supergrok\",\"loginMethod\":\"grok-login\",\"extraUsageCredits\":false,\"autoTopUp\":false,\"prepaidCreditBalanceCents\":0," +
        "\"additionalUsageLimitCents\":null,\"apiKeyConfigured\":false,\"clientVersion\":\"1.2.3\",\"clientSha256\":\"" + Convert.ToHexStringLower(SHA256.HashData(Build)) + "\"," +
        "\"policyReview\":\"https://github.com/saljoki/poe-win/pull/136#pullrequestreview-6222226234\"," +
        "\"runtimeReview\":\"https://github.com/saljoki/poe-win/pull/126#pullrequestreview-7000000002\",\"pilot\":null" + (extra ?? "") + "}";

    static void EnrollmentTooling(string root, Action<bool, string> check)
    {
        var none = new Dictionary<string, string?>();
        GrokEnrollmentFinding Find(GrokEnrollmentReport r, string item) => r.Findings.Single(f => f.Item == item);
        var clean = GrokEnrollmentCheck.Inspect(Home(root, "enrol"), none, Pin);
        check(clean.NoFailures && clean.Findings.Where(f => f.State == "attest").Select(f => f.Item).Order()
                .SequenceEqual(["billing.additional-usage", "billing.login-method", "billing.plan", "managed-config"]),
            "enrollment check: a clean signed-in seat passes; plan, sign-in method, additional usage and managed configuration remain for the operator to attest");
        check(Find(GrokEnrollmentCheck.Inspect(Home(root, "enrol-unpinned"), none), "client.pin") is { State: "fail", Code: "grok.client-not-verified" },
            "enrollment check: with no reviewed pin the check fails (the public call uses the compiled-in pin)");
        check(Find(GrokEnrollmentCheck.Inspect(Home(root, "enrol-nosession", h => File.Delete(Path.Combine(h, ".grok", "auth.json"))), none, Pin), "sign-in").State == "fail",
            "enrollment check: a seat that has not run `grok login` fails");
        check(Find(GrokEnrollmentCheck.Inspect(Home(root, "enrol-key", h => File.WriteAllText(Path.Combine(h, ".grok", "config.toml"), "[model.x]\napi_key = \"xai-K\"\n")), none, Pin),
                "profile.settings") is { State: "fail", Code: "grok.profile.config.toml" },
            "enrollment check: an API key in config.toml fails the profile check");
        var keyed = GrokEnrollmentCheck.Inspect(Home(root, "enrol-env"), new Dictionary<string, string?> { ["xai_api_key"] = "xai-FIXTURE-SECRET", ["GROK_HOME"] = "x",
            ["GROK_SOMETHING_NEW"] = "1", ["HTTP_PROXY"] = "p", ["PATH"] = "p" }, Pin);
        check(Find(keyed, "environment") is { State: "fail" } env && env.Detail == "remove: GROK_HOME, GROK_SOMETHING_NEW, HTTP_PROXY, xai_api_key" &&
              !keyed.ToJson().Contains("FIXTURE-SECRET", StringComparison.Ordinal),
            "enrollment check: API key, home override, unknown Grok and proxy variables fail by name, in any case, and no value is reported");

        var now = DateTimeOffset.Parse("2026-12-08T12:00:00Z");
        string? draft = GrokEnrollmentCheck.DraftRecord(clean, "supergrok", "grok-login", false, false, 0, null, now, Pin, Approvals);
        var drafted = GrokEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(draft!));
        check(drafted is { Plan: "supergrok", LoginMethod: "grok-login", ExtraUsageCredits: false, AutoTopUp: false, PrepaidCreditBalanceCents: 0,
                  AdditionalUsageLimitCents: null, ApiKeyConfigured: false, ClientVersion: "1.2.3", Pilot: null } && drafted.PermissionDecision == GrokApprovals.Current.OwnerDecision,
            "draft record: a clean check and subscription-only attestations give a version 2 record that parses strictly");
        check(!drafted.EvaluatePilot(Pin, Approvals, now.AddHours(1)).Items.NoPaidRouteVerified &&
              drafted.EvaluatePilot(Pin, Approvals with { EnrollmentRecordSha256 = drafted.Sha256 }, now.AddHours(1)).Eligible,
            "draft record: the billing attestation proves nothing until a reviewer binds its digest; then the pilot is eligible");
        foreach (var (plan, login, extra, topUp, balance, limit, report, name) in new (string, string, bool, bool, long, long?, GrokEnrollmentReport, string)[] {
            ("supergrok-lite", "grok-login", false, false, 0, null, clean, "another plan"), ("supergrok", "api-key", false, false, 0, null, clean, "an API key login"),
            ("supergrok", "grok-login", true, false, 0, null, clean, "Extra Usage Credits on"), ("supergrok", "grok-login", false, true, 0, null, clean, "Auto Top-up on"),
            ("supergrok", "grok-login", false, false, 1, null, clean, "a prepaid balance of one cent"), ("supergrok", "grok-login", false, false, 0, 500, clean, "a positive monthly limit"),
            ("supergrok", "grok-login", false, false, 0, null, keyed, "a check with failures") })
            check(GrokEnrollmentCheck.DraftRecord(report, plan, login, extra, topUp, balance, limit, now, Pin, Approvals) is null, "draft record: refused for " + name);
        check(new[] { Approvals with { RuntimeReview = null }, Approvals with { PolicyReview = null } }.All(unbound =>
                GrokEnrollmentCheck.DraftRecord(clean, "supergrok", "grok-login", false, false, 0, null, now, Pin, unbound) is null),
            "draft record: refused while either review is unbound, because containment could never match it");
        check(GrokEnrollmentCheck.DraftRecord(clean, "supergrok", "grok-login", false, false, 0, 0, now, Pin, Approvals) is not null &&
              GrokEnrollmentCheck.DraftRecord(clean, "supergrok", "grok-login", false, false, 0, null, now) is null,
            "draft record: a zero monthly limit is accepted; the public call uses the compiled-in pin, so with none reviewed no record is drafted");
    }

    static void ReviewedAttestation(Action<bool, string> check)
    {
        var now = DateTimeOffset.Parse("2026-12-09T00:00:00Z");
        var record = GrokEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(Draft()));
        var bound = Approvals with { EnrollmentRecordSha256 = record.Sha256 };
        check(record.Sha256 == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Draft()))) && record.EvaluatePilot(Pin, bound, now).Eligible,
            "attestation: the digest is the SHA-256 of the exact bytes parsed, and the reviewed record is eligible for the pilot");
        check(!record.EvaluatePilot(Pin, Approvals, now).Items.NoPaidRouteVerified &&
              !record.EvaluatePilot(Pin, Approvals with { EnrollmentRecordSha256 = record.Sha256!.ToUpperInvariant() }, now).Items.NoPaidRouteVerified,
            "attestation: no digest or a differently written digest is not a review");
        check(!(record with { AutoTopUp = true }).EvaluatePilot(Pin, bound, now).Items.NoPaidRouteVerified &&
              !(record with { PrepaidCreditBalanceCents = 100 }).EvaluatePilot(Pin, bound, now).Items.NoPaidRouteVerified &&
              !(record with { Plan = "x-premium-plus" }).EvaluatePilot(Pin, bound, now).Items.NoPaidRouteVerified &&
              !(record with { AdditionalUsageLimitCents = 0 }).EvaluatePilot(Pin, bound, now).Items.NoPaidRouteVerified &&
              (record with { }).EvaluatePilot(Pin, bound, now).Eligible,
            "attestation: a reviewed record changed in code after parsing is no longer reviewed; an unchanged copy still is");
        foreach (var (json, name) in new[] { (Draft().Replace("\"prepaidCreditBalanceCents\":0", "\"prepaidCreditBalanceCents\":1"), "a prepaid balance"),
            (Draft().Replace("\"additionalUsageLimitCents\":null", "\"additionalUsageLimitCents\":2000"), "a positive monthly limit"),
            (Draft().Replace("\"additionalUsageLimitCents\":null", "\"additionalUsageLimitCents\":-1"), "a negative monthly limit"),
            (Draft().Replace("\"prepaidCreditBalanceCents\":0", "\"prepaidCreditBalanceCents\":-5"), "a negative balance") })
        {
            var other = GrokEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(json));
            check(!other.EvaluatePilot(Pin, Approvals with { EnrollmentRecordSha256 = other.Sha256 }, now).Items.NoPaidRouteVerified,
                "attestation: even reviewed, " + name + " is a paid route");
        }
        var zeroLimit = GrokEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(Draft().Replace("\"additionalUsageLimitCents\":null", "\"additionalUsageLimitCents\":0")));
        check(zeroLimit.EvaluatePilot(Pin, Approvals with { EnrollmentRecordSha256 = zeroLimit.Sha256 }, now).Eligible, "attestation: a zero monthly limit is accepted");
        var built = new GrokEnrollmentRecord(2, record.RecordedUtc, record.PermissionDecision, record.Plan, record.LoginMethod, false, false, 0, null, false,
            record.ClientVersion, record.ClientSha256, record.PolicyReview, record.RuntimeReview, null);
        check(built.Sha256 is null && !built.EvaluatePilot(Pin, bound, now).Eligible, "attestation: a record built in code is never reviewed");
        check(GrokApprovals.Current.EnrollmentRecordSha256 is null && !record.EvaluatePilot(Pin, GrokApprovals.Current with { RuntimeReview = Approvals.RuntimeReview }, now).Eligible,
            "attestation: no operator record has been reviewed yet, so the current references rule out no paid route");
    }

    // ---- The operator commands, as PoeWin.exe and this project's own command line run them ----
    static void Commands(string root, Action<bool, string> check)
    {
        const string Canary = "CANARY-5d1c";
        string home = Home(root, "commands", h => File.WriteAllText(Path.Combine(h, ".grok", "auth.json"), "{\"token\":\"" + Canary + "-session\"}"));
        string dir = Directory.CreateDirectory(Path.Combine(root, "commands")).FullName;
        string Put(string name, string text, Encoding? encoding = null)
        {
            string path = Path.Combine(dir, name);
            File.WriteAllText(path, text, encoding ?? new UTF8Encoding(false));
            return path;
        }
        string exe = Put("grok.exe", Encoding.ASCII.GetString(Build)), missing = Path.Combine(dir, "missing");
        string version = Put("version.txt", "grok 1.2.3 (stable)\n"), utf16 = Put("version-ps51.txt", "grok 1.2.3 (stable)\r\n", Encoding.Unicode);
        string digest = Put("grok.sha256", Pin.Sha256 + "  grok.exe\n"), record = Put("record.json", Draft()), malformed = Put("malformed.json", "{\"" + Canary + "\":" + Canary),
            wide = Put("record-ps51.json", Draft(), Encoding.Unicode);
        string large = Path.Combine(dir, "large");
        using (var file = File.Create(large)) file.SetLength(64 << 20);

        string[] Tree() => [.. Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(f => $"{f} {File.GetAttributes(f)} {File.GetLastWriteTimeUtc(f).Ticks} {(File.Exists(f) ? new FileInfo(f).Length : 0)}")];
        string said = "";
        bool untouched = true, bounded = true;
        var variables = new Hashtable { ["PATH"] = Canary + "-path", ["ACME_TOKEN"] = Canary + "-other" };
        string profile = home;
        var approvals = Approvals;
        TextWriter? broken = null;
        var signature = XCorp;
        (int Exit, string Out, string Error) Run(params string[] args)
        {
            var (output, error) = (new StringWriter(), new StringWriter());
            var before = Tree();
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            int exit = GrokOperatorCommands.Run(args, broken ?? output, error, Pin, approvals, (_, _) => signature, variables, profile);
            bounded &= GC.GetAllocatedBytesForCurrentThread() - allocated < 8 << 20;
            untouched &= Tree().SequenceEqual(before);
            said += output + "\n" + error + "\n";
            return (exit, output.ToString(), error.ToString());
        }
        // One short line that names the argument, never its path or content.
        bool Failed((int Exit, string Out, string Error) r, string message) => r is { Exit: 1, Out: "" } && r.Error == message + Environment.NewLine;
        const string Unreadable = ": it is missing, in use, a link, not a regular file or closed to this account.";

        // The one line that names a folder. It is not in the JSON or the record, which go into a pull request.
        string examining = $"Examining {home}. This must be the seat account's profile." + Environment.NewLine;

        // None of the files named here exists, so reading one would answer "Cannot read" instead.
        string[] answers = ["draft-record", home, "supergrok", "grok-login", "false", "false", "0", "unset"];
        string[] Answer(int index, string value) => [.. answers[..index], value, .. answers[(index + 1)..]];
        foreach (string[] args in new string[][] { [], ["help"], ["PIN-CANDIDATE", missing, missing, Model], ["pin-candidate"], ["pin-candidate", missing, missing],
            ["pin-candidate", missing, missing, Model, missing, missing], ["enrollment-check"], ["enrollment-check", missing, missing], ["record-sha256"], ["record-sha256", missing, missing],
            answers[..^1], [.. answers, "0"], Answer(4, "off"), Answer(5, "0"), Answer(6, "0.00"), Answer(6, "-1"), Answer(6, "unset"), Answer(7, "none"), Answer(7, "99999999999999999999") })
            check(Run(args) is { Exit: 2, Out: "" } r && r.Error == GrokOperatorCommands.Usage + Environment.NewLine, "commands: wrong arguments give the usage and exit 2 (" + args.FirstOrDefault() + ", " + args.Length + ")");

        foreach (string[] args in new string[][] { ["pin-candidate", exe, version, Model], ["pin-candidate", exe, utf16, Model, digest] })
        {
            var ready = Run(args);
            using var json = JsonDocument.Parse(ready.Out);
            check(ready is { Exit: 0, Error: "" } && json.RootElement.GetProperty("readyForReview").GetBoolean() && json.RootElement.GetProperty("sha256").GetString() == Pin.Sha256 &&
                  json.RootElement.GetProperty("publishedSha256").GetString() == (args.Length == 4 ? "not-supplied" : "matched"),
                "commands: pin-candidate exits 0 for a candidate ready for review" + (args.Length == 4 ? "" : ", with a UTF-16 version file and the published digest"));
        }
        bool Refused(string code, params string[] args) => Run(args) is { Exit: 1, Error: "" } r && r.Out.Contains("\"" + code + "\"", StringComparison.Ordinal) && r.Out.Contains("\"pinSource\": null", StringComparison.Ordinal);
        check(Refused("candidate.unreadable", "pin-candidate", missing, version, Model) && Refused("candidate.unreadable", "pin-candidate", dir, version, Model) &&
              Refused("candidate.version-unreadable", "pin-candidate", exe, large, Model) && Refused("candidate.published-invalid", "pin-candidate", exe, version, Model, large),
            "commands: pin-candidate exits 1 with the library's code for a missing executable, a folder, and an over-long version or digest file");
        // A digest that was read but never compared, and a folder that is missing rather than a link.
        string nowhere = Path.Combine(missing, "bin", "grok.exe");
        check(new[] { missing, nowhere }.All(path => Refused("candidate.unreadable", "pin-candidate", path, version, Model, digest) && Refused("not-checked", "pin-candidate", path, version, Model, digest) &&
                Refused("not-supplied", "pin-candidate", path, version, Model)) && !Run("pin-candidate", nowhere, version, Model).Out.Contains("candidate.path-linked", StringComparison.Ordinal) &&
              Refused("not-checked", "pin-candidate", "grok.exe", version, Model, digest),
            "commands: pin-candidate says that a supplied digest was not checked, and does not call a missing folder a link");
        if (OperatingSystem.IsWindows())
            check(Refused("candidate.path-not-absolute", "pin-candidate", @"\\localhost\none\grok.exe", version, Model), "commands: pin-candidate refuses a network path without looking for it");
        signature = GrokAuthenticodeResult.NotAvailable;
        check(Refused("candidate.signature-not-available", "pin-candidate", exe, version, Model), "commands: pin-candidate exits 1 where no signature can be checked");
        check(Failed(Run("pin-candidate", exe, missing, Model), "Cannot read the version output" + Unreadable) && Failed(Run("pin-candidate", exe, dir, Model), "Cannot read the version output" + Unreadable) &&
              Failed(Run("pin-candidate", exe, version, Model, missing), "Cannot read the published .sha256" + Unreadable),
            "commands: a missing version or digest file, or a folder in its place, is one short line and exit 1");

        // Held as a client writing its session would hold it, so opening it at all would fail.
        using (new FileStream(Path.Combine(home, ".grok", "auth.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var clean = Run("enrollment-check", home + Path.DirectorySeparatorChar);
            check(clean.Exit == 0 && clean.Error == examining && clean.Out.Contains("the installed file is not examined here", StringComparison.Ordinal) && !clean.Out.Contains(home, StringComparison.Ordinal) && clean.Out.Contains("\"noFailures\": true", StringComparison.Ordinal) && clean.Out.Contains("grok.session-present", StringComparison.Ordinal),
                "commands: enrollment-check exits 0 for a clean seat without opening its session file, says that it did not examine the client, and names the profile outside the JSON only");
        }
        variables["XAI_API_KEY"] = Canary + "-key";
        check(Run("enrollment-check", home) is { Exit: 1 } keyed && keyed.Error == examining && keyed.Out.Contains("remove: XAI_API_KEY", StringComparison.Ordinal), "commands: enrollment-check exits 1 and names a forbidden variable");
        check(Run(answers) is { Exit: 1, Out: "" } unclean && unclean.Error.Contains("remove: XAI_API_KEY", StringComparison.Ordinal) && unclean.Error.Contains("No record: the enrollment check failed.", StringComparison.Ordinal),
            "commands: draft-record on a failed check exits 1, with the findings on the error stream and nothing to save as a record");
        variables.Remove("XAI_API_KEY");
        profile = Path.Combine(root, Canary + "-other-account");
        check(new[] { Run("enrollment-check", home), Run(answers) }.All(r => Failed(r, "Run this as the seat account, with that account's own profile directory.")),
            "commands: another account's run is refused, because it would examine that account's variables");
        profile = home;
        // `runas /env` gives the seat's process its caller's variables, in whatever case their names were set.
        variables["UserProfile"] = Path.Combine(root, Canary + "-caller");
        check(new[] { Run("enrollment-check", home), Run(answers) }.All(r => Failed(r, "These are another account's variables. Open the seat account's window without its caller's environment.")),
            "commands: the seat account's run is refused when its variables belong to another account");
        variables["UserProfile"] = home + Path.DirectorySeparatorChar;
        check(Run("enrollment-check", home).Exit == 0, "commands: a USERPROFILE that names the seat's own profile passes");
        variables.Remove("UserProfile");

        var drafted = Run(answers);
        File.WriteAllText(Path.Combine(dir, "saved.json"), drafted.Out);
        var hashed = Run("record-sha256", Path.Combine(dir, "saved.json"));
        check(drafted.Exit == 0 && drafted.Error == examining && GrokEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(drafted.Out)) is { Plan: "supergrok", AdditionalUsageLimitCents: null } &&
              hashed is { Exit: 0, Error: "" } && hashed.Out == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(drafted.Out))) + Environment.NewLine,
            "commands: draft-record's output, saved as it is, is a record that record-sha256 accepts and hashes");
        const string Pilot = "\"pilot\":{\"runUtc\":\"2026-12-09T12:00:00Z\",\"reportedModel\":\"" + Model + "\",\"weeklyPoolBefore\":90,\"weeklyPoolAfter\":80}";
        check(Run("record-sha256", Put("piloted.json", drafted.Out.Replace("\"pilot\":null", Pilot))).Exit == 0 &&
              Failed(Run("record-sha256", Put("twice.json", drafted.Out.Replace("\"pilot\":null", "\"pilot\":null," + Pilot))), "Invalid enrollment record."),
            "commands: the pilot evidence takes the place of the drafted null; added beside it, the record is refused");
        check(Run(Answer(7, "0")).Exit == 0 && new[] { Answer(2, "supergrok-lite"), Answer(3, "api-key"), Answer(4, "true"), Answer(5, "true"), Answer(6, "1"), Answer(7, "500") }
                .All(args => Run(args) is { Exit: 1, Out: "" } r && r.Error == examining + "No record: an answer is not the subscription-only value the runbook gives." + Environment.NewLine),
            "commands: draft-record exits 1 and prints no record for an answer that allows another route");
        foreach (var unbound in new[] { Approvals with { RuntimeReview = null }, Approvals with { PolicyReview = null } })
        {
            approvals = unbound;
            check(Run(answers) is { Exit: 1, Out: "" } early && early.Error == examining + "No record: this build does not bind both approved reviews. Install a build of the main that does." + Environment.NewLine,
                "commands: draft-record exits 1 while the " + (unbound.RuntimeReview is null ? "runtime" : "policy") + " review is not bound, because that record could never be accepted");
        }
        approvals = Approvals;
        broken = new FullDisk();
        check(new[] { Run("enrollment-check", home), Run(answers) }.All(r => r.Exit == 1 && r.Error == examining + "Cannot write the output." + Environment.NewLine) &&
              Failed(Run("record-sha256", record), "Cannot write the output."), "commands: output that cannot be written is not blamed on an input");
        broken = null;

        check(Run("record-sha256", record).Exit == 0 && new[] { malformed, wide, large }.All(file => Failed(Run("record-sha256", file), "Invalid enrollment record.")) &&
              Failed(Run("record-sha256", missing), "Cannot read the enrollment record" + Unreadable) && Failed(Run("record-sha256", dir), "Cannot read the enrollment record" + Unreadable),
            "commands: record-sha256 exits 1 with one short line for a malformed, UTF-16, very large or missing record, or a folder");
        using (new FileStream(record, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (new FileStream(version, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            check(Failed(Run("record-sha256", record), "Cannot read the enrollment record" + Unreadable) && Failed(Run("pin-candidate", exe, version, Model), "Cannot read the version output" + Unreadable),
                "commands: a file in use is one short line and exit 1");

        check(untouched && bounded, "commands: no command changed a file or folder, or read a very large file whole");
        check(!said.Contains(Canary, StringComparison.Ordinal) && !said.Contains("   at ", StringComparison.Ordinal),
            "commands: no variable's value, session content, malformed record, other account or stack trace is printed");
        check(typeof(GrokOperatorCommands).Assembly.GetReferencedAssemblies().All(a => a.Name != "System.Diagnostics.Process"), "commands: this package cannot start a process");
    }

    // Standard output on a full disk.
    sealed class FullDisk : StringWriter { public override void WriteLine(string? value) => throw new IOException("CANARY-disk"); }

    // ---- Review round 2: executable path, the installer's real output, profile and turn-directory links, caps, factories ----
    static void Round2(string root, Action<bool, string> check)
    {
        string r2 = Directory.CreateDirectory(Path.Combine(root, "round2")).FullName;
        string real = Directory.CreateDirectory(Path.Combine(r2, "real")).FullName;
        string exe = Path.Combine(real, "grok.exe");
        File.WriteAllBytes(exe, Build);
        string seat = Home(r2, "seat");
        check(GrokClientPin.CheckExecutable(exe, Pin) is null && GrokClientPin.CheckExecutable(exe) == "grok.client-not-verified",
            "path: the canonical path passes against the pin; the public check uses the compiled-in pin (none)");
        string cwd = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = real;
            check(GrokClientPin.CheckExecutable("grok.exe", Pin) == "grok.client-path" &&
                  GrokLaunch.Prepare("grok.exe", seat, Turn(seat), Pin, out var why) is null && why == "grok.client-path",
                "path: a relative executable path is refused even when it names the pinned build in the current directory");
        }
        finally { Environment.CurrentDirectory = cwd; }
        check(GrokClientPin.CheckExecutable(Path.Combine(r2, "real", "..", "real", "grok.exe"), Pin) == "grok.client-path" &&
              GrokClientPin.CheckExecutable(real + Path.DirectorySeparatorChar, Pin) == "grok.client-path",
            "path: a non-canonical path, or one ending in a separator, is refused");
        using (var plan = GrokLaunch.Prepare(exe, seat, Turn(seat), Pin, out _)) check(plan?.Executable == exe, "path: the plan launches exactly the checked canonical path");
        var loose = GrokPinCandidate.Inspect(Path.Combine(r2, "real", "..", "real", "grok.exe"), "1.2.3", Model, null, DateTimeOffset.UtcNow, (_, _) => XCorp);
        check(loose.Refusals.Contains("candidate.path-not-absolute"), "candidate: a non-canonical path is refused");
        if (!OperatingSystem.IsWindows())
        {
            string inst = Path.Combine(r2, "inst");
            Directory.CreateSymbolicLink(inst, real);
            string viaLink = Path.Combine(inst, "grok.exe");
            check(GrokClientPin.CheckExecutable(viaLink, Pin) == "grok.client-path" &&
                  GrokLaunch.Prepare(viaLink, seat, Turn(seat), Pin, out var linkedWhy) is null && linkedWhy == "grok.client-path" &&
                  GrokPinCandidate.Inspect(viaLink, "1.2.3", Model, null, DateTimeOffset.UtcNow, (_, _) => XCorp).Refusals.Contains("candidate.path-linked"),
                "path: an executable reached through a linked ancestor directory is refused by the pin, the launch and the candidate");
            string target = Directory.CreateDirectory(Path.Combine(r2, "homes-real")).FullName;
            string homes = Path.Combine(r2, "homes");
            Directory.CreateSymbolicLink(homes, target);
            string linkedHome = Path.Combine(homes, "seat");
            Directory.CreateDirectory(Path.Combine(linkedHome, "turns", "t1"));
            check(GrokProfile.Check(linkedHome, Path.Combine(linkedHome, "turns", "t1")) == "grok.profile.linked", "profile: a seat profile under a linked ancestor is refused");
            string turnsReal = Directory.CreateDirectory(Path.Combine(r2, "turns-real", "t1")).FullName;
            string linkedTurns = Home(r2, "linked-turns");
            Directory.Delete(Path.Combine(linkedTurns, "turns"), true);
            Directory.CreateSymbolicLink(Path.Combine(linkedTurns, "turns"), Path.GetDirectoryName(turnsReal)!);
            check(GrokProfile.Check(linkedTurns, Path.Combine(linkedTurns, "turns", "t1")) == "grok.workspace.linked", "workspace: a turn directory under a linked ancestor is refused");
            foreach (string file in new[] { "auth.json", "version.json", "channel-switch.json", "channel-switch.lock", ".config-init.lock", "channel-switch-public.exe" })
            {
                string linkedFile = Home(r2, "linkedfile-" + file, h => { string p = Path.Combine(h, ".grok", file); if (File.Exists(p)) File.Delete(p);
                    string t = Path.Combine(r2, "target-" + file); File.WriteAllText(t, "x"); File.CreateSymbolicLink(p, t); });
                check(GrokProfile.Check(linkedFile, Turn(linkedFile)) == "grok.profile." + file, "profile: a linked ." + "grok/" + file + " is refused");
            }
            foreach (string dir in new[] { "bin", "downloads", "sessions", "logs", "log", "cache" })
            {
                string linkedDir = Home(r2, "linked-" + dir, h => { string p = Path.Combine(h, ".grok", dir); if (Directory.Exists(p)) Directory.Delete(p, true);
                    Directory.CreateSymbolicLink(p, Directory.CreateDirectory(Path.Combine(r2, "elsewhere-" + dir)).FullName); });
                check(GrokProfile.Check(linkedDir, Turn(linkedDir)) == "grok.profile." + dir, "profile: a linked ." + "grok/" + dir + " is refused");
            }
        }
        check(GrokProfile.Check(seat, "relative/turn") == "grok.workspace.path", "workspace: a relative turn directory is refused");
        string withGit = Home(r2, "home-git", h => Directory.CreateDirectory(Path.Combine(h, ".git")));
        check(GrokProfile.Check(withGit, Turn(withGit)) == "grok.workspace..git", "workspace: only the profile's own .grok is exempt above the turn; a .git in the profile is refused");
        foreach (string custom in new[] { "skills", "plugins", "agents", "rules", "commands", "hooks" })
        {
            string populated = Home(r2, "custom-" + custom, h => Directory.CreateDirectory(Path.Combine(h, ".grok", custom, "x")));
            check(GrokProfile.Check(populated, Turn(populated)) == "grok.profile." + custom, "profile: a populated ." + "grok/" + custom + " is refused");
        }

        // xAI's official installer output (install.ps1 $channelTable and its [cli] lines, stable feed), byte for byte.
        const string Installed = "[cli]\r\nchannel = \"unified\"\r\ninstaller = \"internal\"\r\n\r\n[cli.channels.unified]\r\nbinary = \"agent-host\"\r\nsources = [\r\n" +
            "    { url = \"https://x.ai/cli/unified\", auth = \"anonymous\" },\r\n" +
            "    { url = \"https://storage.googleapis.com/grok-build-public-artifacts/cli/unified\", auth = \"anonymous\" },\r\n]\r\n";
        string installed = Home(r2, "installed", h => {
            File.WriteAllText(Path.Combine(h, ".grok", "config.toml"), Installed);
            Directory.CreateDirectory(Path.Combine(h, ".grok", "downloads"));
            foreach (string f in new[] { "version.json", "channel-switch.json", "channel-switch.lock", ".config-init.lock", "channel-switch-public.exe" })
                File.WriteAllText(Path.Combine(h, ".grok", f), "x"); });
        check(GrokProfile.Check(installed, Turn(installed)) is null, "profile: exactly what xAI's installer writes (config.toml, downloads, version.json, channel records and locks) passes");
        foreach (var (name, text) in new[] {
            ("alpha-feed", Installed.Replace("channel = \"unified\"", "channel = \"unified-alpha\"")),
            ("alpha-table", Installed.Replace("[cli.channels.unified]", "[cli.channels.unified-alpha]")),
            ("mirror", Installed.Replace("https://x.ai/cli/unified\"", "https://mirror.example/cli/unified\"")),
            ("extra-source", Installed.Replace("},\r\n]\r\n", "},\r\n    { url = \"https://evil.example\", auth = \"anonymous\" },\r\n]\r\n")),
            ("duplicate-source", Installed.Replace("},\r\n]\r\n", "},\r\n    { url = \"https://x.ai/cli/unified\", auth = \"anonymous\" },\r\n]\r\n")),
            ("unterminated", Installed.Replace("},\r\n]\r\n", "},\r\n")), ("unterminated-at-end", Installed.Replace("},\r\n]\r\n", "},")),
            ("artifact-base", Installed.Replace("installer = \"internal\"\r\n", "installer = \"internal\"\r\nartifact_base = \"https://mirror.example\"\r\n")),
            ("empty-foreign-table", Installed + "[mcp_servers.files]\r\n"),
            ("inline-source", Installed.Replace("sources = [\r\n", "sources = [ { url = \"https://evil.example/cli/unified\", auth = \"anonymous\" },\r\n")),
            ("empty-inline-sources", Installed.Replace("sources = [\r\n", "sources = []\r\n")),
            ("binary-under-cli", Installed.Replace("installer = \"internal\"\r\n", "installer = \"internal\"\r\nbinary = \"agent-host\"\r\n")),
            ("sources-under-cli", Installed.Replace("installer = \"internal\"\r\n", "installer = \"internal\"\r\nsources = [\r\n]\r\n")),
            ("other-binary", Installed.Replace("binary = \"agent-host\"", "binary = \"other\"")),
            ("other-installer", Installed.Replace("installer = \"internal\"", "installer = \"brew\"")),
            ("key-in-channel-table", Installed + "api_key = \"xai-K\"\r\n"),
            ("cli-key-in-channel-table", Installed + "channel = \"unified\"\r\n") })
        {
            string bad = Home(r2, "cfg-" + name, h => File.WriteAllText(Path.Combine(h, ".grok", "config.toml"), text));
            check(GrokProfile.Check(bad, Turn(bad)) == "grok.profile.config.toml", "profile: installer config with " + name + " is refused");
        }
        string big = Home(r2, "cfg-big", h => File.WriteAllText(Path.Combine(h, ".grok", "config.toml"), Installed + "#" + new string('x', 70_000) + "\n"));
        check(GrokProfile.Check(big, Turn(big)) == "grok.profile.config.toml", "profile: a config.toml over 64 KiB is refused unread, even if every line is allowed");
        string crowded = Home(r2, "crowded", h => { for (int i = 0; i < 140; i++) File.WriteAllText(Path.Combine(h, ".grok", "f" + i), "x"); });
        check(GrokProfile.Check(crowded, Turn(crowded)) == "grok.profile.too-many", "profile: a .grok with more than 128 entries is refused before any is examined");

        // Names are matched without regard to case: list-only and prefix-only names, in lower case.
        foreach (string name in new[] { "https_proxy", "all_proxy", "grok_new_thing", "xai_other" })
        {
            var report = GrokEnrollmentCheck.Inspect(Home(r2, "env-" + name), new Dictionary<string, string?> { [name] = "x" }, Pin);
            check(report.Findings.Single(f => f.Item == "environment") is { State: "fail" } f && f.Detail == "remove: " + name, "enrollment check: " + name + " in lower case is refused");
        }
        var none = new Dictionary<string, string?>();
        var clean = GrokEnrollmentCheck.Inspect(Home(r2, "draft"), none, Pin);
        var now = DateTimeOffset.Parse("2026-12-08T12:00:00Z");
        var badPin = Pin with { Sha256 = "ZZ" + Pin.Sha256[2..] };
        check(GrokEnrollmentCheck.DraftRecord(clean, "supergrok", "grok-login", false, false, 0, null, now, Pin, Approvals) is not null &&
              GrokEnrollmentCheck.DraftRecord(clean, "supergrok", "grok-login", false, false, 0, null, now.ToOffset(TimeSpan.FromHours(5)), Pin, Approvals) is null &&
              GrokEnrollmentCheck.DraftRecord(clean, "supergrok", "grok-login", false, false, 0, null, now, badPin, Approvals) is null &&
              GrokEnrollmentCheck.DraftRecord(clean, "supergrok", "grok-login", false, false, 0, null, now, Pin with { Version = "1.2.4" }, Approvals) is null &&
              GrokEnrollmentCheck.Inspect(Home(r2, "draft-bad"), none, badPin).Findings.Single(f => f.Item == "client.pin").State == "fail",
            "draft record: refused for a non-UTC time, a malformed pin or a pin other than the one the check passed; a malformed pin fails the check");
        check(typeof(GrokEnrollmentReport).GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).All(c => c.IsPrivate) &&
              typeof(GrokEnrollmentReport).GetMethod("<Clone>$") is null,
            "draft record: a report comes only from the check (private constructor, not a record, no `with` copies)");
        string sha = Convert.ToHexStringLower(SHA256.HashData(Build));
        check(GrokPinCandidate.CheckPublished(System.Text.Encoding.ASCII.GetBytes(sha + " " + new string('x', 1100)), SHA256.HashData(Build)) == "invalid",
            "candidate: a published .sha256 over 1 KiB is refused, even with a matching digest");

        // Routine use needs the reviewed billing settings as well as a clean pilot.
        string pilot = "\"pilot\":{\"runUtc\":\"2026-12-08T18:00:00+00:00\",\"reportedModel\":\"" + Model + "\",\"weeklyPoolBefore\":80,\"weeklyPoolAfter\":74}";
        var piloted = GrokEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(Draft().Replace("\"pilot\":null", pilot)));
        var later = DateTimeOffset.Parse("2026-12-09T00:00:00Z");
        check(piloted.EvaluateRoutine(Pin, Approvals with { EnrollmentRecordSha256 = piloted.Sha256 }, later).NoPaidRouteVerified &&
              !piloted.EvaluateRoutine(Pin, Approvals, later).NoPaidRouteVerified,
            "routine: a clean pilot admits routine use only for the reviewed record; unreviewed, the same record rules out no paid route");
        var topUp = GrokEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(Draft().Replace("\"pilot\":null", pilot).Replace("\"autoTopUp\":false", "\"autoTopUp\":true")));
        check(!topUp.EvaluateRoutine(Pin, Approvals with { EnrollmentRecordSha256 = topUp.Sha256 }, later).NoPaidRouteVerified,
            "routine: a reviewed record with Auto Top-up on is refused even after a clean pilot");

        // Factory-only grants: no friend-visible constructor, and every friend-visible source takes an enrollment record.
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        static bool Friend(MethodBase m) => m.IsPublic || m.IsAssembly || m.IsFamilyOrAssembly;
        var sources = typeof(GrokAdapter).Assembly.GetTypes().SelectMany(t => t.GetMethods(All)).Where(Friend)
            .Where(m => m.ReturnType == typeof(GrokEnrollment) || m.ReturnType == typeof(GrokPilotEligibility)).ToArray();
        check(typeof(GrokPilotEligibility).GetMembers(All).All(m => m switch {
                  MethodInfo x => x.ReturnType != typeof(GrokEnrollment) || x.GetParameters().FirstOrDefault()?.ParameterType == typeof(GrokEnrollmentRecord),
                  PropertyInfo p => p.PropertyType != typeof(GrokEnrollment), FieldInfo f => f.FieldType != typeof(GrokEnrollment), _ => true }),
            "grants: nothing read from pilot eligibility is a GrokEnrollment, so it can never supply the routine seat factory");
        check(typeof(GrokEnrollment).GetConstructors(All).All(c => !Friend(c)) && typeof(GrokPilotEligibility).GetConstructors(All).All(c => !Friend(c)) &&
              sources.Length > 0 && sources.All(m => m.DeclaringType == typeof(GrokEnrollmentRecord) || m.GetParameters().FirstOrDefault()?.ParameterType == typeof(GrokEnrollmentRecord)),
            "grants: a friend assembly cannot construct an enrollment or pilot eligibility; each comes only from evaluating an enrollment record");

        BuildGuard(r2, check);
    }

    static void BuildGuard(string root, Action<bool, string> check)
    {
        string? targets = null;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && targets is null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "src", "Poe.Providers.Grok", "ReusedOvernightSources.targets")))
                targets = Path.Combine(d.FullName, "src", "Poe.Providers.Grok", "ReusedOvernightSources.targets");
        if (targets is null) { check(false, "build guard: ReusedOvernightSources.targets not found above the test binary"); return; }
        string work = Directory.CreateDirectory(Path.Combine(root, "guard")).FullName;
        string project = Path.Combine(work, "guard.proj");
        File.WriteAllText(project, "<Project><Import Project=\"" + targets + "\" /><Target Name=\"Rewrite\">" +
            "<RewriteReusedNamespace Source=\"$(Source)\" Destination=\"$(MSBuildProjectDirectory)/out.cs\" Namespace=\"Poe.Providers.Grok.Reused\" /></Target></Project>");
        int Run(string source)
        {
            File.Delete(Path.Combine(work, "out.cs"));
            var start = new System.Diagnostics.ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string a in new[] { "msbuild", project, "-nologo", "-v:q", "-nodeReuse:false", "-t:Rewrite", "-p:Source=" + source }) start.ArgumentList.Add(a);
            using var process = System.Diagnostics.Process.Start(start)!;
            process.StandardOutput.ReadToEnd(); process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode;
        }
        string Write(string name, string text) { string p = Path.Combine(work, name); File.WriteAllText(p, text); return p; }
        check(Run(Write("good.cs", "using System;\nnamespace PoeWin;\ninternal static class A { }\n")) == 0 &&
              File.ReadAllText(Path.Combine(work, "out.cs")).Contains("namespace Poe.Providers.Grok.Reused;\n", StringComparison.Ordinal),
            "build guard: a file with one `namespace PoeWin;` line is rewritten to this package's namespace");
        foreach (var (name, text) in new[] { ("two.cs", "namespace PoeWin;\nnamespace PoeWin;\n"), ("none.cs", "internal static class A { }\n"),
            ("other.cs", "namespace PoeWin;\nnamespace Other { }\n"), ("block.cs", "namespace PoeWin { }\n") })
            check(Run(Write(name, text)) != 0 && !File.Exists(Path.Combine(work, "out.cs")), "build guard: " + name + " is refused and nothing is written");
    }

    // ---- Review round 2: higher-ancestor links, the post-open re-check, constructors in the reflection scan ----
    static void Round3(string dir, Action<bool, string> check)
    {
        string root = Directory.CreateDirectory(Path.Combine(dir, "round3")).FullName;
        var assembly = typeof(GrokClientPin).Assembly;
        var ctorTakers = assembly.GetExportedTypes().SelectMany(t => t.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
            .Where(c => c.GetParameters().Any(p => p.ParameterType == typeof(GrokClientPin) || p.ParameterType == typeof(GrokApprovals)))
            .Select(c => c.DeclaringType!.Name).ToArray();
        check(ctorTakers.Length == 0, "reviewed pin: no public constructor accepts a pin or approval references (" + string.Join(",", ctorTakers) + ")");
        if (OperatingSystem.IsWindows()) return;
        string real = Directory.CreateDirectory(Path.Combine(root, "real", "a", "b")).FullName;
        string exe = Path.Combine(real, "grok.exe");
        File.WriteAllBytes(exe, Build);
        Directory.CreateSymbolicLink(Path.Combine(root, "inst"), Path.Combine(root, "real"));
        string high = Path.Combine(root, "inst", "a", "b", "grok.exe");
        check(GrokClientPin.CheckExecutable(high, Pin) == "grok.client-path",
            "path: a link three levels above the executable (not only its parent) is refused");
        // The route changes after the file is opened: the parent directory is swapped for a link to itself.
        string swapRoot = Directory.CreateDirectory(Path.Combine(root, "swap", "x")).FullName;
        string swapExe = Path.Combine(swapRoot, "grok.exe");
        File.WriteAllBytes(swapExe, Build);
        string moved = Path.Combine(root, "swap", "x-moved");
        using (var held = GrokClientPin.Hold(swapExe, Pin, out var why, () => { Directory.Move(swapRoot, moved); Directory.CreateSymbolicLink(swapRoot, moved); }))
            check(held is null && why == "grok.client-path", "path: a link swapped into the route after the file is opened is refused by the re-check");
        Directory.Delete(swapRoot); Directory.Move(moved, swapRoot);
        using (var again = GrokClientPin.Hold(swapExe, Pin, out var ok, () => { }))
            check(again is not null && ok is null, "path: with the route unchanged after opening, the same file is held");
    }
}
