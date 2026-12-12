using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using PoeWin;

internal static class MemoryDeploymentChecks
{
    const string VmId = "a1111111-b222-c333-d444-eeeeeeeeeeee";
    const string Lineage = "b2222222-c333-d444-e555-ffffffffffff";
    const string Slot = "c3333333-d444-e555-f666-aaaaaaaaaaaa";
    const string PrincipalId = "d4444444-e555-f666-a777-bbbbbbbbbbbb";
    static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    static JsonObject Manifest() => new()
    {
        ["version"] = 1, ["deployment"] = "azure-vm-system-assigned", ["vmId"] = VmId,
        ["systemAssignedPrincipalId"] = PrincipalId, ["lineage"] = Lineage,
        ["account"] = "fixturestorage", ["container"] = "memory-fixture", ["slot"] = Slot,
        ["supervisedUtc"] = true, ["writersFenced"] = true, ["controlsOutsideContentRestore"] = true
    };

    static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }

    static void Refuses<T>(Action operation, string name) where T : Exception
    {
        try { operation(); }
        catch (T) { Check(true, name); return; }
        throw new Exception("FAIL " + name);
    }

    static async Task RefusesAsync<T>(Func<Task> operation, string name) where T : Exception
    {
        try { await operation().WaitAsync(Watchdog); }
        catch (T) { Check(true, name); return; }
        catch (TimeoutException ex) { throw new Exception("FAIL fixture watchdog expired: " + name, ex); }
        throw new Exception("FAIL " + name);
    }

    static DirectoryInfo PrivateChild(string path)
    {
        if (!OperatingSystem.IsWindows())
            return Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var directory = Directory.CreateDirectory(path);
        var acl = directory.GetAccessControl();
        acl.SetAccessRuleProtection(true, true);
        directory.SetAccessControl(acl);
        return directory;
    }

    internal static void ShareForCheck(FileSystemInfo item, Action check)
    {
        if (OperatingSystem.IsWindows())
        {
            FileSystemSecurity ReadAcl() => item is DirectoryInfo d ? d.GetAccessControl() : ((FileInfo)item).GetAccessControl();
            void WriteAcl(FileSystemSecurity acl)
            {
                if (item is DirectoryInfo d) d.SetAccessControl((DirectorySecurity)acl);
                else ((FileInfo)item).SetAccessControl((FileSecurity)acl);
            }
            var shared = ReadAcl();
            var original = shared.GetSecurityDescriptorBinaryForm();
            shared.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.Read, AccessControlType.Allow));
            WriteAcl(shared);
            try { check(); }
            finally
            {
                // SetAccessControl persists only sections marked as modified.
                var restore = ReadAcl();
                restore.SetSecurityDescriptorBinaryForm(original, AccessControlSections.Access);
                WriteAcl(restore);
            }
        }
        else
        {
            var original = File.GetUnixFileMode(item.FullName);
            File.SetUnixFileMode(item.FullName, original | UnixFileMode.GroupRead);
            try { check(); } finally { File.SetUnixFileMode(item.FullName, original); }
        }
    }

    static void RequireUnlinked(FileSystemInfo item, Func<ProjectMemoryDeployment> read)
    {
        string path = item.FullName, target = path + ".target";
        bool directory = item is DirectoryInfo;
        void Move(string from, string to)
        {
            if (directory) Directory.Move(from, to); else File.Move(from, to);
        }
        Move(path, target);
        try
        {
            try
            {
                if (directory) Directory.CreateSymbolicLink(path, target); else File.CreateSymbolicLink(path, target);
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && (ex is UnauthorizedAccessException ||
                ex is IOException && (ex.HResult & 0xffff) == 1314))
            {
                Console.WriteLine($"SKIP {item.Name} link check requires Windows symlink privilege");
                return;
            }
            Refuses<UnauthorizedAccessException>(() => read(), $"linked {item.Name} refuses even with a matching protected target");
        }
        finally
        {
            item.Refresh();
            if (item.LinkTarget != null)
            {
                if (directory) Directory.Delete(path); else File.Delete(path);
            }
            Move(target, path);
        }
    }

    static ProjectMemoryDeployment Enrollment(string root)
    {
        var file = new FileInfo(Path.Combine(root, "project-memory-enrollment.json"));
        string contentPath = Path.Combine(root, "project-memory-content"), controlPath = Path.Combine(root, "project-memory-control");
        void Write(string json)
        {
            File.WriteAllText(file.FullName, json);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        ProjectMemoryDeployment Read() => ProjectMemoryDeployment.Read(root);
        Refuses<FileNotFoundException>(() => Read(), "memory deployment requires an explicit enrollment");
        Check(!Directory.EnumerateFileSystemEntries(root).Any(), "reading a missing enrollment creates no files or directories");
        string valid = Manifest().ToJsonString();
        Write(valid);
        Refuses<DirectoryNotFoundException>(() => Read(), "content directory must already exist");
        var content = PrivateChild(contentPath);
        Refuses<DirectoryNotFoundException>(() => Read(), "control directory must already exist");
        var control = PrivateChild(controlPath);
        Write(valid.PadRight(4096));
        var deployment = Read();
        var previous = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = root;
            Refuses<InvalidDataException>(() => ProjectMemoryDeployment.Read("."), "relative root refuses even with valid enrollment");
        }
        finally { Environment.CurrentDirectory = previous; }
        VmStorageCredentialChecks.CheckHostSelector(deployment);
        Check(deployment.VmId == Guid.Parse(VmId) && deployment.Lineage == Guid.Parse(Lineage) && deployment.Slot == Guid.Parse(Slot) &&
            deployment.Account == "fixturestorage" && deployment.Container == "memory-fixture" &&
            deployment.ContentDirectory == contentPath && deployment.ControlDirectory == controlPath,
            "a protected 4096-byte enrollment binds the exact VM, lineage, blob and two storage directories");
        Check(deployment.SystemAssignedPrincipalId == Guid.Parse(PrincipalId),
            "enrollment preserves the distinct control-plane principal ID for the VM's system-assigned identity");
        Write(valid.PadRight(4097));
        Refuses<InvalidDataException>(() => Read(), "a 4097-byte enrollment refuses even when it is valid JSON");

        foreach (var field in Manifest().Select(p => p.Key))
        {
            var missing = Manifest(); missing.Remove(field); Write(missing.ToJsonString());
            Refuses<InvalidDataException>(() => Read(), $"missing enrollment field {field} refuses");
        }
        foreach (var field in new[] { "supervisedUtc", "writersFenced", "controlsOutsideContentRestore" })
        {
            var unconfirmed = Manifest(); unconfirmed[field] = false; Write(unconfirmed.ToJsonString());
            Refuses<InvalidDataException>(() => Read(), $"false {field} attestation refuses");
        }
        foreach (var (field, value) in new (string, JsonNode?)[]
        {
            ("version", 2), ("deployment", "default"), ("vmId", VmId.ToUpperInvariant()), ("lineage", Lineage.Replace("-", "")),
            ("systemAssignedPrincipalId", ""), ("systemAssignedPrincipalId", Guid.Empty.ToString("D")),
            ("systemAssignedPrincipalId", PrincipalId.ToUpperInvariant()), ("systemAssignedPrincipalId", PrincipalId.Replace("-", "")),
            ("slot", Guid.Empty.ToString("D")), ("account", "FixtureStorage"), ("container", "fixture--memory"),
            ("writersFenced", "true"), ("vmId", null), ("extra", "unused")
        })
        {
            var invalid = Manifest(); invalid[field] = value; Write(invalid.ToJsonString());
            Refuses<InvalidDataException>(() => Read(), $"invalid enrollment member {field}={value} refuses");
        }
        Write(valid.Insert(1, $"\"vmId\":\"{VmId}\","));
        Refuses<InvalidDataException>(() => Read(), "a duplicate VM pin refuses even when both values match");
        Write(valid.Replace("\"lineage\"", "\"Lineage\"", StringComparison.Ordinal));
        Refuses<InvalidDataException>(() => Read(), "mis-cased enrollment fields refuse");
        Write(valid);

        foreach (var item in new FileSystemInfo[] { new DirectoryInfo(root), file, content, control })
            ShareForCheck(item, () => Refuses<UnauthorizedAccessException>(() => Read(), $"shared memory enrollment path {item.Name} refuses"));
        foreach (var item in new FileSystemInfo[] { file, content, control }) RequireUnlinked(item, Read);
        return deployment;
    }

    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return send(request, token);
        }
    }

    sealed class ForwardStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    sealed class StreamedBody(Func<Stream, Task> write) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => write(stream);
    }

    static HttpResponseMessage Response(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StreamContent(new ForwardStream(Encoding.UTF8.GetBytes(body)))
    };

    static async Task Metadata(ProjectMemoryDeployment deployment)
    {
        if (!OperatingSystem.IsWindows())
            await RefusesAsync<PlatformNotSupportedException>(() => deployment.VerifyVmAsync(default),
                "the production VM verifier refuses non-Windows hosts before transport");
        bool correctRequest = false;
        using var good = new Handler((request, _) =>
        {
            correctRequest = request.Method == HttpMethod.Get && request.Content == null && request.Headers.Authorization == null &&
                request.RequestUri?.AbsoluteUri == "http://169.254.169.254/metadata/instance/compute/vmId?api-version=2021-02-01&format=text" &&
                request.Headers.TryGetValues("Metadata", out var values) && values.SequenceEqual(["true"]);
            return Task.FromResult(Response(VmId.ToUpperInvariant()));
        });
        await deployment.VerifyVmAsync(good, Watchdog, default);
        Check(correctRequest && good.Calls == 1, "VM verification sends one metadata-only GET to the fixed IMDS identity field and accepts matching UUID text");
        foreach (var (name, body, status) in new[]
        {
            ("different VM", Slot, HttpStatusCode.OK), ("partial response", VmId, HttpStatusCode.PartialContent),
            ("HTTP redirect", VmId, HttpStatusCode.Redirect), ("JSON string", $"\"{VmId}\"", HttpStatusCode.OK),
            ("trailing newline", VmId + "\n", HttpStatusCode.OK), ("short body", VmId[..35], HttpStatusCode.OK),
            ("UTF-8 byte order mark", "\uFEFF" + VmId, HttpStatusCode.OK)
        })
        {
            using var handler = new Handler((_, _) => Task.FromResult(Response(body, status)));
            await RefusesAsync<InvalidOperationException>(() => deployment.VerifyVmAsync(handler, Watchdog, default),
                $"VM verification refuses {name}");
            Check(handler.Calls == 1, $"VM verification issues no second request after {name}");
        }
        int excessChunks = 0;
        var enormous = new StreamedBody(async stream =>
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(VmId));
            var chunk = new byte[1024];
            for (int i = 0; i < 64; i++) { await stream.WriteAsync(chunk); excessChunks++; }
        });
        using var oversized = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = enormous }));
        await RefusesAsync<InvalidOperationException>(() => deployment.VerifyVmAsync(oversized, Watchdog, default),
            "VM verification refuses an oversized response without a declared length");
        Check(excessChunks == 0, "IMDS buffering stops at the 36-byte VM identity boundary before accepting another chunk");

        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await RefusesAsync<OperationCanceledException>(() => deployment.VerifyVmAsync(good, Watchdog, stopped.Token),
            "pre-cancelled VM verification preserves cancellation");
        Check(good.Calls == 1, "pre-cancelled VM verification sends no metadata request");

        foreach (var (callerStops, bodyStalls) in new[] { (false, false), (true, false), (false, true), (true, true) })
        {
            using var stop = new CancellationTokenSource();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stalled = new Handler(async (_, _) =>
            {
                if (bodyStalls)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamedBody(async stream =>
                    {
                        entered.SetResult();
                        await release.Task;
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(VmId));
                    }) };
                entered.SetResult();
                await release.Task;
                return Response(VmId);
            });
            string stage = bodyStalls ? "body" : "headers";
            var work = deployment.VerifyVmAsync(stalled, callerStops ? Watchdog : TimeSpan.FromMilliseconds(400), stop.Token);
            try
            {
                await entered.Task.WaitAsync(Watchdog);
                if (callerStops)
                {
                    stop.Cancel();
                    await RefusesAsync<OperationCanceledException>(() => work, $"VM verification preserves caller cancellation with stalled response {stage}");
                }
                else
                    await RefusesAsync<InvalidOperationException>(() => work, $"VM verification deadline returns with response {stage} still stalled");
                Check(stalled.Calls == 1 && !release.Task.IsCompleted, $"a VM check stopped while reading {stage} issues no second request");
            }
            finally { release.TrySetResult(); }
        }
    }

    internal static async Task Run()
    {
        string root = Integration.PrivateDirectory();
        try { await Metadata(Enrollment(root)); }
        finally { Directory.Delete(root, true); }
    }
}
