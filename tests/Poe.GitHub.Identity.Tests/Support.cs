using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Poe.GitHub.Identity.Tests;

internal sealed class FakeTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) => send(request, cancellation);
}

internal sealed class Passing(HttpMessageHandler inner) : DelegatingHandler(inner);

// An answer that never ends and never says how long it is.
internal sealed class Endless : Stream
{
    public override int Read(byte[] buffer, int offset, int count) { buffer.AsSpan(offset, count).Fill((byte)' '); return count; }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

// The framework members a compiled assembly refers to ("Type.Member") and every string literal in it.
internal static class Compiled
{
    public static (HashSet<string> Calls, List<string> Text) Read(string path)
    {
        using var file = new PEReader(File.OpenRead(path));
        var metadata = file.GetMetadataReader();
        var calls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var handle in metadata.MemberReferences)
        {
            var member = metadata.GetMemberReference(handle);
            if (member.Parent.Kind == HandleKind.TypeReference)
                calls.Add(metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)member.Parent).Name) + "." + metadata.GetString(member.Name));
        }
        var text = new List<string>();
        for (var handle = MetadataTokens.UserStringHandle(1); !handle.IsNil; handle = metadata.GetNextHandle(handle)) text.Add(metadata.GetUserString(handle));
        return (calls, text);
    }
}

// A real kill in the middle of a write. The child opens the parent's store, starts a comment, and dies inside the request:
// before GitHub has done anything, or after it has and before the broker hears of it. The key goes in over standard input,
// so it is on no command line and in no file.
internal static class Crash
{
    public static async Task RunAsync(string point, string folder, Assignment work, RSA key)
    {
        string self = Environment.ProcessPath!, module = typeof(Crash).Assembly.Location;
        var start = new ProcessStartInfo(self) { RedirectStandardInput = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(module);
        foreach (string argument in new[] { "--crash", point, folder }) start.ArgumentList.Add(argument);
        using var child = Process.Start(start)!;
        await child.StandardInput.WriteAsync(JsonSerializer.Serialize(new[] { work.AssignmentId.ToString(), work.Digest, Convert.ToBase64String(key.ExportPkcs8PrivateKey()) }));
        child.StandardInput.Close();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await child.WaitForExitAsync(limit.Token);
        Check.That(child.ExitCode != 0, "the child finished its write instead of being killed");
    }

    public static async Task<int> ChildAsync(string point, string folder)
    {
        string[] input = JsonSerializer.Deserialize<string[]>(await Console.In.ReadToEndAsync())!;
        using var key = RSA.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(input[2]), out _);
        var clock = new FakeClock(new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero));
        var gitHub = new FakeGitHub(clock);
        var repository = new FakeRepository { Id = World.RepoId, FullName = World.Repo };
        gitHub.Repositories.Add(repository);
        var app = new FakeApp { Id = 9001, ClientId = "Iv23lipoecodex9001", Slug = "poe-codex", PublicKey = key, Bot = new(90010, "poe-codex[bot]", "Bot") };
        gitHub.Apps.Add(app);
        gitHub.Installations.Add(new() { Id = 9101, App = app, Account = "acme", Repositories = [World.RepoId], Permissions = new() { ["metadata"] = "read", ["issues"] = "write" } });
        Task<HttpResponseMessage?> Die(Seen seen)
        {
            if (seen.Method != "POST" || seen.App is null) return Task.FromResult<HttpResponseMessage?>(null);
            if (point == "after") File.WriteAllText(Path.Combine(folder, "effect"), JsonNode.Parse(seen.Body)!["body"]!.GetValue<string>());
            Process.GetCurrentProcess().Kill();
            Thread.Sleep(Timeout.Infinite);
            return null!;
        }
        if (point == "before") gitHub.Before = (seen, _) => Die(seen); else gitHub.After = (seen, _) => Die(seen);
        var keys = new FakeKeys();
        keys.Signers[World.Codex.ActorId] = new RsaAppKeySigner(key);
        using var broker = GitHubIdentityBroker.Open(new(true, [World.Owner.ActorId]), Path.Combine(folder, "identity.db"), keys, gitHub, clock);
        await broker.CommentAsync(World.Codex, new(Guid.Parse(input[0]), input[1], CommentTarget.Issue, "from the child"));
        return 0;
    }
}
