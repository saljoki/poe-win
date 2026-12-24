using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Poe.Alpha.Onboarding;

internal static class SelfTests
{
    static int passed;

    static void Check(bool condition, string description)
    {
        if (!condition) throw new Exception("FAIL " + description);
        passed++;
        Console.WriteLine("PASS " + description);
    }

    static string Hex(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    public static int Run()
    {
        string scratch = Path.Combine(Path.GetTempPath(), "poe-alpha-onboarding-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            Package(scratch);
            Sanitising();
            Config();
            Machine(scratch);
            Bundles(scratch);
            GuideCommands.Run(scratch, Check);
        }
        finally { Directory.Delete(scratch, true); }
        Console.WriteLine($"Alpha onboarding self-tests: {passed} passed");
        return 0;
    }

    // ---- package verification ----------------------------------------------------------------

    static readonly string Rev = "0123456789abcdef0123456789abcdef01234567";

    // A representative #180 extraction: release.json, payload/PoeWin.exe, install scripts, docs.
    static string NewCandidate(string scratch, Action<Dictionary<string, object?>>? editManifest = null, bool perFile = true,
        Dictionary<string, string>? extraFiles = null)
    {
        string dir = Path.Combine(scratch, "cand-" + Guid.NewGuid().ToString("N"));
        var files = new Dictionary<string, string>
        {
            ["payload/PoeWin.exe"] = "exe-bytes", ["install/Install.ps1"] = "installer", ["install/Uninstall.ps1"] = "uninstaller",
            ["install/RoomSeats.ps1"] = "seats", ["install/Supervise.ps1"] = "supervise", ["README.md"] = "readme", ["docs/collaboration/alpha-host.md"] = "doc",
        };
        foreach (var (k, v) in extraFiles ?? []) files[k] = v;
        foreach (var (path, content) in files)
        {
            string full = Path.Combine(dir, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        var manifest = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1, ["version"] = "0.1-preview", ["status"] = "candidate", ["revision"] = Rev, ["runtime"] = "win-x64",
            ["sdkVersion"] = "10.0.100", ["payloadSha256"] = Hex(Encoding.UTF8.GetBytes("exe-bytes")),
        };
        if (perFile) manifest["files"] = files.ToDictionary(f => f.Key, f => Hex(Encoding.UTF8.GetBytes(f.Value)));
        editManifest?.Invoke(manifest);
        File.WriteAllText(Path.Combine(dir, "release.json"), System.Text.Json.JsonSerializer.Serialize(manifest) + "\n");
        return dir;
    }

    static void Expect(string dir, string code, string description, string revision = "", string version = "0.1-preview")
    {
        var r = CandidatePackage.Verify(dir, revision == "" ? Rev : revision, version);
        Check(!r.Trusted && r.Code == code, $"{description} (got {r.Code})");
    }

    static void Package(string scratch)
    {
        string good = NewCandidate(scratch);
        var ok = CandidatePackage.Verify(good, Rev, "0.1-preview");
        Check(ok.Trusted && ok.Code == "trusted" && ok.PerFileList && ok.PayloadSha256 == Hex(Encoding.UTF8.GetBytes("exe-bytes")),
            "a representative #180 extraction (release.json with files map, payload/PoeWin.exe, install/) is accepted for the expected revision and version");
        Expect(NewCandidate(scratch, perFile: false), "files.required", "a release.json without a files member refuses");
        Expect(NewCandidate(scratch, m => m["files"] = null), "files.required", "a null files map refuses");
        Expect(NewCandidate(scratch, m => m["packagingPowerShell"] = "7.4.6"), "manifest.member", "a member #180 no longer writes refuses");
        string noSupervise = NewCandidate(scratch);
        File.Delete(Path.Combine(noSupervise, "install", "Supervise.ps1"));
        Expect(noSupervise, "package.required", "a missing Supervise.ps1 refuses, as in #180");
        // Codex re-review 6314925814 finding 1: a changed installer with the files map removed must not be trusted.
        string strippedMap = NewCandidate(scratch, perFile: false);
        File.AppendAllText(Path.Combine(strippedMap, "install", "Install.ps1"), "# changed");
        var stripped = CandidatePackage.Verify(strippedMap, Rev, "0.1-preview");
        Check(!stripped.Trusted && stripped.Code == "files.required", $"a release.json without its files map is refused, even with a matching payload (got {stripped.Code})");
        var full = CandidatePackage.Verify(NewCandidate(scratch, perFile: true), Rev, "0.1-preview");
        Check(full.Trusted && full.Code == "trusted" && full.PerFileList, "a release.json with a per-file list is enforced and accepted when every file matches");

        Expect(good, "manifest.revision", "a different expected revision refuses", new string('2', 40));
        Expect(good, "expected.revision", "a short expected revision refuses", "1111111");
        Expect(good, "expected.revision", "an upper-case expected revision refuses", new string('A', 40));
        Expect(good, "manifest.version", "a different expected version refuses", Rev, "0.1-alpha");
        Expect(good, "expected.version", "an unknown expected version refuses", Rev, "0.1-PREVIEW");
        Expect(NewCandidate(scratch, m => m["revision"] = new string('2', 40)), "manifest.revision", "a manifest for another revision refuses");
        Expect(NewCandidate(scratch, m => m["revision"] = Rev.ToUpperInvariant()), "manifest.revision", "a manifest revision in another case refuses");
        Expect(NewCandidate(scratch, m => m["version"] = "0.1-alpha"), "manifest.version", "a manifest for another version refuses");
        Expect(NewCandidate(scratch, m => m["schemaVersion"] = "1"), "manifest.schema", "schemaVersion as a string refuses");
        string decimalSchema = NewCandidate(scratch);
        File.WriteAllText(Path.Combine(decimalSchema, "release.json"), File.ReadAllText(Path.Combine(decimalSchema, "release.json")).Replace("\"schemaVersion\":1,", "\"schemaVersion\":1.0,"));
        Expect(decimalSchema, "manifest.schema", "schemaVersion 1.0 refuses");
        Expect(NewCandidate(scratch, m => m["schemaVersion"] = 2), "manifest.schema", "schemaVersion 2 refuses");
        Expect(NewCandidate(scratch, m => m["status"] = "release"), "manifest.status", "a status other than candidate refuses");
        Expect(NewCandidate(scratch, m => m["runtime"] = "win-arm64"), "manifest.runtime", "another runtime refuses");
        Expect(NewCandidate(scratch, m => m["payloadSha256"] = Hex(Encoding.UTF8.GetBytes("exe-bytes")).ToUpperInvariant()), "manifest.payload", "an upper-case payload hash refuses");
        Expect(NewCandidate(scratch, m => m["extra"] = true), "manifest.member", "an unknown manifest member refuses");
        Expect(NewCandidate(scratch, m => m.Remove("status")), "manifest.status", "a missing status refuses");

        string tampered = NewCandidate(scratch);
        File.WriteAllText(Path.Combine(tampered, "payload", "PoeWin.exe"), "evil");
        Expect(tampered, "payload.hash", "a changed payload/PoeWin.exe refuses");
        Expect(NewCandidate(scratch, extraFiles: new() { ["payload/PoeWin.dll"] = "d" }), "payload.extra", "a framework-dependent PoeWin.dll in payload refuses");
        Expect(NewCandidate(scratch, extraFiles: new() { ["payload/helper.exe"] = "h" }), "payload.extra", "any other file in payload refuses");
        string rootExe = NewCandidate(scratch);
        File.Move(Path.Combine(rootExe, "payload", "PoeWin.exe"), Path.Combine(rootExe, "PoeWin.exe"));
        Expect(rootExe, "package.required", "a PoeWin.exe at the root instead of payload/ refuses");
        string noInstaller = NewCandidate(scratch);
        File.Delete(Path.Combine(noInstaller, "install", "Install.ps1"));
        Expect(noInstaller, "package.required", "a missing installer refuses");
        string noManifest = NewCandidate(scratch);
        File.Delete(Path.Combine(noManifest, "release.json"));
        Expect(noManifest, "manifest.missing", "a folder without release.json refuses");
        string dupManifest = NewCandidate(scratch);
        File.WriteAllText(Path.Combine(dupManifest, "release.json"), File.ReadAllText(Path.Combine(dupManifest, "release.json")).Replace("{\"schemaVersion\":1", "{\"schemaVersion\":1,\"status\":\"candidate\""));
        Expect(dupManifest, "manifest.json", "a repeated manifest member refuses");
        string bigManifest = NewCandidate(scratch);
        File.WriteAllBytes(Path.Combine(bigManifest, "release.json"), new byte[CandidatePackage.MaxManifestBytes + 1]);
        Expect(bigManifest, "manifest.size", "an oversized release.json refuses");

        string perFileTampered = NewCandidate(scratch, perFile: true);
        File.AppendAllText(Path.Combine(perFileTampered, "install", "RoomSeats.ps1"), "#x");
        Expect(perFileTampered, "files.hash", "with a per-file list, a changed installer script refuses");
        string perFileExtra = NewCandidate(scratch, perFile: true);
        File.WriteAllText(Path.Combine(perFileExtra, "install", "Extra.ps1"), "x");
        Expect(perFileExtra, "files.extra", "with a per-file list, an unlisted file refuses");
        string perFileMissing = NewCandidate(scratch, perFile: true);
        File.Delete(Path.Combine(perFileMissing, "docs", "collaboration", "alpha-host.md"));
        Expect(perFileMissing, "files.missing", "with a per-file list, a missing listed file refuses");
        foreach (var bad in new[] { "../x", "a/../b", "/abs", "C:/x", "a\\b", ".hidden", "trail.", "release.json" })
        {
            string d = NewCandidate(scratch, m => ((Dictionary<string, string>)m["files"]!)[bad] = new string('a', 64), perFile: true);
            Expect(d, "files.path", $"a per-file list naming an unsafe path refuses ({bad})");
        }
        Expect(NewCandidate(scratch, m => ((Dictionary<string, string>)m["files"]!)["readme.md"] = new string('a', 64), perFile: true), "files.duplicate",
            "a per-file list naming a path twice in different case refuses");
        Expect(NewCandidate(scratch, m => ((Dictionary<string, string>)m["files"]!)["README.md"] = new string('A', 64), perFile: true), "files.format",
            "a per-file hash in upper case refuses");
        Expect(NewCandidate(scratch, m => m["files"] = new[] { "x" }), "files.format", "a per-file list that is not an object refuses");

        string link = NewCandidate(scratch);
        try
        {
            File.Delete(Path.Combine(link, "install", "Uninstall.ps1"));
            File.CreateSymbolicLink(Path.Combine(link, "install", "Uninstall.ps1"), Path.Combine(good, "install", "Uninstall.ps1"));
            Expect(link, "package.link", "a file that is a link refuses");
            string linkDir = NewCandidate(scratch);
            Directory.CreateSymbolicLink(Path.Combine(linkDir, "linked"), Path.Combine(good, "docs"));
            Expect(linkDir, "package.link", "a folder link inside the candidate refuses");
            string outer = Path.Combine(scratch, "outer-" + Guid.NewGuid().ToString("N"));
            Directory.CreateSymbolicLink(outer, good);
            Expect(outer, "package.link", "a candidate folder that is itself a link refuses");
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { Console.WriteLine("SKIP symbolic links need a privilege here"); }

        var tooMany = Enumerable.Range(0, CandidatePackage.MaxFiles).ToDictionary(i => $"docs/f{i}.md", i => "x");
        Expect(NewCandidate(scratch, extraFiles: tooMany), "package.size", "more than 1024 files refuses");
        Check(CandidatePackage.Verify("relative/pkg", Rev, "0.1-preview").Code == "package.path", "a relative folder refuses");
        Check(CandidatePackage.Verify(Path.Combine(scratch, "absent"), Rev, "0.1-preview").Code == "package.missing", "a missing folder refuses");

        // Codex P2 (#185): package-controlled names never reach the message.
        string named = NewCandidate(scratch, perFile: true);
        File.WriteAllText(Path.Combine(named, "owner@example.com sk-ant-abcdefgh12345678.txt"), "x");
        var leak = CandidatePackage.Verify(named, Rev, "0.1-preview");
        Check(leak.Code == "files.extra" && !leak.Detail.Contains("example.com") && !leak.Detail.Contains("sk-ant"),
            "a refusal never repeats a file name from the package");
        string namedPayload = NewCandidate(scratch, extraFiles: new() { ["payload/owner@example.com.txt"] = "x" });
        Check(!CandidatePackage.Verify(namedPayload, Rev, "0.1-preview").Detail.Contains("example.com"), "a payload refusal never repeats a file name");

        Certificates(scratch);
    }

    sealed class RecordingSink : ITrustSink
    {
        public readonly List<byte[]> Added = [];
        public void Add(System.Security.Cryptography.X509Certificates.X509Certificate2 certificate) => Added.Add(certificate.RawData.ToArray());
    }

    static void Certificates(string scratch)
    {
        using var key = RSA.Create(2048);
        var req = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Poe Rooms local server", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var key2 = RSA.Create(2048);
        using var other = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Poe Rooms local server", key2, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        string der = Path.Combine(scratch, "server.cer"), pem = Path.Combine(scratch, "server.pem"), swapped = Path.Combine(scratch, "swapped.cer");
        File.WriteAllBytes(der, cert.RawData);
        File.WriteAllText(pem, cert.ExportCertificatePem());
        File.WriteAllBytes(swapped, other.RawData);
        string expected = Convert.ToHexString(SHA256.HashData(cert.RawData));
        Check(CertificateTrust.Check(der, expected).Match, "the exported DER certificate matches the value from the creating session");
        Check(CertificateTrust.Check(der, expected.ToLowerInvariant()).Match, "the value may be typed in lower case");
        Check(CertificateTrust.Check(pem, expected).Match, "a PEM export of the same certificate matches");
        var swap = CertificateTrust.Check(swapped, expected);
        Check(!swap.Match && swap.Code == "cert.mismatch", "a swapped certificate with the same subject is refused (mismatch)");
        Check(CertificateTrust.Check(der, new string('0', 64)).Code == "cert.mismatch", "a wrong expected value refuses");

        // Codex re-review 6314925814 finding 2: only the bytes that were checked are trusted.
        var sink = new RecordingSink();
        var swappedAfter = CertificateTrust.Trust(der, expected, sink, afterVerify: () => File.WriteAllBytes(der, other.RawData));
        Check(swappedAfter.Match && sink.Added.Count == 1 && sink.Added[0].SequenceEqual(cert.RawData) && !sink.Added[0].SequenceEqual(other.RawData),
            "a file swapped after the check is not what gets trusted: the verified in-memory certificate is");
        File.WriteAllBytes(der, cert.RawData);
        var refusedSink = new RecordingSink();
        Check(!CertificateTrust.Trust(swapped, expected, refusedSink).Match && refusedSink.Added.Count == 0, "a mismatching certificate is never handed to the trust store");
        Check(!CertificateTrust.Trust(der, "abc", refusedSink).Match && refusedSink.Added.Count == 0, "a malformed expected value trusts nothing");
        Check(CertificateTrust.Check(der, "abc").Code == "cert.expected", "a malformed expected value refuses");
        string junk = Path.Combine(scratch, "junk.cer");
        File.WriteAllText(junk, "not a certificate");
        Check(CertificateTrust.Check(junk, expected).Code == "cert.format", "a file that is not a certificate refuses");
        string cwd = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(scratch);
        try { Check(CertificateTrust.Check("server.cer", expected).Code == "cert.missing", "a relative path refuses even when the file exists"); }
        finally { Directory.SetCurrentDirectory(cwd); }
        string big = Path.Combine(scratch, "big.cer");
        File.WriteAllBytes(big, new byte[64 * 1024 + 1]);
        Check(CertificateTrust.Check(big, expected).Code == "cert.file", "an oversized file refuses");
    }

    // ---- sanitiser ----------------------------------------------------------------------------

    static void Sanitising()
    {
        string[] ids = ["ataw", "DESKTOP-7Q2", "CONTOSO"];
        string c(string s) => Sanitizer.Clean(s, ids);
        Check(c("mail owner@example.co.uk now") == "mail <email> now", "e-mail addresses are removed");
        Check(c(@"at C:\Users\someone\poe-win\x") == @"at C:\Users\<user>\poe-win\x", "a Windows profile folder name is removed");
        Check(c("/home/someone/x") == "/home/<user>/x", "a Linux home folder name is removed");
        Check(!c("Authorization: Bearer abc.def-ghi").Contains("abc.def"), "bearer tokens are removed");
        Check(c("password=hunter2 next") == "password=<redacted> next", "a password assignment is removed");
        Check(c("api_key: 'abc def'") == "api_key=<redacted>", "a quoted api key assignment is removed");
        Check(!c("TOKEN=xyz").Contains("xyz"), "secret-named assignments are caught in any case");
        Check(!c("key sk-ant-api03-abcdefgh12345").Contains("abcdefgh"), "Anthropic-style keys are removed");
        Check(!c("jwt eyJhbGciOi.eyJzdWIiOiIx.sig").Contains("eyJ"), "JWT-shaped tokens are removed");
        Check(!c("ghp_abcdefghijklmnopqrstu").Contains("ghp_abc"), "GitHub tokens are removed");
        Check(c("ghs_1234567_eyJhbGci.eyJpc3Mi.c2ln") == "<token>", "GitHub installation tokens are removed whole");
        Check(!c("AIzaSyA1234567890abcdefghijk").Contains("AIza"), "Google API keys are removed");
        Check(c("https://example.test/cb?code=secret#frag") == "https://example.test/cb?<query>", "URL query strings are removed");
        Check(c("blob " + new string('Q', 40)) == "blob <redacted>", "long opaque runs are removed");
        string sha = new string('a', 64), commit = new string('b', 40);
        Check(c("sha " + sha) == "sha " + sha, "a SHA-256 digest is kept");
        Check(c("sha " + sha.ToUpperInvariant()) == "sha " + sha.ToUpperInvariant(), "an upper-case version key is kept");
        Check(c("commit " + commit) == "commit " + commit, "a commit ID is kept");
        Check(c("user ataw on DESKTOP-7Q2 in contoso") == "user <name> on <name> in <name>", "user, machine and domain names are removed in any case");
        Check(c("watawa") == "watawa", "a name inside a longer word is left alone");
        Check(!c("a\u202Eb\u0007c").Any(ch => ch is '\u202E' or '\u0007'), "bidi and control characters are removed");
        Check(c(string.Join(" ", Enumerable.Repeat("word", 300))).Length == Sanitizer.MaxLength + 3, "free text is bounded");
        Check(c("hex " + new string('c', 48)) == "hex <redacted>", "a long hex run that is not a commit ID or SHA-256 is removed");
        Check(c("xataw ataw1 ataw") == "xataw ataw1 <name>", "a name is matched only as a whole word on both sides");
        Check(Sanitizer.Clean(null) == "", "null text becomes empty");
    }

    // ---- pilot.json shape --------------------------------------------------------------------

    static readonly string S = new('a', 64), O = new('b', 64);
    static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    static PilotConfigReport.Report R(string json) => PilotConfigReport.Read(Encoding.UTF8.GetBytes(json), Now);

    // The claude seat has 1 and 2 as its agent and provider, the codex seat 3 and 4.
    static string Id(int n) => $"{n}0000000-0000-4000-8000-000000000000";

    static string Seat(string family, string consent = "2026-12-12T10:00:00Z", bool risk = true) =>
        $"{{\"Family\":\"{family}\",\"AgentId\":\"{Id(family == "codex" ? 3 : 1)}\",\"ProviderId\":\"{Id(family == "codex" ? 4 : 2)}\",\"ModelId\":\"m\",\"AccountSid\":\"S-1-5-21-1-2-3-1001\",\"Executable\":\"C:\\\\clients\\\\{family}.exe\",\"ExecutableSha256\":\"{new string('c', 64)}\",\"OperatorConsentUtc\":\"{consent}\"" +
        (family == "codex" && risk ? ",\"AcceptedRisks\":[\"codex.apply_patch_reads\"]" : "") + "}";

    static void Config()
    {
        string basic = $"{{\"Enabled\":true,\"Port\":8741,\"ServerCertificate\":\"{S}\",\"OperatorCertificate\":\"{O}\"";
        var ok = R(basic + "}");
        Check(ok.Valid && ok.Port == 8741 && ok.OperatorPin == O, "the release.md example shape is accepted");
        Check(!ok.Detail.Contains(S) && !ok.Detail.Contains(O), "the report never prints a certificate pin");
        Check(R("{\"Enabled\":false}").Code == "config.disabled", "Enabled false reports Rooms as off");
        Check(R("{\"Enabled\":\"true\"}").Code == "config.enabled", "a quoted Enabled refuses");
        Check(R(basic.Replace("8741", "80") + "}").Code == "config.port", "a privileged port refuses");
        Check(R(basic.Replace("8741", "70000") + "}").Code == "config.port", "an out-of-range port refuses");
        Check(R(basic.Replace(O, S) + "}").Code == "config.pins", "the same certificate for server and operator refuses");
        Check(R(basic.Replace(O, S.ToUpperInvariant()) + "}").Code == "config.pins", "the same certificate in another case refuses");
        Check(R(basic.Replace(O, "bb") + "}").Code == "config.pins", "a short pin refuses");
        Check(R(basic.Replace("\"Enabled\"", "\"enabled\"") + "}").Code == "config.member", "member names are case-sensitive, as in the host");
        Check(R(basic + ",\"Extra\":1}").Code == "config.member", "an unknown member refuses");
        Check(R(basic + ",\"Port\":8742}").Code == "config.json", "a repeated member refuses");
        Check(R("[1]").Code == "config.json" && R("{").Code == "config.json", "malformed JSON refuses");
        Check(PilotConfigReport.Read(new byte[PilotConfigReport.MaxBytes + 1], Now).Code == "config.size", "more than 8 KiB refuses");
        Check(R(basic + ",\"Features\":{\"SyntheticRoom\":true}}").Code == "config.features", "Features without ConfigVersion 2 refuses");
        Check(R(basic + ",\"ConfigVersion\":3}").Code == "config.version", "an unknown ConfigVersion refuses");
        Check(R(basic + ",\"ConfigVersion\":2,\"Features\":{\"SyntheticRoom\":true}}").Valid, "the synthetic exercise is accepted");
        Check(R(basic + ",\"ConfigVersion\":2,\"Features\":{\"Artifacts\":true,\"SyntheticRoom\":true}}").Valid &&
              R(basic + ",\"ConfigVersion\":2,\"Features\":{\"SyntheticRoom\":true,\"Artifacts\":true}}").Valid, "synthetic with report is accepted in either order");
        Check(R(basic + ",\"ConfigVersion\":2,\"Features\":{\"SyntheticRoom\":true,\"ProjectMemory\":true}}").Code == "config.features", "an unsupported feature mix refuses");
        Check(R(basic + ",\"ConfigVersion\":2,\"Features\":{\"Telepathy\":true}}").Code == "config.features", "an unknown switch refuses");
        Check(R(basic + ",\"ConfigVersion\":2,\"Features\":{\"Tools\":1}}").Code == "config.features", "a non-boolean switch refuses");
        Check(R(basic + ",\"ConfigVersion\":2,\"Features\":{\"Tools\":false}}").Valid, "switches set to false are accepted");
        // HostFeatureChecks compares every combination with the host. These run where the host is not built.
        const string v2 = ",\"ConfigVersion\":2,\"Features\":";
        foreach (var extra in new[] { "Tools", "LiveSessions", "SavedSessions", "Connectors", "Engineering", "PersonalMemory" })
            Check(R(basic + v2 + $"{{\"SyntheticRoom\":true,\"{extra}\":true}}}}").Valid && R(basic + v2 + $"{{\"{extra}\":false}}}}").Valid &&
                  R(basic + v2 + $"{{\"{extra}\":true}}}}").Code == "config.features", $"{extra} is accepted beside SyntheticRoom and refused without it");
        Check(R(basic + v2 + "{\"Channels\":true}}").Valid && R(basic + v2 + "{\"Channels\":true,\"SyntheticRoom\":true}}").Code == "config.features", "Channels is accepted alone");
        string off = basic.Replace("true", "false");
        Check(R(off + "}").Code == "config.disabled" && R(off + v2 + "{\"SyntheticRoom\":true}}") is { Valid: true, Enabled: false } &&
              R(off + v2 + "{\"Tools\":true}}").Code == "config.features", "a host that is switched off still refuses switches it does not accept");
        // Codex #185 finding 2: #184's documented AlphaRoom profile.
        var alpha = R(basic + ",\"ConfigVersion\":2,\"Features\":{\"AlphaRoom\":true}}");
        Check(alpha.Valid && alpha.EnabledFeatures.SequenceEqual(["AlphaRoom"]) && alpha.Detail.Contains("#184"), "the #184 AlphaRoom profile is accepted and named");
        Check(R(basic + ",\"ConfigVersion\":2,\"Features\":{\"AlphaRoom\":true,\"SyntheticRoom\":false,\"Tools\":false}}").Valid, "AlphaRoom with other switches off is accepted");
        foreach (var other in new[] { "SyntheticRoom", "Artifacts", "ProjectMemory", "Tools", "LiveSessions" })
            Check(R(basic + $",\"ConfigVersion\":2,\"Features\":{{\"AlphaRoom\":true,\"{other}\":true}}}}").Code == "config.features", $"AlphaRoom with {other} on refuses");
        Check(R(basic + ",\"ConfigVersion\":2,\"Features\":{\"AlphaRoom\":true,\"SyntheticRoom\":true}}").Detail.Contains("AlphaRoom must be the only switch"),
            "the AlphaRoom conflict names the host's own rule");
        Check(R(basic + ",\"Features\":{\"AlphaRoom\":true}}").Code == "config.features", "AlphaRoom without ConfigVersion 2 refuses");
        Check(R(basic + $",\"ConfigVersion\":2,\"Features\":{{\"AlphaRoom\":true}},\"Seats\":[{Seat("claude")}]}}").Code == "config.mixed", "AlphaRoom with one live seat refuses");
        string pair = $",\"Seats\":[{Seat("claude")},{Seat("codex").Replace("1001", "1002")}]}}";
        Check(R(basic + v2 + "{\"AlphaRoom\":true}" + pair) is { Valid: true, Seats: 2 } both && both.Detail.Contains("cannot be used"), "AlphaRoom with one claude and one codex seat is accepted, and the seats are said to be unusable");
        Check(R(basic + v2 + "{\"AlphaRoom\":true}" + pair.Replace("1002", "1001")).Code == "config.mixed" &&
              R(basic + v2 + "{\"AlphaRoom\":true}" + pair.Replace(Id(1), "5f187d9b-7efd-48b5-a2de-d9f6e96f71a1")).Code == "config.mixed",
            "AlphaRoom refuses seats that share an account or use a synthetic agent's ID");
        Check(R(basic + ",\"ConfigVersion\":2,\"Features\":{\"AlphaRoom\":\"true\"}}").Code == "config.features", "a quoted AlphaRoom refuses");
        Check(R(basic + ",\"ConfigVersion\":2,\"Features\":{\"alpharoom\":true}}").Code == "config.features", "AlphaRoom is case-sensitive");
        Check(R(basic + ",\"ConfigVersion\":2,\"Features\":{\"AlphaRoom\":true}}").ServerPin == S, "the server pin is kept for the local trust lookup only");
        Check(!R(basic.Replace("8741", "9123") + "}").Detail.Contains("9123"), "the configured port never appears in the report");

        var seats = R(basic + $",\"Seats\":[{Seat("claude")},{Seat("codex")}]}}");
        Check(seats.Valid && seats.Seats == 2 && seats.Families.SequenceEqual(["claude", "codex"]), "two consented seats are accepted");
        Check(!seats.Detail.Contains("S-1-5-21") && !seats.Detail.Contains("clients") && !seats.Detail.Contains(Id(1)) && !seats.Detail.Contains("cccc"),
            "the report never prints seat SIDs, IDs, paths or hashes");
        Check(R(basic + $",\"Seats\":[{Seat("codex", risk: false)}]}}").Code == "config.risk", "a codex seat without its accepted risk refuses");
        // ActivationChecks in the seat runtime tests compares more lists with the host's own rule.
        Check(R(basic + $",\"Seats\":[{Seat("codex").Replace("reads\"]", "reads\",\"codex.other\"]")}]}}").Code == "config.risk", "a codex seat with a risk the host does not know refuses");
        Check(R(basic + $",\"Seats\":[{Seat("claude").Replace("}", ",\"AcceptedRisks\":[\"codex.apply_patch_reads\"]}")}]}}").Code == "config.risk", "a claude seat with the codex risk refuses");
        foreach (string member in new[] { "AgentId", "ProviderId", "ModelId", "AccountSid", "Executable", "ExecutableSha256" })
            Check(R(basic + $",\"Seats\":[{System.Text.RegularExpressions.Regex.Replace(Seat("claude"), $",\"{member}\":\"[^\"]*\"", "")}]}}") is { Code: "config.seats" } lost && lost.Detail.Contains("Paste the Seats fragment again"),
                $"a seat without {member} refuses");
        string codex = Seat("codex"), hash = new('c', 64), node = codex.Replace("codex.exe", "node.exe").Replace("\"ModelId\"", $"\"ScriptSha256\":\"{hash}\",\"ModelId\"");
        Check(R(basic + $",\"Seats\":[{Seat("claude")},{node}]}}").Valid, "a seat that starts a script with node.exe is accepted");
        foreach (var (what, damaged) in new[] {
            ("an ID that is not a GUID", codex.Replace(Id(3), "agent")), ("an empty ID", codex.Replace(Id(4), Guid.Empty.ToString())),
            ("a GUID in a form that the host does not read", codex.Replace(Id(3), Id(3).Replace("-", ""))), ("the same ID twice", codex.Replace(Id(4), Id(3))), ("an ID of the other seat", codex.Replace(Id(3), Id(2))),
            ("a cut hash", codex.Replace(hash, hash[1..])), ("a script hash that is not a text", node.Replace($"\"ScriptSha256\":\"{hash}\"", "\"ScriptSha256\":1")), ("an ID that is not a text", codex.Replace($"\"{Id(3)}\"", "3")) })
            Check(damaged != codex && R(basic + $",\"Seats\":[{Seat("claude")},{damaged}]}}").Code == "config.seats", $"a seat with {what} refuses");
        Check(R(basic + $",\"Seats\":[{Seat("claude", "2026-12-13T10:00:00Z")}]}}").Code == "config.consent", "consent in the future refuses");
        Check(R(basic + $",\"Seats\":[{Seat("claude", "")}]}}").Detail.Contains("Part E, step 7"), "a missing consent names the guide step that adds it");
        Check(R(basic + $",\"Seats\":[{Seat("claude", "2026-12-12T10:00:00+00:00")}]}}").Code == "config.consent", "consent without Z refuses");
        Check(R(basic + $",\"Seats\":[{Seat("claude", "12/12/2026 10:00:00Z")}]}}").Code == "config.consent", "a regional date format refuses");
        Check(R(basic + $",\"Seats\":[{Seat("claude", "2026-12-12T10:00Z")}]}}").Code == "config.consent", "consent without seconds refuses, as in the host");
        Check(R(basic + $",\"Seats\":[{Seat("claude", "2026-12-12T10:00:00.123Z")}]}}").Valid, "consent with a fraction of a second is accepted, as in the host");
        Check(R(basic + $",\"Seats\":[{Seat("claude")},{Seat("claude")}]}}").Code == "config.seats", "a repeated seat family refuses");
        Check(R(basic + $",\"Seats\":[{Seat("claude").Replace("claude", "grok")}]}}").Code == "config.seats", "an unknown seat family refuses");
        Check(R(basic + $",\"Seats\":[{Seat("claude").Replace("\"Family\"", "\"Password\":\"x\",\"Family\"")}]}}").Code == "config.seats", "an unknown seat member refuses");
        Check(R(basic + $",\"ConfigVersion\":2,\"Features\":{{\"SyntheticRoom\":true}},\"Seats\":[{Seat("claude")}]}}").Code == "config.mixed", "seats with feature switches refuse");

        // A mistake in Seats is reported while Rooms is still switched off, as it would be afterwards.
        foreach (var (what, list) in new[] {
            ("a codex seat without its accepted risk", Seat("codex", risk: false)), ("a consent in the future", Seat("claude", "2026-12-13T10:00:00Z")), ("no consent", Seat("claude", "")),
            ("a repeated family", Seat("claude") + "," + Seat("claude")), ("an unknown family", Seat("claude").Replace("claude", "grok")), ("a damaged hash", codex.Replace(hash, hash[1..])),
            ("an unknown member", Seat("claude").Replace("\"Family\"", "\"Password\":\"x\",\"Family\"")), ("something that is not a seat", "1") })
        {
            var (now, later) = (R(off + $",\"Seats\":[{list}]}}"), R(basic + $",\"Seats\":[{list}]}}"));
            Check(!now.Valid && !later.Valid && now.Code == later.Code && now.Detail == later.Detail, $"seats with {what} refuse while Rooms is switched off");
        }
        Check(R(off + ",\"Seats\":{}}").Code == "config.seats", "Seats that are not a list refuse while Rooms is switched off");
        Check(R(off + $",\"Seats\":[{Seat("claude")},{Seat("codex")}]}}") is { Valid: true, Code: "config.disabled", Enabled: false, Seats: 0, OperatorPin: null }, "good seats leave Rooms reported as switched off");
    }

    // ---- machine checks (offline parts) ----------------------------------------------------------

    static void Machine(string scratch)
    {
        string root = Path.Combine(scratch, "pf", "PoeWin"), clients = Path.Combine(scratch, "pf", "PoeClients");
        var opts = new PreflightOptions(root, clients, null);
        Check(Preflight.Installation(opts).Single().Status == "OWNER", "no installation is an owner step, not a failure");
        Directory.CreateDirectory(Path.Combine(root, "state"));
        Check(Preflight.Installation(opts).Single().Status == "FAIL", "a folder without the installation record fails");
        File.WriteAllText(Path.Combine(root, "state", "installation.id"), "PoeWin-v0");
        Check(Preflight.Installation(opts).Single() is { Id: "install.present", Status: "FAIL" }, "a different installation record fails");
        File.WriteAllText(Path.Combine(root, "state", "installation.id"), "PoeWin-v1");
        File.WriteAllText(Path.Combine(root, "state", "version"), "../../x");
        Check(Preflight.Installation(opts).Single() is { Id: "install.version", Status: "FAIL" } f && f.Detail.Contains("no valid version record"),
            "a version record that is not a hash fails before it is used as a path");
        string key = new('D', 64);
        File.WriteAllText(Path.Combine(root, "state", "version"), key);
        Check(Preflight.Installation(opts).Single().Status == "FAIL", "a version folder without PoeWin.exe fails");
        Directory.CreateDirectory(Path.Combine(root, key));
        File.WriteAllText(Path.Combine(root, key, "PoeWin.exe"), "installed");
        string exeHash = Hex(Encoding.UTF8.GetBytes("installed"));
        var found = Preflight.Installation(opts).ToList();
        Check(found[0].Status == "PASS" && found[0].Detail.Contains(exeHash) && found[1].Status == "OWNER" && found[1].Detail.Contains("verify-package"), "an installation reports its exe hash and asks for the value that verify-package printed");
        Check(Preflight.Installation(opts with { ExpectedExeSha256 = exeHash.ToUpperInvariant() }).Last().Status == "PASS", "the installed exe matching the package passes");
        Check(Preflight.Installation(opts with { ExpectedExeSha256 = new string('0', 64) }).Last().Status == "FAIL", "an installed exe that differs from the package fails");

        // An ordinary window is denied both files, and File.Exists reports that as absent.
        string unread = Path.Combine(scratch, "unread", "PoeWin");
        Directory.CreateDirectory(Path.Combine(unread, "state"));
        var ordinary = Preflight.Run(opts with { InstallRoot = unread, Elevated = false }, Now);
        var judged = ordinary.Where(f => f.Id.StartsWith("install.") || f.Id == "rooms.config").ToList();
        Check(judged.Select(f => f.Id).SequenceEqual(["install.present", "rooms.config"]) && judged.All(f => f.Status == "SKIP" && f.Detail.Contains("Run as administrator")),
            "without elevation the installation and the configuration are not judged, and the check says what it needs");
        Check(ordinary.Single(f => f.Id == "rooms.port") is { Status: "SKIP" } unknown && unknown.Detail.Contains("no port was read"), "without elevation no other port is tested in the place of the configured one");
        Check(ordinary.Where(f => f.Id.StartsWith("cert.")).All(f => f.Status == "SKIP" && f.Detail.Contains("was read")), "the certificate checks do not claim that there is no configuration");
        Check(Preflight.Installation(opts with { InstallRoot = Path.Combine(scratch, "none"), Elevated = false }).Single().Status == "OWNER", "a machine without an installation is still recognised without elevation");
        Operator();

        Check(Preflight.Clients(clients).Single() is { Status: "OWNER" } none && none.Detail.Contains("Part E, step 3"), "missing client folder is an owner step, with the guide's step");
        var (family, rel, _) = Preflight.PinnedClients[0];
        string exe = Path.Combine(clients, rel.Replace('\\', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "not the pinned build");
        var clientFindings = Preflight.Clients(clients).ToList();
        Check(clientFindings.Single(f => f.Id == "clients." + family).Status == "FAIL", "a client that is not the pinned build fails");
        Check(clientFindings.All(f => f.Detail.Contains("Part E, step 3")), "each open or failed client finding names the guide's step");
        Check(clientFindings.Single(f => f.Id == "clients.codex").Status == "OWNER", "a client not yet unpacked is an owner step");

        var env = Preflight.EnvironmentNames(["PATH", "openai_api_key", "GOOGLE_CLOUD_PROJECT", "HTTPS_PROXY", "ANTHROPIC_BASE_URL"]);
        Check(env.Status == "WARN" && env.Detail.Contains("OPENAI_API_KEY") && env.Detail.Contains("GOOGLE_CLOUD_PROJECT") &&
              env.Detail.Contains("HTTPS_PROXY") && env.Detail.Contains("ANTHROPIC_BASE_URL") && !env.Detail.Contains("PATH,"), "paid-route and proxy variable names are reported");
        Check(Preflight.EnvironmentNames(["PATH", "TEMP", "GOOGLEISH"]).Status == "PASS", "ordinary variables pass");
        Check(Preflight.EnvironmentNames(["AGY_ADC_AUTH"]).Status == "WARN" && Preflight.EnvironmentNames(["CODEX_API_KEY"]).Status == "WARN",
            "Antigravity and Codex key routes are reported");

        var busy = new TcpListener(IPAddress.Loopback, 0);
        busy.Start();
        try
        {
            int port = ((IPEndPoint)busy.LocalEndpoint).Port;
            var used = Preflight.Port(port);
            Check(used.Status == "WARN" && !used.Detail.Contains(port.ToString()), "a port in use is reported without its number (Codex #185 finding)");
            string Rooms(string? json)
            {
                string file = Path.Combine(root, "rooms", "pilot.json");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                if (json is null) File.Delete(file); else File.WriteAllText(file, json);
                return Preflight.Run(opts with { DefaultPort = port }, Now).Single(f => f.Id == "rooms.port").Status;
            }
            Check(Rooms("{\"Enabled\":true}") == "SKIP" && Rooms("{") == "SKIP" && Rooms("{\"Enabled\":false}") == "SKIP" && Rooms(null) == "WARN", "the default port is tested only without a pilot.json");
            Check(Rooms($"{{\"Enabled\":true,\"Port\":{port}}}") == "WARN", "the port of a refused file is still tested");
        }
        finally { busy.Stop(); }
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int free = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Check(Preflight.Port(free) is { Status: "PASS" } p && !p.Detail.Contains(free.ToString()), "a free port passes without its number and is released again");
        Check(Preflight.Port(free).Status == "PASS", "the port check leaves the port free");

        var all = Preflight.Run(opts, Now);
        Check(all.All(f => f.Status is "PASS" or "FAIL" or "WARN" or "OWNER" or "SKIP"), "the full preflight runs offline with known statuses");
    }

    // The guide never exports the operator's private key, so every way out is a new certificate.
    static void Operator()
    {
        using var key = RSA.Create(2048);
        System.Security.Cryptography.X509Certificates.X509Certificate2 Certificate(string usage)
        {
            var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Poe Rooms operator", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension([new(usage)], false));
            return request.CreateSelfSigned(Now.AddDays(-1), Now.AddDays(1));
        }
        using var good = Certificate("1.3.6.1.5.5.7.3.2");
        using var server = Certificate("1.3.6.1.5.5.7.3.1");
        using var bare = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(good.RawData);
        Check(Preflight.Operator(good, Now).Status == "PASS", "a dated client certificate with its private key passes");
        Finding[] bad = [Preflight.Operator(null, Now), Preflight.Operator(bare, Now), Preflight.Operator(server, Now), Preflight.Operator(good, Now.AddDays(2))];
        Check(bad.All(f => f.Status == "FAIL" && !f.Detail.Contains(".pfx") && f.Detail.Contains("Create it again (Guide: C3)")),
            "a certificate that is missing, has no private key, is no client certificate or is out of date is to be created again");
    }

    // ---- evidence ----------------------------------------------------------------------------

    static void Bundles(string scratch)
    {
        string[] ids = ["ataw", "DESKTOP-7Q2"];
        var findings = new List<Finding>
        {
            new("install.version", "PASS", @"C:\Users\ataw\x on DESKTOP-7Q2 owner@example.com token=abc " + new string('f', 64)),
            new("rooms.config", "OWNER", "No rooms\\pilot.json"),
        };
        var b = Evidence.Build(findings, new CandidatePackage.Result(true, "trusted", "x", new string('1', 40), "0.1-preview", new string('e', 64), true, 3), Now, "Microsoft Windows 10.0.26100 DESKTOP-7Q2", ids);
        Check(!b.Json.Contains("ataw") && !b.Summary.Contains("ataw") && !b.Json.Contains("DESKTOP-7Q2") &&
              !b.Json.Contains("owner@example.com") && !b.Json.Contains("abc"), "evidence removes user, machine, e-mail and secret values");
        Check(b.Json.Contains(new string('f', 64)) && b.Json.Contains(new string('e', 64)), "evidence keeps hashes");
        Check(b.Summary.StartsWith("READY SO FAR"), "owner steps make the verdict 'ready so far', not pass");
        Check(Evidence.Verdict([new("a", "PASS", ""), new("b", "FAIL", "")]).StartsWith("FAIL"), "any failure makes the verdict fail");
        Check(Evidence.Verdict([new("a", "PASS", ""), new("b", "WARN", "")]) == "PASS", "warnings alone do not fail");
        bool refused = false;
        try { Evidence.Build([new("user-ataw", "PASS", "x")], null, Now, "os", ids); }
        catch (InvalidOperationException) { refused = true; }
        Check(refused, "evidence that would still name the user is refused before writing");
        var odd = Evidence.Build([new("bad id\n", "PASS\u202E", "x")], null, Now, "os", ids);
        Check(odd.Json.Contains("\"invalid\"") && !odd.Summary.Contains('\u202E'), "ids and statuses outside the fixed alphabet are replaced");
        var badPkg = Evidence.Build([], new CandidatePackage.Result(false, "manifest.json", "x", "rev; rm", "v<script>", "not-a-hash", false, 0), Now, "os", ids);
        Check(badPkg.Json.Contains("\"payloadSha256\": null") && badPkg.Json.Contains("\"revision\": null") && badPkg.Json.Contains("\"version\": null"),
            "package values outside their fixed forms are not recorded");

        string outDir = Path.Combine(scratch, "evidence", "run1");
        Evidence.Write(outDir, b);
        Check(File.Exists(Path.Combine(outDir, "evidence.json")) && File.Exists(Path.Combine(outDir, "summary.txt")), "evidence is written to a new folder");
        bool again = false;
        try { Evidence.Write(outDir, b); } catch (IOException) { again = true; }
        Check(again && File.ReadAllText(Path.Combine(outDir, "summary.txt")) == b.Summary, "an existing evidence folder is never overwritten");
        bool relative = false;
        try { Evidence.Write("relative/out", b); } catch (ArgumentException) { relative = true; }
        Check(relative, "a relative evidence folder refuses");
    }
}
