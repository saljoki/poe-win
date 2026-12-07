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
        public HttpStatusCode? GetStatus;
        public EntityTagHeaderValue? ServedTag = new("\"a\"");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            if (request.RequestUri != Endpoint || request.Headers.Authorization?.ToString() != "Bearer fixture" ||
                !request.Headers.Contains("x-ms-date") || !request.Headers.Contains("x-ms-version"))
                throw new InvalidOperationException("unexpected fixture target or credential");
            if (request.Method == HttpMethod.Get)
            {
                if (GetStatus is {} status) return new(status);
                if (Bytes is null) return new(HttpStatusCode.NotFound);
                var data = Encoding.UTF8.GetBytes(Bytes);
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = Chunked ? new StreamContent(new ForwardStream(data)) : new ByteArrayContent(data)
                };
                response.Headers.ETag = ServedTag;
                return response;
            }
            if (request.Method != HttpMethod.Put || request.Headers.GetValues("x-ms-blob-type").Single() != "BlockBlob") throw new InvalidOperationException();
            if (Race) { Race = false; Tag = "\"raced\""; ServedTag = new(Tag); }
            if (request.Headers.IfMatch.SingleOrDefault()?.Tag != Tag || Bytes == null)
                return new(HttpStatusCode.PreconditionFailed);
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
        (scope, _) => scope == AzureBlobMemoryWitness.TokenScope ? Task.FromResult("fixture") : throw new InvalidOperationException(),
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
        store.Bytes = Initial;
        store.Race = true;
        Refused(() => witness.Advance(Genesis, pending), "ETag conflict between read and put refuses");
        Check(store.Bytes == Initial && store.Writes == 2, "ETag race causes no overwrite");
        store.LosePut = true;
        Refused(() => witness.Advance(Genesis, pending), "lost PUT response is ambiguous and sanitizes diagnostics");
        Check(witness.Read() == pending && store.Writes == 3, "ambiguous write is recoverable by reading and was never retried");
        store.Bytes = null;
        Check(witness.Read() == null, "missing witness produces no checkpoint");
        Refused(() => witness.Advance(Genesis, pending), "absent blob cannot be recreated by Advance");
        Check(store.Writes == 3, "missing witness produced no writes");
        foreach (var status in new[] { HttpStatusCode.Redirect, HttpStatusCode.Forbidden, HttpStatusCode.ServiceUnavailable })
        {
            store.GetStatus = status;
            Refused(() => witness.Read(), "GET refuses " + (int)status);
        }
        store.GetStatus = null;
        store.Bytes = Initial;
        foreach (var tag in new[] { null, EntityTagHeaderValue.Any, new EntityTagHeaderValue("\"weak\"", true) })
        {
            store.ServedTag = tag;
            Refused(() => witness.Read(), "missing, wildcard or weak ETag refuses " + (tag?.ToString() ?? "(missing)"));
        }
        store.ServedTag = new("\"a\"");
        foreach (var invalid in new[] { Initial.Replace("\"version\":1", "\"version\":2"), Initial.Replace("\"generation\":0", "\"generation\":0,\"generation\":0"),
                     Initial.Replace("\"reservationId\":null,", ""), Initial.Replace("committed", "pending"), Initial.Replace("\"phase\"", "\"unexpected\"") })
        {
            store.Bytes = invalid;
            Refused(() => witness.Read(), "malformed or unsupported checkpoint refuses");
        }
        store.Bytes = Initial.PadRight(1024);
        Check(witness.Read() == Genesis, "exactly 1024 bytes is a valid bounded witness");
        store.Bytes = Initial.PadRight(1025);
        foreach (bool chunked in new[] { false, true })
        {
            store.Chunked = chunked;
            Refused(() => witness.Read(), "oversize checkpoint refuses for chunked=" + chunked);
        }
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
