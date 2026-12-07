using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Poe.Contracts;
using Poe.Memory.Host;
using PoeWin;

internal static class MemoryWitnessChecks
{
    static readonly Guid Slot = Guid.NewGuid(), Lineage = Guid.NewGuid();
    static readonly MemoryCheckpoint Genesis = new(Lineage, 0);
    static readonly string Initial = $$"""{"version":1,"lineage":"{{Lineage}}","generation":0,"reservationId":null,"phase":"committed"}""";
    static readonly Uri Endpoint = new($"https://poefixture.blob.core.windows.net/witness-check/{Slot:N}.json");

    sealed class Store : HttpMessageHandler
    {
        public string? Bytes = Initial;
        public string Tag = "\"a\"";
        public bool Race, LosePut, Chunked, Disposed;
        public int Requests, Writes;
        public long? DeclaredLength;
        public HttpStatusCode? GetStatus, PutStatus;
        public EntityTagHeaderValue? ServedTag = new("\"a\"");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            if (request.RequestUri != Endpoint || request.Headers.Authorization?.ToString() != "Bearer fixture" ||
                !request.Headers.Contains("x-ms-date") || !request.Headers.Contains("x-ms-version"))
                throw new InvalidOperationException("unexpected fixture target or credential");
            if (request.Method == HttpMethod.Get)
            {
                if (Bytes is null) return new(HttpStatusCode.NotFound);
                var data = Encoding.UTF8.GetBytes(Bytes);
                var response = new HttpResponseMessage(GetStatus ?? HttpStatusCode.OK)
                {
                    Content = Chunked ? new StreamContent(new ForwardStream(data)) : new ByteArrayContent(data)
                };
                if (DeclaredLength.HasValue) response.Content.Headers.ContentLength = DeclaredLength;
                response.Headers.ETag = ServedTag;
                return response;
            }
            if (request.Method != HttpMethod.Put || request.Headers.GetValues("x-ms-blob-type").Single() != "BlockBlob") throw new InvalidOperationException();
            if (Race) { Race = false; Tag = "\"raced\""; ServedTag = new(Tag); }
            if (request.Headers.IfMatch.SingleOrDefault()?.Tag != Tag || Bytes == null)
                return new(HttpStatusCode.PreconditionFailed);
            if (PutStatus.HasValue) return new(PutStatus.Value);
            Writes++;
            Bytes = await request.Content!.ReadAsStringAsync(ct);
            Tag = "\"" + Writes + "\"";
            ServedTag = new(Tag);
            if (LosePut) throw new HttpRequestException("private diagnostic fixture");
            return new(HttpStatusCode.Created);
        }

        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }

    sealed class ForwardStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    sealed class ExportAuthority : IMemoryAuthority
    {
        public readonly Guid Session = Guid.NewGuid();
        readonly OperatorGrant grant = new(Guid.NewGuid(), new(Guid.NewGuid()), new Room(Guid.NewGuid(),
            Guid.NewGuid(), "export", RoomMode.Roundtable, RoomState.Running, 1, DateTimeOffset.UtcNow,
            [new(Guid.NewGuid(), "author"), new(Guid.NewGuid(), "reviewer")], RoomLimits.Pilot,
            Classification.Restricted, "fixture-v1", Visibility.Room, [Guid.NewGuid()]), Classification.Restricted);
        public OperatorGrant? ResolveOperator(Guid session, OperatorAction action) =>
            session == Session && action == OperatorAction.Export ? grant : null;
        public TurnGrant? ResolveTurn(Guid turn) => null;
    }

    static AzureBlobMemoryWitness Make(Store store) => new("poefixture", "witness-check", Slot,
        (scope, _) => scope == "https://storage.azure.com/.default" ? Task.FromResult("fixture") : throw new InvalidOperationException(),
        store, TimeSpan.FromSeconds(2));

    static void Check(bool result, string name)
    {
        if (!result) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }

    static void Refused(Action action, string name)
    {
        try { action(); }
        catch (InvalidOperationException error) when (error.Message == "Independent project memory witness unavailable or changed.")
        { Check(true, name); return; }
        throw new InvalidOperationException("Expected witness refusal: " + name);
    }

    sealed class CallbackHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    static void VerifyTransportAndCredentials()
    {
        using var handler = AzureBlobMemoryWitness.PrivateTransport();
        Check(!handler.AllowAutoRedirect && !handler.UseProxy && !handler.UseCookies, "the production handler disables redirects, proxies and cookies");
        foreach (var (slot, wait) in new[] { (Guid.Empty, TimeSpan.FromSeconds(2)), (Slot, TimeSpan.Zero), (Slot, TimeSpan.FromSeconds(31)) })
        {
            try { using var invalid = new AzureBlobMemoryWitness("poefixture", "witness-check", slot, (_, _) => Task.FromResult("fixture"), new Store(), wait); }
            catch (ArgumentException) { Check(true, "invalid slot or deadline refuses enrollment"); continue; }
            throw new InvalidOperationException("invalid slot or deadline accepted");
        }
        foreach (var token in new[] { "", " ", "invalid token", "bad\nheader", new string('a', 32769), "é" })
        {
            var store = new Store();
            using var witness = new AzureBlobMemoryWitness("poefixture", "witness-check", Slot, (_, _) => Task.FromResult(token), store, TimeSpan.FromSeconds(2));
            Refused(() => witness.Read(), "malformed token refused");
            Check(store.Requests == 0, "invalid bearer never reaches transport");
        }

        foreach (bool atCredential in new[] { true, false })
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var transport = new CallbackHandler(async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task; // Deliberately disregards cancellation.
                return new(HttpStatusCode.NotFound);
            });
            using var witness = new AzureBlobMemoryWitness("poefixture", "witness-check", Slot, (_, _) =>
            {
                if (atCredential) { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); }
                return Task.FromResult("fixture");
            }, transport, TimeSpan.FromMilliseconds(400));
            var call = Task.Run(() => Refused(() => witness.Read(), "a blocking source or uncancellable transport is deadline bounded"));
            try
            {
                entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                call.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            }
            finally { release.TrySetResult(); }
        }

        bool correctRequest = false;
        string resource = "https://storage.azure.com/", kind = "Bearer";
        var status = HttpStatusCode.OK;
        using var client = new HttpClient(new CallbackHandler((request, _) =>
        {
            correctRequest = request.Method == HttpMethod.Get && request.Headers.GetValues("Metadata").Single() == "true" &&
                request.RequestUri!.AbsoluteUri == "http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fstorage.azure.com%2F";
            var json = $$"""{"resource":"{{resource}}","token_type":"{{kind}}","access_token":"fixture"}""";
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json) });
        }));
        string Get() => AzureBlobMemoryWitness.GetVmStorageToken(client, "https://storage.azure.com/.default", default).GetAwaiter().GetResult();
        Check(Get() == "fixture" && correctRequest, "VM identity requests the Storage resource only at the fixed metadata endpoint");
        correctRequest = false;
        Refused(() => AzureBlobMemoryWitness.GetVmStorageToken(client, "other", default).GetAwaiter().GetResult(), "VM identity rejects an unenrolled credential scope");
        Check(!correctRequest, "unsupported scope sends no metadata request");
        status = HttpStatusCode.BadRequest;
        Refused(() => Get(), "unsuccessful token status refuses even with a valid body");
        status = HttpStatusCode.OK;
        kind = "Other";
        Refused(() => Get(), "VM identity requires a bearer token");
        kind = "Bearer";
        resource = "https://other.invalid/";
        Refused(() => Get(), "VM identity refuses a token for another resource");
    }

    internal static void Run()
    {
        var store = new Store();
        using var witness = Make(store);
        var pending = new MemoryCheckpoint(Lineage, 1, Guid.NewGuid(), MemoryCheckpointPhase.Pending);
        var committed = pending with { Phase = MemoryCheckpointPhase.Committed };
        Check(witness.Read() == Genesis, "enrolled private blob contains the committed genesis");
        witness.Advance(Genesis, pending);
        Check(witness.Read() == pending && store.Writes == 1, "reservation persists generation, unique ID and pending phase");
        witness.Advance(pending, committed);
        Check(witness.Read() == committed && store.Writes == 2, "conditional finalization preserves the exact reservation ID");
        Refused(() => witness.Advance(Genesis, pending), "stale checkpoint cannot replace the current witness");
        Refused(() => witness.Advance(committed, Genesis), "committed generation cannot rewind");
        string trustedBytes = store.Bytes!, trustedTag = store.Tag;
        foreach (var invalid in new[] { Initial, trustedBytes.Replace(Lineage.ToString(), Guid.NewGuid().ToString()),
            trustedBytes.Replace(pending.ReservationId!.Value.ToString(), Guid.NewGuid().ToString()), trustedBytes.Replace("committed", "pending") })
        {
            var history = new Store { Bytes = trustedBytes, ServedTag = new(trustedTag) };
            using var observer = Make(history);
            Check(observer.Read() == committed, "reader observes the committed checkpoint");
            history.Bytes = invalid;
            history.ServedTag = new("\"other-version\"");
            Refused(() => observer.Read(), "a backwards or divergent observation stops the live witness");
            history.Bytes = trustedBytes;
            history.ServedTag = new(trustedTag);
            Refused(() => observer.Read(), "later observations cannot reinstate a rewound live witness");
        }
        var contention = new Store { Race = true };
        using (var competing = Make(contention))
        {
            Refused(() => competing.Advance(Genesis, pending), "ETag conflict between read and put refuses");
            Check(contention.Bytes == Initial && contention.Writes == 0, "ETag race causes no overwrite");
        }
        var ambiguous = new Store { LosePut = true };
        using (var recovering = Make(ambiguous))
        {
            Refused(() => recovering.Advance(Genesis, pending), "lost PUT response is ambiguous and sanitizes diagnostics");
            Check(recovering.Read() == pending && ambiguous.Writes == 1, "ambiguous write is recoverable by reading and was never retried");
        }
        VerifyTransportAndCredentials();
        var empty = new Store { Bytes = null };
        using (var missing = Make(empty))
        {
            Check(missing.Read() == null, "missing witness produces no checkpoint");
            Refused(() => missing.Advance(Genesis, pending), "absent blob cannot be recreated by Advance");
            Check(empty.Writes == 0, "missing witness produced no writes");
        }
        var payloads = new Store();
        using var decoder = Make(payloads);
        foreach (var status in new[] { HttpStatusCode.PartialContent, HttpStatusCode.Redirect, HttpStatusCode.Forbidden, HttpStatusCode.ServiceUnavailable })
        {
            payloads.GetStatus = status;
            Refused(() => decoder.Read(), "GET refuses " + (int)status);
        }
        payloads.GetStatus = null;
        payloads.Bytes = Initial;
        foreach (var tag in new[] { null, EntityTagHeaderValue.Any, new EntityTagHeaderValue("\"weak\"", true) })
        {
            payloads.ServedTag = tag;
            Refused(() => decoder.Read(), "missing, wildcard or weak ETag refuses " + (tag?.ToString() ?? "(missing)"));
        }
        payloads.ServedTag = new("\"a\"");
        foreach (var invalid in new[] { Initial.Replace("\"version\":1", "\"version\":2"), Initial.Replace("\"generation\":0", "\"generation\":0,\"generation\":0"),
                     Initial.Replace("\"reservationId\":null,", ""), Initial.Replace("committed", "pending"), Initial.Replace("\"phase\"", "\"unexpected\"") })
        {
            payloads.Bytes = invalid;
            Refused(() => decoder.Read(), "malformed or unsupported checkpoint refuses");
        }
        payloads.Bytes = Initial;
        payloads.DeclaredLength = 1025;
        Refused(() => decoder.Read(), "oversize Content-Length refuses before accepting a short valid body");
        payloads.DeclaredLength = null;
        payloads.Bytes = Initial.PadRight(1024);
        Check(decoder.Read() == Genesis, "exactly 1024 bytes is a valid bounded witness");
        payloads.Bytes = Initial.PadRight(1025);
        foreach (bool chunked in new[] { false, true })
        {
            payloads.Chunked = chunked;
            Refused(() => decoder.Read(), "oversize checkpoint refuses for chunked=" + chunked);
        }
        payloads.Bytes = Initial.Replace("committed", "unknown");
        Refused(() => decoder.Read(), "unknown phase cannot be interpreted as committed");
        payloads.Bytes = Initial.Insert(1, "\"extra\":null,");
        Refused(() => decoder.Read(), "additional field in an otherwise valid checkpoint is refused");
        payloads.Bytes = Initial;
        payloads.PutStatus = HttpStatusCode.OK;
        Refused(() => decoder.Advance(Genesis, pending), "a 200 PUT does not acknowledge a committed write");
        foreach (var (account, container) in new[] { ("other.example", "private"), ("store", "../secret"), ("store", "blob?sig=text"), ("store", "aa--bb") })
        {
            try { using var invalid = new AzureBlobMemoryWitness(account, container, Slot, (_, _) => Task.FromResult("fixture")); }
            catch (ArgumentException) { Check(true, "invalid enrolled endpoint refuses before access"); continue; }
            throw new InvalidOperationException("Unsafe enrollment accepted");
        }
        var stalled = new Store();
        using var timeout = new AzureBlobMemoryWitness("poefixture", "witness-check", Slot,
            (_, _) => new TaskCompletionSource<string>().Task, stalled, TimeSpan.FromMilliseconds(100));
        Refused(() => timeout.Read(), "stalled credential provider is deadline bounded");
        Check(stalled.Requests == 0, "stalled credential causes no storage request");
        var authority = new ExportAuthority();
        Check(WitnessedProjectMemory.Start(false, "unused", "unused", () => throw new Exception(), authority,
            () => throw new Exception(), TimeProvider.System) == null, "feature off opens neither witness nor database");

        var content = Integration.PrivateDirectory();
        var control = Integration.PrivateDirectory();
        try
        {
            var liveFixture = new Store();
            using (var mounted = WitnessedProjectMemory.Start(true, content, control, () => [], authority, () => Make(liveFixture), TimeProvider.System)!)
            {
                Check(!mounted.Host.Completion.IsCompleted && liveFixture.Requests > 0 && liveFixture.Writes == 0,
                    "staged memory host opens SQLite after independent evidence and startup retention");
                int beforeExport = liveFixture.Requests;
                Check(mounted.Host.Export(authority.Session).Length == 0 && liveFixture.Requests > beforeExport && liveFixture.Writes == 0,
                    "staged export confirms the current Azure checkpoint without writing");
                liveFixture.GetStatus = HttpStatusCode.Forbidden;
                Refused(() => mounted.Host.Export(authority.Session), "loss of access to the blob withholds a live export");
                Check(mounted.Host.Completion.IsFaulted, "loss of witness access faults the mounted host");
            }
            Check(liveFixture.Disposed, "host disposal closes the witness transport");
            var rewind = new Store();
            using (var stale = WitnessedProjectMemory.Start(true, content, control, () => [], authority, () => Make(rewind), TimeProvider.System)!)
            {
                // The mounted instance never observes the other host's writes. Azure gives a restored
                // copy a fresh strong ETag even when its bytes match the original checkpoint exactly.
                using var writer = Make(rewind);
                writer.Advance(Genesis, pending);
                writer.Advance(pending, committed);
                rewind.Bytes = Initial;
                rewind.ServedTag = new("\"restored\"");
                Refused(() => stale.Host.Export(authority.Session), "restoring an old blob with a fresh ETag withholds a live export");
                Check(stale.Host.Completion.IsFaulted && rewind.Writes == 2, "blob rewind stops the stale host without a repair write");
            }
            var absent = new Store { Bytes = null };
            try { using var unexpected = WitnessedProjectMemory.Start(true, content, control, () => [], authority, () => Make(absent), TimeProvider.System); throw new InvalidOperationException("Absent witness was accepted"); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("checkpoint", StringComparison.OrdinalIgnoreCase))
            {
                Check(absent.Disposed && absent.Writes == 0, "an absent enrolled blob refuses the mounted host and releases its resources");
            }
            if (!absent.Disposed || absent.Writes != 0 || absent.Requests != 1) throw new InvalidOperationException("absent witness mounted or repaired");
            var later = new Store { Bytes = Initial.Replace("\"generation\":0", "\"generation\":1") };
            try { using var unexpected = WitnessedProjectMemory.Start(true, content, control, () => [], authority, () => Make(later), TimeProvider.System); }
            catch (InvalidOperationException error) when (error.Message.Contains("checkpoint", StringComparison.OrdinalIgnoreCase))
            {
                Check(later.Disposed && later.Writes == 0, "fresh witness refuses restored control and closes the transport");
                return;
            }
            throw new InvalidOperationException("Restored content/control pair served");
        }
        finally { Directory.Delete(content, true); Directory.Delete(control, true); }
    }
}
