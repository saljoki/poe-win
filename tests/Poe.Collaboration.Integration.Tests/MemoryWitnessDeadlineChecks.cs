using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Poe.Memory.Host;
using PoeWin;

internal static class MemoryWitnessDeadlineChecks
{
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(2);
    static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }

    sealed class ForwardOnlyStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    static void Check(bool passed, string description)
    {
        if (!passed) throw new InvalidOperationException("FAIL " + description);
        Console.WriteLine("PASS " + description);
    }

    static bool Refused(Action operation)
    {
        try { operation(); return false; }
        catch (InvalidOperationException ex) when (ex.Message == "Independent project memory witness unavailable or changed.") { return true; }
    }

    static async Task ReadAfterRelease(AzureBlobMemoryWitness witness)
    {
        // The timed-out worker still owns the adapter until its callback returns. Observe its
        // completion by admitting an ordinary read, without inspecting private state.
        using var watchdog = new CancellationTokenSource(Watchdog);
        while (Refused(() => witness.Read())) await Task.Delay(10, watchdog.Token);
    }

    static async Task OutstandingRead(bool blockCredential)
    {
        int credentials = 0, gets = 0, cancelledGets = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new Handler(async (_, token) =>
        {
            int call = Interlocked.Increment(ref gets);
            if (token.IsCancellationRequested) Interlocked.Increment(ref cancelledGets);
            if (!blockCredential && call == 1) { entered.SetResult(); await release.Task; }
            return new(HttpStatusCode.NotFound);
        });
        using var witness = new AzureBlobMemoryWitness("poefixture", "witness-check", Guid.NewGuid(), (_, _) =>
        {
            if (Interlocked.Increment(ref credentials) == 1 && blockCredential)
            {
                entered.SetResult();
                release.Task.GetAwaiter().GetResult(); // Noncooperating source blocks before it even returns a Task.
            }
            return Task.FromResult("fixture");
        }, transport, Deadline);

        string stage = blockCredential ? "credential" : "GET";
        try
        {
            var first = Task.Run(() => Refused(() => witness.Read()));
            await entered.Task.WaitAsync(Watchdog);
            Check(await first.WaitAsync(Watchdog), $"witness deadline releases the caller with an outstanding {stage}");
            var second = Task.Run(() => Refused(() => witness.Read()));
            Check(await second.WaitAsync(Deadline / 2) && credentials == 1 && gets == (blockCredential ? 0 : 1),
                $"busy witness refuses a second caller before its deadline without another credential or GET during an outstanding {stage}");
        }
        finally { release.TrySetResult(); }

        await ReadAfterRelease(witness);
        Check(credentials == 2 && gets == (blockCredential ? 1 : 2) && cancelledGets == 0,
            $"releasing the timed-out {stage} admits a fresh read without dispatching a cancelled GET");
    }

    static async Task CancelledWrite()
    {
        var lineage = Guid.NewGuid();
        var current = new MemoryCheckpoint(lineage, 0);
        var pending = new MemoryCheckpoint(lineage, 1, Guid.NewGuid(), MemoryCheckpointPhase.Pending, 0, null, Guid.NewGuid());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int credentials = 0, gets = 0, puts = 0;
        var transport = new Handler((request, _) =>
        {
            if (request.Method == HttpMethod.Put)
            {
                Interlocked.Increment(ref puts);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
            }
            Interlocked.Increment(ref gets);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"version":1,"lineage":"{{lineage}}","generation":0,"reservationId":null,"phase":"committed"}""")
            };
            response.Headers.ETag = new EntityTagHeaderValue("\"fixture\"");
            return Task.FromResult(response);
        });
        using var witness = new AzureBlobMemoryWitness("poefixture", "witness-check", Guid.NewGuid(), (_, _) =>
        {
            if (Interlocked.Increment(ref credentials) == 2)
            {
                entered.SetResult();
                release.Task.GetAwaiter().GetResult();
            }
            return Task.FromResult("fixture");
        }, transport, Deadline);
        try
        {
            var write = Task.Run(() => Refused(() => witness.Advance(current, pending)));
            await entered.Task.WaitAsync(Watchdog);
            Check(await write.WaitAsync(Watchdog) && gets == 1 && puts == 0,
                "witness write deadline releases the caller while the PUT credential is outstanding");
        }
        finally { release.TrySetResult(); }
        await ReadAfterRelease(witness);
        Check(credentials == 3 && gets == 2 && puts == 0, "a credential returned after the write deadline never dispatches the PUT");
    }

    static async Task MetadataLimit()
    {
        const int limit = 64 * 1024;
        var expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var json = $$"""{"resource":"https://storage.azure.com/","token_type":"Bearer","access_token":"fixture","expires_on":"{{expires}}"}""";
        int size = limit;
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ForwardOnlyStream(Encoding.ASCII.GetBytes(json.PadRight(size))))
        })));
        Task<string> GetToken() => new AzureBlobMemoryWitness.VmStorageCredential(client, TimeProvider.System, VmStorageCredentialChecks.PrincipalId)
            .GetAsync(AzureBlobMemoryWitness.TokenScope, default);
        Check(await GetToken() == "fixture", "VM identity accepts a valid streamed token response exactly 64 KiB long");
        size++;
        bool refused = false;
        try { await GetToken(); }
        catch (HttpRequestException) { refused = true; }
        Check(refused, "VM identity refuses the same valid streamed token response one byte above 64 KiB");
    }

    internal static async Task Run()
    {
        await OutstandingRead(blockCredential: true);
        await OutstandingRead(blockCredential: false);
        await CancelledWrite();
        await MetadataLimit();
    }
}
