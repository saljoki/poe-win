using System.Collections.Immutable;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Engine.Peer;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Providers;
using Poe.Providers.Google;
using Poe.Providers.Grok;
using Poe.Rooms.BoundaryFixture;
using Poe.Runtime.Windows.Collaboration;
using PoeWin;

// #115 / #114: rooms of three different providers through the real Alpha host. Grok and Antigravity run behind their own adapter,
// hold record and contained launcher, and scripted clients speak their protocols. Only this seam can add them: see Refusals.
internal static partial class AlphaHostNativeChecks
{
    static async Task RunThreeProvidersAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        Names();
        Refusals(server, peer);
        var options = new RoomsPilot.Options(true, 8741, server.GetCertHashString(HashAlgorithmName.SHA256), peer.GetCertHashString(HashAlgorithmName.SHA256),
            [Seat("codex", "1001"), Seat("claude", "1002")], 2, new(AlphaRoom: true));
        using var bench = new ProviderBench(options);
        NativeSeatProvider[] others = [NativeSeatProvider.Grok, NativeSeatProvider.Antigravity];
        await using (var app = await bench.BuildAsync(server, options with { Features = null }))
        {
            var agents = await app.Services.GetRequiredService<Poe.Collaboration.Engine.RoomService>().ListAgentsAsync(app.Services.GetRequiredService<Caller>(), null, 10, default);
            Check(app.Services.GetService<AlphaRooms>() is null && agents.Items.Select(a => (a.AgentId, a.ExecutionProfile)).ToHashSet()
                    .SetEquals([(bench.Agent(NativeSeatProvider.Codex), "native.codex"), (bench.Agent(NativeSeatProvider.Claude), "native.claude")]),
                "without AlphaRoom the host has exactly its two enrolled seats, and the same stand-ins add none");
        }

        await MismatchesAsync(bench, server, options);
        // Three hosts over the same files, one after the other: a sign-in failure and an unknown ending each have to outlive a restart.
        var signIns = new Dictionary<NativeSeatProvider, (AlphaAccountHold Hold, int Contacts)>();
        await StartedAsync(bench, server, options, async (host, owner, listener) =>
        {
            Check((await host.AgentsAsync(owner, default)).ToDictionary(a => a.Id, a => (a.DisplayName, a.Selectable)).OrderBy(a => a.Value.DisplayName)
                .SequenceEqual(new[] { (NativeSeatProvider.Antigravity, "Antigravity"), (NativeSeatProvider.Claude, "Claude Code"), (NativeSeatProvider.Codex, "Codex"), (NativeSeatProvider.Grok, "Grok Build") }
                    .Select(p => KeyValuePair.Create(bench.Agent(p.Item1), (p.Item2, true)))), "the catalog offers each provider's seat under its own name");
            // Grok and Antigravity each as the partner of a Claude or Codex lead, and as the lead that writes the synthesis.
            await CompletedAsync(bench, host, owner, [NativeSeatProvider.Codex, NativeSeatProvider.Grok, NativeSeatProvider.Antigravity]);
            await CompletedAsync(bench, host, owner, [NativeSeatProvider.Antigravity, NativeSeatProvider.Claude, NativeSeatProvider.Grok]);
            await CompletedAsync(bench, host, owner, [NativeSeatProvider.Grok, NativeSeatProvider.Antigravity, NativeSeatProvider.Claude]);
            foreach (var provider in others) await LimitedAsync(bench, host, owner, listener, peer, provider);
            foreach (var provider in others.Append(NativeSeatProvider.Claude)) signIns[provider] = await SignedOutAsync(bench, host, owner, listener, peer, provider);
        });
        await StartedAsync(bench, server, options, async (host, owner, listener) =>
        {
            foreach (var (provider, (hold, contacts)) in signIns) await SignedInAsync(bench, host, owner, listener, peer, provider, hold, contacts);
            foreach (var provider in others) await UncertainAsync(bench, host, owner, listener, peer, provider);
        });
        var before = bench.Records();
        await StartedAsync(bench, server, options, async (host, owner, listener) =>
        {
            var agents = await host.AgentsAsync(owner, default);
            int turns = bench.Turns.Count;
            foreach (var provider in others)
                await Denied(() => Create(host, owner, bench.Participants([NativeSeatProvider.Codex, NativeSeatProvider.Claude, provider])));
            foreach (var provider in others) await UnrecordedAsync(bench, host, owner, listener, peer, provider);
            await CompletedAsync(bench, host, owner, [NativeSeatProvider.Codex, NativeSeatProvider.Claude]);
            var after = bench.Records();
            Check(agents.All(a => a.Selectable == !others.Any(p => a.Id == bench.Agent(p))) &&
                agents.Where(a => !a.Selectable).All(a => a is { Reason: PeerReasons.TurnUnknown, Quota: "held" }),
                "after a restart the room's holds still keep both uncertain seats out, and Claude and Codex are still offered");
            Check(others.All(p => after[p] is { Held: false, Pending.Count: 1 } && after[p].Pending.SequenceEqual(before[p].Pending)),
                "after a restart each uncertain seat's own record still shows the same unended launch");
            Check(!bench.Turns.Skip(turns).Any(t => others.Contains(t.Provider)), "after a restart neither uncertain seat is contacted while another room runs");
        });
    }

    static async Task StartedAsync(ProviderBench bench, X509Certificate2 server, RoomsPilot.Options options, Func<AlphaRooms, Caller, AlphaHostChecks.InMemoryServer, Task> run)
    {
        var listener = new AlphaHostChecks.InMemoryServer();
        await using var app = await bench.BuildAsync(server, options, listener);
        await app.StartAsync();
        var (host, owner) = Services(app.Services);
        await run(host, owner, listener);
        await app.StopAsync();
    }

    static void Names()
    {
        var providers = Enum.GetValues<NativeSeatProvider>();
        Check(providers.Select(AlphaNativeSeat.Name).Distinct().Count() == providers.Length, "every native provider has a display name of its own");
        try { AlphaNativeSeat.Name((NativeSeatProvider)providers.Length); }
        catch (InvalidDataException) { Check(true, "a provider without a display name is refused, not shown as another one"); return; }
        throw new InvalidOperationException("FAIL an unknown provider was named.");
    }

    // #174: a third native seat, and any Grok or Antigravity seat, needs the owner's approval. No configuration can ask for one.
    static void Refusals(X509Certificate2 server, X509Certificate2 peer)
    {
        string data = Integration.PrivateDirectory();
        try
        {
            var file = new FileInfo(Path.Combine(data, "pilot.json"));
            var (codex, claude) = (Seat("codex", "1001"), Seat("claude", "1002"));
            foreach (var features in new RoomsPilot.FeatureOptions?[] { null, new(AlphaRoom: true) })
                foreach (string family in new[] { "grok", "antigravity" })
                    foreach (RoomsPilot.SeatOptions[] seats in new RoomsPilot.SeatOptions[][] { [codex, claude, Seat(family, "1003")], [codex, Seat(family, "1003")], [Seat(family, "1003")] })
                    {
                        var options = new RoomsPilot.Options(true, 8741, server.GetCertHashString(HashAlgorithmName.SHA256),
                            peer.GetCertHashString(HashAlgorithmName.SHA256), seats, 2, features);
                        File.WriteAllText(file.FullName, JsonSerializer.Serialize(options).Replace("+00:00\"", "Z\"", StringComparison.Ordinal));
                        string expected = features is not null ? "Alpha native Rooms requires a Claude and a Codex seat"
                            : seats.Length > 2 ? "Rooms allows at most two seats" : "Rooms seat family must be claude or codex";
                        try { Plan(RoomsPilot.ReadOptions(file)); }
                        catch (InvalidDataException e) when (e.Message.StartsWith(expected, StringComparison.Ordinal)) { continue; }
                        throw new InvalidOperationException($"FAIL {seats.Length} configured seats with {family} were not refused.");
                    }
            Check(true, "a configured third seat, and any configured Grok or Antigravity seat, stops the host with and without AlphaRoom");
        }
        finally { Directory.Delete(data, true); }
    }

    // A seat runs only as the agent, provider, account and profile that were approved for it.
    static async Task MismatchesAsync(ProviderBench bench, X509Certificate2 server, RoomsPilot.Options options)
    {
        foreach (var (what, disguise) in new (string, Func<StandInSeat, INativeSeat>)[]
        {
            ("agent", seat => new StandInSeat(Guid.NewGuid(), seat.HoldKey, seat.Adapter)),
            ("provider", seat => new StandInSeat(seat.AgentId, seat.HoldKey, seat.Adapter, NativeSeatProvider.Codex)),
            ("account", seat => new StandInSeat(seat.AgentId, seat.HoldKey with { AccountSid = "S-1-5-21-100-200-300-1009" }, seat.Adapter)),
        })
        {
            try { await using var app = await bench.BuildAsync(server, options, alter: s => s with { CreateSeat = (hold, clock) => disguise((StandInSeat)s.CreateSeat(hold, clock)) }); }
            catch (InvalidDataException e) when (e.Message == "The Alpha runtime seat does not match its enrollment.") { continue; }
            throw new InvalidOperationException($"FAIL a stand-in that reports another {what} was composed.");
        }
        Check(true, "a stand-in that reports another agent, provider or account than its approved one stops the host");

        await using (var app = await bench.BuildAsync(server, options, alter: s => s with { Approved = s.Approved with { ExecutionProfile = "native.grok" } }))
        {
            var (host, owner) = Services(app.Services);
            var room = await Command(host, owner, await Create(host, owner, bench.Participants([NativeSeatProvider.Grok, NativeSeatProvider.Codex])), AlphaRoomCommand.Start);
            await host.Rooms.StepAsync(owner, room.Room.RoomId, default);
            var stopped = await host.Rooms.GetAsync(owner, room.Room.RoomId, default);
            Check(stopped.Events.Single(e => e.Kind == PeerEventKind.Settled).Status == TurnStatus.Denied && bench.Turns.Count == 0,
                "a stand-in whose adapter reports another profile than its approved one is refused before contact");
            await Command(host, owner, stopped, AlphaRoomCommand.Cancel);
        }
    }

    static async Task CompletedAsync(ProviderBench bench, AlphaRooms host, Caller owner, NativeSeatProvider[] providers)
    {
        string room = string.Join(", ", providers);
        var (state, turns) = await RunAsync(bench, host, owner, providers);
        Check(state.State.State == PeerRoomState.Completed && AlphaRooms.Execution(state.Room) == "native" &&
            turns.Select(t => t.Provider).SequenceEqual([.. providers, .. providers, providers[0]]) &&
            state.State.Items.Select(i => i.Answer).SequenceEqual(turns.Select(t => ProviderBench.Answer(t.Provider, t.Request))) &&
            state.State.Items.Select(i => i.Item.To).SequenceEqual(turns.Select(t => bench.Agent(t.Provider))) &&
            providers.All(p => bench.Records()[p] is { Held: false, Pending.Count: 0 }),
            $"{room}: the room completes with each provider's own answers and leaves none of its seats held");
        int seats = providers.Length;
        Check(turns.Select(t => t.Request.Purpose).SequenceEqual([.. providers.Select(_ => TurnPurpose.InitialAssessment), .. providers.Select(_ => TurnPurpose.PeerReply), TurnPurpose.Synthesis]) &&
            turns.Index().All(t => t.Item.Request.Context.Messages.Where(m => m.SenderKind == SenderKind.Agent).Select(m => (m.SenderId, m.Content))
                .SequenceEqual(t.Index < seats ? [] : turns.Take(t.Index).Select(s => (bench.Agent(s.Provider), ProviderBench.Answer(s.Provider, s.Request))))),
            $"{room}: a first assessment is given no answer, and every later turn exactly the answers before it, in order and under their own senders");
        // Claude and Codex have no scripted client: what the host hands their launcher, above, is as far as these rooms go.
        Check(turns.All(t => (t.Read is null) == (t.Provider is NativeSeatProvider.Claude or NativeSeatProvider.Codex) &&
                (t.Read is null || t.Read.SequenceEqual(t.Request.Context.Messages.Select(m => (m.SenderId, m.Content))))),
            $"{room}: each Grok and Antigravity client reads exactly the messages that its turn was given");
    }

    static async Task LimitedAsync(ProviderBench bench, AlphaRooms host, Caller owner, AlphaHostChecks.InMemoryServer listener, X509Certificate2 peer, NativeSeatProvider provider)
    {
        var (stopped, hold) = await HeldAsync(bench, host, owner, provider, TurnStatus.UsageLimited);
        var (listed, shown) = await AccountAsync(bench, listener, peer, provider);
        Check(hold.Reason == AlphaHoldReason.UsageLimited && bench.Records()[provider] is { Held: true, Pending.Count: 0 } &&
            listed.GetProperty("seat").GetProperty("usageHold").GetString() == "held" && shown.GetProperty("reason").GetString() == "usageLimited" && shown.GetProperty("releasable").GetBoolean(),
            $"{provider}: a usage limit is recorded for its account, and the holds list offers the release");
        await Command(host, owner, stopped, AlphaRoomCommand.Cancel);
        await Denied(() => Create(host, owner, bench.Participants([NativeSeatProvider.Claude, provider])));
        bench.Clock.Advance(TimeSpan.FromSeconds(2));
        var released = await AlphaHostHoldChecks.Send(listener, peer, AlphaHostHoldChecks.Release,
            AlphaHostHoldChecks.Request(Guid.NewGuid(), bench.Key(provider), hold, bench.Clock.GetUtcNow().AddSeconds(-1)));
        Check(released.Status == 200 && released.Data.GetProperty("account").GetProperty("holds").GetArrayLength() == 0 && bench.Records()[provider] is { Held: false, Pending.Count: 0 } &&
            (await host.AgentsAsync(owner, default)).All(a => a.Selectable), $"{provider}: the owner's release clears its record and its seat is offered again");
        await CompletedAsync(bench, host, owner, [NativeSeatProvider.Codex, provider, NativeSeatProvider.Claude]);
    }

    // Claude and Codex seats remember the failure until the host restarts. The Grok and Antigravity adapters do not yet
    // (alpha-host.md): until they do, only the room's hold keeps such a seat out, and the owner could release it too early.
    static async Task<(AlphaAccountHold Hold, int Contacts)> SignedOutAsync(ProviderBench bench, AlphaRooms host, Caller owner, AlphaHostChecks.InMemoryServer listener, X509Certificate2 peer, NativeSeatProvider provider)
    {
        var (stopped, hold) = await HeldAsync(bench, host, owner, provider, TurnStatus.AuthRequired);
        await Command(host, owner, stopped, AlphaRoomCommand.Cancel);
        int contacts = bench.Contacts(provider);
        await Denied(() => Create(host, owner, bench.Participants([NativeSeatProvider.Codex, provider])));
        var (listed, shown) = await AccountAsync(bench, listener, peer, provider);
        string? availability = listed.GetProperty("seat").GetProperty("availability").GetString(), blocked = shown.GetProperty("blockedReason").GetString();
        Check(hold.Reason == AlphaHoldReason.AuthRequired && shown.GetProperty("reason").GetString() == "authRequired" && bench.Records()[provider] is { Held: false, Pending.Count: 0 },
            $"{provider}: a sign-in failure is held by the room for its account, and is no usage hold in the seat's own record");
        if (provider == NativeSeatProvider.Claude)
        {
            bench.Clock.Advance(TimeSpan.FromSeconds(2));
            var release = await AlphaHostHoldChecks.Send(listener, peer, AlphaHostHoldChecks.Release,
                AlphaHostHoldChecks.Request(Guid.NewGuid(), bench.Key(provider), hold, signedIn: true));
            Check(availability == "authRequired" && blocked == "seat.not_ready" && release.Status == 409,
                $"{provider}: the release of a sign-in failure is refused until the host restarts");
        }
        else
            Check(availability == "ready" && blocked is null && shown.GetProperty("releasable").GetBoolean(),
                $"{provider}, known gap: the seat forgets a sign-in failure at once, so its release is offered before the host restarts");
        return (hold, contacts);
    }

    static async Task SignedInAsync(ProviderBench bench, AlphaRooms host, Caller owner, AlphaHostChecks.InMemoryServer listener, X509Certificate2 peer, NativeSeatProvider provider, AlphaAccountHold hold, int contacts)
    {
        var held = (await host.AgentsAsync(owner, default)).Single(a => a.Id == bench.Agent(provider));
        bench.Clock.Advance(TimeSpan.FromSeconds(2));
        int since = bench.Contacts(provider);
        var release = await AlphaHostHoldChecks.Send(listener, peer, AlphaHostHoldChecks.Release,
            AlphaHostHoldChecks.Request(Guid.NewGuid(), bench.Key(provider), hold, signedIn: true));
        Check(held is { Selectable: false, Reason: "authRequired" } && since == contacts && release.Status == 200 &&
            (await host.AgentsAsync(owner, default)).Single(a => a.Id == bench.Agent(provider)).Selectable,
            $"{provider}: a sign-in failure outlives a restart, the seat is not contacted meanwhile, and the owner can then release it");
        await CompletedAsync(bench, host, owner, [NativeSeatProvider.Codex, provider]);
    }

    static async Task UncertainAsync(ProviderBench bench, AlphaRooms host, Caller owner, AlphaHostChecks.InMemoryServer listener, X509Certificate2 peer, NativeSeatProvider provider)
    {
        var (stopped, hold) = await HeldAsync(bench, host, owner, provider, TurnStatus.Unknown);
        var (listed, shown) = await AccountAsync(bench, listener, peer, provider);
        await Command(host, owner, stopped, AlphaRoomCommand.Cancel);
        bench.Clock.Advance(TimeSpan.FromSeconds(2));
        var release = await AlphaHostHoldChecks.Send(listener, peer, AlphaHostHoldChecks.Release,
            AlphaHostHoldChecks.Request(Guid.NewGuid(), bench.Key(provider), hold, bench.Clock.GetUtcNow(), reason: "usageLimited"));
        Check(hold.Reason == AlphaHoldReason.Unknown && listed.GetProperty("seat").GetProperty("usageHold").GetString() == "unended" &&
            shown.GetProperty("blockedReason").GetString() == "seat.client_unconfirmed" && release.Status == 403 && bench.Records()[provider].Pending.Count == 1,
            $"{provider}: an unknown ending leaves the launch unended, and the list shows it without a release");
        await CompletedAsync(bench, host, owner, [NativeSeatProvider.Claude, NativeSeatProvider.Codex]);
    }

    // The launch paths of Grok and Antigravity record no process. So Poe cannot confirm that the client of a lost turn has ended, even
    // when it can read the process list, and the account stays held (#176, 1 January 2027).
    static async Task UnrecordedAsync(ProviderBench bench, AlphaRooms host, Caller owner, AlphaHostChecks.InMemoryServer listener, X509Certificate2 peer, NativeSeatProvider provider)
    {
        var (_, shown) = await AccountAsync(bench, listener, peer, provider);
        var hold = await AlphaHostHoldChecks.HoldOf(host, owner, bench.Key(provider));
        var release = await AlphaHostHoldChecks.Send(listener, peer, AlphaHostHoldChecks.Release,
            AlphaHostHoldChecks.Request(Guid.NewGuid(), bench.Key(provider), hold, reason: "unknown"));
        Check(shown.GetProperty("blockedReason").GetString() == "seat.client_unconfirmed" && !shown.GetProperty("releasable").GetBoolean() && release.Status == 409,
            $"{provider}: after a restart an unknown ending still has no release, because no process was recorded that Poe could look for");
    }

    // The provider stops its own first turn. The seat after it in the room is then never contacted.
    static async Task<(AlphaRoomSnapshot Room, AlphaAccountHold Hold)> HeldAsync(ProviderBench bench, AlphaRooms host, Caller owner, NativeSeatProvider provider, TurnStatus ending)
    {
        var others = (await host.AgentsAsync(owner, default)).Where(a => a.Selectable && a.Id != bench.Agent(provider)).Select(a => a.Id).ToHashSet();
        bench.Stop = (provider, ending);
        var (stopped, turns) = await RunAsync(bench, host, owner, provider == NativeSeatProvider.Claude ? [NativeSeatProvider.Codex, provider] : [NativeSeatProvider.Codex, provider, NativeSeatProvider.Claude]);
        var agents = await host.AgentsAsync(owner, default);
        Check(stopped.State.State == PeerRoomState.Paused && stopped.Events.Last(e => e.Kind == PeerEventKind.Settled).Status == ending && turns.Select(t => t.Provider).SequenceEqual([NativeSeatProvider.Codex, provider]) &&
            agents.Where(a => a.Selectable).Select(a => a.Id).ToHashSet().SetEquals(others) &&
            agents.Single(a => a.Id == bench.Agent(provider)).Reason == (ending switch
                { TurnStatus.Unknown => PeerReasons.TurnUnknown, TurnStatus.AuthRequired => "authRequired", _ => "usageHeld" }),
            $"{provider}: a turn that ends as {ending} holds its own seat and no other");
        return (stopped, await AlphaHostHoldChecks.HoldOf(host, owner, bench.Key(provider)));
    }

    static async Task<(JsonElement Account, JsonElement Hold)> AccountAsync(ProviderBench bench, AlphaHostChecks.InMemoryServer listener, X509Certificate2 peer, NativeSeatProvider provider)
    {
        var account = (await AlphaHostHoldChecks.Send(listener, peer, AlphaHostHoldChecks.Holds)).Data.GetProperty("accounts").EnumerateArray()
            .Single(a => a.GetProperty("accountKey").GetString() == bench.Key(provider).Id);
        return (account, account.GetProperty("holds").EnumerateArray().Single());
    }

    static async Task<(AlphaRoomSnapshot Room, ProviderTurn[] Turns)> RunAsync(ProviderBench bench, AlphaRooms host, Caller owner, NativeSeatProvider[] providers)
    {
        int before = bench.Turns.Count;
        var room = await Command(host, owner, await Create(host, owner, bench.Participants(providers), deadlineMinutes: 5), AlphaRoomCommand.Start);
        // The started host's own scheduler runs the room. A second driver here would race it for each turn.
        using var bound = new CancellationTokenSource(RoomBound);
        while (room.State.State == PeerRoomState.Running || room.State.OpenClaim.HasValue)
        {
            await Task.Delay(20, bound.Token);
            room = await host.Rooms.GetAsync(owner, room.Room.RoomId, default);
        }
        return (room, [.. bench.Turns.Skip(before)]);
    }

    // Only so that a room that never stops fails. No check depends on how long a room takes.
    static readonly TimeSpan RoomBound = TimeSpan.FromSeconds(60);

    // Read: the messages in the text that a scripted client took from its own input. Null where no client started.
    sealed record ProviderTurn(NativeSeatProvider Provider, TurnRequest Request, (Guid Sender, string Content)[]? Read);

    // The enrolled Claude and Codex pair with a Grok and an Antigravity stand-in, each on a Windows account of its own.
    sealed class ProviderBench : IDisposable
    {
        readonly string data = Integration.PrivateDirectory(), holds = Integration.PrivateDirectory(), work = Integration.PrivateDirectory();
        readonly IReadOnlyList<SeatActivation> pair;
        readonly ContainedSeat[] others = [.. new[] { NativeSeatProvider.Grok, NativeSeatProvider.Antigravity }.Select((provider, i) =>
            new ContainedSeat(provider, Guid.NewGuid(), Guid.NewGuid(), provider == NativeSeatProvider.Antigravity ? AntigravityInvocation.Model : "fixture-model",
                "S-1-5-21-100-200-300-" + (1003 + i), @"C:\Fixture\client.exe", DateTimeOffset.UtcNow.AddMinutes(-1), new()))];
        readonly Dictionary<NativeSeatProvider, (Guid Agent, SeatHoldKey Key)> seats;
        readonly RoomPrompt prompts = new(_ => false);

        internal readonly NativeTurnClock Clock = new();
        internal readonly List<ProviderTurn> Turns = [];
        internal (NativeSeatProvider Provider, TurnStatus Status)? Stop;

        internal ProviderBench(RoomsPilot.Options options)
        {
            pair = Plan(options);
            seats = pair.Select(a => (a.Seat.AgentId, SeatHoldKey.For(a)))
                .Concat(others.Select(o => (o.AgentId, SeatHoldKey.Create(o.Provider, o.AccountSid)))).ToDictionary(s => s.Item2.Provider);
            foreach (var (_, key) in seats.Values) SeatUsageHoldFile.Initialize(holds, key);
        }

        internal Guid Agent(NativeSeatProvider provider) => seats[provider].Agent;
        internal SeatHoldKey Key(NativeSeatProvider provider) => seats[provider].Key;
        internal int Contacts(NativeSeatProvider provider) => Turns.Count(t => t.Provider == provider);
        internal static string Answer(NativeSeatProvider provider, TurnRequest request) => $"{provider} answers {request.Purpose}.";
        internal Dictionary<NativeSeatProvider, SeatUsageHoldState> Records() => seats.ToDictionary(s => s.Key, s => SeatUsageHoldFile.Open(holds, s.Value.Key).Read());
        // The scripted clients take their behaviour from the role, which a room gives freely.
        internal ImmutableArray<Participant> Participants(NativeSeatProvider[] providers) => [.. providers.Select(p => new Participant(Agent(p), ContainedStandIn.Complete))];

        internal Task<Microsoft.AspNetCore.Builder.WebApplication> BuildAsync(X509Certificate2 server, RoomsPilot.Options options, AlphaHostChecks.InMemoryServer? listener = null,
            Func<AlphaStandInSeat, AlphaStandInSeat>? alter = null) =>
            RoomsPilot.BuildAsync(options, server, data, pair, listenerOverride: listener, alphaHooks: new(Clock: Clock,
                NativeFixture: ForBroker(holds, (activation, request, ct) => TurnAsync(SeatHoldKey.For(activation).Provider, request, ct)) with { Others = [.. others.Select(StandIn).Select(s => alter?.Invoke(s) ?? s)],
                    Processes = new AlphaHostHoldChecks.FixtureProcesses() }));

        AlphaStandInSeat StandIn(ContainedSeat seat)
        {
            var approved = new AgentRegistration(seat.AgentId, seat.ProviderId, seat.ModelId, [Capability.StructuredResponse], "fixture." + seat.Name, true, Entitlement.Permitted);
            var launcher = ContainedTurnLauncher.ForBoundaryDrill(seat, (request, ct) => TurnAsync(seat.Provider, request, ct));
            return new(approved, Key(seat.Provider), (hold, clock) => new StandInSeat(seat.AgentId, hold.Key, seat.Provider == NativeSeatProvider.Grok
                ? new GrokAdapter(approved, room => new(room, true, true), launcher, clock, new NativeSeats.GrokHoldView(hold))
                : new AntigravityAdapter(approved, room => new(room, true, true), launcher, clock, new NativeSeats.AntigravityHoldView(hold))));
        }

        async Task<TurnResult> TurnAsync(NativeSeatProvider provider, TurnRequest request, CancellationToken ct)
        {
            Check(Records().All(r => r.Value is { Held: false } && r.Value.Pending.Count == (r.Key == provider ? 1 : 0) || Stopped(r.Key)), $"{provider}: only its own launch is recorded before its client starts");
            string answer = Answer(provider, request);
            void Contacted(string? text)
            {
                using var asked = text is null ? null : JsonDocument.Parse(text);
                Turns.Add(new(provider, request, asked is null ? null : [.. asked.RootElement.GetProperty("messages").EnumerateArray()
                    .Select(m => (m.GetProperty("senderId").GetGuid(), m.GetProperty("content").GetString()!))]));
            }
            if (Stop is { } stop && stop.Provider == provider)
            {
                Stop = null;
                if (stop.Status == TurnStatus.Unknown) uncertain.Add(provider);
                Contacted(null);
                return new(stop.Status, null, null, "fixture.stop", []);
            }
            if (provider == NativeSeatProvider.Grok) return await GrokAsync(prompts.Render(request), answer, Contacted, ct);
            if (provider == NativeSeatProvider.Antigravity) return await AntigravityAsync(prompts.Render(request), answer, Contacted, ct);
            Contacted(null);
            return new(TurnStatus.Success, answer, new(9_000, 700), null, []);
        }

        readonly HashSet<NativeSeatProvider> uncertain = [];
        bool Stopped(NativeSeatProvider provider) => uncertain.Contains(provider);

        async Task<TurnResult> GrokAsync(string prompt, string answer, Action<string> read, CancellationToken ct)
        {
            var (toAgent, fromAgent) = (new Pipe(), new Pipe());
            var agent = ContainedStandIn.GrokAsync(toAgent.Reader.AsStream(), fromAgent.Writer.AsStream(), work, _ => Task.CompletedTask, answer, read);
            var result = await GrokAcp.RunAsync(toAgent.Writer.AsStream(), fromAgent.Reader.AsStream(), work, prompt, "fixture-model", ct);
            await toAgent.Writer.CompleteAsync();
            if (await agent.WaitAsync(TestBound) != 0) throw new InvalidOperationException("FAIL the scripted Grok client refused its input.");
            return result;
        }

        async Task<TurnResult> AntigravityAsync(string prompt, string answer, Action<string> read, CancellationToken ct)
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(AntigravityInvocation.StdinLine(prompt) + "\n"));
            using var output = new MemoryStream();
            int exit = await ContainedStandIn.AntigravityAsync(input, output, work, AntigravityInvocation.Model, _ => Task.CompletedTask, () => Task.CompletedTask, answer, read);
            output.Position = 0;
            return await AntigravityTranscript.CaptureAsync(output, Stream.Null, Task.FromResult<int?>(exit), work, ct);
        }

        public void Dispose() { foreach (string directory in new[] { data, holds, work }) Directory.Delete(directory, true); }
    }

    // What NativeSeats.Grok and NativeSeats.Antigravity compose, without their refusal to launch.
    sealed class StandInSeat(Guid agentId, SeatHoldKey key, IProviderAdapter adapter, NativeSeatProvider? reported = null) : INativeSeat
    {
        internal IProviderAdapter Adapter => adapter;
        public Guid AgentId => agentId;
        public NativeSeatProvider Provider => reported ?? key.Provider;
        public SeatHoldKey HoldKey => key;
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => adapter.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => adapter.HealthAsync(ct);
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct) => adapter.InvokeAsync(request, ct);
        public async Task<NativeSeatStatus> StatusAsync(CancellationToken ct) => new(AgentId, Provider, NativeSeats.Map(await adapter.HealthAsync(ct)), null);
    }
}
