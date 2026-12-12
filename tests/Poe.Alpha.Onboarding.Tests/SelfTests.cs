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
        }
        finally { Directory.Delete(scratch, true); }
        Console.WriteLine($"Alpha onboarding self-tests: {passed} passed");
        return 0;
    }

    // ---- package verification ----------------------------------------------------------------

    static string NewPackage(string scratch, Dictionary<string, string>? files = null, Func<string, string>? editSums = null)
    {
        string dir = Path.Combine(scratch, "pkg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        files ??= new() { ["PoeWin.exe"] = "exe-bytes", ["install/Install.ps1"] = "installer", ["install/Uninstall.ps1"] = "uninstaller" };
        var sb = new StringBuilder();
        foreach (var (path, content) in files)
        {
            string full = Path.Combine(dir, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
            sb.Append(Hex(Encoding.UTF8.GetBytes(content))).Append("  ").Append(path).Append('\n');
        }
        string sums = editSums is null ? sb.ToString() : editSums(sb.ToString());
        File.WriteAllBytes(Path.Combine(dir, PackageSums.SumsFile), Encoding.UTF8.GetBytes(sums));
        return dir;
    }

    static string SumsHash(string dir) => Hex(File.ReadAllBytes(Path.Combine(dir, PackageSums.SumsFile)));

    static void Expect(string dir, string code, string description, string? expected = "auto")
    {
        var r = PackageSums.Verify(dir, expected == "auto" ? SumsHash(dir) : expected);
        Check(!r.Trusted && r.Code == code, $"{description} (got {r.Code})");
    }

    static void Package(string scratch)
    {
        string good = NewPackage(scratch);
        var ok = PackageSums.Verify(good, SumsHash(good));
        Check(ok.Trusted && ok.Code == "trusted" && ok.Files == 3, "verify-package trusts an intact package whose SHA256SUMS hash matches the release page");
        Check(PackageSums.Verify(good, SumsHash(good).ToUpperInvariant()).Trusted, "the release-page hash may be typed in upper case");
        var unconfirmed = PackageSums.Verify(good, null);
        Check(!unconfirmed.Trusted && unconfirmed.Code == "identity.unconfirmed" && unconfirmed.SumsSha256 == SumsHash(good),
            "matching files without the release-page hash are not trusted, and the hash to compare is printed");
        Expect(good, "identity.mismatch", "a different release-page hash refuses", new string('0', 64));
        Expect(good, "identity.format", "a malformed release-page hash refuses", "abc");

        string tampered = NewPackage(scratch);
        File.WriteAllText(Path.Combine(tampered, "PoeWin.exe"), "evil");
        Expect(tampered, "package.hash", "a changed PoeWin.exe refuses even when SHA256SUMS itself is the trusted one");
        string tamperedScript = NewPackage(scratch);
        File.AppendAllText(Path.Combine(tamperedScript, "install", "Install.ps1"), "\n# extra");
        Expect(tamperedScript, "package.hash", "a changed installer script refuses");

        string extra = NewPackage(scratch);
        File.WriteAllText(Path.Combine(extra, "helper.dll"), "x");
        Expect(extra, "package.extra", "an unlisted file beside PoeWin.exe refuses");
        string extraNested = NewPackage(scratch);
        File.WriteAllText(Path.Combine(extraNested, "install", "Extra.ps1"), "x");
        Expect(extraNested, "package.extra", "an unlisted file in a subfolder refuses");
        string caseMismatch = NewPackage(scratch, new() { ["PoeWin.exe"] = "e" },
            s => s.Replace("PoeWin.exe", "poewin.exe"));
        Expect(caseMismatch, "payload.exe", "a listing that names poewin.exe instead of PoeWin.exe refuses");

        string missing = NewPackage(scratch);
        File.Delete(Path.Combine(missing, "install", "Uninstall.ps1"));
        Expect(missing, "package.missing-file", "a listed file that is missing refuses");

        string link = NewPackage(scratch);
        File.Delete(Path.Combine(link, "install", "Uninstall.ps1"));
        try
        {
            File.CreateSymbolicLink(Path.Combine(link, "install", "Uninstall.ps1"), Path.Combine(good, "install", "Uninstall.ps1"));
            Expect(link, "package.link", "a file that is a link refuses, even when its target matches");
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { Console.WriteLine("SKIP symbolic links need a privilege here"); }
        string linkDir = NewPackage(scratch);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(linkDir, "linked"), Path.Combine(good, "install"));
            Expect(linkDir, "package.link", "a folder link inside the package refuses");
            string outer = Path.Combine(scratch, "outer-link-" + Guid.NewGuid().ToString("N"));
            Directory.CreateSymbolicLink(outer, good);
            Expect(outer, "package.link", "a package folder that is itself a link refuses", SumsHash(good));
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { Console.WriteLine("SKIP symbolic links need a privilege here"); }

        foreach (var (bad, label) in new[] {
            ("../escape.txt", "a parent-folder path"), ("install/../PoeWin.exe", "a path that climbs back"),
            ("install/a..b", "a path with a double dot"), ("trail.", "a name ending in a dot") })
        {
            string dir = NewPackage(scratch, null, s => s + new string('a', 64) + "  " + bad + "\n");
            var r = PackageSums.Verify(dir, SumsHash(dir));
            Check(!r.Trusted && r.Code is "sums.path" or "sums.format", $"SHA256SUMS naming {label} refuses (got {r.Code})");
        }
        foreach (var (bad, label) in new[] {
            ("/etc/passwd", "an absolute path"), ("C:\\Windows\\x", "a drive path"), ("install\\Install.ps1", "a backslash path"),
            (".hidden", "a name starting with a dot"), ("a b", "a space in a name") })
        {
            string dir = NewPackage(scratch, null, s => s + new string('a', 64) + "  " + bad + "\n");
            Expect(dir, "sums.format", $"SHA256SUMS naming {label} refuses");
        }
        Expect(NewPackage(scratch, null, s => s + new string('a', 64) + "  SHA256SUMS\n"), "sums.path", "SHA256SUMS listing itself refuses");
        Expect(NewPackage(scratch, null, s => s + s.Split('\n')[0].Replace("PoeWin.exe", "POEWIN.EXE") + "\n"), "sums.duplicate",
            "a second listing of PoeWin.exe in another case refuses");
        Expect(NewPackage(scratch, null, s => s.ToUpperInvariant().Replace("POEWIN.EXE", "PoeWin.exe").Replace("INSTALL/INSTALL.PS1", "install/Install.ps1").Replace("INSTALL/UNINSTALL.PS1", "install/Uninstall.ps1")),
            "sums.format", "upper-case hashes in SHA256SUMS refuse");
        Expect(NewPackage(scratch, null, s => s.TrimEnd('\n')), "sums.format", "SHA256SUMS without its final newline refuses");
        Expect(NewPackage(scratch, null, s => s.Replace("\n", "\r\n")), "sums.format", "SHA256SUMS with Windows line endings refuses");
        Expect(NewPackage(scratch, null, s => "\uFEFF" + s), "sums.encoding", "SHA256SUMS with a byte-order mark refuses");
        Expect(NewPackage(scratch, null, s => "# comment\n" + s), "sums.format", "a comment line in SHA256SUMS refuses");
        Expect(NewPackage(scratch, null, s => s.Replace("  ", "\t")), "sums.format", "a tab separator refuses");
        Expect(NewPackage(scratch, null, s => "x" + s), "sums.format", "text before a hash refuses");
        Expect(NewPackage(scratch, null, s => s.Replace("PoeWin.exe\n", "PoeWin.exe extra\n")), "sums.format", "text after a path refuses");
        var star = NewPackage(scratch, null, s => s.Replace("  ", " *"));
        Check(PackageSums.Verify(star, SumsHash(star)).Trusted, "the binary-mode marker ' *' of sha256sum is accepted");
        string empty = NewPackage(scratch, new() { ["PoeWin.exe"] = "e" }, _ => "");
        Expect(empty, "sums.size", "an empty SHA256SUMS refuses");
        string invalidUtf8 = NewPackage(scratch);
        File.WriteAllBytes(Path.Combine(invalidUtf8, PackageSums.SumsFile), [0xff, 0xfe, 0x0a]);
        Expect(invalidUtf8, "sums.encoding", "SHA256SUMS that is not UTF-8 refuses");
        string big = NewPackage(scratch);
        File.WriteAllBytes(Path.Combine(big, PackageSums.SumsFile), new byte[PackageSums.MaxSumsBytes + 1]);
        Expect(big, "sums.size", "an oversized SHA256SUMS refuses");
        string tooMany = NewPackage(scratch, Enumerable.Range(0, PackageSums.MaxEntries + 1).ToDictionary(i => i == 0 ? "PoeWin.exe" : $"f{i}", i => "x"));
        Expect(tooMany, "sums.size", "more than 512 listed files refuses");
        string tooManyListed = NewPackage(scratch, new() { ["PoeWin.exe"] = "e" },
            s => s + string.Concat(Enumerable.Range(0, PackageSums.MaxEntries).Select(i => new string('a', 64) + "  f" + i + "\n")));
        Expect(tooManyListed, "sums.size", "a listing of more than 512 files refuses before the folder is read");

        Expect(NewPackage(scratch, new() { ["other.exe"] = "x" }), "payload.exe", "a package without PoeWin.exe refuses");
        Expect(NewPackage(scratch, new() { ["PoeWin.exe"] = "e", ["PoeWin.dll"] = "d" }), "payload.framework", "a listed framework-dependent PoeWin.dll refuses");
        Expect(NewPackage(scratch, new() { ["PoeWin.exe"] = "e", ["PoeWin.runtimeconfig.json"] = "{}" }), "payload.framework", "a listed runtimeconfig refuses");
        string unlistedDll = NewPackage(scratch);
        File.WriteAllText(Path.Combine(unlistedDll, "PoeWin.dll"), "d");
        Expect(unlistedDll, "payload.framework", "an unlisted PoeWin.dll on disk refuses as framework-dependent");

        Check(PackageSums.Verify("relative/pkg", null).Code == "package.path", "a relative package path refuses");
        Check(PackageSums.Verify(Path.Combine(scratch, "absent"), null).Code == "package.missing", "a missing package folder refuses");
        string noSums = NewPackage(scratch);
        File.Delete(Path.Combine(noSums, PackageSums.SumsFile));
        Check(PackageSums.Verify(noSums, null).Code == "sums.missing", "a package without SHA256SUMS refuses");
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

    static string Seat(string family, string consent = "2026-12-12T10:00:00Z", bool risk = true) =>
        $"{{\"Family\":\"{family}\",\"AgentId\":\"{Guid.Empty}\",\"AccountSid\":\"S-1-5-21-1-2-3-1001\",\"Executable\":\"C:\\\\x.exe\",\"ExecutableSha256\":\"{new string('c', 64)}\",\"OperatorConsentUtc\":\"{consent}\"" +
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
        var seats = R(basic + $",\"Seats\":[{Seat("claude")},{Seat("codex")}]}}");
        Check(seats.Valid && seats.Seats == 2 && seats.Families.SequenceEqual(["claude", "codex"]), "two consented seats are accepted");
        Check(!seats.Detail.Contains("S-1-5-21") && !seats.Detail.Contains("x.exe") && !seats.Detail.Contains("cccc"),
            "the report never prints seat SIDs, paths or hashes");
        Check(R(basic + $",\"Seats\":[{Seat("codex", risk: false)}]}}").Code == "config.risk", "a codex seat without its accepted risk refuses");
        Check(R(basic + $",\"Seats\":[{Seat("claude", "2026-12-13T10:00:00Z")}]}}").Code == "config.consent", "consent in the future refuses");
        Check(R(basic + $",\"Seats\":[{Seat("claude", "2026-12-12T10:00:00+00:00")}]}}").Code == "config.consent", "consent without Z refuses");
        Check(R(basic + $",\"Seats\":[{Seat("claude", "12/12/2026 10:00:00Z")}]}}").Code == "config.consent", "a regional date format refuses");
        Check(R(basic + $",\"Seats\":[{Seat("claude", "2026-12-12T10:00Z")}]}}").Code == "config.consent", "consent without seconds refuses, as in the host");
        Check(R(basic + $",\"Seats\":[{Seat("claude", "2026-12-12T10:00:00.123Z")}]}}").Valid, "consent with a fraction of a second is accepted, as in the host");
        Check(R(basic + $",\"Seats\":[{Seat("claude")},{Seat("claude")}]}}").Code == "config.seats", "a repeated seat family refuses");
        Check(R(basic + $",\"Seats\":[{Seat("claude").Replace("claude", "grok")}]}}").Code == "config.seats", "an unknown seat family refuses");
        Check(R(basic + $",\"Seats\":[{Seat("claude").Replace("\"Family\"", "\"Password\":\"x\",\"Family\"")}]}}").Code == "config.seats", "an unknown seat member refuses");
        Check(R(basic + $",\"ConfigVersion\":2,\"Features\":{{\"SyntheticRoom\":true}},\"Seats\":[{Seat("claude")}]}}").Code == "config.mixed", "seats with feature switches refuse");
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
        Check(found[0].Status == "PASS" && found[0].Detail.Contains(exeHash) && found[1].Status == "OWNER", "an installation reports its exe hash and asks for the trusted value");
        Check(Preflight.Installation(opts with { ExpectedExeSha256 = exeHash.ToUpperInvariant() }).Last().Status == "PASS", "the installed exe matching the package passes");
        Check(Preflight.Installation(opts with { ExpectedExeSha256 = new string('0', 64) }).Last().Status == "FAIL", "an installed exe that differs from the package fails");

        Check(Preflight.Clients(clients).Single().Status == "OWNER", "missing client folder is an owner step");
        var (family, rel, _) = Preflight.PinnedClients[0];
        string exe = Path.Combine(clients, rel.Replace('\\', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "not the pinned build");
        var clientFindings = Preflight.Clients(clients).ToList();
        Check(clientFindings.Single(f => f.Id == "clients." + family).Status == "FAIL", "a client that is not the pinned build fails");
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
            Check(Preflight.Port(port).Status == "WARN", "a port in use is reported");
        }
        finally { busy.Stop(); }
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int free = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Check(Preflight.Port(free).Status == "PASS", "a free port passes and is released again");
        Check(Preflight.Port(free).Status == "PASS", "the port check leaves the port free");

        var all = Preflight.Run(opts, Now);
        Check(all.All(f => f.Status is "PASS" or "FAIL" or "WARN" or "OWNER" or "SKIP"), "the full preflight runs offline with known statuses");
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
        var b = Evidence.Build(findings, new PackageSums.Result(true, "trusted", "x", new string('e', 64), 3), Now, "Microsoft Windows 10.0.26100 DESKTOP-7Q2", ids);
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
        var badSums = Evidence.Build([], new PackageSums.Result(false, "sums.format", "x", "not-a-hash", 0), Now, "os", ids);
        Check(badSums.Json.Contains("\"sumsSha256\": null"), "a package hash that is not a SHA-256 is not recorded");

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
