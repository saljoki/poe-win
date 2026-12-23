using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Poe.Providers.Google;

namespace GoogleProviderChecks;

// Operational acceptance tooling (#115): the reviewed-pin mechanism and the operator's pin candidate, the enrollment check
// and draft record, the reviewed billing attestation, and the overnight path's regression guard. Synthetic files only.
internal static class Acceptance
{
    static readonly byte[] Build = Encoding.ASCII.GetBytes("synthetic agy build 2.0.1");
    static readonly AuthenticodeResult Google = new("valid", "Google LLC", new string('A', 40));

    internal static void Run(string root, Action<bool, string> check)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "acceptance")).FullName;
        ReviewedPin(dir, check);
        Candidate(dir, check);
        RealSignature(dir, check);
        EnrollmentTooling(dir, check);
        ReviewedAttestation(check);
        Commands(dir, check);
        Overnight(dir, check);
        Round2(dir, check);
        Round3(dir, check);
    }

    static string Manifest(string version, string sha512) => "{\"version\":\"" + version + "\",\"url\":\"https://example.invalid/agy.exe\",\"sha512\":\"" + sha512 + "\"}";

    // ---- The pin only takes effect through a reviewed source change ----
    static void ReviewedPin(string dir, Action<bool, string> check)
    {
        string exe = Path.Combine(dir, "pinned-agy.exe");
        File.WriteAllBytes(exe, Build);
        string home = Directory.CreateDirectory(Path.Combine(dir, "pin-home")).FullName;
        string turn = Directory.CreateDirectory(Path.Combine(dir, "pin-turn")).FullName;
        check(AntigravityLaunch.Prepare(exe, home, turn, "p", out var why) is null && why == "antigravity.client-not-verified",
            "reviewed pin: the C27 launch call takes no pin and uses the compiled-in one, so with none reviewed nothing launches");
        var record = AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(Draft()));
        var now = DateTimeOffset.Parse("2026-12-09T00:00:00Z");
        check(!record.EvaluatePilot(now).Eligible && !record.EvaluateRoutine(now).Permitted && record.EvaluatePilot(now).Items.VerifiedClientVersion is null,
            "reviewed pin: the C27 evaluation calls take no pin or approvals and use the compiled-in references");
        var assembly = typeof(AntigravityAdapter).Assembly;
        // Every exported type, the pin's and approvals' own included; only their record equality members are exempt.
        var publicTakers = assembly.GetExportedTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(m => m.Name is not ("Equals" or "op_Equality" or "op_Inequality"))
            .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(AntigravityClientPin) || p.ParameterType == typeof(AntigravityApprovals)))
            .Select(m => m.DeclaringType!.Name + "." + m.Name).ToArray();
        check(publicTakers.Length == 0, "reviewed pin: no public call accepts a pin or approval references from its caller (" + string.Join(",", publicTakers) + ")");
        check(typeof(AntigravityPinCandidate).GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .All(m => m switch { MethodInfo x => x.ReturnType != typeof(AntigravityClientPin), PropertyInfo p => p.PropertyType != typeof(AntigravityClientPin),
                    FieldInfo f => f.FieldType != typeof(AntigravityClientPin), _ => true }) &&
              typeof(AntigravityClientPin).GetField("Pinned")!.IsInitOnly && AntigravityClientPin.Pinned is null,
            "reviewed pin: a candidate yields no pin; the pin is a read-only compiled-in field, still null");
    }

    // ---- Operator pin candidate ----
    static void Candidate(string dir, Action<bool, string> check)
    {
        string exe = Path.Combine(dir, "agy.exe");
        File.WriteAllBytes(exe, Build);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(Build)), sha512 = Convert.ToHexStringLower(SHA512.HashData(Build));
        var now = DateTimeOffset.Parse("2026-12-08T12:00:00Z");
        bool seenOpen = false; string? seenPath = null;
        AntigravityPinCandidate Inspect(string path, string version, string? manifest, AuthenticodeResult? signature = null) =>
            AntigravityPinCandidate.Inspect(path, version, manifest is null ? null : Encoding.UTF8.GetBytes(manifest), now,
                (held, p) => { seenOpen = held.CanRead && held.Position == held.Length; seenPath = p; return signature ?? Google; });

        var good = Inspect(exe, "agy 2.0.1\n", Manifest("2.0.1", sha512));
        check(good.ReadyForReview && good.Version == "2.0.1" && good.Sha256 == sha256 && good.Sha512 == sha512 && good.Length == Build.Length &&
              good.Manifest == "matched" && good.PinSource() == $"public static readonly AntigravityClientPin? Pinned = new(\"2.0.1\", \"{sha256}\", \"{sha512}\");",
            "candidate: a signed build that matches Google's manifest is ready for review, with the exact pin line to paste");
        check(seenOpen && seenPath == exe, "candidate: the signature is checked while the hashed handle is still held open, on the same path");
        using (var json = JsonDocument.Parse(good.ToJson()))
            check(json.RootElement.GetProperty("kind").GetString() == "antigravity-pin-candidate" && json.RootElement.GetProperty("readyForReview").GetBoolean() &&
                  json.RootElement.GetProperty("signature").GetProperty("publisher").GetString() == "Google LLC",
                "candidate: the review document records path, hashes, version, manifest and signer");
        check(Inspect(exe, "2.0.1", Manifest("v2.0.1", Convert.ToBase64String(SHA512.HashData(Build)))).ReadyForReview,
            "candidate: the manifest's SHA-512 may be base64, and a leading v on its version is accepted");

        void Refused(AntigravityPinCandidate c, string code, string name) =>
            check(!c.ReadyForReview && c.Refusals.Contains(code) && c.PinSource() is null, "candidate: " + name + " is refused (" + code + ")");
        Refused(Inspect("agy.exe", "2.0.1", Manifest("2.0.1", sha512)), "candidate.path-not-absolute", "a relative path");
        Refused(Inspect(Path.Combine(dir, "..", Path.GetFileName(dir), "agy.exe"), "2.0.1", Manifest("2.0.1", sha512)), "candidate.path-not-absolute", "a non-canonical path");
        Refused(Inspect(Path.Combine(dir, "missing.exe"), "2.0.1", Manifest("2.0.1", sha512)), "candidate.unreadable", "a missing file");
        Refused(Inspect(dir, "2.0.1", Manifest("2.0.1", sha512)), "candidate.unreadable", "a directory");
        if (!OperatingSystem.IsWindows())
        {
            string link = Path.Combine(dir, "agy-link.exe");
            File.CreateSymbolicLink(link, exe);
            Refused(Inspect(link, "2.0.1", Manifest("2.0.1", sha512)), "candidate.unreadable", "a linked executable");
        }
        string empty = Path.Combine(dir, "empty.exe");
        File.WriteAllBytes(empty, []);
        Refused(Inspect(empty, "2.0.1", Manifest("2.0.1", Convert.ToHexStringLower(SHA512.HashData([])))), "candidate.empty", "an empty file");
        foreach (var (output, name) in new[] { ("", "empty version output"), ("agy\n2.0.1", "multi-line version output"), ("agy 2.0.1 (go 1.24.2)", "two different versions"),
            ("agy dev build", "no version"), (new string('1', 300), "over-long output"), ("2", "a bare number") })
            Refused(Inspect(exe, output, Manifest("2.0.1", sha512)), "candidate.version-unreadable", name);
        Refused(Inspect(exe, "2.0.1", null), "candidate.manifest-not-supplied", "no manifest");
        foreach (var (manifest, name) in new[] { ("not json", "malformed manifest"), ("[]", "a manifest that is not an object"),
            ("{\"version\":\"2.0.1\"}", "a manifest without sha512"), ("{\"version\":\"2.0.1\",\"sha512\":\"" + sha512[..127] + "\"}", "a truncated sha512"),
            ("{\"version\":\"2.0.1\",\"sha512\":\"" + sha512 + "\",\"sha512\":\"" + sha512 + "\"}", "duplicate members"),
            ("{\"version\":2,\"sha512\":\"" + sha512 + "\"}", "a version that is not a string") })
            Refused(Inspect(exe, "2.0.1", manifest), "candidate.manifest-invalid", name);
        Refused(Inspect(exe, "2.0.1", Manifest("2.0.2", sha512)), "candidate.manifest-version-mismatch", "a manifest for another version");
        Refused(Inspect(exe, "2.0.1", Manifest("2.0.1", new string('0', 128))), "candidate.manifest-hash-mismatch", "a build whose SHA-512 differs from Google's manifest");
        Refused(Inspect(exe, "2.0.1", Manifest("2.0.1", sha512), new("unsigned", null, null)), "candidate.signature-unsigned", "an unsigned build");
        Refused(Inspect(exe, "2.0.1", Manifest("2.0.1", sha512), new("invalid", null, null)), "candidate.signature-invalid", "a build whose signature does not verify");
        Refused(Inspect(exe, "2.0.1", Manifest("2.0.1", sha512), AuthenticodeResult.NotAvailable), "candidate.signature-not-available", "a candidate inspected where no signature can be checked");
        Refused(Inspect(exe, "2.0.1", Manifest("2.0.1", sha512), new("valid", "Google LLC Updates", "B")), "candidate.publisher-unexpected", "a signer other than Google LLC");
        Refused(Inspect(exe, "2.0.1", Manifest("2.0.1", sha512), new("valid", null, "B")), "candidate.publisher-unexpected", "a valid signature with no signer name");
        check(AntigravityPinCandidate.CheckManifest(Encoding.UTF8.GetBytes(Manifest("2.0.1", sha512)[..^1] + ",\"pad\":\"" + new string('x', AntigravityPinCandidate.MaxManifestBytes) + "\"}"),
                  "2.0.1", SHA512.HashData(Build)) == "invalid",
            "candidate: a manifest over 64 KiB is refused unread");
    }

    // ---- Real Authenticode, where Windows provides it ----
    static void RealSignature(string dir, Action<bool, string> check)
    {
        string unsigned = Path.Combine(dir, "unsigned.exe");
        File.WriteAllBytes(unsigned, Build);
        AuthenticodeResult Verify(string path)
        {
            using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Authenticode.Verify(held, path);
        }
        check(Authenticode.RdnSet(new System.Security.Cryptography.X509Certificates.X500DistinguishedName("CN=X Corp., O=X Corp., L=Bastrop, S=Texas, C=US")) ==
                  "C=US, CN=X Corp., L=Bastrop, O=X Corp., ST=Texas",
            "signature: a signer's distinguished name is compared as a set of parts, as xAI's installer compares it");
        var smuggled = new System.Security.Cryptography.X509Certificates.X500DistinguishedNameBuilder();
        smuggled.AddCountryOrRegion("US"); smuggled.AddCommonName("X Corp."); smuggled.AddLocalityName("Bastrop"); smuggled.AddOrganizationName("X Corp., ST=Texas");
        check(Authenticode.RdnSet(smuggled.Build()) is { } flattened && flattened != "C=US, CN=X Corp., L=Bastrop, O=X Corp., ST=Texas" && flattened.Contains("O=X Corp.\\, ST\\=Texas", StringComparison.Ordinal),
            "signature: a value holding a separator (O=\"X Corp., ST=Texas\", no state) never reads as the accepted signer's separate parts");
        if (!OperatingSystem.IsWindows())
        {
            check(Verify(unsigned) == AuthenticodeResult.NotAvailable &&
                  AntigravityPinCandidate.Inspect(unsigned, "2.0.1", null, DateTimeOffset.UtcNow).Refusals.Contains("candidate.signature-not-available"),
                "signature: outside Windows nothing is claimed, so no candidate is ready for review");
            return;
        }
        // Microsoft-signed files with embedded Authenticode on the runner: the runtime's CoreLib, the dotnet host and PowerShell 7.
        // At least one must verify offline as valid with a Microsoft signer (the .NET files are signed by ".NET"); each raw result is printed.
        string runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var candidates = new[] { typeof(object).Assembly.Location, Path.GetFullPath(Path.Combine(runtime, "..", "..", "..", "dotnet.exe")),
            Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles") ?? "C:\\Program Files", "PowerShell", "7", "pwsh.exe") }.Where(File.Exists).ToArray();
        string? signedPath = null;
        AuthenticodeResult? signed = null;
        foreach (string path in candidates)
        {
            int raw;
            using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) raw = Authenticode.WinVerify(held, path);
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
                  signed.Thumbprint == embedded.Thumbprint && subject == Authenticode.RdnSet(embedded.SubjectName),
                "signature: the signer, its thumbprint, subject and timestamp come from the same verification of the held file");
        signedPath ??= candidates[0];
        check(Verify(unsigned).Status == "unsigned", "signature: an unsigned file is reported unsigned");
        string tampered = Path.Combine(dir, "tampered.dll");
        byte[] bytes = File.ReadAllBytes(signedPath);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(tampered, bytes);
        check(Verify(tampered).Status == "invalid", "signature: a signed file changed after signing is reported invalid");
        var microsoft = AntigravityPinCandidate.Inspect(signedPath, "2.0.1", null, DateTimeOffset.UtcNow);
        check(microsoft.Refusals.Contains("candidate.publisher-unexpected"), "signature: a validly signed build from another publisher is not a Google candidate");
    }

    // ---- Enrollment check and draft record ----
    static string Draft() =>
        "{\"schemaVersion\":1,\"recordedUtc\":\"2026-12-08T12:00:00+00:00\",\"permissionDecision\":\"https://github.com/saljoki/poe-win/issues/115#issuecomment-7473403159\"," +
        "\"plan\":\"google-ai-pro\",\"loginMethod\":\"google-account\",\"useG1Credits\":false,\"creditOverages\":\"never\"," +
        "\"clientVersion\":\"2.0.1\",\"clientSha256\":\"" + Convert.ToHexStringLower(SHA256.HashData(Build)) + "\",\"clientManifestSha512\":\"" +
        Convert.ToHexStringLower(SHA512.HashData(Build)) + "\",\"policyReview\":\"https://github.com/saljoki/poe-win/pull/136#pullrequestreview-6222226234\"," +
        "\"runtimeReview\":\"https://github.com/saljoki/poe-win/pull/126#pullrequestreview-7000000002\",\"pilot\":null}";

    static AntigravityClientPin Pin => new("2.0.1", Convert.ToHexStringLower(SHA256.HashData(Build)), Convert.ToHexStringLower(SHA512.HashData(Build)));
    static AntigravityApprovals Approvals => AntigravityApprovals.Current with { RuntimeReview = "https://github.com/saljoki/poe-win/pull/126#pullrequestreview-7000000002" };

    static void EnrollmentTooling(string dir, Action<bool, string> check)
    {
        string Home(string name, string? settings = null, string? configFile = null)
        {
            string home = Directory.CreateDirectory(Path.Combine(dir, "seat-" + name)).FullName;
            Directory.CreateDirectory(Path.Combine(home, ".gemini", "antigravity-cli"));
            Directory.CreateDirectory(Path.Combine(home, ".gemini", "config"));
            if (settings is not null) File.WriteAllText(Path.Combine(home, ".gemini", "antigravity-cli", "settings.json"), settings);
            if (configFile is not null) File.WriteAllText(Path.Combine(home, ".gemini", "config", configFile), "{}");
            return home;
        }
        var none = new Dictionary<string, string?>();
        EnrollmentFinding Find(AntigravityEnrollmentReport r, string item) => r.Findings.Single(f => f.Item == item);

        var clean = AntigravityEnrollmentCheck.Inspect(Home("clean"), none, Pin);
        check(clean.NoFailures && Find(clean, "settings.credits").Code == "antigravity.credits-default-off" &&
              clean.Findings.Where(f => f.State == "attest").Select(f => f.Item).Order().SequenceEqual(["billing.login-method", "billing.overages", "billing.plan", "managed-config"]),
            "enrollment check: a clean seat profile passes; plan, sign-in method, overages and managed configuration remain for the operator to attest");
        var unpinned = AntigravityEnrollmentCheck.Inspect(Home("unpinned"), none);
        check(!unpinned.NoFailures && Find(unpinned, "client.pin") is { State: "fail", Code: "antigravity.client-not-verified" },
            "enrollment check: with no reviewed pin the check fails (the public call uses the compiled-in pin)");
        check(Find(AntigravityEnrollmentCheck.Inspect(Home("off"), none, Pin), "settings.credits").State == "pass" &&
              Find(AntigravityEnrollmentCheck.Inspect(Home("explicit-off", "{\"useG1Credits\":false}"), none, Pin), "settings.credits").Code == "antigravity.credits-off",
            "enrollment check: useG1Credits absent (off by default) or false passes");
        foreach (var (settings, code, name) in new[] { ("{\"useG1Credits\":true}", "antigravity.credits-on", "AI credits on"),
            ("{\"gcp\":{\"project\":\"p\"}}", "antigravity.paid-route-configured", "a Cloud project sign-in (gcp)"),
            ("{\"modelProvider\":\"gemini\"}", "antigravity.paid-route-configured", "the Gemini API-key provider"),
            ("{\"customModelsConfig\":{}}", "antigravity.paid-route-configured", "custom models"),
            ("[1]", "antigravity.settings-unreadable", "settings that are not an object"),
            ("{\"useG1Credits\":false,\"useG1Credits\":true}", "antigravity.settings-unreadable", "duplicate members") })
        {
            var report = AntigravityEnrollmentCheck.Inspect(Home("settings-" + code + name.Length, settings), none, Pin);
            check(!report.NoFailures && Find(report, "settings.credits") is { State: "fail" } f && f.Code == code && Find(report, "profile.settings").State == "fail",
                "enrollment check: " + name + " fails both the credit check and the profile check");
        }
        var mcp = AntigravityEnrollmentCheck.Inspect(Home("mcp", configFile: "mcp_config.json"), none, Pin);
        check(Find(mcp, "profile.settings") is { State: "fail" } m && m.Detail.EndsWith("config/mcp_config.json", StringComparison.Ordinal),
            "enrollment check: a shared MCP configuration fails, naming the entry");
        var keyed = AntigravityEnrollmentCheck.Inspect(Home("keyed"), new Dictionary<string, string?> { ["gemini_api_key"] = "AIza-FIXTURE-SECRET",
            ["AGY_ADC_AUTH"] = "true", ["GOOGLE_SOMETHING_NEW"] = "x", ["HTTPS_PROXY"] = "http://127.0.0.1:9", ["PATH"] = "p" }, Pin);
        check(Find(keyed, "environment") is { State: "fail" } env && env.Detail == "remove: AGY_ADC_AUTH, GOOGLE_SOMETHING_NEW, HTTPS_PROXY, gemini_api_key" &&
              !keyed.ToJson().Contains("AIza", StringComparison.Ordinal),
            "enrollment check: API-key, ADC, unknown Google and proxy variables fail by name, in any case, and no value is reported");

        var now = DateTimeOffset.Parse("2026-12-08T12:00:00Z");
        string? draft = AntigravityEnrollmentCheck.DraftRecord(clean, "google-ai-pro", "google-account", "never", now, Pin, Approvals);
        var drafted = AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(draft!));
        check(drafted is { Plan: "google-ai-pro", LoginMethod: "google-account", UseG1Credits: false, CreditOverages: "never", ClientVersion: "2.0.1", Pilot: null } &&
              drafted.PermissionDecision == AntigravityApprovals.Current.OwnerDecision,
            "draft record: a clean check and subscription attestations give a record that parses strictly, bound to the owner decision and the pin");
        check(!drafted.EvaluatePilot(Pin, Approvals, now.AddHours(1)).Items.NoPaidRouteVerified &&
              drafted.EvaluatePilot(Pin, Approvals with { EnrollmentRecordSha256 = drafted.Sha256 }, now.AddHours(1)).Eligible,
            "draft record: the operator's billing attestation proves nothing until a reviewer binds its digest; then the pilot is eligible");
        foreach (var (plan, login, overages, when, report, name) in new[] {
            ("google-ai-plus", "google-account", "never", now, clean, "a plan without Antigravity frontier models"),
            ("google-ai-pro", "google-cloud-project", "never", now, clean, "a Cloud project sign-in"),
            ("google-ai-pro", "google-account", "always", now, clean, "credit overages on"),
            ("google-ai-pro", "google-account", "never", now.ToOffset(TimeSpan.FromHours(5)), clean, "a non-UTC time"),
            ("google-ai-pro", "google-account", "never", now, keyed, "a check with failures") })
            check(AntigravityEnrollmentCheck.DraftRecord(report, plan, login, overages, when, Pin, Approvals) is null, "draft record: refused for " + name);
        check(new[] { Approvals with { RuntimeReview = null }, Approvals with { PolicyReview = null } }.All(unbound =>
                AntigravityEnrollmentCheck.DraftRecord(clean, "google-ai-pro", "google-account", "never", now, Pin, unbound) is null),
            "draft record: refused while either review is unbound, because containment could never match it");
        check(AntigravityEnrollmentCheck.DraftRecord(clean, "google-ai-pro", "google-account", "never", now) is null,
            "draft record: the public call uses the compiled-in pin, so with none reviewed no record is drafted");
    }

    // ---- The billing attestation counts only as the exact reviewed record ----
    static void ReviewedAttestation(Action<bool, string> check)
    {
        var now = DateTimeOffset.Parse("2026-12-09T00:00:00Z");
        var record = AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(Draft()));
        var bound = Approvals with { EnrollmentRecordSha256 = record.Sha256 };
        check(record.Sha256 == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Draft()))),
            "attestation: the digest is the SHA-256 of the exact bytes parsed");
        check(record.EvaluatePilot(Pin, bound, now).Eligible, "attestation: the reviewed record is eligible for the pilot");
        check(!record.EvaluatePilot(Pin, Approvals, now).Items.NoPaidRouteVerified && !record.EvaluatePilot(Pin, Approvals with { EnrollmentRecordSha256 = new string('0', 64) }, now).Items.NoPaidRouteVerified &&
              !record.EvaluatePilot(Pin, Approvals with { EnrollmentRecordSha256 = record.Sha256!.ToUpperInvariant() }, now).Items.NoPaidRouteVerified,
            "attestation: no digest, another digest or a differently written digest is not a review");
        string reworded = Draft().Replace("\"plan\":\"google-ai-pro\"", "\"plan\":\"google-ai-ultra\"");
        check(!AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(reworded)).EvaluatePilot(Pin, bound, now).Items.NoPaidRouteVerified,
            "attestation: a record that differs from the reviewed one by any byte is not reviewed");
        check(!(record with { CreditOverages = "always" }).EvaluatePilot(Pin, bound, now).Items.NoPaidRouteVerified &&
              !(record with { UseG1Credits = true }).EvaluatePilot(Pin, bound, now).Items.NoPaidRouteVerified &&
              !(record with { Plan = "google-ai-ultra" }).EvaluatePilot(Pin, bound, now).Items.NoPaidRouteVerified &&
              !(record with { Pilot = new(now.AddHours(-1), AntigravityInvocation.Model, 5, 5) }).EvaluateRoutine(Pin, bound, now).Permitted &&
              (record with { }).EvaluatePilot(Pin, bound, now).Eligible,
            "attestation: a reviewed record changed in code after parsing is no longer the reviewed attestation; an unchanged copy still is");
        var built = new AntigravityEnrollmentRecord(1, record.RecordedUtc, record.PermissionDecision, record.Plan, record.LoginMethod, false, "never",
            record.ClientVersion, record.ClientSha256, record.ClientManifestSha512, record.PolicyReview, record.RuntimeReview, null);
        check(built.Sha256 is null && !built.EvaluatePilot(Pin, bound, now).Eligible && !built.EvaluatePilot(Pin, Approvals with { EnrollmentRecordSha256 = null }, now).Eligible,
            "attestation: a record built in code, not read from the operator's file, is never reviewed");
        check(AntigravityApprovals.Current.EnrollmentRecordSha256 is null && !record.EvaluatePilot(Pin, AntigravityApprovals.Current with { RuntimeReview = Approvals.RuntimeReview }, now).Eligible,
            "attestation: no operator record has been reviewed yet, so the current references rule out no paid route");
        bool refused;
        try { AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(Draft().Replace("\"pilot\":null",
            "\"pilot\":{\"runUtc\":\"2026-12-08T13:00:00+05:00\",\"reportedModel\":\"gemini-4-neon-high\",\"creditsBefore\":5,\"creditsAfter\":5}"))); refused = false; }
        catch (InvalidDataException) { refused = true; }
        check(refused, "attestation: pilot evidence with a non-UTC run time is refused at parse");
    }

    // ---- The overnight path is unchanged ----
    static void Overnight(string dir, Action<bool, string> check)
    {
        check(string.Join(" ", AntigravityInvocation.Arguments()) ==
              "--input-format stream-json --output-format stream-json --disable-slash-commands --model gemini-4-neon-high --settings " + AntigravityInvocation.Settings &&
              AntigravityInvocation.Settings == "{\"agentMode\":\"\",\"toolPermission\":\"strict\",\"allowNonWorkspaceAccess\":false,\"useG1Credits\":false,\"historySize\":0," +
                  "\"permissions\":{\"deny\":[\"command(*)\",\"unsandboxed(*)\",\"read_file(*)\",\"write_file(*)\",\"read_url(*)\",\"execute_url(*)\",\"mcp(*)\"]}}" &&
              AntigravityInvocation.StdinLine("x") == "{\"event\":\"user\",\"message\":{\"content\":\"x\"}}" &&
              string.Join(",", AntigravityInvocation.KeptEnvironment) == "APPDATA,LOCALAPPDATA,USERPROFILE,HOME,USERNAME,USERDOMAIN,HOMEDRIVE,HOMEPATH,SystemRoot," +
                  "SystemDrive,WINDIR,ComSpec,TEMP,TMP,TMPDIR,PATH,PATHEXT,LANG,LC_ALL,PROGRAMDATA,ProgramFiles,ProgramFiles(x86),CommonProgramFiles",
            "overnight regression: the shared vector, settings, stdin event and environment allow-list are byte-for-byte those on main at a35bc5c");
        var overnight = typeof(PoeWin.ProviderStop).Assembly;
        check(overnight.GetType("PoeWin.AntigravityProfile") is not null && overnight.GetType("PoeWin.OperatorFile") is not null &&
              typeof(AntigravityAdapter).Assembly.GetTypes().All(t => t.Namespace != "PoeWin") &&
              typeof(AntigravityAdapter).Assembly.GetType("Poe.Providers.Google.Reused.AntigravityProfile") is not null,
            "overnight regression: the overnight assembly keeps its own profile and operator-file types; this package defines no PoeWin type");
        var overnightCheck = overnight.GetType("PoeWin.AntigravityProfile")!.GetMethod("Check", BindingFlags.NonPublic | BindingFlags.Static)!;
        string Outcome(Action run)
        {
            try { run(); return "pass"; }
            catch (TargetInvocationException e) when (e.InnerException is { } inner) { return inner.GetType().Name + ":" + (inner.Data["entry"] as string ?? ""); }
            catch (Exception e) { return e.GetType().Name + ":" + (e.Data["entry"] as string ?? ""); }
        }
        foreach (var (name, populate) in new (string, Action<string>)[] {
            ("clean", _ => { }),
            ("credits-on", h => File.WriteAllText(Path.Combine(h, ".gemini", "antigravity-cli", "settings.json"), "{\"useG1Credits\":true}")),
            ("gcp", h => File.WriteAllText(Path.Combine(h, ".gemini", "antigravity-cli", "settings.json"), "{\"gcp\":{}}")),
            ("adc", h => File.WriteAllText(Path.Combine(h, ".gemini", "config", "config.json"), "{\"enableAdc\":true}")),
            ("adc-off", h => File.WriteAllText(Path.Combine(h, ".gemini", "config", "config.json"), "{\"enableAdc\":false}")),
            ("hooks", h => File.WriteAllText(Path.Combine(h, ".gemini", "config", "hooks.json"), "{}")),
            ("legacy", h => { Directory.CreateDirectory(Path.Combine(h, ".antigravity")); File.WriteAllText(Path.Combine(h, ".antigravity", "settings.json"), "{}"); }),
            ("skills", h => { Directory.CreateDirectory(Path.Combine(h, ".gemini", "skills", "s")); }) })
        {
            string home = Directory.CreateDirectory(Path.Combine(dir, "parity-" + name)).FullName;
            Directory.CreateDirectory(Path.Combine(home, ".gemini", "antigravity-cli"));
            Directory.CreateDirectory(Path.Combine(home, ".gemini", "config"));
            populate(home);
            string before = Outcome(() => overnightCheck.Invoke(null, [home]));
            string rooms = Outcome(() => Poe.Providers.Google.Reused.AntigravityProfile.Check(home));
            check(before == rooms && (name is "clean" or "adc-off") == (rooms == "pass"),
                $"overnight regression: the reused profile rules decide '{name}' exactly as the overnight copy does ({rooms})");
        }
    }

    // ---- The operator commands, as PoeWin.exe and this project's own command line run them ----
    static void Commands(string root, Action<bool, string> check)
    {
        const string Canary = "CANARY-8b2e";
        string dir = Directory.CreateDirectory(Path.Combine(root, "commands")).FullName;
        string home = Directory.CreateDirectory(Path.Combine(root, "seat-commands")).FullName;
        string cli = Directory.CreateDirectory(Path.Combine(home, ".gemini", "antigravity-cli")).FullName, credential = Path.Combine(home, ".gemini", "oauth_creds.json");
        string Put(string name, string text, Encoding? encoding = null)
        {
            string path = Path.Combine(dir, name);
            File.WriteAllText(path, text, encoding ?? new UTF8Encoding(false));
            return path;
        }
        string exe = Put("agy.exe", Encoding.ASCII.GetString(Build)), missing = Path.Combine(dir, "missing");
        string version = Put("version.txt", "agy 2.0.1\n"), utf16 = Put("version-ps51.txt", "agy 2.0.1\r\n", Encoding.Unicode);
        string manifest = Put("manifest.json", Manifest("2.0.1", Pin.ManifestSha512)), record = Put("record.json", Draft()), malformed = Put("malformed.json", "{\"" + Canary + "\":" + Canary),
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
        var signature = Google;
        (int Exit, string Out, string Error) Run(params string[] args)
        {
            var (output, error) = (new StringWriter(), new StringWriter());
            var before = Tree();
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            int exit = AntigravityOperatorCommands.Run(args, broken ?? output, error, Pin, approvals, (_, _) => signature, variables, profile);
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
        string[] answers = ["draft-record", home, "google-ai-pro", "google-account", "never"];
        string[] Answer(int index, string value) => [.. answers[..index], value, .. answers[(index + 1)..]];
        foreach (string[] args in new string[][] { [], ["help"], ["PIN-CANDIDATE", missing, missing, missing], ["pin-candidate"], ["pin-candidate", missing, missing],
            ["pin-candidate", missing, missing, missing, missing], ["enrollment-check"], ["enrollment-check", missing, missing], ["record-sha256"], ["record-sha256", missing, missing],
            answers[..^1], [.. answers, "0"] })
            check(Run(args) is { Exit: 2, Out: "" } r && r.Error == AntigravityOperatorCommands.Usage + Environment.NewLine, "commands: wrong arguments give the usage and exit 2 (" + args.FirstOrDefault() + ", " + args.Length + ")");

        foreach (string file in new[] { version, utf16 })
        {
            var ready = Run("pin-candidate", exe, file, manifest);
            using var json = JsonDocument.Parse(ready.Out);
            check(ready is { Exit: 0, Error: "" } && json.RootElement.GetProperty("readyForReview").GetBoolean() && json.RootElement.GetProperty("sha256").GetString() == Pin.Sha256 &&
                  json.RootElement.GetProperty("manifest").GetString() == "matched",
                "commands: pin-candidate exits 0 for a candidate ready for review" + (file == version ? "" : ", with a UTF-16 version file"));
        }
        bool Refused(string code, params string[] args) => Run(args) is { Exit: 1, Error: "" } r && r.Out.Contains("\"" + code + "\"", StringComparison.Ordinal) && r.Out.Contains("\"pinSource\": null", StringComparison.Ordinal);
        check(Refused("candidate.unreadable", "pin-candidate", missing, version, manifest) && Refused("candidate.unreadable", "pin-candidate", dir, version, manifest) &&
              Refused("candidate.version-unreadable", "pin-candidate", exe, large, manifest) && Refused("candidate.manifest-invalid", "pin-candidate", exe, version, large) &&
              Refused("candidate.manifest-invalid", "pin-candidate", exe, version, malformed),
            "commands: pin-candidate exits 1 with the library's code for a missing executable, a folder, an over-long version or manifest file and a malformed manifest");
        // A manifest that was read but never compared, and a folder that is missing rather than a link.
        string nowhere = Path.Combine(missing, "bin", "agy.exe");
        check(new[] { missing, nowhere }.All(path => Refused("candidate.unreadable", "pin-candidate", path, version, manifest) && Refused("not-checked", "pin-candidate", path, version, manifest)) &&
              !Run("pin-candidate", nowhere, version, manifest).Out.Contains("candidate.path-linked", StringComparison.Ordinal) && Refused("not-checked", "pin-candidate", "agy.exe", version, manifest) &&
              AntigravityPinCandidate.Inspect(missing, "2.0.1", null, DateTimeOffset.UtcNow, (_, _) => Google).Manifest == "not-supplied",
            "commands: pin-candidate says that the manifest was not checked, and does not call a missing folder a link");
        if (OperatingSystem.IsWindows())
            check(Refused("candidate.path-not-absolute", "pin-candidate", @"\\localhost\none\agy.exe", version, manifest), "commands: pin-candidate refuses a network path without looking for it");
        signature = AuthenticodeResult.NotAvailable;
        check(Refused("candidate.signature-not-available", "pin-candidate", exe, version, manifest), "commands: pin-candidate exits 1 where no signature can be checked");
        check(Failed(Run("pin-candidate", exe, missing, manifest), "Cannot read the version output" + Unreadable) && Failed(Run("pin-candidate", exe, dir, manifest), "Cannot read the version output" + Unreadable) &&
              Failed(Run("pin-candidate", exe, version, missing), "Cannot read the updater manifest" + Unreadable),
            "commands: a missing version or manifest file, or a folder in its place, is one short line and exit 1");

        check(Run("enrollment-check", home + Path.DirectorySeparatorChar) is { Exit: 0 } clean && clean.Error == examining && clean.Out.Contains("the installed file is not examined here", StringComparison.Ordinal) && !clean.Out.Contains(home, StringComparison.Ordinal) && clean.Out.Contains("\"noFailures\": true", StringComparison.Ordinal),
            "commands: enrollment-check exits 0 for a clean seat, says that it did not examine the client, and names the profile outside the JSON only");
        File.WriteAllText(credential, "{\"refresh_token\":\"" + Canary + "-credential\"}");
        // Held as a client writing it would hold it, so opening it at all would give the refusal without its name.
        using (new FileStream(credential, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            check(Run("enrollment-check", home) is { Exit: 1 } stray && stray.Error == examining && stray.Out.Contains("refused entry: .gemini/oauth_creds.json", StringComparison.Ordinal),
                "commands: enrollment-check exits 1 for a credential file in the profile, by name and without opening it");
        File.Delete(credential);
        File.WriteAllText(Path.Combine(cli, "settings.json"), "{\"useG1Credits\":\"" + Canary + "-setting\"}");
        variables["GEMINI_API_KEY"] = Canary + "-key";
        check(Run("enrollment-check", home) is { Exit: 1 } keyed && keyed.Error == examining && keyed.Out.Contains("remove: GEMINI_API_KEY", StringComparison.Ordinal) && keyed.Out.Contains("settings.json member: useG1Credits", StringComparison.Ordinal),
            "commands: enrollment-check exits 1 and names a forbidden variable and a paid setting");
        check(Run(answers) is { Exit: 1, Out: "" } unclean && unclean.Error.Contains("remove: GEMINI_API_KEY", StringComparison.Ordinal) && unclean.Error.Contains("No record: the enrollment check failed.", StringComparison.Ordinal),
            "commands: draft-record on a failed check exits 1, with the findings on the error stream and nothing to save as a record");
        variables.Remove("GEMINI_API_KEY");
        File.Delete(Path.Combine(cli, "settings.json"));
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
        check(drafted.Exit == 0 && drafted.Error == examining && AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(drafted.Out)) is { Plan: "google-ai-pro", CreditOverages: "never" } &&
              hashed is { Exit: 0, Error: "" } && hashed.Out == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(drafted.Out))) + Environment.NewLine,
            "commands: draft-record's output, saved as it is, is a record that record-sha256 accepts and hashes");
        const string Pilot = "\"pilot\":{\"runUtc\":\"2026-12-09T12:00:00Z\",\"reportedModel\":\"gemini-4-neon-high\",\"creditsBefore\":5,\"creditsAfter\":5}";
        check(Run("record-sha256", Put("piloted.json", drafted.Out.Replace("\"pilot\":null", Pilot))).Exit == 0 &&
              Failed(Run("record-sha256", Put("twice.json", drafted.Out.Replace("\"pilot\":null", "\"pilot\":null," + Pilot))), "Invalid enrollment record."),
            "commands: the pilot evidence takes the place of the drafted null; added beside it, the record is refused");
        check(new[] { Answer(2, "google-ai-free"), Answer(3, "gcp-project"), Answer(4, "always") }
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
            check(Failed(Run("record-sha256", record), "Cannot read the enrollment record" + Unreadable) && Failed(Run("pin-candidate", exe, version, manifest), "Cannot read the version output" + Unreadable),
                "commands: a file in use is one short line and exit 1");

        check(untouched && bounded, "commands: no command changed a file or folder, or read a very large file whole");
        check(!said.Contains(Canary, StringComparison.Ordinal) && !said.Contains("   at ", StringComparison.Ordinal),
            "commands: no variable's value, credential, setting, malformed file, other account or stack trace is printed");
        check(typeof(AntigravityOperatorCommands).Assembly.GetReferencedAssemblies().All(a => a.Name != "System.Diagnostics.Process"), "commands: this package cannot start a process");
    }

    // Standard output on a full disk.
    sealed class FullDisk : StringWriter { public override void WriteLine(string? value) => throw new IOException("CANARY-disk"); }

    // ---- Review round 2: executable path, check-only reports, case-insensitive names, caps, build guard ----
    static void Round2(string dir, Action<bool, string> check)
    {
        string root = Directory.CreateDirectory(Path.Combine(dir, "round2")).FullName;
        string real = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
        string exe = Path.Combine(real, "agy.exe");
        File.WriteAllBytes(exe, Build);
        string home = Directory.CreateDirectory(Path.Combine(root, "home")).FullName;
        string Turn(string name) => Directory.CreateDirectory(Path.Combine(root, "turn-" + name)).FullName;

        check(AntigravityClientPin.CheckExecutable(exe, Pin) is null && AntigravityClientPin.CheckExecutable(exe) == "antigravity.client-not-verified",
            "path: the canonical path passes against the pin; the public check uses the compiled-in pin (none)");
        check(AntigravityClientPin.CheckExecutable(exe, Pin with { Sha256 = new string('0', 64) }) == "antigravity.client-unrecognised",
            "pin: a build whose SHA-512 matches but SHA-256 does not is refused");
        string cwd = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = real;
            check(AntigravityClientPin.CheckExecutable("agy.exe", Pin) == "antigravity.client-path" &&
                  AntigravityLaunch.Prepare("agy.exe", home, Turn("relative"), "p", Pin, out var why) is null && why == "antigravity.client-path",
                "path: a relative executable path is refused even when it names the pinned build in the current directory");
        }
        finally { Environment.CurrentDirectory = cwd; }
        string loose = Path.Combine(root, "real", "..", "real", "agy.exe");
        check(AntigravityClientPin.CheckExecutable(loose, Pin) == "antigravity.client-path" && AntigravityClientPin.CheckExecutable(real + Path.DirectorySeparatorChar, Pin) == "antigravity.client-path",
            "path: a non-canonical path, or one ending in a separator, is refused");
        using (var plan = AntigravityLaunch.Prepare(exe, home, Turn("canonical"), "p", Pin, out _))
            check(plan is { Executable: var planned } && planned == exe, "path: the plan launches exactly the checked canonical path");
        if (!OperatingSystem.IsWindows())
        {
            string other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
            File.WriteAllBytes(Path.Combine(other, "agy.exe"), Build);
            string inst = Path.Combine(root, "inst");
            Directory.CreateSymbolicLink(inst, real);
            string viaLink = Path.Combine(inst, "agy.exe");
            check(AntigravityClientPin.CheckExecutable(viaLink, Pin) == "antigravity.client-path" &&
                  AntigravityLaunch.Prepare(viaLink, home, Turn("linked"), "p", Pin, out var linkedWhy) is null && linkedWhy == "antigravity.client-path",
                "path: an executable reached through a linked ancestor directory is refused (the link could be retargeted)");
            var linkedCandidate = AntigravityPinCandidate.Inspect(viaLink, "2.0.1", Encoding.UTF8.GetBytes(Manifest("2.0.1", Convert.ToHexStringLower(SHA512.HashData(Build)))),
                DateTimeOffset.UtcNow, (_, _) => Google);
            check(linkedCandidate.Refusals.Contains("candidate.path-linked") && !linkedCandidate.ReadyForReview,
                "candidate: an executable reached through a linked ancestor directory is refused");
        }

        // Names are matched without regard to case: a list-only name and a prefix-only name, both lower case.
        var none = new Dictionary<string, string?>();
        foreach (string name in new[] { "https_proxy", "all_proxy", "google_new_thing", "agy_other", "antigravity_x" })
        {
            var report = AntigravityEnrollmentCheck.Inspect(Directory.CreateDirectory(Path.Combine(root, "env-" + name)).FullName,
                new Dictionary<string, string?> { [name] = "x" }, Pin);
            check(report.Findings.Single(f => f.Item == "environment") is { State: "fail" } f && f.Detail == "remove: " + name,
                "enrollment check: " + name + " in lower case is refused");
        }
        var badPin = Pin with { Sha256 = "ZZ" + Pin.Sha256[2..] };
        var clean = AntigravityEnrollmentCheck.Inspect(Directory.CreateDirectory(Path.Combine(root, "seat")).FullName, none, Pin);
        check(AntigravityEnrollmentCheck.Inspect(Directory.CreateDirectory(Path.Combine(root, "seat-bad")).FullName, none, badPin)
                  .Findings.Single(f => f.Item == "client.pin").State == "fail" &&
              AntigravityEnrollmentCheck.DraftRecord(clean, "google-ai-pro", "google-account", "never", DateTimeOffset.Parse("2026-12-08T12:00:00Z"), badPin, Approvals) is null,
            "enrollment: a malformed pin fails the check and drafts nothing");
        check(AntigravityEnrollmentCheck.DraftRecord(clean, "google-ai-pro", "google-account", "never", DateTimeOffset.Parse("2026-12-08T12:00:00Z"),
                  Pin with { Version = "2.0.2" }, Approvals) is null,
            "draft record: a check that ran against another pin drafts nothing");
        check(typeof(AntigravityEnrollmentReport).GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).All(c => c.IsPrivate) &&
              typeof(AntigravityEnrollmentReport).GetMethod("<Clone>$") is null,
            "draft record: a report comes only from the check (private constructor, not a record, no `with` copies)");

        bool refused;
        string padded = Draft()[..^1] + new string(' ', AntigravityEnrollmentRecord.MaxBytes) + "}";
        try { AntigravityEnrollmentRecord.Parse(Encoding.UTF8.GetBytes(padded)); refused = false; } catch (InvalidDataException) { refused = true; }
        check(refused, "record: a valid record padded past 4096 bytes is refused");

        string spaced = Convert.ToBase64String(SHA512.HashData(Build)).Insert(40, " ");
        check(AntigravityPinCandidate.CheckManifest(Encoding.UTF8.GetBytes(Manifest("2.0.1", spaced)), "2.0.1", SHA512.HashData(Build)) == "invalid",
            "candidate: a base64 digest that is not exactly 88 characters (here with a space) is refused");
        string longer = Convert.ToBase64String([.. SHA512.HashData(Build), 0, 0]);
        check(longer.Length == 88 && AntigravityPinCandidate.CheckManifest(Encoding.UTF8.GetBytes(Manifest("2.0.1", longer)), "2.0.1", SHA512.HashData(Build)) == "invalid",
            "candidate: an 88-character base64 value of 66 bytes (the digest plus two) is refused, not truncated");

        BuildGuard(root, check);
    }

    // The csproj step that compiles the overnight sources into this package's namespace refuses a file that does not
    // declare exactly one `namespace PoeWin;` line. Runs the real task through MSBuild on synthetic files.
    static void BuildGuard(string root, Action<bool, string> check)
    {
        string? targets = null;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && targets is null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "src", "Poe.Providers.Google", "ReusedOvernightSources.targets")))
                targets = Path.Combine(d.FullName, "src", "Poe.Providers.Google", "ReusedOvernightSources.targets");
        if (targets is null) { check(false, "build guard: ReusedOvernightSources.targets not found above the test binary"); return; }
        string work = Directory.CreateDirectory(Path.Combine(root, "guard")).FullName;
        string project = Path.Combine(work, "guard.proj");
        File.WriteAllText(project, "<Project><Import Project=\"" + targets + "\" /><Target Name=\"Rewrite\">" +
            "<RewriteReusedNamespace Source=\"$(Source)\" Destination=\"$(MSBuildProjectDirectory)/out.cs\" Namespace=\"Poe.Providers.Google.Reused\" /></Target></Project>");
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
        string File1(string name, string text) { string p = Path.Combine(work, name); File.WriteAllText(p, text); return p; }
        bool good = Run(File1("good.cs", "using System;\nnamespace PoeWin;\ninternal static class A { }\n")) == 0 &&
            File.ReadAllText(Path.Combine(work, "out.cs")).Contains("namespace Poe.Providers.Google.Reused;\n", StringComparison.Ordinal);
        check(good, "build guard: a file with one `namespace PoeWin;` line is rewritten to this package's namespace");
        foreach (var (name, text) in new[] { ("two.cs", "namespace PoeWin;\nnamespace PoeWin;\n"), ("none.cs", "internal static class A { }\n"),
            ("other.cs", "namespace PoeWin;\nnamespace Other { }\n"), ("block.cs", "namespace PoeWin { }\n") })
            check(Run(File1(name, text)) != 0 && !File.Exists(Path.Combine(work, "out.cs")), "build guard: " + name + " is refused and nothing is written");
    }

    // ---- Review round 2: higher-ancestor links, the post-open re-check, constructors in the reflection scan ----
    static void Round3(string dir, Action<bool, string> check)
    {
        string root = Directory.CreateDirectory(Path.Combine(dir, "round3")).FullName;
        var assembly = typeof(AntigravityClientPin).Assembly;
        var ctorTakers = assembly.GetExportedTypes().SelectMany(t => t.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
            .Where(c => c.GetParameters().Any(p => p.ParameterType == typeof(AntigravityClientPin) || p.ParameterType == typeof(AntigravityApprovals)))
            .Select(c => c.DeclaringType!.Name).ToArray();
        check(ctorTakers.Length == 0, "reviewed pin: no public constructor accepts a pin or approval references (" + string.Join(",", ctorTakers) + ")");
        if (OperatingSystem.IsWindows()) return;
        string real = Directory.CreateDirectory(Path.Combine(root, "real", "a", "b")).FullName;
        string exe = Path.Combine(real, "agy.exe");
        File.WriteAllBytes(exe, Build);
        Directory.CreateSymbolicLink(Path.Combine(root, "inst"), Path.Combine(root, "real"));
        string high = Path.Combine(root, "inst", "a", "b", "agy.exe");
        check(AntigravityClientPin.CheckExecutable(high, Pin) == "antigravity.client-path",
            "path: a link three levels above the executable (not only its parent) is refused");
        // The route changes after the file is opened: the parent directory is swapped for a link to itself.
        string swapRoot = Directory.CreateDirectory(Path.Combine(root, "swap", "x")).FullName;
        string swapExe = Path.Combine(swapRoot, "agy.exe");
        File.WriteAllBytes(swapExe, Build);
        string moved = Path.Combine(root, "swap", "x-moved");
        using (var held = AntigravityClientPin.Hold(swapExe, Pin, out var why, () => { Directory.Move(swapRoot, moved); Directory.CreateSymbolicLink(swapRoot, moved); }))
            check(held is null && why == "antigravity.client-path", "path: a link swapped into the route after the file is opened is refused by the re-check");
        Directory.Delete(swapRoot); Directory.Move(moved, swapRoot);
        using (var again = AntigravityClientPin.Hold(swapExe, Pin, out var ok, () => { }))
            check(again is not null && ok is null, "path: with the route unchanged after opening, the same file is held");
    }
}
