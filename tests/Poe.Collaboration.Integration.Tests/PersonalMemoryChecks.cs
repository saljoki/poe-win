using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Poe.Collaboration.Web;
using Poe.Collaboration.Web.Features.Memory;
using Poe.Contracts;
using Poe.Memory.Personal;
using PoeWin;

// The operator's personal notes on the Rooms host (#117, #126), over its own loopback HTTPS. Every note here is invented.
internal static class PersonalMemoryChecks
{
    const string Personal = "/notes?scope=personal", Modules = "/collaboration/features/memory/";
    const string Secret = "quillmarker";
    static readonly string Credential = "ghp_" + new string('q', 30);

    static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("FAIL memory: " + name);
        Console.WriteLine("PASS memory: " + name);
    }

    static ErrorCode? Refusal(Action action)
    {
        try { action(); return null; }
        catch (ContractException e) { return e.Code; }
    }

    internal static async Task Run(X509Certificate2 server, X509Certificate2 peer, X509Certificate2 stranger)
    {
        RoomsPilot.SelectHostSqlite();
        SqliteVersion();
        Mapping();
        using (var rooms = new Rooms(server, peer))
        {
            await Off(rooms);
            await Access(rooms, stranger);
            await Notes(rooms);
            await Turns(rooms);
        }
        using (var rooms = new Rooms(server, peer)) await Disclosures(rooms);
        using (var rooms = new Rooms(server, peer)) await Sweeps(rooms, stranger);
        using (var rooms = new Rooms(server, peer)) await NotErased(rooms);
        using (var rooms = new Rooms(server, peer)) await Blocked(rooms);
        using (var rooms = new Rooms(server, peer)) await Storage(rooms);
    }

    // Real time, except that the test moves the date and fires the sweep's own timer.
    sealed class SweepClock : TimeProvider
    {
        readonly Channel<(TimeSpan Wait, Action Fire)> sleeps = Channel.CreateUnbounded<(TimeSpan, Action)>();
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != RoomsMemory.SweepInterval) return base.CreateTimer(callback, state, dueTime, period);
            sleeps.Writer.TryWrite((dueTime, () => callback(state)));
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        // Returns once a sweep has ended and the host waits for the next.
        internal async Task<(TimeSpan Wait, Action Fire)> Swept() => await sleeps.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    sealed class Log : ILoggerProvider, ILogger
    {
        internal readonly ConcurrentQueue<(EventId Id, string Text)> Lines = [];
        public ILogger CreateLogger(string category) => this;
        public IDisposable? BeginScope<T>(T state) where T : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        void ILogger.Log<T>(LogLevel level, EventId id, T state, Exception? exception, Func<T, Exception?, string> format) =>
            Lines.Enqueue((id, format(state, exception) + exception));
        public void Dispose() { }
    }

    // One installed rooms folder, and the host that runs in it.
    sealed class Rooms : IDisposable
    {
        readonly X509Certificate2 server;
        internal X509Certificate2 Operator { get; private set; }
        internal string Root { get; } = Integration.PrivateDirectory();
        internal string Data => Path.Combine(Root, "data");
        internal string Folder => Path.Combine(Root, "personal-memory");
        internal string File => Path.Combine(Folder, "personal-memory.sqlite");
        internal SweepClock Clock { get; } = new();
        internal Uri Origin { get; }
        internal Guid Owner { get; private set; }
        internal RoomsPilot.Options Options { get; private set; }

        internal Rooms(X509Certificate2 server, X509Certificate2 peer)
        {
            this.server = server;
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            Origin = new($"https://127.0.0.1:{((IPEndPoint)reservation.LocalEndpoint).Port}/");
            Enrol(peer);
        }

        [MemberNotNull(nameof(Operator), nameof(Options))]
        internal void Enrol(X509Certificate2 certificate)
        {
            Operator = certificate;
            string pin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            Owner = new(Convert.FromHexString(pin).AsSpan(0, 16));
            Options = new(true, Origin.Port, server.GetCertHashString(HashAlgorithmName.SHA256), pin, ConfigVersion: 2,
                Features: new(SyntheticRoom: true, PersonalMemory: true));
        }

        internal Task<WebApplication> Build(bool on = true, string? data = null, Func<IProviderAdapter, IProviderAdapter>? decorate = null) =>
            RoomsPilot.BuildAsync(on ? Options : Options with { Features = new(SyntheticRoom: true) }, server, data ?? Data,
                syntheticHooks: new(Decorate: decorate, Clock: Clock));

        internal HttpClient Client(X509Certificate2? certificate) => Integration.Client(Origin, server, certificate);

        internal async Task Serve(Func<HttpClient, WebApplication, Log, Task> body, bool on = true)
        {
            await using var host = await Build(on);
            var log = new Log();
            host.Services.GetRequiredService<ILoggerFactory>().AddProvider(log);
            await host.StartAsync();
            using (var http = Client(Operator)) await body(http, host, log);
            await host.StopAsync();
        }

        internal bool OnDisk(string text)
        {
            // Shared, because the host has the file open.
            using var file = new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            return bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0;
        }

        internal void Sql(string text)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = File, Pooling = false }.ToString());
            db.Open();
            // Known here and not to the host, which then cannot rewrite a file that has an index sorted by it.
            db.CreateCollation("ELSEWHERE", string.CompareOrdinal);
            using var command = db.CreateCommand();
            command.CommandText = text;
            command.ExecuteNonQuery();
        }

        internal string Day(int days) => Clock.Now.UtcDateTime.AddDays(days).ToString("yyyy-MM-dd");

        internal JsonObject Note(Guid id, string title, string body, string? topic = null, int retain = 90, bool shared = false) => new()
        {
            ["idempotencyKey"] = Guid.NewGuid(), ["noteId"] = id, ["scope"] = "personal", ["kind"] = "preference", ["title"] = title, ["body"] = body,
            ["topicKey"] = topic, ["classification"] = "nonSensitive", ["validUntil"] = Day(Math.Min(retain, 30)), ["retainUntil"] = Day(retain),
            ["disclosureMode"] = shared ? "approvedProvidersOnly" : "localOnly", ["allowedProviderIds"] = new JsonArray(),
            ["provenanceKind"] = "operatorDirect", ["explicitOperatorApproval"] = true
        };

        public void Dispose() => Directory.Delete(Root, true);
    }

    static async Task<JsonElement> Send(HttpClient http, string method, string path, int status, JsonObject? data = null, bool confirm = false)
    {
        using var request = new HttpRequestMessage(new(method), MemoryEndpoints.MemoryApiPrefix + path);
        if (data is not null)
            request.Content = new StringContent(new JsonObject { ["schemaVersion"] = 1, ["data"] = data.DeepClone() }.ToJsonString(), Encoding.UTF8, "application/json");
        if (confirm) request.Headers.Add("X-Poe-Confirm-Delete", "1");
        using var response = await http.SendAsync(request);
        string text = await response.Content.ReadAsStringAsync();
        if ((int)response.StatusCode != status) throw new InvalidOperationException($"FAIL memory: {method} {path} gave {(int)response.StatusCode}, not {status}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.GetProperty("data").Clone();
    }

    static Task<JsonElement> Consent(HttpClient http, bool granted) =>
        Send(http, "POST", "/consent", 200, new() { ["idempotencyKey"] = Guid.NewGuid(), ["granted"] = granted });

    static Task<JsonElement> Delete(HttpClient http, Guid id, long version, int status, bool confirm = true) =>
        Send(http, "DELETE", $"/notes/{id}?expectedVersion={version}", status, confirm: confirm);

    static void SqliteVersion()
    {
        bool refused = false;
        try { RoomsPilot.CheckSqliteVersion("3.41.2", personalMemory: true); }
        catch (InvalidDataException e) { refused = e.Message.Contains("3.42.0"); }
        Check(refused && RoomsPilot.CheckSqliteVersion("3.41.2") == new Version(3, 41, 2) &&
            RoomsPilot.CheckSqliteVersion("3.42.0", personalMemory: true) == new Version(3, 42, 0), "an SQLite that cannot wipe its search index is refused, for this feature only");
    }

    // Without the endpoints in front, which refuse much of this first.
    static void Mapping()
    {
        var clock = new SweepClock();
        using var store = new PersonalMemoryStore(":memory:", new(Enabled: true), clock.GetUtcNow);
        var service = new PersonalMemoryService(store, clock);
        var caller = new Caller(Guid.NewGuid());
        store.GrantConsent(caller);
        string Day(int days) => clock.Now.UtcDateTime.AddDays(days).ToString("yyyy-MM-dd");
        Guid provider = Guid.NewGuid(), room = Guid.NewGuid(), message = Guid.NewGuid();
        var good = new MemoryCreateNoteRequest(Guid.NewGuid(), Guid.NewGuid(), "personal", "note", "Title", "Body", null, "private", Day(5), Day(9),
            "localOnly", [], "operatorDirect", true, null, null, null);
        T Run<T>(Task<T> task) => task.GetAwaiter().GetResult();
        MemoryNoteDto Create(MemoryCreateNoteRequest request) =>
            Run(service.CreateNoteAsync(caller, request with { IdempotencyKey = Guid.NewGuid(), NoteId = Guid.NewGuid() }, default));

        foreach (var request in new[]
        {
            good, good with { Kind = "decision", Classification = "nonSensitive", TopicKey = "a.topic" },
            good with { Kind = "preference", Classification = "restricted", DisclosureMode = "approvedProvidersOnly", AllowedProviderIds = [provider] }
        })
        {
            var note = Create(request);
            Check((note.Scope, note.Version, note.Kind, note.Title, note.Body, note.TopicKey, note.Classification, note.ValidUntil, note.RetainUntil) ==
                    ("personal", 1, request.Kind, "Title", "Body", request.TopicKey, request.Classification, Day(5), Day(9)) &&
                note.DisclosureMode == request.DisclosureMode && note.AllowedProviderIds.SequenceEqual(request.AllowedProviderIds) &&
                note.Provenance == new MemoryProvenanceDto(request.ProvenanceKind, caller.ActorId, clock.Now, true, request.SourceRoomId, request.SourceMessageId) &&
                (note.ConflictState, note.SupersededByNoteId, note.ResolutionReason, note.Stale, note.CreatedUtc, note.UpdatedUtc) ==
                    ("none", null, null, false, clock.Now, clock.Now) && note.ConflictingNoteIds.IsEmpty,
                $"a {request.Kind} from {request.ProvenanceKind} keeps every field");
        }

        foreach (string kind in new[] { "approvedRoomExcerpt", "approvedDecision" })
            Check(Refusal(() => Create(good with { ProvenanceKind = kind, SourceRoomId = room, SourceMessageId = message })) == ErrorCode.Denied,
                $"a note that claims to be an {kind} is refused, because nothing here checks the claim");

        var update = new MemoryUpdateNoteRequest(1, "Title", "Body", null, "private", Day(5), Day(9), "localOnly", []);
        var disclosure = new MemoryDisclosureUpdateRequest(Guid.NewGuid(), provider, true, "private", ["note"], Day(5));
        foreach (string wrong in new[] { "", "0", "1", "Private", "PRIVATE", "Note", "LocalOnly", "OperatorDirect", "note,decision", " note", "other" })
            Check(new Action[]
            {
                () => Create(good with { Kind = wrong }), () => Create(good with { Classification = wrong }), () => Create(good with { DisclosureMode = wrong }),
                () => Create(good with { ProvenanceKind = wrong }), () => Create(good with { Scope = wrong }),
                () => Run(service.UpdateNoteAsync(caller, good.NoteId, update with { Classification = wrong }, default)),
                () => Run(service.UpdateNoteAsync(caller, good.NoteId, update with { DisclosureMode = wrong }, default)),
                () => Run(service.SetDisclosureAsync(caller, disclosure with { MaxClassification = wrong }, default)),
                () => Run(service.SetDisclosureAsync(caller, disclosure with { AllowedKinds = [wrong] }, default)),
                () => Run(service.SearchNotesAsync(caller, wrong, null, false, default)), () => Run(service.InspectNoteAsync(caller, wrong, good.NoteId, default)),
                () => Run(service.ExportAsync(caller, new(wrong), default))
            }.All(call => Refusal(call) == ErrorCode.InvalidInput), $"\"{wrong}\" is no name for a kind, class, mode, source or scope");
        foreach (string wrong in new[] { "", "2099-1-2", "2099-02-30", "02/01/2099", " 2099-01-02", "2099-01-02T00:00:00Z", "tomorrow" })
            Check(new Action[]
            {
                () => Create(good with { ValidUntil = wrong }), () => Create(good with { RetainUntil = wrong }),
                () => Run(service.UpdateNoteAsync(caller, good.NoteId, update with { ValidUntil = wrong }, default)),
                () => Run(service.UpdateNoteAsync(caller, good.NoteId, update with { RetainUntil = wrong }, default)),
                () => Run(service.SetDisclosureAsync(caller, disclosure with { ExpiresUtcDay = wrong }, default))
            }.All(call => Refusal(call) == ErrorCode.InvalidInput), $"\"{wrong}\" is not a day");
        Check(Refusal(() => Create(good with { ExternalAccountSource = "mail" })) == ErrorCode.Denied &&
            Refusal(() => Create(good with { ExplicitOperatorApproval = false })) == ErrorCode.InvalidInput, "a connected account and an unapproved note are refused");
        Check(new Action[]
        {
            () => Create(good with { Scope = "project" }), () => Run(service.SearchNotesAsync(caller, "project", null, false, default)),
            () => Run(service.InspectNoteAsync(caller, "project", good.NoteId, default)), () => Run(service.ExportAsync(caller, new("project"), default))
        }.All(call => Refusal(call) == ErrorCode.Denied), "the project scope is refused, never shown empty");

        for (int i = 0; i < 130; i++) Create(good with { TopicKey = "many" });
        Check(Run(service.GetStateAsync(caller, default)) is { Enabled: true, ConflictCount: 130 } state && state.Scopes.SequenceEqual(["personal"]),
            "the state counts every conflicting note and lists only the personal scope");
    }

    static async Task<(string Page, WorkspaceOverview Overview)> Workspace(HttpClient http)
    {
        var overview = JsonSerializer.Deserialize<WorkspaceEnvelope<WorkspaceOverview>>(await http.GetByteArrayAsync(WorkspaceEndpoints.WorkspacePath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Data;
        return (await http.GetStringAsync("/collaboration/"), overview);
    }

    static string Asset(string name)
    {
        using var reader = new StreamReader(typeof(RoomsEndpoints).Assembly.GetManifestResourceStream("Rooms/" + name)!);
        return reader.ReadToEnd();
    }

    static async Task Off(Rooms rooms)
    {
        await rooms.Serve(async (http, host, _) =>
        {
            var (page, overview) = await Workspace(http);
            Check(page == Asset("index.html") && !overview.Memory.Enabled && !overview.Memory.ComponentMounted && !overview.Surfaces.Single(s => s.Id == "memory").Enabled,
                "without the feature the page and its memory surface are unchanged");
            foreach (string path in new[] { MemoryEndpoints.MemoryApiPrefix + "/state", MemoryEndpoints.MemoryApiPrefix + Personal, Modules + "memory-ui.mjs", Modules + "register.mjs" })
            {
                using var response = await http.GetAsync(path);
                Check(response.StatusCode == HttpStatusCode.NotFound, "without the feature there is no " + path);
            }
            Check(host.Services.GetService<RoomsMemory>() is null, "without the feature nothing sweeps");
        }, on: false);
        Check(Directory.GetFileSystemEntries(rooms.Root).SequenceEqual([rooms.Data]), "without the feature nothing is created on disk");
    }

    static async Task Access(Rooms rooms, X509Certificate2 stranger) => await rooms.Serve(async (http, host, _) =>
    {
        Check(!Directory.GetFileSystemEntries(rooms.Data, "*", SearchOption.AllDirectories).Any(f => f.Contains("personal")) && File.Exists(rooms.File) &&
            (OperatingSystem.IsWindows() || File.GetUnixFileMode(rooms.Folder) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)),
            "the notes have a private folder of their own, outside the data folder that is copied for a backup");

        var (page, overview) = await Workspace(http);
        const string script = "  <script type=\"module\" src=\"./features/memory/register.mjs\"></script>\n";
        Check(page.Contains(script) && page.Replace(script, "") == Asset("index.html"), "the page loads the memory component and is otherwise unchanged");
        Check(overview.Memory is { Enabled: true, ComponentMounted: true, MountId: "surface-memory-mount" } &&
            overview.Surfaces.Where(s => s.Enabled).Select(s => s.Id).SequenceEqual(["collaborate", "memory"]), "the overview turns on the memory surface and no other");
        string policy = "";
        foreach (string path in new[] { "", "features/memory/memory-ui.mjs", "features/memory/register.mjs" })
        {
            using var response = await http.GetAsync("/collaboration/" + path);
            string current = response.Headers.GetValues("Content-Security-Policy").Single();
            Check(response.IsSuccessStatusCode && (path == "" || (response.Content.Headers.ContentType!.MediaType == "text/javascript" &&
                    await response.Content.ReadAsStringAsync() == Asset(Path.GetFileName(path)) && current == policy)) &&
                current.StartsWith("default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self';"), $"/collaboration/{path} is served under the page's own strict policy");
            policy = current;
        }

        Guid id = Guid.NewGuid();
        foreach (var certificate in new X509Certificate2?[] { null, stranger })
        {
            using var other = rooms.Client(certificate);
            bool refused;
            try { using var response = await other.GetAsync(MemoryEndpoints.MemoryApiPrefix + "/state"); refused = !response.IsSuccessStatusCode; }
            catch (HttpRequestException) { refused = true; }
            Check(refused, certificate is null ? "a client without a certificate is refused" : "another certificate is refused");
        }
        // The TLS listener refuses those clients first, so ask the route itself too.
        var route = ((IEndpointRouteBuilder)host).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == MemoryEndpoints.MemoryApiPrefix + "/state");
        foreach (var (certificate, status) in new (X509Certificate2?, int)[] { (null, 401), (stranger, 401), (rooms.Operator, 200) })
        {
            var context = new DefaultHttpContext { RequestServices = host.Services };
            (context.Connection.RemoteIpAddress, context.Connection.ClientCertificate) = (IPAddress.Loopback, certificate);
            (context.Request.Method, context.Request.Scheme, context.Request.Host) = ("GET", "https", new(rooms.Origin.Authority));
            await route.RequestDelegate!(context);
            Check(context.Response.StatusCode == status, $"the memory route itself answers {status} to {(certificate is null ? "no" : status == 200 ? "the operator's" : "another")} certificate");
        }
        async Task Forbidden(string name, Action<HttpClient> change)
        {
            using var client = rooms.Client(rooms.Operator);
            change(client);
            await Send(client, "POST", "/consent", 403, new() { ["idempotencyKey"] = Guid.NewGuid(), ["granted"] = true });
            await Send(client, "POST", "/notes", 403, rooms.Note(id, "Title", "Body"));
            await Send(client, "PUT", $"/notes/{id}", 403, new());
            await Delete(client, id, 1, 403);
            await Send(client, "POST", "/disclosures/revoke-all", 403, new() { ["idempotencyKey"] = Guid.NewGuid() });
            await Send(client, "POST", "/export", 403, new() { ["scope"] = "personal" });
            Check(true, name);
        }
        await Forbidden("a change without the operator header is refused", c => c.DefaultRequestHeaders.Remove("X-Poe-Operator"));
        await Forbidden("a change from another origin is refused", c => { c.DefaultRequestHeaders.Remove("Origin"); c.DefaultRequestHeaders.Add("Origin", "https://127.0.0.1:1"); });
        var state = await Send(http, "GET", "/state", 200);
        Check(state.GetProperty("consent").GetProperty("revision").GetInt64() == 0 && !state.GetProperty("consent").GetProperty("granted").GetBoolean() &&
            state.GetProperty("enabled").GetBoolean() && state.GetProperty("scopes").GetRawText() == "[\"personal\"]", "consent starts refused and no refused request changed it");
        await Send(http, "POST", "/notes", 403, rooms.Note(id, "Title", "Body"));
        Check((await Send(http, "GET", Personal, 200)).GetArrayLength() == 0, "no note is stored before consent");
    });

    static async Task Notes(Rooms rooms)
    {
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        await rooms.Serve(async (http, _, _) =>
        {
            Check((await Consent(http, true)).GetProperty("granted").GetBoolean(), "the operator grants consent");
            var asked = rooms.Note(first, "Editor", $"Tabs are four {Secret} spaces", "pref.editor", shared: true);
            var created = await Send(http, "POST", "/notes", 201, asked);
            Check(created.GetProperty("noteId").GetGuid() == first && created.GetProperty("version").GetInt64() == 1 && created.GetProperty("kind").GetString() == "preference" &&
                created.GetProperty("provenance").GetProperty("approvedByOperatorId").GetGuid() == rooms.Owner, "a note is stored in the operator's name");
            rooms.Clock.Now = rooms.Clock.Now.AddMinutes(1);
            Check((await Send(http, "POST", "/notes", 201, asked)).GetRawText() == created.GetRawText(), "a retry after a lost reply returns the same note");
            var changed = (JsonObject)asked.DeepClone();
            changed["body"] = "Another body";
            await Send(http, "POST", "/notes", 409, changed);
            Check((await Send(http, "GET", Personal, 200)).GetArrayLength() == 1, "a retry stores nothing twice");

            Check((await Send(http, "GET", Personal + "&q=" + Secret, 200)).GetArrayLength() == 1 && (await Send(http, "GET", Personal + "&q=absent", 200)).GetArrayLength() == 0 &&
                (await Send(http, "GET", $"/notes/{first}?scope=personal", 200)).GetProperty("title").GetString() == "Editor", "a note is found by its words and its ID");
            await Send(http, "GET", $"/notes/{Guid.NewGuid()}?scope=personal", 404);

            JsonObject Edit(long version, string body) => new()
            {
                ["expectedVersion"] = version, ["title"] = "Editor", ["body"] = body, ["topicKey"] = "pref.editor", ["classification"] = "nonSensitive",
                ["validUntil"] = rooms.Day(30), ["retainUntil"] = rooms.Day(90), ["disclosureMode"] = "approvedProvidersOnly"
            };
            Check((await Send(http, "PUT", $"/notes/{first}", 200, Edit(1, $"Tabs are two {Secret} spaces"))).GetProperty("version").GetInt64() == 2, "a note is updated");
            await Send(http, "PUT", $"/notes/{first}", 409, Edit(1, "Too late"));
            Check(!rooms.OnDisk("Tabs are four"), "the text before an update is gone from the file");

            await Send(http, "POST", "/notes", 201, rooms.Note(second, "Editor again", $"Tabs are eight {Secret} spaces", "pref.editor", shared: true));
            var conflicts = await Send(http, "GET", Personal + "&conflictsOnly=true", 200);
            Check(conflicts.GetArrayLength() == 2 && conflicts.EnumerateArray().All(n => n.GetProperty("conflictState").GetString() == "conflicting") &&
                (await Send(http, "GET", "/state", 200)).GetProperty("conflictCount").GetInt32() == 2, "two notes on one topic conflict");
            JsonObject Resolve(long loser) => new()
            {
                ["idempotencyKey"] = Guid.NewGuid(), ["winningExpectedVersion"] = 2, ["reason"] = "Two reads better",
                ["supersededNotes"] = new JsonArray(new JsonObject { ["noteId"] = second, ["expectedVersion"] = loser })
            };
            await Send(http, "POST", $"/notes/{first}/resolve-conflict", 409, Resolve(7));
            var winner = await Send(http, "POST", $"/notes/{first}/resolve-conflict", 200, Resolve(1));
            var loser = await Send(http, "GET", $"/notes/{second}?scope=personal", 200);
            Check(winner.GetProperty("conflictState").GetString() == "none" && loser.GetProperty("conflictState").GetString() == "superseded" &&
                loser.GetProperty("supersededByNoteId").GetGuid() == first && (await Send(http, "GET", "/state", 200)).GetProperty("conflictCount").GetInt32() == 0,
                "the operator settles the conflict on the versions they saw");
            Check((await Send(http, "GET", Personal + "&q=eight", 200)).EnumerateArray().Single().GetProperty("noteId").GetGuid() == second &&
                (await Send(http, "GET", Personal + "&conflictsOnly=true", 200)).GetArrayLength() == 0, "the note that lost is still found, so the operator can delete it");

            foreach (string field in new[] { "title", "body" })
            {
                var note = rooms.Note(Guid.NewGuid(), "Title", "Body");
                note[field] = "Use " + Credential;
                await Send(http, "POST", "/notes", 403, note);
            }
            await Send(http, "PUT", $"/notes/{first}", 403, Edit(3, Credential));
            Check(!rooms.OnDisk(Credential), "text that looks like a credential is refused and never written");
            var imported = rooms.Note(Guid.NewGuid(), "Title", "Body");
            imported["externalAccountSource"] = "mail";
            await Send(http, "POST", "/notes", 403, imported);
            await Send(http, "GET", "/notes?scope=project", 403);
            await Send(http, "GET", $"/notes/{first}?scope=project", 403);
            var project = rooms.Note(Guid.NewGuid(), "Title", "Body");
            project["scope"] = "project";
            await Send(http, "POST", "/notes", 403, project);
            await Send(http, "POST", "/export", 403, new() { ["scope"] = "project" });
            Check((await Send(http, "GET", Personal, 200)).GetArrayLength() == 2, "connected accounts and the project scope are refused");
        });
        Check(!Directory.Exists(Path.Combine(rooms.Root, ProjectMemoryDeployment.ContentFolder)), "no project memory is created");

        await rooms.Serve(async (http, _, _) =>
        {
            var kept = await Send(http, "GET", $"/notes/{first}?scope=personal", 200);
            Check(kept.GetProperty("version").GetInt64() == 3 && (await Send(http, "GET", "/state", 200)).GetProperty("consent").GetProperty("granted").GetBoolean(),
                "notes and consent outlast a restart of the host");
            var exported = await Send(http, "POST", "/export", 200, new() { ["scope"] = "personal" });
            Check(exported.GetProperty("scope").GetString() == "personal" && exported.GetProperty("ownerOperatorId").GetGuid() == rooms.Owner &&
                exported.GetProperty("notes").EnumerateArray().Select(n => n.GetProperty("noteId").GetGuid()).ToHashSet().SetEquals([first, second]), "an export holds every note");
            await Delete(http, second, 2, 403, confirm: false);
            await Delete(http, second, 1, 409);
            Check((await Delete(http, second, 2, 200)).GetProperty("deleted").GetBoolean() && !rooms.OnDisk("Tabs are eight"), "a confirmed delete removes the text from the file");
            await Send(http, "GET", $"/notes/{second}?scope=personal", 404);
            await Send(http, "POST", "/notes", 409, rooms.Note(second, "Back again", "Body"));
        });
    }

    sealed class Watched(IProviderAdapter inner, List<TurnRequest> turns) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => inner.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => inner.HealthAsync(ct);
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct) { turns.Add(request); return inner.InvokeAsync(request, ct); }
    }

    // The note left by Notes may go to approved providers, consent is given and a provider is allowed. Still no turn has it.
    static async Task Turns(Rooms rooms)
    {
        await rooms.Serve(async (http, _, _) => await Allow(http, rooms, Guid.NewGuid()));
        var turns = new List<TurnRequest>();
        await using (var host = await rooms.Build(decorate: inner => new Watched(inner, turns)))
            Check(rooms.OnDisk(Secret) && turns.Count == 4 && !turns.Any(t => JsonSerializer.Serialize(t).Contains(Secret)) &&
                !((SyntheticWorkspace)host.Services.GetRequiredService<IWorkspaceProvider>()).ReadSynthesis(new(rooms.Owner)).Contains(Secret),
                "no turn of the synthetic room is given a personal note");
        byte[] kept = File.ReadAllBytes(rooms.File);
        await rooms.Serve(async (http, _, _) =>
        {
            using var response = await http.GetAsync(MemoryEndpoints.MemoryApiPrefix + Personal);
            Check(response.StatusCode == HttpStatusCode.NotFound && kept.SequenceEqual(File.ReadAllBytes(rooms.File)),
                "turning the feature off leaves the notes on disk, untouched and out of reach");
        }, on: false);
    }

    static Task<JsonElement> Allow(HttpClient http, Rooms rooms, Guid provider, int status = 200) => Send(http, "POST", "/disclosures", status, new()
    {
        ["idempotencyKey"] = Guid.NewGuid(), ["providerId"] = provider, ["allowed"] = true, ["maxClassification"] = "private",
        ["allowedKinds"] = new JsonArray("note", "preference"), ["expiresUtcDay"] = rooms.Day(10)
    });

    static async Task Disclosures(Rooms rooms) => await rooms.Serve(async (http, _, _) =>
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var key = new JsonObject { ["idempotencyKey"] = Guid.NewGuid() };
        async Task<Guid[]> Allowed() => [.. (await Send(http, "GET", "/disclosures", 200)).EnumerateArray().Where(d => d.GetProperty("allowed").GetBoolean())
            .Select(d => d.GetProperty("providerId").GetGuid())];
        await Allow(http, rooms, a, 403);
        await Consent(http, true);
        var rule = await Allow(http, rooms, a);
        Check(rule.GetProperty("providerId").GetGuid() == a && rule.GetProperty("maxClassification").GetString() == "private" && rule.GetProperty("revision").GetInt64() == 1 &&
            rule.GetProperty("allowedKinds").GetRawText() == "[\"note\",\"preference\"]" && rule.GetProperty("expiresUtcDay").GetString() == rooms.Day(10) &&
            (await Allowed()).SequenceEqual([a]), "a provider is allowed only after consent, for the kinds, class and days asked");
        await Allow(http, rooms, b);
        await Send(http, "POST", $"/disclosures/{a}/revoke", 200, key);
        Check((await Allowed()).SequenceEqual([b]), "one provider is revoked alone");
        await Allow(http, rooms, a);
        Check((await Send(http, "POST", "/disclosures/revoke-all", 200, key)).GetProperty("revokedCount").GetInt32() == 2 && (await Allowed()).Length == 0, "all providers are revoked at once");
        await Allow(http, rooms, a);
        Guid note = Guid.NewGuid();
        await Send(http, "POST", "/notes", 201, rooms.Note(note, "Title", "Body"));
        await Consent(http, false);
        Check((await Allowed()).Length == 0, "withdrawing consent revokes every provider");
        await Send(http, "POST", "/notes", 403, rooms.Note(Guid.NewGuid(), "Title", "Body"));
        Check((await Send(http, "POST", "/export", 200, new() { ["scope"] = "personal" })).GetProperty("notes").GetArrayLength() == 1 &&
            (await Delete(http, note, 1, 200)).GetProperty("deleted").GetBoolean(), "without consent the operator can still export and delete");
        await Consent(http, true);
        Check((await Allowed()).Length == 0, "granting consent again allows no provider");
    });

    static async Task<bool> Erased(HttpClient http) => (await Send(http, "GET", "/state", 200)).GetProperty("forgottenTextErased").GetBoolean();

    static async Task Sweeps(Rooms rooms, X509Certificate2 replacement)
    {
        Guid keep = Guid.NewGuid();
        async Task<bool> OnlyKept(HttpClient http) => (await Send(http, "GET", Personal, 200)).EnumerateArray().Select(n => n.GetProperty("noteId").GetGuid()).SequenceEqual([keep]);
        Task? sweeping = null;
        await rooms.Serve(async (http, host, log) =>
        {
            var sleep = await rooms.Clock.Swept();
            await Consent(http, true);
            await Send(http, "POST", "/notes", 201, rooms.Note(keep, "Kept", "Kept body"));
            await Send(http, "POST", "/notes", 201, rooms.Note(Guid.NewGuid(), "Short", $"First {Secret} body", retain: 2));
            await Send(http, "POST", "/notes", 201, rooms.Note(Guid.NewGuid(), "Short", $"Second {Secret} body", retain: 5));
            await Send(http, "POST", "/notes", 201, rooms.Note(Guid.NewGuid(), "Short", $"Third {Secret} body", retain: 8));
            Check(await Erased(http), "with no note expired there is nothing to erase");
            rooms.Clock.Now = rooms.Clock.Now.AddDays(2);
            Check((await Send(http, "GET", Personal, 200)).GetArrayLength() == 3 && rooms.OnDisk($"First {Secret}") && !await Erased(http),
                "an expired note is hidden at once but still in the file, and the state says so");
            sleep.Fire();
            var next = await rooms.Clock.Swept();
            Check(sleep.Wait == TimeSpan.FromHours(1) && next.Wait == sleep.Wait && !rooms.OnDisk($"First {Secret}") && rooms.OnDisk($"Second {Secret}") && await Erased(http), "the hourly sweep wipes it, and only it");

            rooms.Clock.Now = rooms.Clock.Now.AddDays(3);
            rooms.Sql("ALTER TABLE retired RENAME TO broken");
            next.Fire();
            var retry = await rooms.Clock.Swept();
            var line = log.Lines.Single(l => l.Id.Id == 5130);
            using (var response = await http.GetAsync(RoomApi.Prefix + "/rooms"))
                Check(retry.Wait == TimeSpan.FromHours(1) && line.Text.Contains(nameof(SqliteException)) && !line.Text.Contains("retired") && response.IsSuccessStatusCode &&
                    rooms.OnDisk($"Second {Secret}"), "a sweep that fails tells the operator, tries again in an hour and leaves the rooms running");
            Check((await Send(http, "GET", Personal, 200)).GetArrayLength() == 2 && !await Erased(http), "after it the state still says that the hidden note is in the file");
            rooms.Sql("ALTER TABLE broken RENAME TO retired");
            retry.Fire();
            Check((await rooms.Clock.Swept()).Wait == TimeSpan.FromHours(1) && !rooms.OnDisk($"Second {Secret}") && log.Lines.Count(l => l.Id.Id == 5130) == 1 && await Erased(http), "the next sweep catches up");
            Check(!log.Lines.Any(l => l.Text.Contains(Secret) || l.Text.Contains("Kept") || l.Text.Contains(keep.ToString())), "no log line holds a note's text, title or ID");
            sweeping = host.Services.GetRequiredService<RoomsMemory>().ExecuteTask;
        });
        Check(sweeping is { IsCompleted: true, IsFaulted: false }, "the sweep ends with the host");
        rooms.Clock.Now = rooms.Clock.Now.AddDays(3);
        await rooms.Serve(async (http, _, _) =>
        {
            await rooms.Clock.Swept();
            Check(!rooms.OnDisk(Secret) && await OnlyKept(http), "a note that expired while the host was stopped is wiped at the next start");
        });
        rooms.Enrol(replacement);
        await rooms.Serve(async (http, _, _) =>
        {
            var sleep = await rooms.Clock.Swept();
            Check((await Send(http, "GET", Personal, 200)).GetArrayLength() == 0 && rooms.OnDisk("Kept body") &&
                !(await Send(http, "GET", "/state", 200)).GetProperty("consent").GetProperty("granted").GetBoolean(), "a new operator certificate sees none of the earlier notes or consent");
            await Send(http, "GET", $"/notes/{keep}?scope=personal", 404);
            Check(await Erased(http), "they are kept, not forgotten");
            rooms.Clock.Now = rooms.Clock.Now.AddDays(90);
            Check(!await Erased(http), "an earlier operator's expired note counts too");
            sleep.Fire();
            await rooms.Clock.Swept();
            Check(!rooms.OnDisk("Kept body") && await Erased(http), "the sweep still wipes them when they expire");
        });
    }

    static async Task NotErased(Rooms rooms)
    {
        static string[] Failures(Log log) => [.. log.Lines.Where(l => l.Id.Id == 5130).Select(l => l.Text)];
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        await rooms.Serve(async (http, _, log) =>
        {
            var sleep = await rooms.Clock.Swept();
            await Consent(http, true);
            foreach (Guid id in new[] { first, second }) await Send(http, "POST", "/notes", 201, rooms.Note(id, "Title", $"{Secret} body"));
            rooms.Sql("CREATE TABLE blocker(text TEXT); CREATE INDEX blocker_text ON blocker(text COLLATE ELSEWHERE)");
            Check(await Erased(http), "nothing is left to erase before a note is deleted");
            Check((await Delete(http, first, 1, 200)).GetProperty("deleted").GetBoolean() && !await Erased(http) && (await Send(http, "GET", Personal, 200)).GetArrayLength() == 1,
                "a delete that cannot rewrite the file still deletes the note, and the state says that its text is not erased yet");
            sleep.Fire();
            sleep = await rooms.Clock.Swept();
            Check(!await Erased(http) && Failures(log) is [var line] && line.Contains("could not be rewritten") && !line.Contains(Secret) && !line.Contains(first.ToString()),
                "a sweep that cannot rewrite it either tells the operator");
            rooms.Sql("DROP TABLE blocker");
            sleep.Fire();
            sleep = await rooms.Clock.Swept();
            Check(await Erased(http) && Failures(log).Length == 1, "the next sweep erases it");

            rooms.Sql("CREATE TABLE blocker(text TEXT); CREATE INDEX blocker_text ON blocker(text COLLATE ELSEWHERE)");
            await Delete(http, second, 1, 200);
            Check(!await Erased(http), "a second delete is held up in the same way");
        });
        await rooms.Serve(async (http, _, log) =>
        {
            await rooms.Clock.Swept();
            Check(!await Erased(http) && Failures(log).Length == 1, "a restart that cannot erase it says so again");
        });
        rooms.Sql("DROP TABLE blocker");
        await rooms.Serve(async (http, _, log) =>
        {
            await rooms.Clock.Swept();
            Check(await Erased(http) && Failures(log).Length == 0 && !rooms.OnDisk(Secret), "the next start erases it");
        });
    }

    // Another program reads the notes file, so nothing can be written to it.
    static async Task Blocked(Rooms rooms) => await rooms.Serve(async (http, host, log) =>
    {
        // Far below one wait after another, and far above one wait on a slow machine.
        var limit = TimeSpan.FromSeconds(14);
        var sleep = await rooms.Clock.Swept();
        await Consent(http, true);
        await Send(http, "POST", "/notes", 201, rooms.Note(Guid.NewGuid(), "Short", $"{Secret} body", retain: 2));
        rooms.Clock.Now = rooms.Clock.Now.AddDays(2);
        using var other = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = rooms.File, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        other.Open();
        using var query = other.CreateCommand();
        query.CommandText = "SELECT name FROM sqlite_schema";
        var watch = Stopwatch.StartNew();
        using (var reader = query.ExecuteReader())
        {
            reader.Read();
            sleep.Fire();
            sleep = await rooms.Clock.Swept();
            Check(watch.Elapsed < limit && log.Lines.Single(l => l.Id.Id == 5130).Text.Contains(nameof(SqliteException)) && !await Erased(http) && rooms.OnDisk(Secret),
                "a sweep that another program blocks gives up after a short wait and says that the text is still there");
        }
        sleep.Fire();
        sleep = await rooms.Clock.Swept();
        Check(await Erased(http) && !rooms.OnDisk(Secret), "the next sweep erases it once the file is free");

        using (var reader = query.ExecuteReader())
        {
            reader.Read();
            var saves = Enumerable.Range(0, 3).Select(i => Send(http, "POST", "/notes", 503, rooms.Note(Guid.NewGuid(), "Blocked", $"Save {i}"))).ToArray();
            // The host holds the file's write lock while its first save waits for the reader.
            using var probe = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = rooms.File, Pooling = false, DefaultTimeout = 1 }.ToString());
            probe.Open();
            bool Saving()
            {
                try { probe.BeginTransaction().Dispose(); return false; }
                catch (SqliteException e) when (e.SqliteErrorCode == 5) { return true; }
            }
            watch.Restart();
            while (!Saving())
            {
                if (watch.Elapsed > limit) throw new InvalidOperationException("FAIL memory: no save reached the file");
                await Task.Delay(10);
            }
            var sweep = Task.Run(sleep.Fire);
            using (var response = await http.GetAsync(RoomApi.Prefix + "/rooms")) Check(response.IsSuccessStatusCode, "the rooms answer while saves wait");
            watch.Restart();
            await host.StopAsync();
            Check(watch.Elapsed < limit, $"three blocked saves and a sweep hold the stop for one short wait, not one after another ({watch.Elapsed.TotalSeconds:0.0} s)");
            await Task.WhenAll(saves);
            await sweep;
        }
        Check(!rooms.OnDisk("Blocked") && log.Lines.Count(l => l.Id.Id == 5130) == 1, "the saves were refused, and the sweep that the stop ended is not reported as a failure");
    });

    static async Task Storage(Rooms rooms)
    {
        async Task<string?> Refused<T>(Func<Task<WebApplication>> build) where T : Exception
        {
            try { await using var host = await build(); return null; }
            catch (T e) { return e.Message; }
        }
        await rooms.Serve(async (http, _, _) =>
        {
            Check(await Refused<IOException>(() => rooms.Build(data: Path.Combine(rooms.Root, "data2"))) is not null, "a second host on the same notes is refused");
            await Send(http, "GET", "/state", 200);
        });
        Directory.Delete(rooms.Folder, true);
        if (OperatingSystem.IsWindows()) { Console.WriteLine("SKIP memory: links and shared folders are made here only on Linux"); return; }

        foreach (string project in new[] { ProjectMemoryDeployment.ContentFolder, ProjectMemoryDeployment.ControlFolder })
        {
            string link = Path.Combine(rooms.Root, project);
            File.CreateSymbolicLink(link, rooms.Folder);
            Check(await Refused<ArgumentException>(() => rooms.Build()) is { } reason && reason.Contains("separate") && !File.Exists(rooms.File), $"a {project} folder that leads to the notes is refused");
            File.Delete(link);
        }
        File.SetUnixFileMode(rooms.Folder, File.GetUnixFileMode(rooms.Folder) | UnixFileMode.GroupRead);
        Check(await Refused<UnauthorizedAccessException>(() => rooms.Build()) is not null && !File.Exists(rooms.File), "a notes folder that other accounts can read is refused");
        Directory.Delete(rooms.Folder);
        File.SetUnixFileMode(rooms.Root, File.GetUnixFileMode(rooms.Root) | UnixFileMode.GroupRead);
        Check(await Refused<UnauthorizedAccessException>(() => rooms.Build()) is not null && !Directory.Exists(rooms.Folder), "a rooms folder that other accounts can read gets no notes folder");
    }
}
