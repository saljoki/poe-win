using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AdditionalProviderFixtures;
using Microsoft.Data.Sqlite;
using Poe.Collaboration.Store;
using Poe.Contracts;
using Poe.Policy;
using Poe.Providers.Additional;
using Poe.Usage;
using PoeWin;

// The C17A adapter joined to the host's claim, policy and ledger. The broker and its daemon are simulated in memory.
internal static class OllamaTurnChecks
{
    const int Ceiling = 81920;
    static readonly UsageTotals None = new(0, 0, 0, 0, 0), Open = new(0, 0, 0, 1, Ceiling),
        Kept = new(0, 0, 1, 0, Ceiling), Measured = new(13, 0, 0, 0, 13);

    // Each leaves a valid approval behind, but not the one that was inspected.
    static readonly (string Name, Action<World> Apply)[] Replacements =
    [
        ("a changed approval", w => w.Approve(18)), ("a new approval of the same limits", w => w.Approve(17)),
        ("a later message and its new approval", w => { w.Post("a later message"); w.Approve(17); })
    ];

    static void Check(bool pass, string name) => OllamaAdmissionChecks.Check(pass, name);

    internal static async Task RunAsync()
    {
        await Success();
        await Restart();
        await Refusals();
        Reservation();
        Replaced();
        await Revocations();
        await Recorded();
        await Stops();
        await Transport();
        await LastBudget();
    }

    // Timers run only when a check advances the clock, once at most for each advance. A one-shot timer never runs again.
    sealed class StepClock(Func<DateTimeOffset> now) : TimeProvider
    {
        readonly List<Step> steps = [];
        internal int Live { get { lock (steps) return steps.Count; } }
        public override DateTimeOffset GetUtcNow() => now();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
        {
            var step = new Step(steps, callback, state, now() + due, period);
            lock (steps) steps.Add(step);
            return step;
        }
        internal void Run()
        {
            Step[] ready;
            lock (steps)
            {
                ready = [.. steps.Where(s => s.Due <= now())];
                foreach (var step in ready) step.Due = step.Period > TimeSpan.Zero ? now() + step.Period : DateTimeOffset.MaxValue;
            }
            foreach (var step in ready) step.Callback(step.State);
        }
        sealed class Step(List<Step> steps, TimerCallback callback, object? state, DateTimeOffset due, TimeSpan period) : ITimer
        {
            internal readonly TimerCallback Callback = callback;
            internal readonly object? State = state;
            internal readonly TimeSpan Period = period;
            internal DateTimeOffset Due = due;
            public bool Change(TimeSpan due, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() { lock (steps) steps.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    // One claimed, approved and funded turn. A second world can share the first one's project, provider and ledger.
    sealed class World : IDisposable
    {
        static readonly OllamaPeer Daemon = new("S-1-5-21-1-2-3-1001", 12, 123, new('d', 64));
        const string BrokerSid = "S-1-5-21-1-2-3-1002";
        static readonly string Isolation = new('e', 64), Model = new('a', 64), License = new('b', 64);

        readonly string root = Integration.PrivateDirectory(), records = Integration.PrivateDirectory(), usagePath;
        readonly Caller operatorCaller = new(Guid.NewGuid()), coordinator = new(Guid.NewGuid());
        readonly Guid project;
        readonly PolicyGrant grant;
        readonly long revision;
        readonly OllamaEnrollmentRecord enrollment;
        SqliteRoomStore rooms = null!;
        SqliteConnection policyDb = null!, usageDb = null!;
        SqliteGrantAuthority grants = null!;
        FixturePolicyService policy = null!;
        readonly PolicyDecisionChecks.Fixture decisions = new();
        UsageLedger usage = null!;
        Room room;

        internal readonly StepClock Clock;
        internal readonly TurnRequest Turn;
        internal AgentRegistration Agent;
        internal bool Enabled = true, HasBroker = true;
        internal Func<OllamaConnection, OllamaConnection> Evidence = c => c;
        internal Action? OnOpen, OnInventory, OnChat;
        internal string? Chat = Reply(9);
        internal int Opens;
        internal LocalHttpStream? Line;

        internal World(World? shared = null)
        {
            project = shared?.project ?? Guid.NewGuid();
            usagePath = shared?.usagePath ?? Path.Combine(root, "usage.sqlite");
            Agent = new(Guid.NewGuid(), shared?.Agent.ProviderId ?? Guid.NewGuid(), LocalProvider.Model, [], "local.ollama", true, Entitlement.Permitted);
            Clock = new(() => policy.Clock.UtcNow);
            OpenStores();
            var now = Clock.GetUtcNow();
            var input = new CreateRoom(Guid.NewGuid(), project, "offline", RoomMode.Roundtable,
                [new(Agent.AgentId, "author"), new(Guid.NewGuid(), "critic")], RoomLimits.Pilot, Classification.NonSensitive);
            room = rooms.CreateAsync(operatorCaller, input, new(Guid.NewGuid(), project, input.Title, input.Mode, RoomState.Draft, 1, now,
                input.Participants, input.Limits, input.Classification, policy.Engine.ActivePolicyVersion, Visibility.Room, [Agent.ProviderId]), default).Result;
            Post("offline brief");
            Append("start", new StateWrite(RoomState.Running, RoomReasons.OperatorStart));
            var message = new Message(Guid.NewGuid(), room.RoomId, 1, SenderKind.Operator, operatorCaller.ActorId, [],
                MessageKind.Proposal, null, null, now, "fixture report", [], "fixture", Visibility.Room);
            Turn = new(room.RoomId, Guid.NewGuid(), Agent.AgentId, 1, TurnPurpose.InitialAssessment, RoomMode.Roundtable, "author",
                new([message], false, null), now.AddMinutes(10), []);
            enrollment = new(1, new(Guid.NewGuid(), 1, Agent, Daemon, BrokerSid, Isolation, Model, License, Ceiling, 512),
                FixturePolicyService.CreateSyntheticPin(agentId: Agent.AgentId, providerId: Agent.ProviderId, modelId: Agent.ModelId,
                    executionProfile: Agent.ExecutionProfile, advertised: [PolicyCapabilities.NetworkEgress]));
            Enroll(enrollment);
            grant = IssueGrant();
            revision = grants.CurrentRevision(room.RoomId, Agent.AgentId);
            room = rooms.ClaimAsync(Turn, room.Version, default).Result.Room;
            Approve(17);
            Fund(Ceiling);
        }

        internal PolicyGrant IssueGrant() => grants.Issue(new(room.RoomId, Turn.TurnId, Agent.AgentId), [PolicyCapabilities.NetworkEgress],
            [new(ResourceKind.Destination, OllamaTurnAdmission.Destination, ResourceEffect.Export)], room.PolicyVersion, Clock.GetUtcNow().AddMinutes(15));

        void OpenStores()
        {
            static SqliteConnection Database(string path)
            {
                var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
                db.Open();
                return db;
            }
            rooms = new(root);
            policyDb = Database(Path.Combine(root, "ollama-policy.sqlite"));
            usageDb = Database(usagePath);
            grants = new(policyDb);
            policy = new(initialUtc: policy?.Clock.UtcNow, grantAuthority: grants, projectId: project, boundAgentId: Agent.AgentId,
                operatorCaller: operatorCaller, coordinatorCaller: coordinator);
            usage = new(usageDb);
        }

        void CloseStores() { usageDb.Dispose(); policyDb.Dispose(); rooms.Dispose(); }

        void Append(string operation, EventWrite item)
        {
            var command = new RoomCommand(room.Version, Guid.NewGuid());
            room = rooms.AppendAsync(room.RoomId, room.Version, new(operatorCaller.ActorId, command.IdempotencyKey, operation,
                Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(command)))), [item], default).Result;
        }

        internal void Post(string text) => Append("post", new MessageWrite(Guid.NewGuid(), SenderKind.Operator, operatorCaller.ActorId, [],
            MessageKind.Proposal, null, null, text, [], "fixture", Visibility.Room));

        void Enroll(OllamaEnrollmentRecord record) =>
            OllamaAdmissionChecks.Write(Path.Combine(records, Agent.AgentId.ToString("N") + ".enrollment.json"), record);

        internal void Approve(int outputTokens) =>
            OllamaAdmissionChecks.Write(Path.Combine(records, Turn.TurnId.ToString("N") + ".approval.json"), new OllamaTurnConsent(1, room.Version, outputTokens,
                policy.Approve(OllamaTurnAdmission.Subject(enrollment, room, OllamaPermit.Digest(Turn), Turn.TurnId, outputTokens, revision), TimeSpan.FromMinutes(5))));

        internal void Fund(long provider)
        {
            usage.SetBudget(project, BudgetDimension.Room, room.RoomId, Ceiling);
            usage.SetBudget(project, BudgetDimension.Provider, Agent.ProviderId, provider);
        }

        internal void Reopen() { CloseStores(); OpenStores(); }
        internal void Advance(TimeSpan by) { Skip(by); Clock.Run(); }
        internal void Skip(TimeSpan by) => policy.Clock.UtcNow += by;

        internal long LastDecision => decisions.Last;
        internal IReadOnlyList<PolicyDecisionRow> DecisionsAfter(long last) => decisions.Log.Read(last);
        internal void RefuseDecisions() => OnLog("CREATE TRIGGER refuse_fixture BEFORE INSERT ON decisions BEGIN SELECT RAISE(ABORT, 'fixture'); END");
        internal void AcceptDecisions() => OnLog("DROP TRIGGER refuse_fixture");
        void OnLog(string sql) => PolicyDecisionChecks.Execute(Path.Combine(decisions.Folder, HostPolicy.DecisionFile), sql);

        internal void RevokeGrant() => grants.RevokeGrant(grant.GrantId);
        internal void PauseRoom() => Append("pause", new StateWrite(RoomState.Paused, RoomReasons.OperatorPause));
        internal void RemoveEnrollment() => File.Delete(Path.Combine(records, Agent.AgentId.ToString("N") + ".enrollment.json"));
        internal void RemoveApproval() => File.Delete(Path.Combine(records, Turn.TurnId.ToString("N") + ".approval.json"));
        internal void EnrollRestartedDaemon() => Enroll(enrollment with
            { Installation = enrollment.Installation with { Peer = Daemon with { ProcessCreationTicks = 124 } } });
        internal void OnLedger(string sql, Action? action = null)
        {
            usageDb.CreateFunction("fixture_action", () => { action?.Invoke(); return 0L; });
            using var command = usageDb.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        internal static string Reply(long? input, string answer = "synthetic answer", long output = 4, bool tools = false, bool done = true)
        {
            var message = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = answer };
            if (tools) message["tool_calls"] = Array.Empty<object>();
            var reply = new Dictionary<string, object?>
            {
                ["model"] = LocalProvider.Model, ["done"] = done, ["done_reason"] = "stop", ["eval_count"] = output, ["message"] = message
            };
            if (input.HasValue) reply["prompt_eval_count"] = input;
            return Http(JsonSerializer.Serialize(reply));
        }
        static string Http(string body) =>
            $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";

        string? Serve(string request)
        {
            if (request.StartsWith("GET /api/tags ", StringComparison.Ordinal))
            {
                OnInventory?.Invoke();
                return Http(JsonSerializer.Serialize(new { models = new[] { new { name = LocalProvider.Model, model = LocalProvider.Model, digest = Model } } }));
            }
            OnChat?.Invoke();
            return Chat;
        }

        // The broker reports what it measured of the running daemon, not what the enrolment says.
        Task<OllamaConnection> OpenDaemon(OllamaInstallation pin, CancellationToken cancellation)
        {
            Opens++;
            OnOpen?.Invoke();
            Line = new(Serve);
            return Task.FromResult(Evidence(new(Line, Daemon, Isolation, "1", [BrokerSid], [], [], Model, License)));
        }

        internal OllamaTurnAdmission Admission() => new(rooms, new RecordedPolicyEngine(policy.Engine, decisions.Log, Clock), usage, records, coordinator, operatorCaller.ActorId, Turn,
            new("fixture.local", 1, [PolicyCapabilities.NetworkEgress]), [PolicyCapabilities.NetworkEgress], Enabled, Clock);
        OllamaBroker? Broker => HasBroker ? OpenDaemon : null;
        internal OllamaTurnAuthority Authority() => new(Admission(), Broker, Turn, Clock);
        // The wait only stops a defect from hanging the suite.
        internal Task<TurnResult> InvokeAsync(CancellationToken cancellation = default) =>
            OllamaTurnAuthority.InvokeAsync(Admission(), Broker, Agent, Turn, Clock, cancellation).WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);

        internal bool Spent(UsageTotals expected) => ProviderSpent(expected) &&
            usage.Totals(project, BudgetDimension.Room, room.RoomId) == expected;
        internal bool ProviderSpent(UsageTotals expected) => usage.Totals(project, BudgetDimension.Provider, Agent.ProviderId) == expected;
        // The room store accepts the outcome and shows its usage.
        internal bool Records(TurnResult result)
        {
            rooms.CompleteAsync(room.RoomId, Turn.TurnId, result, null, default).GetAwaiter().GetResult();
            var events = rooms.ReadAsync(room.RoomId, 0, 100, default).GetAwaiter().GetResult();
            return events.Items.Single(e => e.Kind == EventKind.TurnCompleted).Turn is { } turn && turn.Status == result.Status && turn.Usage == result.Usage;
        }
        internal bool Asked => Line?.Requests.Any(r => r.StartsWith("POST ", StringComparison.Ordinal) || r.Contains("fixture report")) == true;

        public void Dispose()
        {
            CloseStores();
            decisions.Dispose();
            Directory.Delete(root, true);
            Directory.Delete(records, true);
        }
    }

    static async Task Success()
    {
        using (var w = new World())
        {
            bool reserved = false, replayed = true;
            w.OnChat = () =>
            {
                reserved = w.Spent(Open);
                // The turn is still current, so the regular check leaves it running.
                w.Advance(TimeSpan.FromSeconds(1));
                replayed = w.InvokeAsync().GetAwaiter().GetResult().Status != TurnStatus.Denied || !w.Spent(Open);
            };
            var result = await w.InvokeAsync();
            Check(result is { Status: TurnStatus.Success, Answer: "synthetic answer" } && w.Opens == 1 && w.Line is { Closed: true, Requests.Count: 2 },
                "an admitted Ollama turn sends one inventory and one chat on one brokered connection");
            Check(reserved && w.Spent(Measured), "the joined turn reserves the whole ceiling once and settles once at the measured tokens");
            Check(!replayed, "a second dispatch of a turn in flight is refused and leaves the first reservation open");
            Check(w.Clock.Live == 0, "the revocation check ends with the lease");
            Check((await w.InvokeAsync()).Status == TurnStatus.Denied && w.Opens == 1 && w.Spent(Measured), "a settled turn cannot run again");
        }
        using (var w = new World { Chat = World.Reply(null) })
            Check((await w.InvokeAsync()).Status == TurnStatus.Success && w.Spent(new(4, 0, 1, 0, Ceiling)),
                "an incomplete usage report keeps the whole ceiling charged");
        using (var w = new World { Chat = World.Reply(9, "-----BEGIN PRIVATE KEY-----") })
            Check(await w.InvokeAsync() is { Status: TurnStatus.Denied, Answer: null, DiagnosticCode: "reply.sensitive" } && w.Spent(Measured),
                "the host screen withholds a credential in the answer and the measured tokens are still charged");
        foreach (var (name, chat, code) in new[]
        {
            ("a tool call", World.Reply(9, tools: true), "reply.tools-refused"), ("an empty answer", World.Reply(9, ""), "reply.invalid-terminal")
        })
        {
            using var w = new World { Chat = chat };
            var result = await w.InvokeAsync();
            Check(result.Status != TurnStatus.Success && result.Answer is null && result.DiagnosticCode == code && w.Spent(Measured),
                name + " is refused and its complete token report is charged");
        }
        using (var w = new World { Chat = World.Reply(null, tools: true) })
            Check((await w.InvokeAsync()).DiagnosticCode == "reply.tools-refused" && w.Spent(new(4, 0, 1, 0, Ceiling)),
                "a refused reply with an incomplete token report keeps the whole ceiling charged");
        const long most = Wire.MaxExactInteger;
        foreach (var (name, chat, code, spent) in new (string, string, string, UsageTotals)[]
        {
            ("output", World.Reply(9, output: 200_000), "reply.invalid-terminal", new(200_009, 0, 0, 0, 200_009)),
            ("output beside no input count", World.Reply(null, output: 200_000, tools: true), "reply.tools-refused", new(200_000, 0, 1, 0, 200_000)),
            ("input beside an unusable output count", World.Reply(200_000, output: -1), "reply.invalid-terminal", new(200_000, 0, 1, 0, 200_000)),
            ("the sum of an unfinished reply", World.Reply(80_000, output: 80_000, done: false), "reply.invalid-terminal", new(160_000, 0, 0, 0, 160_000)),
            ("the largest counts", World.Reply(most, output: most, tools: true), "reply.tools-refused", new(2 * most, 0, 0, 0, 2 * most))
        })
        {
            using var w = new World { Chat = chat };
            using var later = new World(w);
            // Without the overrun this budget has room for a second turn.
            later.Fund(2 * Ceiling);
            var result = await w.InvokeAsync();
            Check(result.DiagnosticCode == code && w.Spent(spent) && w.Records(result),
                name + " reported above the reservation is charged in full although the reply is refused");
            Check((await later.InvokeAsync()).Status == TurnStatus.Denied && later.Opens == 0, name + " above the reservation stops the next turn at the provider budget");
        }
        using (var w = new World { Chat = World.Reply(9, done: false) })
            Check((await w.InvokeAsync()).DiagnosticCode == "reply.invalid-terminal" && w.Spent(Kept), "an unfinished reply's lower counts release nothing");
        foreach (var (name, status, stop) in new (string, TurnStatus, Action<World>)[]
        {
            ("a revoked grant", TurnStatus.Unknown, w => w.RevokeGrant()), ("an approval that expired", TurnStatus.TimedOut, w => w.Skip(TimeSpan.FromMinutes(5)))
        })
        foreach (var (output, spent) in new (long, UsageTotals)[] { (4, Kept), (200_000, new(200_009, 0, 0, 0, 200_009)) })
        {
            using var w = new World { Chat = World.Reply(9, output: output) };
            w.OnChat = () => stop(w);
            var result = await w.InvokeAsync();
            Check(result.Status == status && result.Answer is null && w.Spent(spent) && w.Records(result),
                $"{name} withholds the reply and charges at least the ceiling for {output} output tokens");
        }
        using (var w = new World())
        {
            w.OnLedger("CREATE TEMP TRIGGER refuse_settlement BEFORE UPDATE ON turns BEGIN SELECT RAISE(ABORT, 'fixture'); END");
            Check((await w.InvokeAsync()).Status == TurnStatus.Success && w.Spent(Open),
                "a failed settlement keeps the outcome and leaves the whole reservation charged");
        }
    }

    static async Task Restart()
    {
        using (var w = new World())
        {
            w.Reopen();
            Check((await w.InvokeAsync()).Status == TurnStatus.Success && w.Spent(Measured), "an unused admission survives a restart");
            w.Reopen();
            Check((await w.InvokeAsync()).Status == TurnStatus.Denied && w.Opens == 1 && w.Spent(Measured), "a settled admission is refused after a restart");
        }
        using (var w = new World())
        {
            var admission = w.Admission();
            Check(admission.ReserveFixtureDispatch(admission.Inspect(w.Turn.AgentId, w.Turn.TurnId, OllamaPermit.Digest(w.Turn))!), "a turn is reserved before the host stops");
            w.Reopen();
            Check((await w.InvokeAsync()).Status == TurnStatus.Denied && w.Opens == 0 && w.Spent(Open),
                "a reservation left by a crash is refused after a restart and stays charged");
        }
    }

    static async Task Refusals()
    {
        foreach (var (name, change) in new (string, Action<World>)[]
        {
            ("no broker", w => w.HasBroker = false), ("a disabled exercise", w => w.Enabled = false),
            ("a missing enrolment", w => w.RemoveEnrollment()), ("a missing approval", w => w.RemoveApproval()),
            ("a daemon enrolled again without a new approval", w => w.EnrollRestartedDaemon()),
            ("a revoked grant", w => w.RevokeGrant()), ("a paused room", w => w.PauseRoom()),
            ("a disabled registration", w => w.Agent = w.Agent with { Enabled = false }),
            ("another agent's registration", w => w.Agent = w.Agent with { AgentId = Guid.NewGuid() }),
            ("a provider budget one token short", w => w.Fund(Ceiling - 1)), ("a decision log that cannot be written", w => w.RefuseDecisions())
        })
        {
            using var w = new World();
            change(w);
            Check((await w.InvokeAsync()).Status == TurnStatus.Denied && w.Opens == 0 && w.Spent(None), name + " opens nothing and charges nothing");
        }
        using (var w = new World())
            Check((await w.InvokeAsync(new(true))).Status == TurnStatus.Cancelled && w.Opens == 0 && w.Spent(None), "a turn cancelled before dispatch charges nothing");
        using (var w = new World())
        {
            w.Advance(TimeSpan.FromMinutes(10));
            Check((await w.InvokeAsync()).Status == TurnStatus.TimedOut && w.Opens == 0 && w.Spent(None), "a turn past its deadline charges nothing");
        }
        foreach (var (name, change) in Replacements.Append(("a revoked grant", w => w.RevokeGrant())))
        {
            using var w = new World();
            w.OnLedger("CREATE TEMP TRIGGER change_fixture AFTER INSERT ON turns BEGIN SELECT fixture_action(); END", () => change(w));
            Check((await w.InvokeAsync()).Status == TurnStatus.Denied && w.Opens == 0 && w.Spent(Open),
                name + " during the reservation opens nothing and leaves the charge for reconciliation");
        }
    }

    static void Reservation()
    {
        using var w = new World();
        var digest = OllamaPermit.Digest(w.Turn);
        w.HasBroker = false;
        var closed = w.Authority();
        w.HasBroker = true;
        var authority = w.Authority();
        var pin = authority.Resolve(w.Turn.AgentId) ?? throw new InvalidOperationException("FAIL current Ollama enrolment");
        var (id, revision, turn) = (pin.EnrollmentId, pin.Revision, w.Turn.TurnId);
        Check(closed.Resolve(w.Turn.AgentId) is null && closed.Inspect(id, revision, turn, digest) is not null &&
            closed.TryReserve(id, revision, turn, digest) is null && w.Spent(None), "without a broker there is no enrolment and no reservation");
        Check(authority.Resolve(Guid.NewGuid()) is null && authority.TryReserve(id, revision, turn, digest) is null && w.Spent(None),
            "another agent has no enrolment and an uninspected turn has no reservation");
        Check(authority.Inspect(Guid.NewGuid(), revision, turn, digest) is null && authority.Inspect(id, revision + 1, turn, digest) is null &&
            authority.Inspect(id, revision, turn, digest) is { OutputTokens: 17 }, "inspection answers only for the current enrolment");
        Check(authority.TryReserve(Guid.NewGuid(), revision, turn, digest) is null && authority.TryReserve(id, revision + 1, turn, digest) is null &&
            authority.TryReserve(id, revision, Guid.NewGuid(), digest) is null && authority.TryReserve(id, revision, turn, new('0', 64)) is null &&
            w.Spent(None), "a reservation for any other selector charges nothing");
        var current = authority.Inspect(id, revision, turn, digest);
        using (var lease = authority.TryReserve(id, revision, turn, digest))
            Check(lease is not null && lease.Permit == current && !lease.Revoked.IsCancellationRequested && w.Spent(Open) &&
                authority.TryReserve(id, revision, turn, digest) is null && authority.Resolve(w.Turn.AgentId) == pin &&
                authority.Resolve(Guid.NewGuid()) is null, "the lease carries the inspected permit, is issued once and serves only its own agent");
    }

    static void Replaced()
    {
        foreach (var (name, change) in Replacements)
        {
            using var w = new World();
            var digest = OllamaPermit.Digest(w.Turn);
            var authority = w.Authority();
            var pin = authority.Resolve(w.Turn.AgentId) ?? throw new InvalidOperationException("FAIL current Ollama enrolment");
            bool TryReserve() { using var lease = authority.TryReserve(pin.EnrollmentId, pin.Revision, w.Turn.TurnId, digest); return lease is not null; }
            bool inspected = authority.Inspect(pin.EnrollmentId, pin.Revision, w.Turn.TurnId, digest) is { OutputTokens: 17 };
            change(w);
            Check(inspected && !TryReserve() && w.Spent(None), name + " after inspection charges nothing");
            Check(authority.Inspect(pin.EnrollmentId, pin.Revision, w.Turn.TurnId, digest) is not null && TryReserve() && w.Spent(Open),
                name + " is itself valid once inspected");
        }
    }

    static async Task Revocations()
    {
        foreach (var (source, revoke) in new (string, Action<World>)[]
        {
            ("a revoked grant", w => w.RevokeGrant()), ("a paused room", w => w.PauseRoom()), ("a removed enrolment", w => w.RemoveEnrollment()),
            ("a daemon enrolled again", w => w.EnrollRestartedDaemon()), ("a later room message", w => w.Post("a later message"))
        }.Concat(Replacements))
        {
            using (var w = new World())
            {
                w.OnOpen = () => revoke(w);
                Check(await w.InvokeAsync() is { Status: TurnStatus.Denied, Answer: null } && w.Line is { Closed: true, Requests.Count: 0 } && w.Spent(Kept),
                    $"{source} while the broker connects sends nothing and keeps the charge");
            }
            using (var w = new World())
            {
                w.OnInventory = () => revoke(w);
                Check(await w.InvokeAsync() is { Status: TurnStatus.Denied, Answer: null } && w.Line is { Closed: true, Requests.Count: 1 } && !w.Asked && w.Spent(Kept),
                    $"{source} during the inventory sends no prompt and keeps the charge");
            }
            using (var w = new World())
            {
                w.OnChat = () => revoke(w);
                Check(await w.InvokeAsync() is { Status: TurnStatus.Unknown, Answer: null, DiagnosticCode: "turn.unknown-no-retry" } && w.Asked &&
                    w.Opens == 1 && w.Line!.Requests.Count == 2 && w.Spent(Kept),
                    $"{source} after the prompt was sent withholds the answer as Unknown and keeps the charge");
            }
            using (var w = new World { Chat = null })
            {
                w.OnChat = () => { revoke(w); w.Advance(TimeSpan.FromSeconds(1)); };
                Check(await w.InvokeAsync() is { Status: TurnStatus.Unknown, Answer: null } && w.Line!.Closed && w.Clock.Live == 0 && w.Spent(Kept),
                    $"{source} while the model runs closes the connection as Unknown and keeps the charge");
            }
        }
    }

    // One admission asks policy about egress, the approval and egress again.
    static async Task Recorded()
    {
        static bool Admissions(IReadOnlyList<PolicyDecisionRow> rows, int count) => rows.Count == 3 * count && rows.All(r => r.Outcome == PolicyOutcome.Permitted) &&
            rows.Select((r, i) => r.Kind == (i % 3 == 1 ? PolicyDecisionKind.Approval : PolicyDecisionKind.Egress)).All(expected => expected);
        static void Minute(World w) { for (int i = 0; i < 60; i++) w.Advance(TimeSpan.FromSeconds(1)); }

        foreach (bool refused in new[] { false, true })
        {
            using var w = new World();
            long sent = 0, running = -1;
            w.OnChat = () =>
            {
                sent = w.LastDecision;
                if (refused) w.RefuseDecisions();
                Minute(w);
                if (refused) w.AcceptDecisions();
                running = w.LastDecision;
            };
            var result = await w.InvokeAsync();
            Check(result.Status == TurnStatus.Success && running == sent && w.Spent(Measured), refused
                ? "a decision log that cannot be written does not stop a turn while nothing changed" : "sixty checks of an unchanged turn add no decision");
            // Before the prompt: resolve, inspect, before and after the charge, before and after connecting, before sending.
            Check(Admissions([.. w.DecisionsAfter(0).Where(r => r.Sequence <= sent)], 7) && Admissions(w.DecisionsAfter(sent), 1),
                "every check that starts something is recorded" + (refused ? " once the log works again" : ""));
        }
        foreach (var (name, change, expected) in new (string, Action<World>, (PolicyDecisionKind, PolicyOutcome, string)[])[]
        {
            ("a grant revoked", w => w.RevokeGrant(), [(PolicyDecisionKind.Egress, PolicyOutcome.Denied, "policy.egress_grant_missing")]),
            ("a new grant", w => w.IssueGrant(), [(PolicyDecisionKind.Egress, PolicyOutcome.Permitted, "policy.permitted"),
                (PolicyDecisionKind.Approval, PolicyOutcome.StaleRevision, "policy.approval_stale_revision")])
        })
        foreach (bool refused in new[] { false, true })
        {
            using var w = new World { Chat = null };
            long sent = 0;
            w.OnChat = () =>
            {
                w.Advance(TimeSpan.FromSeconds(1));
                sent = w.LastDecision;
                change(w);
                if (refused) w.RefuseDecisions();
                w.Advance(TimeSpan.FromSeconds(1));
                w.Advance(TimeSpan.FromSeconds(1));
            };
            bool stopped = await w.InvokeAsync() is { Status: TurnStatus.Unknown, Answer: null } && w.Line!.Closed && w.Clock.Live == 0 && w.Spent(Kept);
            Check(stopped && w.DecisionsAfter(sent).Select(r => (r.Kind, r.Outcome, r.Reason)).SequenceEqual(refused ? [] : expected),
                name + " during the turn stops it " + (refused ? "although the answer cannot be recorded" : "and only the changed answer is recorded"));
        }
        using (var w = new World())
        {
            w.OnChat = w.RefuseDecisions;
            Check(await w.InvokeAsync() is { Status: TurnStatus.Unknown, Answer: null } && w.Spent(Kept), "an answer is withheld if its last check cannot be recorded");
        }
    }

    static async Task Stops()
    {
        using (var w = new World { Chat = null })
        {
            w.OnChat = () =>
            {
                w.Advance(TimeSpan.FromSeconds(1));
                w.RevokeGrant();
                w.Advance(TimeSpan.FromSeconds(1));
            };
            var turn = w.InvokeAsync();
            // A check that stopped repeating would leave the model running. The wait makes that fail here, and soon.
            bool ended = await Task.WhenAny(turn, Task.Delay(TimeSpan.FromSeconds(10))) == turn;
            Check(ended && await turn is { Status: TurnStatus.Unknown, Answer: null } && w.Line!.Closed && w.Clock.Live == 0 && w.Spent(Kept),
                "a grant revoked after a passing check closes the connection at the next one");
        }
        using (var w = new World())
        {
            using var stop = new CancellationTokenSource();
            w.OnOpen = stop.Cancel;
            Check((await w.InvokeAsync(stop.Token)).Status == TurnStatus.Cancelled && w.Line is { Requests.Count: 0 } && w.Spent(Kept),
                "cancelling while the broker connects sends nothing and keeps the charge");
        }
        using (var w = new World { Chat = null })
        {
            using var stop = new CancellationTokenSource();
            w.OnChat = stop.Cancel;
            Check(await w.InvokeAsync(stop.Token) is { Status: TurnStatus.Cancelled, Answer: null } && w.Line!.Closed && w.Spent(Kept),
                "cancelling a running turn closes the connection and keeps the charge");
        }
        using (var w = new World { Chat = null })
        {
            w.OnChat = () => w.Advance(TimeSpan.FromMinutes(5));
            Check(await w.InvokeAsync() is { Status: TurnStatus.TimedOut, Answer: null } && w.Line!.Closed && w.Spent(Kept),
                "an approval that expires while the model runs times out and keeps the charge");
        }
        using (var w = new World { OnOpen = () => throw new IOException("fixture") })
            Check((await w.InvokeAsync()).Status == TurnStatus.Denied && w.Opens == 1 && w.Spent(Kept), "a broker that cannot connect spends the turn");
    }

    static async Task Transport()
    {
        foreach (var (name, change) in new (string, Func<OllamaConnection, OllamaConnection>)[]
        {
            ("a restarted daemon", c => c with { Peer = c.Peer with { ProcessCreationTicks = 124 } }),
            ("another process", c => c with { Peer = c.Peer with { ProcessId = 13 } }),
            ("another account's listener", c => c with { Peer = c.Peer with { OwnerSid = "S-1-5-21-1-2-3-1003" } }),
            ("a replaced daemon image", c => c with { Peer = c.Peer with { ImageSha256 = new('f', 64) } }),
            ("a changed isolation policy", c => c with { IsolationPolicySha256 = new('f', 64) }),
            ("a daemon with cloud models on", c => c with { NoCloudSetting = "0" }),
            ("replaced model weights", c => c with { ModelSha256 = new('f', 64) })
        })
        {
            using var w = new World { Evidence = change };
            Check((await w.InvokeAsync()).Status == TurnStatus.Denied && w.Opens == 1 && w.Line is { Closed: true, Requests.Count: 0 } && w.Spent(Kept),
                name + " receives no bytes and spends the turn");
        }
    }

    static async Task LastBudget()
    {
        // C02 lets one host run one room, so the second turn comes from a second store with the same provider budget.
        using (var first = new World())
        using (var second = new World(first))
        {
            TurnResult? late = null;
            first.OnChat = () => late = second.InvokeAsync().GetAwaiter().GetResult();
            Check((await first.InvokeAsync()).Status == TurnStatus.Success && late?.Status == TurnStatus.Denied && second.Opens == 0 && first.ProviderSpent(Measured),
                "a turn cannot spend a provider budget that another turn still holds");
        }
        using (var first = new World())
        using (var second = new World(first))
        {
            using var start = new Barrier(2);
            Task<TurnResult> Race(World w) => Task.Run(() => { start.SignalAndWait(); return w.InvokeAsync(); });
            var results = await Task.WhenAll(Race(first), Race(second));
            Check(results.Count(r => r.Status == TurnStatus.Success) == 1 && results.Count(r => r.Status == TurnStatus.Denied) == 1 &&
                first.Opens + second.Opens == 1 && first.ProviderSpent(Measured), "two turns started at once cannot both spend the last provider budget");
        }
    }
}
