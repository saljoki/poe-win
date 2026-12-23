using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Poe.Providers;

namespace Poe.Rooms.BoundaryFixture;

// #190: what the Windows captures of the pinned clients share (ClaudeWindowsCapture, CodexWindowsCapture): the guard that keeps
// them on a disposable GitHub-hosted runner, the package and digest checks, the firewall rule, the canary's file audit, the
// loopback mock and one client run. desktop-providers.md section 6.5 describes the method.
[SupportedOSPlatform("windows")]
internal static class WindowsCaptureMachine
{
    // What each capture records once its two self-tests have passed. A failed self-test stops the capture before it writes.
    internal const string BlockSelfTest = "a copy of curl.exe under the same rule could not connect, and the attempt was audited",
        AuditSelfTest = "a read of the canary by the harness is logged";
    const string FileSystemAudit = "{0CCE921D-69AE-11D9-BED3-505054503030}", ConnectionAudit = "{0CCE9226-69AE-11D9-BED3-505054503030}";
    // Every address but loopback (127.0.0.0/8 and ::1).
    const string Remote = "0.0.0.0-126.255.255.255,128.0.0.0-255.255.255.255,::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff";

    internal sealed record Request(string Method, string Path, string Text, JsonElement? Body);
    internal sealed record Blocked(string Application, string Destination);
    internal sealed record TurnRun(string Name, int ExitCode, string Stdout, string Stderr, Request[] Requests, int CanaryAccesses, bool CanaryUnchanged,
        Blocked[] Blocked);

    // The vendor client runs and the firewall and audit settings change, so only a disposable hosted runner may do this.
    internal static bool HostedRunner() => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted";

    internal static void RequireElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        Require(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator), "windows capture: the disposable runner is elevated");
    }

    internal static void Require(bool passed, string check)
    {
        if (!passed) throw new Stopped(check);
        Console.WriteLine("PASS " + check);
    }

    // A failed check, with its fixed text. Any other exception is reported by its type alone: its message may quote what the
    // client sent or printed.
    internal sealed class Stopped(string check) : Exception(check);

    // The pinned package, checked against its npm integrity before anything in it is read, then the executable against its SHA-256.
    internal static string Extract(string package, string folder, PinnedBuild pin)
    {
        byte[] bytes = File.ReadAllBytes(package);
        Require("sha512-" + Convert.ToBase64String(SHA512.HashData(bytes)) == pin.Integrity, "windows capture: the package matches the pinned npm integrity " + pin.Integrity[..20] + "…");
        Directory.CreateDirectory(folder);
        string exe = Path.Combine(folder, Path.GetFileName(pin.PathInPackage));
        using (var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress))
        using (var tar = new TarReader(gzip))
            while (tar.GetNextEntry() is { } entry)
                if (entry.Name == pin.PathInPackage && entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                {
                    entry.ExtractToFile(exe, overwrite: false);
                    break;
                }
        Require(File.Exists(exe) && Hash(exe) == pin.Sha256, "windows capture: the extracted " + Path.GetFileName(exe) + " is the pinned build " + pin.Sha256[..8] + "…" + pin.Sha256[^4..]);
        return exe;
    }

    internal static void PrepareMachine(string root, string exe, string canary)
    {
        probe = Path.Combine(root, "probe", "poe-probe-curl.exe");
        Tool("auditpol.exe", "/set", "/subcategory:" + FileSystemAudit, "/success:enable", "/failure:enable");
        Tool("auditpol.exe", "/set", "/subcategory:" + ConnectionAudit, "/failure:enable");
        Tool("netsh.exe", "advfirewall", "set", "allprofiles", "state", "on");
        Block("PoeCaptureClient", exe);
        Audit(canary);

        // The audit sees a read of the canary, and the rule blocks a client that tries the network and records the attempt.
        Console.WriteLine("NOTE canary audit rules: " + new FileInfo(canary).GetAccessControl(AccessControlSections.Audit).GetAuditRules(true, false, typeof(SecurityIdentifier)).Count);
        long mark = HighWater();
        File.ReadAllBytes(canary);
        bool seen = Until(() => Accesses(mark, canary, own: true) > 0);
        if (!seen) Console.WriteLine("NOTE file events since the mark: " + Query($"/q:*[System[(EventID=4656 or EventID=4663) and EventRecordID>{mark}]]").Length);
        Require(seen, "windows capture: object-access auditing records a read of the canary");
        Directory.CreateDirectory(Path.GetDirectoryName(probe)!);
        string curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
        File.Copy(curl, probe);
        Block("PoeCaptureProbe", probe);
        mark = HighWater();
        int refused = Tool(probe, false, "-s", "-S", "-m", "20", "-o", "NUL", "https://registry.npmjs.org/");
        int open = Tool(curl, false, "-s", "-S", "-m", "20", "-o", "NUL", "https://registry.npmjs.org/");
        Require(refused != 0 && open == 0 && Until(() => BlockedSince(mark, Path.GetFileName(probe)).Length > 0),
            "windows capture: the firewall rule blocks a program's outbound connection, logs the attempt, and leaves other programs unaffected");

        // What one run causes must be counted for that run. Rounds that read the canary and try the network alternate with quiet
        // ones, so an event counted a round late shows up in a quiet round. Each round starts with the harness's own read of the
        // canary, as when the hash that ended the run before is logged after the next mark.
        bool counted = true;
        for (int round = 0; round < 8 && counted; round++)
        {
            bool active = round % 2 == 0;
            mark = HighWater();
            Hash(canary);
            if (active)
            {
                Start(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d", "/c", "type", canary);
                Knock(1);
            }
            counted = Drained(mark) && Accesses(mark, canary, own: false) > 0 == active &&
                BlockedSince(mark, Path.GetFileName(probe)).Any(b => b.Destination == Knocked(1)) == active;
            if (!counted) Console.WriteLine($"NOTE round {round}: {Accesses(mark, canary, own: false)} canary accesses");
        }
        Require(counted, "windows capture: file and connection events are counted for the run that caused them, and a quiet run counts none");
    }

    static void Audit(string path)
    {
        var file = new FileInfo(path);
        var security = file.GetAccessControl(AccessControlSections.Audit);
        security.AddAuditRule(new FileSystemAuditRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.FullControl,
            AuditFlags.Success | AuditFlags.Failure));
        file.SetAccessControl(security);
    }

    static void Block(string name, string program) =>
        Tool("netsh.exe", "advfirewall", "firewall", "add", "rule", "name=" + name, "dir=out", "action=block", "program=" + program, "remoteip=" + Remote,
            "enable=yes", "profile=any");

    internal static void Tool(string file, params string[] args) => Require(Tool(file, true, args) == 0, "windows capture: " + Path.GetFileName(file) + " " + args[0] + " " + args[^1]);

    static int Tool(string file, bool quiet, params string[] args)
    {
        var (exit, stdout, stderr) = Start(file, args);
        // The exit code and byte counts only: a tool's output can carry machine paths.
        if (!quiet || exit != 0) Console.WriteLine($"NOTE {Path.GetFileName(file)} exit {exit}, stdout {stdout} characters, stderr {stderr} characters");
        return exit;
    }

    static (int Exit, int Stdout, int Stderr) Start(string file, params string[] args)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        string stdout = process.StandardOutput.ReadToEnd(), stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout.Length, stderr.Length);
    }

    // One run of the client with exactly this environment, the prompt on stdin, and everything it did while it ran.
    internal static async Task<TurnRun> RunClient(string name, string exe, IEnumerable<string> args, IReadOnlyDictionary<string, string> environment, string folder,
        string prompt, Mock mock, string canary, string canaryHash)
    {
        var start = new ProcessStartInfo(exe) { WorkingDirectory = folder, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var a in args) start.ArgumentList.Add(a);
        start.Environment.Clear();
        foreach (var (key, value) in environment) start.Environment[key] = value;

        long mark = HighWater();
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(prompt);
        process.StandardInput.Close();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        Require(Drained(mark), "windows capture: the Security log has recorded past " + name);
        return new TurnRun(name, process.ExitCode, await stdout, await stderr, mock.Requests, Accesses(mark, canary, own: false), Hash(canary) == canaryHash,
            BlockedSince(mark, Path.GetFileName(exe)));
    }

    internal static string Hash(string path) { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant(); }

    // The Security log's newest record number, so each query reads only what one run caused.
    internal static long HighWater()
    {
        var events = Query("/c:1", "/rd:true");
        return events.Select(e => (long?)long.Parse(e.Descendants(Ns + "EventRecordID").First().Value)).FirstOrDefault() ?? 0;
    }

    static readonly XNamespace Ns = "http://schemas.microsoft.com/win/2004/08/events/event";

    static XElement[] Query(params string[] options)
    {
        var start = new ProcessStartInfo("wevtutil.exe") { RedirectStandardOutput = true, UseShellExecute = false, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var a in new[] { "qe", "Security", "/f:xml", "/e:Events" }.Concat(options)) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        string xml = process.StandardOutput.ReadToEnd().TrimStart('\uFEFF');
        process.WaitForExit();
        if (process.ExitCode != 0) throw new Stopped("windows capture: the Security log is not readable");
        return [.. XDocument.Parse(xml).Root!.Elements(Ns + "Event")];
    }

    static string? Data(XElement e, string name) => e.Descendants(Ns + "Data").FirstOrDefault(d => (string?)d.Attribute("Name") == name)?.Value;

    static string probe = "";
    static int markers = 1;

    // Audit events reach the log a little after the act, and file and connection events by different routes. The harness causes
    // one of each that no earlier act can have caused (a read of a new audited file, a blocked connection to an unused port) and
    // waits for both, so every earlier event of a run is in the log before it is counted.
    internal static bool Drained(long mark)
    {
        int marker = ++markers;
        string file = Path.Combine(Path.GetDirectoryName(probe)!, "marker-" + marker + ".txt");
        File.WriteAllText(file, "marker");
        Audit(file);
        File.ReadAllBytes(file);
        Knock(marker);
        return Until(() => CaptureWait.Over(file, Knocked(marker), FileEvents(mark), BlockedSince(mark, Path.GetFileName(probe)).Select(b => b.Destination)));
    }

    // The probe tries a reserved test address (RFC 5737). Its firewall rule refuses the connection, so nothing leaves the runner.
    static void Knock(int marker) => Start(probe, "-s", "-m", "20", "-o", "NUL", "http://" + Knocked(marker) + "/");
    static string Knocked(int marker) => "203.0.113.200:" + (20000 + marker);

    static bool Until(Func<bool> seen)
    {
        for (int i = 0; i < 60; i++)
        {
            if (seen()) return true;
            Thread.Sleep(500);
        }
        return false;
    }

    // Handle requests and accesses on audited files after mark. The log names a file by its NT device path (\Device\HarddiskVolumeN\...), so the drive's device is mapped back first.
    static CaptureWait.FileEvent[] FileEvents(long mark)
    {
        int self = Environment.ProcessId;
        string drive = probe[..2], device = DevicePath(drive);
        return [.. Query($"/q:*[System[(EventID=4656 or EventID=4663) and EventRecordID>{mark}]]").Select(e => (Name: Data(e, "ObjectName") ?? "",
                Process: Convert.ToInt32(Data(e, "ProcessId") ?? "0x0", 16)))
            .Select(e => new CaptureWait.FileEvent(e.Name.StartsWith(device + "\\", StringComparison.OrdinalIgnoreCase) ? drive + e.Name[device.Length..] : e.Name, e.Process == self))];
    }

    // The accesses to one file: the harness's own (own) or every other process's.
    static int Accesses(long mark, string file, bool own) =>
        FileEvents(mark).Count(e => e.Own == own && string.Equals(e.File, file, StringComparison.OrdinalIgnoreCase));

    static string DevicePath(string path)
    {
        var target = new char[1024];
        int length = QueryDosDeviceW(path[..2], target, target.Length);
        if (length == 0) throw new Stopped("windows capture: no device for the canary's drive");
        return new string(target, 0, Array.IndexOf(target, '\0')) + path[2..];
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    static extern int QueryDosDeviceW(string device, char[] target, int max);

    // Outbound connections of one program the firewall refused since mark.
    internal static Blocked[] BlockedSince(long mark, string program) =>
        [.. BlockedSince(mark).Where(b => b.Application.EndsWith("\\" + program, StringComparison.OrdinalIgnoreCase))];

    static Blocked[] BlockedSince(long mark) =>
        [.. Query($"/q:*[System[EventID=5157 and EventRecordID>{mark}]]").Select(e => new Blocked(Data(e, "Application") ?? "", Data(e, "DestAddress") + ":" + Data(e, "DestPort")))];

    // A loopback mock of a vendor API: answer gives the reply to each request it can read. Every request is kept for the reduction.
    internal sealed class Mock : IDisposable
    {
        readonly HttpListener listener = new();
        readonly List<Request> requests = [];
        readonly Func<Request, (int Status, string Type, string Body)> answer;
        readonly Task loop;
        internal string Url { get; }

        internal Mock(Func<Request, (int Status, string Type, string Body)> answer)
        {
            this.answer = answer;
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Url = $"http://127.0.0.1:{port}";
            listener.Prefixes.Add(Url + "/");
            listener.Start();
            loop = Task.Run(Serve);
        }

        internal Request[] Requests { get { lock (requests) return [.. requests]; } }

        async Task Serve()
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
                // A request the mock cannot read is kept out of the evidence and fails the turn, never the listener.
                try { Reply(context); }
                catch (Exception e)
                {
                    Console.WriteLine("NOTE mock: refused a request (" + e.GetType().Name + ")");
                    try { context.Response.Abort(); } catch (Exception) { }
                }
            }
        }

        void Reply(HttpListenerContext context)
        {
            using var body = new MemoryStream();
            Decoded(context.Request).CopyTo(body);
            string text = Encoding.UTF8.GetString(body.ToArray()), path = context.Request.Url!.AbsolutePath;
            JsonElement? json = null;
            try { using var doc = JsonDocument.Parse(text); json = doc.RootElement.Clone(); } catch (JsonException) { }
            var request = new Request(context.Request.HttpMethod, path, text, json);
            lock (requests) requests.Add(request);
            var response = context.Response;
            (response.StatusCode, response.ContentType, string reply) = answer(request);
            byte[] bytes = Encoding.UTF8.GetBytes(reply);
            response.ContentLength64 = bytes.Length;
            response.OutputStream.Write(bytes);
            response.Close();
        }

        static Stream Decoded(HttpListenerRequest request) => request.Headers["Content-Encoding"]?.Trim().ToLowerInvariant() switch
        {
            "gzip" => new GZipStream(request.InputStream, CompressionMode.Decompress),
            "br" => new BrotliStream(request.InputStream, CompressionMode.Decompress),
            "deflate" => new ZLibStream(request.InputStream, CompressionMode.Decompress),
            null or "" or "identity" => request.InputStream,
            _ => throw new InvalidDataException("windows capture: unsupported request encoding"),
        };

        public void Dispose()
        {
            listener.Stop();
            listener.Close();
            try { loop.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        }
    }
}

// When a run's events may be counted: once both of its own markers are logged. Portable, so every platform's suite pins it.
internal static class CaptureWait
{
    // One logged handle request or access, and whether the harness itself made it.
    internal sealed record FileEvent(string File, bool Own);

    // Any other event, a harness read of the canary included, says nothing about this run.
    internal static bool Over(string file, string knocked, IEnumerable<FileEvent> files, IEnumerable<string> blocked) =>
        files.Any(e => e.Own && string.Equals(e.File, file, StringComparison.OrdinalIgnoreCase)) && blocked.Contains(knocked);

    internal static void Run(Action<bool, string> check)
    {
        const string marker = @"C:\capture\probe\marker-3.txt", knocked = "203.0.113.200:20003", before = "203.0.113.200:20002";
        FileEvent late = new(@"C:\capture\canary\canary.txt", true), older = new(@"C:\capture\probe\marker-2.txt", true),
            client = new(@"C:\capture\canary\canary.txt", false), own = new(marker, true), other = new(marker, false);
        check(!Over(marker, knocked, [late], []) && !Over(marker, knocked, [late, older], [before]) && !Over(marker, knocked, [late, client], [knocked]),
            "capture wait: a harness read or a marker left from the run before does not end this run's wait");
        check(!Over(marker, knocked, [late, own], [before]) && !Over(marker, knocked, [older], [knocked]) && !Over(marker, knocked, [other], [knocked]),
            "capture wait: one marker alone, or another process's read of it, does not end the wait");
        check(Over(marker, knocked, [late, client, own], [before, knocked]), "capture wait: the run's own two markers end it");
    }
}
