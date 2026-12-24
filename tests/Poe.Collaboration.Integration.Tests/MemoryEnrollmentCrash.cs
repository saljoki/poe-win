using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Poe.Memory.Host;
using PoeWin;

internal static partial class MemoryWitnessChecks
{
    static string EnrollmentGenesis(Guid lineage) => JsonSerializer.Serialize(new
    {
        version = 2, lineage, generation = 0, reservationId = (Guid?)null, phase = "committed",
        predecessorGeneration = (long?)null, predecessorReservationId = (Guid?)null, abandonmentId = (Guid?)null
    });

    // The parent retains the last accepted blob independently of the child and its SQLite files.
    internal static async Task EnrollmentChildAsync(Guid id, string stop)
    {
        var root = Path.Combine(Path.GetTempPath(), "poe-rooms-integration-" + id.ToString("N"));
        var deployment = ProjectMemoryDeployment.Read(root);
        var blob = new Store
        {
            ExpectedEndpoint = new Uri($"https://poefixture.blob.core.windows.net/witness-check/{deployment.Slot:N}.json"),
            Bytes = EnrollmentGenesis(deployment.Lineage)
        };
        using var transport = new HttpMessageInvoker(blob);
        var operations = new ProjectMemoryOperations((_, _) => Task.CompletedTask, d =>
            new AzureBlobMemoryWitness(d.Account, d.Container, d.Slot, (_, _) => Task.FromResult("fixture"),
                new CallbackHandler(async (request, ct) =>
                {
                    var response = await transport.SendAsync(request, ct);
                    // Stop before returning the response, including lost reservation and commit receipts.
                    if ((stop == "genesis" && blob.Requests == 1) ||
                        (request.Method == HttpMethod.Put && blob.Writes == (stop == "pending" ? 1 : 2)))
                    {
                        Console.WriteLine(blob.Bytes);
                        Console.Out.Flush();
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    return response;
                }), TimeSpan.FromSeconds(30)), TimeProvider.System);
        await RoomsPilot.ProvisionProjectMemoryAsync(root, operations);
        throw new InvalidOperationException("Provision escaped the crash barrier");
    }

    internal static async Task EnrollmentCrashAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        foreach (var stop in new[] { "genesis", "pending", "committed" })
        {
            var root = Integration.PrivateDirectory();
            try
            {
                var content = Path.Combine(root, ProjectMemoryDeployment.ContentFolder);
                var control = Path.Combine(root, ProjectMemoryDeployment.ControlFolder);
                MakePrivateDirectory(content);
                MakePrivateDirectory(control);
                WritePrivateJson(Path.Combine(root, "pilot.json"), new RoomsPilot.Options(true, 18742,
                    server.GetCertHashString(HashAlgorithmName.SHA256), peer.GetCertHashString(HashAlgorithmName.SHA256),
                    ConfigVersion: 2, Features: new(ProjectMemory: true)));
                WritePrivateJson(Path.Combine(root, ProjectMemoryDeployment.FileName), new
                {
                    version = 1, deployment = "azure-vm-system-assigned", vmId = Guid.NewGuid(),
                    systemAssignedPrincipalId = Guid.NewGuid(), lineage = Lineage, slot = Slot,
                    account = "poefixture", container = "witness-check",
                    supervisedUtc = true, writersFenced = true, controlsOutsideContentRestore = true
                });

                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true };
                if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(typeof(Integration).Assembly.Location);
                start.ArgumentList.Add("--enrollment-child");
                start.ArgumentList.Add(Path.GetFileName(root)["poe-rooms-integration-".Length..]);
                start.ArgumentList.Add(stop);
                using var child = Process.Start(start)!;
                string bytes;
                try
                {
                    bytes = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30))
                        ?? throw new InvalidOperationException("Enrollment exited before " + stop);
                    Check(!child.HasExited, "provision reached the " + stop + " barrier");
                }
                finally
                {
                    if (!child.HasExited) child.Kill();
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                Check(child.ExitCode != 0, "provision interrupted at " + stop);
                // On Windows a lock file can stay open for a moment after its process has ended, and the next start then refuses it.
                foreach (var path in new[] { content, control }.SelectMany(folder => Directory.GetFiles(folder, "*.lock")))
                    await ReleasedAsync(path);
                var blob = new Store { Bytes = bytes };
                using var storage = new HttpMessageInvoker(blob);
                var operations = new ProjectMemoryOperations((_, _) => Task.CompletedTask, d =>
                    new AzureBlobMemoryWitness(d.Account, d.Container, d.Slot, (_, _) => Task.FromResult("fixture"),
                        new CallbackHandler(storage.SendAsync), TimeSpan.FromSeconds(5)), TimeProvider.System);
                Task<int> Provision() => RoomsPilot.ProvisionProjectMemoryAsync(root, operations);
                async Task Reopen()
                {
                    using var mount = await operations.OpenAsync(root, MemoryOpenMode.Reopen, default);
                }
                if (stop == "genesis")
                {
                    Check(bytes == EnrollmentGenesis(Lineage), "first witness read left the independent genesis intact");
                    // Model the narrower pre-binding window after CreateNew and before SQLite initialization.
                    var empty = Path.Combine(content, "project-memory.sqlite");
                    using (File.Create(empty)) { }
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(empty, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    await RefuseMemoryOperation<InvalidOperationException>(Reopen, "unbound files refuse normal startup",
                        "Reopening project memory requires both enrolled databases");
                    await RefuseMemoryOperation<InvalidOperationException>(Provision, "unbound files prevent blind reprovision",
                        "New project memory enrollment requires two unused directories");
                    Check(blob.Bytes == EnrollmentGenesis(Lineage) && blob.Writes == 0, "both refusals preserve the original genesis");
                    foreach (var path in new[] { content, control })
                    {
                        var archive = path + ".preserved";
                        MakePrivateDirectory(archive);
                        foreach (var entry in Directory.GetFileSystemEntries(path))
                            File.Move(entry, Path.Combine(archive, Path.GetFileName(entry)));
                    }
                    Check(await Provision() == 0 && File.Exists(Path.Combine(content + ".preserved", "project-memory.sqlite")),
                        "preserved unbound attempt permits retry with original enrollment");
                }
                else
                {
                    using var doc = JsonDocument.Parse(bytes);
                    Check(doc.RootElement.GetProperty("phase").GetString() == stop, "independent witness retained " + stop);
                    await RefuseMemoryOperation<InvalidOperationException>(Provision, stop + " cannot be provisioned again");
                    Check(blob.Bytes == bytes && blob.Writes == 0, "refused provision preserves " + stop);
                }
                await Reopen();
                using var settled = JsonDocument.Parse(blob.Bytes!);
                Check(settled.RootElement.GetProperty("phase").GetString() == "committed" &&
                    settled.RootElement.GetProperty("generation").GetInt64() > 0 &&
                    settled.RootElement.GetProperty("lineage").GetGuid() == Lineage, "recovered original lineage after " + stop);
                var committed = blob.Bytes;
                await Reopen();
                Check(blob.Bytes == committed, "second reopen is stable after " + stop);
            }
            finally { Directory.Delete(root, true); }
        }
    }

    static async Task ReleasedAsync(string path)
    {
        for (int tries = 200; ; tries--)
        {
            try { using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return; }
            catch (IOException) when (tries > 0) { await Task.Delay(50); }
        }
    }
}
