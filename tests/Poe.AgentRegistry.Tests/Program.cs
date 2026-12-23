using System.Collections.Immutable;
using System.Text;
using Microsoft.Data.Sqlite;
using Poe.AgentRegistry;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Providers;

var tests = new (string Name, Func<Fixture, Task> Run)[] {
    ("enrollment, immutable identity, bounded pages and audited revisions", Enrollment),
    ("three participants, room-local roles and two-seat compatibility", Rosters),
    ("the contract's seat ceiling bounds a roster, not the inventory", Ceiling),
    ("only the authenticated operator manages the registry", Authorization),
    ("stale identities and forged or unentitled capabilities fail closed", Forged),
    ("host revocation prevents all adapter probes and database writes", RevokedBeforeContact),
    ("revocation during enrollment stops the next probe or commit", RevokedDuringEnrollment),
    ("unknown host entitlement permits disabled staging but no active seat", UnknownEntitlement),
    ("health, revocation, safe errors and offline disable", Revocation),
    ("competing connections cannot return a stale roster or grant", Race),
    ("cancelled probes and interrupted audit writes roll back", Rollback),
    ("durability, private operator binding and secret-free storage", Durable),
    ("foreign databases and future schemas are refused", Foreign),
};
foreach (var test in tests)
{
    using var fixture = new Fixture();
    await test.Run(fixture);
    Console.WriteLine("PASS " + test.Name);
}
Console.WriteLine($"{tests.Length} registry test groups passed");

static async Task Enrollment(Fixture f)
{
    var (a, b, c) = await f.Three();
    var page = f.Registry.List(f.Caller, null, 2);
    var rest = f.Registry.List(f.Caller, page[^1].AgentId, 2);
    Assert(page.Count == 2 && rest.Count == 1);
    Assert(page.Concat(rest).Select(x => x.AgentId).Order().SequenceEqual(new[] { a.AgentId, b.AgentId, c.AgentId }.Order()));
    Assert(a.AgentId != b.AgentId && a.ProviderId == b.ProviderId && a.EnrollmentId != b.EnrollmentId);
    Assert(!a.Enabled && a.Revision == 1 && !(await f.Registry.InspectAsync(f.Caller, a.AgentId, default)).Registration.Enabled);
    await Reject(ErrorCode.Conflict, () => f.Registry.EnrollAsync(f.Caller, a.EnrollmentId, default));
    var impersonation = f.Bindings[a.EnrollmentId].Approved with { AgentId = f.Caller.ActorId };
    await Reject(ErrorCode.Denied, () => f.Registry.EnrollAsync(f.Caller, f.Add(new(impersonation, new TestAdapter(impersonation))), default));
    var duplicate = f.Add(f.Bindings[a.EnrollmentId]);
    await Reject(ErrorCode.Conflict, () => f.Registry.EnrollAsync(f.Caller, duplicate, default));
    var enabled = await f.Enable(a);
    var repeated = await f.Enable(enabled);
    var disabled = await f.Registry.SetEnabledAsync(f.Caller, a.AgentId, repeated.Revision, false, default);
    Assert(enabled.Revision == 2 && repeated == enabled && disabled.Revision == 3 && !disabled.Enabled);
    await Reject(ErrorCode.StaleVersion, () => f.Enable(a));
    var audit = f.Registry.ReadAudit(f.Caller, 0, 3).Concat(f.Registry.ReadAudit(f.Caller, 3, 3)).ToArray();
    Assert(audit.Length == 5 && audit.All(e => e.ActorId == f.Caller.ActorId));
    Assert(audit.Select(e => e.Sequence).SequenceEqual(new long[] { 1, 2, 3, 4, 5 }));
    Assert(audit.Where(e => e.AgentId == a.AgentId).Select(e => e.Change)
        .SequenceEqual(new[] { RegistryChange.Enrolled, RegistryChange.Enabled, RegistryChange.Disabled }));
    await Reject(ErrorCode.InvalidInput, () => Task.FromResult(f.Registry.List(f.Caller, null, 101)));
    await Reject(ErrorCode.InvalidInput, () => Task.FromResult(f.Registry.ReadAudit(f.Caller, -1, 1)));
}

static async Task Rosters(Fixture f)
{
    var (a, b, c) = await f.Three();
    var room = Guid.NewGuid();
    await Reject(ErrorCode.Denied, () => f.Roster(room, [Seat(a), Seat(b)]));
    var seats = ImmutableArray.Create(Seat(await f.Enable(a)), Seat(await f.Enable(b)), Seat(await f.Enable(c)));
    var roster = await f.Roster(room, seats);
    var other = seats.SetItem(0, seats[0] with { Participant = new(a.AgentId, "reviewer") });
    var second = await f.Roster(Guid.NewGuid(), other);
    Assert(roster.RoomId != second.RoomId && roster.Seats.Length == 3 && roster.Seats[0].Participant.Role == "builder");
    Assert(second.Seats[0].Participant.Role == "reviewer" && second.Seats[0].Participant.AgentId == roster.Seats[0].Participant.AgentId);
    await Reject(ErrorCode.InvalidInput, () => f.Roster(room, [seats[0]]));
    await Reject(ErrorCode.InvalidInput, () => f.Roster(room, seats.Add(seats[0])));
    await Reject(ErrorCode.InvalidInput, () => f.Roster(room, [seats[0], seats[0]]));
    await Reject(ErrorCode.InvalidInput, () => f.Roster(Guid.Empty, seats));
    await Reject(ErrorCode.StaleVersion, () => f.Roster(room, seats.SetItem(0, Seat(a))));
    await Reject(ErrorCode.NotFound, () => f.Roster(room, seats.SetItem(0, seats[0] with { Participant = new(Guid.NewGuid(), "builder") })));
    await Reject(ErrorCode.InvalidInput, () => f.Roster(room, seats.SetItem(0, seats[0] with { Requested = [(Capability)90] })));
    await Reject(ErrorCode.InvalidInput, () => f.Roster(room, seats.SetItem(0, seats[0] with { Requested = [Capability.Streaming, Capability.Streaming] })));
    await Reject(ErrorCode.Denied, () => f.Roster(room, seats.SetItem(0, seats[0] with { Requested = [Capability.Streaming] })));
    using var db = f.Open();
    var pilot = new AgentInventory(db, f.Caller.ActorId, f.Resolve, Fixture.ContainsCredential);
    await pilot.PrepareRosterAsync(f.Caller, room, [seats[0], seats[1]], default);
    await Reject(ErrorCode.InvalidInput, () => pilot.PrepareRosterAsync(f.Caller, room, seats, default));
    await Reject(ErrorCode.InvalidInput, () => pilot.PrepareRosterAsync(f.Caller, room, [seats[0]], default));
    var single = new AgentInventory(db, f.Caller.ActorId, f.Resolve, Fixture.ContainsCredential, minParticipants: 1);
    Assert((await single.PrepareRosterAsync(f.Caller, room, [seats[0]], default)).Seats.Length == 1);
    await Reject(ErrorCode.InvalidInput, () => single.PrepareRosterAsync(f.Caller, room, [], default));
    await Reject(ErrorCode.InvalidInput, () => single.PrepareRosterAsync(f.Caller, room, seats, default));
    foreach (int minimum in new[] { 0, 3 })
        try
        {
            _ = new AgentInventory(db, f.Caller.ActorId, f.Resolve, Fixture.ContainsCredential, minParticipants: minimum);
            throw new InvalidOperationException("An unsupported participant minimum was accepted.");
        }
        catch (ArgumentException) { }
    var resume = f.Bindings[a.EnrollmentId].Approved with { AgentId = Guid.NewGuid(), Capabilities = [Capability.NativeSessionResume] };
    var resumeEntry = await f.Enable(await f.Registry.EnrollAsync(f.Caller, f.Add(new(resume, new TestAdapter(resume))), default));
    await Reject(ErrorCode.Denied, () => f.Roster(room, [Seat(resumeEntry) with { Requested = [Capability.NativeSessionResume] }, seats[1]]));
    var create = new CreateRoom(Guid.NewGuid(), null, "Pilot", RoomMode.Roundtable,
        [seats[0].Participant, seats[1].Participant], RoomLimits.Pilot, Classification.NonSensitive);
    create.Validate();
    await Reject(ErrorCode.TooLarge, () => { (create with { Participants = [.. seats.Select(x => x.Participant)] }).Validate(); return Task.CompletedTask; });
}

static async Task Ceiling(Fixture f)
{
    using var db = f.Open();
    AgentInventory Limited(int limit) => new(db, f.Caller.ActorId, f.Resolve, Fixture.ContainsCredential, limit);
    foreach (int limit in new[] { 1, RoomSpec.MaxSeats + 1, 100 })
        try
        {
            _ = Limited(limit);
            throw new InvalidOperationException($"A participant limit of {limit} was accepted.");
        }
        catch (ArgumentException) { }

    // More agents than one room can seat. Each stays enrolled, enabled and available to some room.
    var seats = new List<AgentSelection>();
    while (seats.Count <= RoomSpec.MaxSeats)
    {
        var (a, b, c) = await f.Three();
        foreach (var entry in new[] { a, b, c }) seats.Add(Seat(await f.Enable(entry)));
    }
    var registry = Limited(RoomSpec.MaxSeats);
    var entries = registry.List(f.Caller, null, 100);
    Assert(entries.Count == seats.Count && entries.All(e => e.Enabled));
    foreach (var full in new[] { seats.Take(RoomSpec.MaxSeats), seats.TakeLast(RoomSpec.MaxSeats) })
    {
        var roster = await registry.PrepareRosterAsync(f.Caller, Guid.NewGuid(), [.. full], default);
        new RoomSpec(roster.RoomId, null, "Full room", StrategyRef.Roundtable,
            [.. roster.Seats.Select(s => new Seat(s.Participant.AgentId, s.Participant.Role, s.ExpectedRevision))],
            new(1, RoomSpec.MaxSeats + 1, 60, 600, 32768), Classification.NonSensitive, "fixture.v2", 1, []).ValidateNew();
    }
    await Reject(ErrorCode.InvalidInput, () => registry.PrepareRosterAsync(f.Caller, Guid.NewGuid(),
        [.. seats.Take(RoomSpec.MaxSeats + 1)], default));
    Assert(registry.List(f.Caller, null, 100).SequenceEqual(entries));
}

static async Task Authorization(Fixture f)
{
    var (a, b, _) = await f.Three();
    var other = new Caller(Guid.NewGuid());
    await Reject(ErrorCode.Unauthorized, () => f.Registry.EnrollAsync(other, Guid.NewGuid(), default));
    await Reject(ErrorCode.Unauthorized, () => Task.FromResult(f.Registry.List(other, null, 1)));
    await Reject(ErrorCode.Unauthorized, () => Task.FromResult(f.Registry.ReadAudit(other, 0, 1)));
    await Reject(ErrorCode.Unauthorized, () => f.Registry.SetEnabledAsync(other, a.AgentId, a.Revision, true, default));
    await Reject(ErrorCode.Unauthorized, () => f.Registry.InspectAsync(other, a.AgentId, default));
    await Reject(ErrorCode.Unauthorized, () => f.Registry.PrepareRosterAsync(other, Guid.NewGuid(), [Seat(a), Seat(b)], default));
    await Reject(ErrorCode.Unavailable, () => f.Registry.EnrollAsync(f.Caller, Guid.NewGuid(), default));
    Assert(f.Registry.ReadAudit(f.Caller, 0, 100).Count == 3);
}

static async Task Forged(Fixture f)
{
    var (a, _, _) = await f.Three();
    var native = f.Bindings[a.EnrollmentId];
    var pin = native.Approved;
    var adapter = new TestAdapter(pin);
    f.Bindings[a.EnrollmentId] = new(pin, adapter);
    foreach (var forged in new[] {
        pin with { AgentId = Guid.NewGuid() }, pin with { ProviderId = Guid.NewGuid() }, pin with { ModelId = "other" },
        pin with {ExecutionProfile = "fixture.other"}, pin with {Capabilities=[Capability.StructuredResponse,Capability.ReadOnlyTools]} })
    {
        adapter.Report = forged;
        await Reject(ErrorCode.Denied, () => f.Enable(a));
    }
    adapter.Report = pin;
    foreach (var replaced in new[] {pin with {ModelId="other"},pin with {AgentId=Guid.NewGuid()},pin with {ProviderId=Guid.NewGuid()},
        pin with {ExecutionProfile="fixture.other"},pin with {Capabilities=[Capability.StructuredResponse,Capability.ReadOnlyTools]}})
    {
        f.Bindings[a.EnrollmentId] = new(replaced, adapter);
        await Reject(ErrorCode.StaleVersion, () => f.Registry.InspectAsync(f.Caller, a.AgentId, default));
    }
    f.Bindings[a.EnrollmentId] = new(pin, adapter);
    adapter.Report = pin with { Capabilities = [] };
    var enabled = await f.Enable(a);
    Assert((await f.Registry.InspectAsync(f.Caller, enabled.AgentId, default)).Registration.Capabilities.IsEmpty);
}

static async Task RevokedBeforeContact(Fixture f)
{
    var (enabled, available, disabled) = await f.Three();
    enabled = await f.Enable(enabled);
    available = await f.Enable(available);
    using var observerDb = f.Open();
    var observer = new AgentInventory(observerDb, f.Caller.ActorId, f.Resolve, Fixture.ContainsCredential);
    var entries = observer.List(f.Caller, null, 100);
    var audit = observer.ReadAudit(f.Caller, 0, 100);
    var source = f.Bindings[available.EnrollmentId].Approved;
    var other = new TestAdapter(source);
    f.Bindings[available.EnrollmentId] = new(source, other);

    foreach (var (policy, hostEnabled) in new[] {
        (Entitlement.Denied, true), (Entitlement.Permitted, false) })
    {
        TestAdapter Revoke(Guid enrollment, AgentRegistration pin)
        {
            // A torn-down adapter would report Unavailable if contacted. The host's denial takes precedence.
            var adapter = new TestAdapter(pin) { OnDiscover = () => throw new InvalidOperationException("revoked adapter") };
            f.Bindings[enrollment] = new(pin with { Enabled = hostEnabled, PolicyStatus = policy }, adapter);
            return adapter;
        }

        var newId = Guid.NewGuid();
        var newAdapter = Revoke(newId, source with { AgentId = Guid.NewGuid() });
        var disabledAdapter = Revoke(disabled.EnrollmentId, f.Bindings[disabled.EnrollmentId].Approved);
        var enabledAdapter = Revoke(enabled.EnrollmentId, f.Bindings[enabled.EnrollmentId].Approved);

        await Reject(ErrorCode.Denied, () => f.Registry.EnrollAsync(f.Caller, newId, default));
        await Reject(ErrorCode.Denied, () => f.Enable(disabled));
        await Reject(ErrorCode.Denied, () => f.Roster(Guid.NewGuid(), [Seat(available), Seat(enabled)]));
        var inspection = await f.Registry.InspectAsync(f.Caller, enabled.AgentId, default);
        Assert(!inspection.Registration.Enabled && inspection.Registration.Capabilities.IsEmpty &&
            inspection.Health == ProviderHealth.Denied);
        Assert(new[] { newAdapter, disabledAdapter, enabledAdapter, other }.All(a => a.DiscoverCalls == 0 && a.HealthCalls == 0),
            "Rejected enrollment, enable, inspection and roster must make zero probes across all seats");
        Assert(observer.List(f.Caller, null, 100).SequenceEqual(entries) && observer.ReadAudit(f.Caller, 0, 100).SequenceEqual(audit),
            "A rejected operation must preserve durable entries, revisions and audit history");
    }
}

static async Task UnknownEntitlement(Fixture f)
{
    var (other, _, _) = await f.Three();
    other = await f.Enable(other);
    var permitted = f.Bindings[other.EnrollmentId].Approved with { AgentId = Guid.NewGuid() };
    var pending = permitted with { PolicyStatus = Entitlement.Unknown };
    var adapter = new TestAdapter(permitted);
    var id = f.Add(new(pending, adapter));
    var entry = await f.Registry.EnrollAsync(f.Caller, id, default);
    Assert(!entry.Enabled && adapter.DiscoverCalls == 1 && adapter.HealthCalls == 1);
    var status = await f.Registry.InspectAsync(f.Caller, entry.AgentId, default);
    Assert(!status.Registration.Enabled && status.Registration.PolicyStatus == Entitlement.Unknown &&
        status.Health == ProviderHealth.Ready && status.Registration.Capabilities.Contains(Capability.StructuredResponse));
    await Reject(ErrorCode.Denied, () => f.Enable(entry));

    f.Bindings[id] = new(permitted, adapter);
    entry = await f.Enable(entry);
    f.Bindings[id] = new(pending, adapter);
    await Reject(ErrorCode.Denied, () => f.Roster(Guid.NewGuid(), [Seat(other), Seat(entry)]));
    Assert(f.Registry.ReadAudit(f.Caller, 0, 100).Where(e => e.AgentId == entry.AgentId)
        .Select(e => e.Change).SequenceEqual(new[] { RegistryChange.Enrolled, RegistryChange.Enabled }));
}

static async Task RevokedDuringEnrollment(Fixture f)
{
    var (existing, _, _) = await f.Three();
    var source = f.Bindings[existing.EnrollmentId].Approved;
    using var observerDb = f.Open();
    var observer = new AgentInventory(observerDb, f.Caller.ActorId, f.Resolve, Fixture.ContainsCredential);
    var entries = observer.List(f.Caller, null, 100);
    var audit = observer.ReadAudit(f.Caller, 0, 100);

    foreach (bool duringHealth in new[] { false, true })
    {
        var pin = source with { AgentId = Guid.NewGuid() };
        var adapter = new TestAdapter(pin);
        var enrollment = f.Add(new(pin, adapter));
        void Revoke() => f.Bindings[enrollment] = new(pin with { PolicyStatus = Entitlement.Denied }, adapter);
        if (duringHealth) adapter.Probe = () => { Revoke(); return Task.CompletedTask; };
        else adapter.OnDiscover = Revoke;

        await Reject(ErrorCode.Denied, () => f.Registry.EnrollAsync(f.Caller, enrollment, default));
        Assert(adapter.DiscoverCalls == 1 && adapter.HealthCalls == (duringHealth ? 1 : 0),
            "Revoking during discovery must stop the health probe");
        Assert(observer.List(f.Caller, null, 100).SequenceEqual(entries) && observer.ReadAudit(f.Caller, 0, 100).SequenceEqual(audit),
            "A rejected operation must preserve durable entries, revisions and audit history");
    }
}

static async Task Revocation(Fixture f)
{
    var (a, _, _) = await f.Three();
    var pin = f.Bindings[a.EnrollmentId].Approved;
    var adapter = new TestAdapter(pin);
    f.Bindings[a.EnrollmentId] = new(pin, adapter);
    foreach (var health in Enum.GetValues<ProviderHealth>().Where(x => x != ProviderHealth.Ready))
    {
        adapter.Health = health;
        Assert((await f.Registry.InspectAsync(f.Caller, a.AgentId, default)).Health == health);
        await Reject(ErrorCode.Denied, () => f.Enable(a));
    }
    adapter.Health = ProviderHealth.Ready;
    foreach (var policy in new[] { Entitlement.Unknown, Entitlement.Denied })
    {
        f.Bindings[a.EnrollmentId] = new(pin with { PolicyStatus = policy }, adapter);
        await Reject(ErrorCode.Denied, () => f.Enable(a));
        f.Bindings[a.EnrollmentId] = new(pin, adapter);
        adapter.Report = pin with { PolicyStatus = policy };
        await Reject(ErrorCode.Denied, () => f.Enable(a));
        adapter.Report = pin;
    }
    f.Bindings[a.EnrollmentId] = new(pin with { Enabled = false }, adapter);
    await Reject(ErrorCode.Denied, () => f.Enable(a));
    f.Bindings[a.EnrollmentId] = new(pin, adapter);
    adapter.Report = pin with { Enabled = false };
    await Reject(ErrorCode.Denied, () => f.Enable(a));
    adapter.Report = pin;
    adapter.Probe = () => throw new InvalidOperationException(Fixture.Secret);
    await Reject(ErrorCode.Unavailable, () => f.Enable(a));
    adapter.Probe = null;
    var enabled = await f.Enable(a);
    f.Bindings.Remove(a.EnrollmentId);
    await Reject(ErrorCode.Unavailable, () => f.Registry.InspectAsync(f.Caller, a.AgentId, default));
    var disabled = await f.Registry.SetEnabledAsync(f.Caller, a.AgentId, enabled.Revision, false, default);
    Assert(!disabled.Enabled);
    await Reject(ErrorCode.Unavailable, () => f.Enable(disabled));
}

static async Task Race(Fixture f)
{
    var (a, b, _) = await f.Three();
    a = await f.Enable(a);
    b = await f.Enable(b);
    using var db = f.Open();
    var other = new AgentInventory(db, f.Caller.ActorId, f.Resolve, Fixture.ContainsCredential);
    var binding = f.Bindings[b.EnrollmentId];
    var adapter = new TestAdapter(binding.Approved);
    f.Bindings[b.EnrollmentId] = new(binding.Approved, adapter);
    var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    adapter.Probe = () => pending.Task;
    var roster = f.Roster(Guid.NewGuid(), [Seat(a), Seat(b)]);
    Assert(!roster.IsCompleted);
    a = await other.SetEnabledAsync(f.Caller, a.AgentId, a.Revision, false, default);
    pending.SetResult();
    await Reject(ErrorCode.StaleVersion, () => roster);
    a = await f.Enable(a);
    var first = f.Bindings[a.EnrollmentId];
    adapter.Probe = () =>
    {
        f.Bindings[a.EnrollmentId] = first with { Approved = first.Approved with { PolicyStatus = Entitlement.Denied } };
        return Task.CompletedTask;
    };
    await Reject(ErrorCode.Denied, () => f.Roster(Guid.NewGuid(), [Seat(a), Seat(b)]));
    adapter.Probe = () =>
    {
        f.Bindings[b.EnrollmentId] = binding with { Approved = binding.Approved with { PolicyStatus = Entitlement.Denied } };
        return Task.CompletedTask;
    };
    await Reject(ErrorCode.Denied, () => f.Enable(b));
    f.Bindings[b.EnrollmentId] = new(binding.Approved, adapter);
    pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    adapter.Probe = () => pending.Task;
    var refreshing = f.Enable(b);
    await other.SetEnabledAsync(f.Caller, b.AgentId, b.Revision, false, default);
    pending.SetResult();
    await Reject(ErrorCode.StaleVersion, () => refreshing);
}

static async Task Rollback(Fixture f)
{
    var (a, _, _) = await f.Three();
    var bind = f.Bindings[a.EnrollmentId];
    var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var adapter = new TestAdapter(bind.Approved) { Probe = () => pending.Task };
    f.Bindings[a.EnrollmentId] = new(bind.Approved, adapter);
    using var stop = new CancellationTokenSource();
    var enabling = f.Registry.SetEnabledAsync(f.Caller, a.AgentId, a.Revision, true, stop.Token);
    stop.Cancel();
    try { await enabling; throw new Exception("Expected cancelled enable"); }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    pending.SetResult();
    Assert(f.Registry.List(f.Caller, null, 100).Contains(a));
    f.Bindings[a.EnrollmentId] = bind;
    using var db = f.Open();
    using var cmd = db.CreateCommand();
    cmd.CommandText = "CREATE TRIGGER reject_audit BEFORE INSERT ON audit BEGIN SELECT raise(ABORT, 'fixture audit failure'); END";
    cmd.ExecuteNonQuery();
    try { await f.Enable(a); throw new Exception("Expected failed audit"); }
    catch (SqliteException ex) when (ex.SqliteErrorCode == 19) { }
    Assert(f.Registry.List(f.Caller, null, 100).Contains(a) && f.Registry.ReadAudit(f.Caller, 0, 100).Count == 3);
}

static async Task Durable(Fixture f)
{
    var (a, _, _) = await f.Three();
    a = await f.Enable(a);
    var binding = f.Bindings[a.EnrollmentId];
    var sensitive = binding.Approved with { AgentId = Guid.NewGuid(), ModelId = Fixture.Secret };
    await Reject(ErrorCode.Denied, () => f.Registry.EnrollAsync(f.Caller, f.Add(new(sensitive, new TestAdapter(sensitive))), default));
    var profile = sensitive with { ModelId = "x", ExecutionProfile = Fixture.Secret };
    await Reject(ErrorCode.Denied, () => f.Registry.EnrollAsync(f.Caller, f.Add(new(profile, new TestAdapter(profile))), default));
    f.CloseOriginal();
    using (var db = f.Open())
    {
        await Reject(ErrorCode.Unauthorized, () => Task.FromResult(new AgentInventory(db, Guid.NewGuid(), f.Resolve, Fixture.ContainsCredential)));
        var reopened = new AgentInventory(db, f.Caller.ActorId, f.Resolve, Fixture.ContainsCredential);
        Assert(reopened.List(f.Caller, null, 100).Contains(a) && reopened.ReadAudit(f.Caller, 0, 100).Count == 4);
        var view = await reopened.InspectAsync(f.Caller, a.AgentId, default);
        Assert(view.Registration.Enabled && view.Registration.ModelId == binding.Approved.ModelId);
    }

    // All non-pooled SQLite handles must be closed before Windows can open the database for a raw byte scan.
    var bytes = Encoding.Latin1.GetString(File.ReadAllBytes(f.Path));
    Assert(bytes.Contains(a.AgentId.ToString("N"), StringComparison.Ordinal));
    Assert(!bytes.Contains(Fixture.Secret, StringComparison.Ordinal) && !bytes.Contains(binding.Approved.ModelId, StringComparison.Ordinal) &&
        !bytes.Contains(binding.Approved.ExecutionProfile, StringComparison.Ordinal));
}

static async Task Foreign(Fixture f)
{
    foreach (var sql in new[] { "CREATE TABLE other (value TEXT)", "PRAGMA application_id=2", "PRAGMA user_version=2" })
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
        await Reject(ErrorCode.UnsupportedVersion, () => Task.FromResult(new AgentInventory(db, f.Caller.ActorId, f.Resolve, Fixture.ContainsCredential)));
        cmd.CommandText = "SELECT count(*) FROM sqlite_schema WHERE name='registry_owner'";
        Assert(Convert.ToInt64(cmd.ExecuteScalar()) == 0);
    }
}

static AgentSelection Seat(InventoryEntry entry) => new(new(entry.AgentId, "builder"), entry.Revision, [Capability.StructuredResponse]);
static void Assert(bool condition, string message = "Assertion failed") { if (!condition) throw new Exception(message); }
static async Task Reject(ErrorCode code, Func<Task> operation)
{
    try { await operation(); }
    catch (ContractException ex) when (ex.Code == code && ex.Message == code.ToString()) { return; }
    throw new Exception($"Expected {code}");
}

sealed class Fixture : IDisposable
{
    public const string Secret = "fixture.credential.canary";
    readonly SqliteConnection db;
    readonly string directory = Directory.CreateTempSubdirectory("poe-registry-").FullName;
    public readonly Caller Caller = new(Guid.NewGuid());
    public readonly Dictionary<Guid, HostEnrollment> Bindings = new();
    public readonly AgentInventory Registry;
    public string Path => System.IO.Path.Combine(directory, "inventory.db");
    public Fixture()
    {
        db = Open();
        Registry = new(db, Caller.ActorId, Resolve, ContainsCredential, 3);
    }
    public static bool ContainsCredential(string text) => text.Contains(Secret, StringComparison.Ordinal);
    public HostEnrollment? Resolve(Guid id) => Bindings.GetValueOrDefault(id);
    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }
    public Guid Add(HostEnrollment binding)
    {
        var id = Guid.NewGuid();
        Bindings.Add(id, binding);
        return id;
    }
    public async Task<(InventoryEntry, InventoryEntry, InventoryEntry)> Three()
    {
        var provider = Guid.NewGuid();
        async Task<InventoryEntry> One(Guid providerId)
        {
            var adapter = NativeAdapter.CreateSynthetic(Guid.NewGuid(), providerId);
            var registration = await adapter.DiscoverAsync(default);
            return await Registry.EnrollAsync(Caller, Add(new(registration, adapter)), default);
        }
        return (await One(provider), await One(provider), await One(Guid.NewGuid()));
    }
    public Task<InventoryEntry> Enable(InventoryEntry entry) => Registry.SetEnabledAsync(Caller, entry.AgentId, entry.Revision, true, default);
    public Task<RoomRoster> Roster(Guid room, ImmutableArray<AgentSelection> seats) => Registry.PrepareRosterAsync(Caller, room, seats, default);
    public void CloseOriginal() => db.Close();
    public void Dispose() { db.Dispose(); Directory.Delete(directory, true); }
}

sealed class TestAdapter(AgentRegistration registration) : IProviderAdapter
{
    public AgentRegistration Report = registration;
    public ProviderHealth Health = ProviderHealth.Ready;
    public int DiscoverCalls, HealthCalls;
    public Action? OnDiscover;
    public Func<Task>? Probe;
    public Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation)
    {
        DiscoverCalls++;
        OnDiscover?.Invoke();
        return Task.FromResult(Report);
    }
    public async Task<ProviderHealth> HealthAsync(CancellationToken cancellation)
    {
        HealthCalls++;
        if (Probe != null) await Probe();
        return Health;
    }
    public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken cancellation) => throw new Exception("Inventory attempted a turn");
}
