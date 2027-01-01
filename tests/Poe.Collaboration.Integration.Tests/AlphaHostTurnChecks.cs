using System.Collections.Immutable;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using Poe.Providers;
using PoeWin;

// The turns in the room view: the whole plan in order, what became of each turn and when it began.
internal static partial class AlphaHostChecks
{
    // Kind, agent and the agent it replies to, by seat. Written out here, so that a changed schedule fails these checks.
    static readonly ImmutableArray<(string Kind, int Agent, int? To)> TwoSeatPlan =
        [("assessment", 0, null), ("assessment", 1, null), ("peerReply", 0, 1), ("peerReply", 1, 0), ("synthesis", 0, null)];
    static readonly ImmutableArray<(string Kind, int Agent, int? To)> ThreeSeatPlan =
        [("assessment", 0, null), ("assessment", 1, null), ("assessment", 2, null),
            ("peerReply", 0, 2), ("peerReply", 1, 0), ("peerReply", 2, 1), ("synthesis", 0, null)];

    static async Task CheckTurnsAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        await CheckTurnsToTheEndAsync(server, peer, TwoSeatPlan);
        await CheckTurnsToTheEndAsync(server, peer, ThreeSeatPlan);
        foreach (var status in new[] { TurnStatus.UsageLimited, TurnStatus.AuthRequired, TurnStatus.Unknown, TurnStatus.Denied,
            TurnStatus.Failed, TurnStatus.TimedOut, TurnStatus.Cancelled })
            await CheckStoppedTurnAsync(server, peer, status);
        await CheckReturnedTurnAsync(server, peer);
        await CheckCancelledTurnAsync(server, peer);
        await CheckLostTurnAsync(server, peer);
        await CheckUnplannedRoomAsync(server, peer);
    }

    sealed record TurnRow(int Number, string Kind, Guid AgentId, Guid? ToAgentId, string State, DateTimeOffset? StartedUtc);

    // A composed host with one room, read and commanded through the real routes. Its pump is stopped: the check takes each step.
    sealed class TurnBench(X509Certificate2 server, X509Certificate2 peer, ImmutableArray<(string Kind, int Agent, int? To)> plan) : IAsyncDisposable
    {
        readonly string data = Integration.PrivateDirectory();
        readonly DateTimeOffset?[] started = new DateTimeOffset?[plan.Length];
        InMemoryServer listener = null!;
        WebApplication? app;
        Guid[] agents = [];
        string path = "";
        Func<IProviderAdapter, TurnRequest, CancellationToken, Task<TurnResult>> invoke = (_, _, _) => throw new InvalidOperationException("No turn is expected.");
        internal readonly MutableClock Clock = new();

        internal async Task OpenAsync()
        {
            if (app is not null) await app.DisposeAsync();
            listener = new();
            var hooks = new AlphaHostHooks(a => new Observer(a, (request, ct) => invoke(a, request, ct)), Clock: Clock);
            app = await RoomsPilot.BuildAsync(Options(server, peer), server, data, listenerOverride: listener, alphaHooks: hooks);
            await app.StartAsync();
            await app.Services.GetRequiredService<AlphaRoomsPump>().StopAsync(default);
        }

        internal async Task<JsonElement> CreateAsync()
        {
            // Not the catalog's order: the plan follows the room's seats.
            agents = [.. (await SendAsync(Prefix + "/agents")).EnumerateArray().Select(a => a.GetProperty("id").GetGuid()).Take(plan.Length / 2).Reverse()];
            Array.Clear(started);
            var room = await SendAsync(Rooms, new CreateRequest(Guid.NewGuid(), "Compare designs", "Compare two local fixture designs.", "roundtable",
                [.. agents.Select((a, i) => new Participant(a, $"Role {i + 1}"))], 10));
            path = $"{Rooms}/{Text(room, "id")}";
            return room;
        }

        async Task<JsonElement> SendAsync(string route, object? body = null)
        {
            var (status, answer) = await AlphaHostHoldChecks.Send(listener, peer, route, body);
            return status is 200 or 201 ? answer : throw new InvalidOperationException($"FAIL alpha turns: {route} answered {status}.");
        }

        internal async Task<JsonElement> CommandAsync(string action) =>
            await SendAsync($"{path}/{action}", new CommandRequest(Guid.NewGuid(), Revision(await SendAsync(path))));

        internal Task<bool> StepAsync()
        {
            var services = app!.Services;
            return services.GetRequiredService<AlphaRooms>().Rooms.StepAsync(services.GetRequiredService<Caller>(), Guid.Parse(path[(Rooms.Length + 1)..]), default);
        }

        // Returns while the turn is with its adapter. It ends when the check gives it a status or cancels it.
        internal async Task<(TaskCompletionSource<TurnStatus> End, Task<bool> Step)> BeginAsync(int turn)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var end = new TaskCompletionSource<TurnStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            invoke = async (adapter, request, ct) =>
            {
                entered.SetResult();
                var status = await end.Task.WaitAsync(ct);
                return status == TurnStatus.Success ? await adapter.InvokeAsync(request, ct) : new(status, null, null, "fixture.stop", []);
            };
            Clock.Advance(TimeSpan.FromSeconds(1));
            started[turn] = Clock.GetUtcNow();
            var step = StepAsync();
            await entered.Task.WaitAsync(StopBound);
            Clock.Advance(TimeSpan.FromSeconds(1));
            return (end, step);
        }

        internal async Task RunAsync(int turn, TurnStatus status)
        {
            var (end, step) = await BeginAsync(turn);
            end.SetResult(status);
            await step.WaitAsync(StopBound);
        }

        internal void Returned(int turn) => started[turn] = null;

        // The view must hold exactly the plan, with these states and then only waiting turns.
        internal void Expect(JsonElement view, string check, params string[] states)
        {
            var turns = view.GetProperty("turns");
            var rows = turns.Deserialize<TurnRow[]>(Json)!;
            Check(rows.SequenceEqual(plan.Select((turn, i) => new TurnRow(i + 1, turn.Kind, agents[turn.Agent],
                    turn.To is { } to ? agents[to] : null, states.ElementAtOrDefault(i) ?? "waiting", started[i]))) &&
                turns.EnumerateArray().All(t => t.EnumerateObject().Select(p => p.Name).SequenceEqual(["number", "kind", "agentId", "toAgentId", "state", "startedUtc"])),
                $"alpha turns, {plan.Length / 2} seats: {check} ({string.Join(' ', rows.Select(r => r.State))})");
        }

        // The same turns in the room and in the list, and one message for each turn that is done.
        internal async Task ExpectAsync(string check, params string[] states)
        {
            var view = await SendAsync(path);
            var listed = (await SendAsync(Rooms)).EnumerateArray().Single(r => Text(r, "id") == Text(view, "id"));
            var answers = (await SendAsync(path + "/messages")).GetProperty("items").EnumerateArray()
                .Where(m => Text(m, "kind") is not ("peerRequest" or "steer"))
                .Select(m => (Text(m, "kind"), m.GetProperty("agentId").GetGuid(), m.GetProperty("toAgentId").Deserialize<Guid?>()));
            if (listed.GetProperty("turns").GetRawText() != view.GetProperty("turns").GetRawText())
                throw new InvalidOperationException($"FAIL alpha turns: the list and the room differ ({check}).");
            if (!answers.SequenceEqual(view.GetProperty("turns").Deserialize<TurnRow[]>(Json)!.Where(t => t.State == "done")
                .Select(t => (t.Kind, t.AgentId, t.ToAgentId))))
                throw new InvalidOperationException($"FAIL alpha turns: the turns that are done and the messages differ ({check}).");
            Expect(view, check, states);
        }

        internal Task<JsonElement> ViewAsync() => SendAsync(path);
        internal async Task<string> StateAsync() => Text(await SendAsync(path), "state");
        internal async Task<JsonElement> TurnsAsync() => (await SendAsync(path)).GetProperty("turns");
        internal void Execute(string sql) => PolicyDecisionChecks.Execute(Path.Combine(data, "rooms.sqlite"), sql);

        public async ValueTask DisposeAsync()
        {
            if (app is not null) await app.DisposeAsync();
            Directory.Delete(data, true);
        }
    }

    static async Task CheckTurnsToTheEndAsync(X509Certificate2 server, X509Certificate2 peer, ImmutableArray<(string Kind, int Agent, int? To)> plan)
    {
        await using var bench = new TurnBench(server, peer, plan);
        await bench.OpenAsync();
        bench.Expect(await bench.CreateAsync(), "the receipt of a new room has the whole plan, waiting");
        await bench.ExpectAsync("a draft has the whole plan, waiting");
        bench.Expect(await bench.CommandAsync("start"), "the receipt of Start has no turn running yet");
        for (int turn = 0; turn < plan.Length; turn++)
        {
            var done = Enumerable.Repeat("done", turn).ToArray();
            var (end, step) = await bench.BeginAsync(turn);
            await bench.ExpectAsync($"turn {turn + 1} is running since it was claimed", [.. done, "running"]);
            end.SetResult(TurnStatus.Success);
            await step.WaitAsync(StopBound);
            if (turn != 1) continue;
            bench.Expect(await bench.CommandAsync("pause"), "the receipt of a pause between turns has none running", "done", "done");
            await bench.ExpectAsync("a room paused between turns has none running", "done", "done");
            await bench.CommandAsync("resume");
        }
        var all = Enumerable.Repeat("done", plan.Length).ToArray();
        Check(!await bench.StepAsync() && await bench.StateAsync() == "completed", $"alpha turns, {plan.Length / 2} seats: the room completes after the last turn of its plan");
        await bench.ExpectAsync("a completed room has every turn done", all);
        await bench.OpenAsync();
        await bench.ExpectAsync("a completed room has the same turns after a host restart", all);
    }

    static async Task CheckStoppedTurnAsync(X509Certificate2 server, X509Certificate2 peer, TurnStatus status)
    {
        await using var bench = new TurnBench(server, peer, ThreeSeatPlan);
        await bench.OpenAsync();
        await bench.CreateAsync();
        await bench.CommandAsync("start");
        await bench.RunAsync(0, TurnStatus.Success);
        await bench.RunAsync(1, status);
        await bench.ExpectAsync($"a turn that ended {status} is stopped and the rest wait", "done", "stopped");
        // The room waits for the operator, who reads which turn stopped it and why. It neither goes on nor finishes without an answer.
        string reason = status switch
        {
            TurnStatus.UsageLimited => "peer.usageLimited", TurnStatus.AuthRequired => "peer.authRequired", TurnStatus.Unknown => "peer.turnUnknown",
            TurnStatus.Denied => "peer.dispatchDenied", TurnStatus.TimedOut => "peer.timedOut", _ => "peer.turnFailed"
        };
        string? refusal = status == TurnStatus.Denied ? "fixture.stop" : null, failure = status is TurnStatus.Failed or TurnStatus.TimedOut or TurnStatus.Cancelled ? "fixture.stop" : null;
        async Task StoppedAsync(string when)
        {
            var view = await bench.ViewAsync();
            Check(Text(view, "state") == "paused" && Text(view, "reason") == reason && view.GetProperty("refusal").GetString() == refusal &&
                view.GetProperty("failure").GetString() == failure && view.GetProperty("allowedActions").Deserialize<string[]>()!.SequenceEqual(["cancel"]),
                $"alpha turns: {when} a turn that ended {status}, the room is paused with {reason}, says why and can only be cancelled ({view.GetProperty("state")}, {view.GetProperty("reason")}, {view.GetProperty("failure")})");
        }
        await StoppedAsync("after");
        Check(!await bench.StepAsync(), $"alpha turns: no turn follows one that ended {status}");
        await bench.OpenAsync();
        await StoppedAsync("after a host restart that follows");
        bench.Expect(await bench.CommandAsync("cancel"), $"Cancel after {status} changes no turn", "done", "stopped");
        await bench.OpenAsync();
        await bench.ExpectAsync($"a turn that ended {status} is still stopped after a host restart", "done", "stopped");
        // A limit, a sign-in failure and an unknown outcome hold the agent's account. The others hold nothing.
        if (status is TurnStatus.UsageLimited or TurnStatus.AuthRequired or TurnStatus.Unknown) return;
        await bench.CreateAsync();
        Check(Text(await bench.CommandAsync("start"), "state") == "running", $"alpha turns: once a room whose turn ended {status} is cancelled, the same agents can start another");
    }

    static async Task CheckReturnedTurnAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        await using var bench = new TurnBench(server, peer, TwoSeatPlan);
        await bench.OpenAsync();
        await bench.CreateAsync();
        await bench.CommandAsync("start");
        await bench.RunAsync(0, TurnStatus.Success);
        var (_, step) = await bench.BeginAsync(1);
        bench.Expect(await bench.CommandAsync("pause"), "a pause during a turn has it stopped until its end is known", "done", "stopped");
        await step.WaitAsync(StopBound);
        bench.Returned(1);
        await bench.ExpectAsync("a confirmed stop returns the turn to the queue", "done");
        Check((await bench.ViewAsync()).GetProperty("failure").ValueKind == JsonValueKind.Null, "alpha turns: a turn that the operator interrupted did not fail");
        await bench.OpenAsync();
        await bench.ExpectAsync("a returned turn still waits after a host restart", "done");
        await bench.CommandAsync("resume");
        var (end, again) = await bench.BeginAsync(1);
        await bench.ExpectAsync("a returned turn that runs again has its latest start", "done", "running");
        end.SetResult(TurnStatus.Success);
        await again.WaitAsync(StopBound);
        await bench.ExpectAsync("a returned turn is done once", "done", "done");
    }

    static async Task CheckCancelledTurnAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        await using var bench = new TurnBench(server, peer, ThreeSeatPlan);
        await bench.OpenAsync();
        await bench.CreateAsync();
        bench.Expect(await bench.CommandAsync("cancel"), "a cancelled draft reached none of its turns");
        await bench.CreateAsync();
        await bench.CommandAsync("start");
        await bench.RunAsync(0, TurnStatus.Success);
        var (_, step) = await bench.BeginAsync(1);
        bench.Expect(await bench.CommandAsync("cancel"), "a cancel during a turn has it stopped at once", "done", "stopped");
        await step.WaitAsync(StopBound);
        await bench.ExpectAsync("a cancelled room has its turn stopped and reached no other", "done", "stopped");
    }

    // The process ends during a turn: the claim is still open in a running room, and the next start settles it as Unknown.
    static async Task CheckLostTurnAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        await using var bench = new TurnBench(server, peer, TwoSeatPlan);
        await bench.OpenAsync();
        await bench.CreateAsync();
        await bench.CommandAsync("start");
        await bench.RunAsync(0, TurnStatus.Success);
        var (end, step) = await bench.BeginAsync(1);
        end.SetException(new OutOfMemoryException("fixed fixture"));
        try { await step.WaitAsync(StopBound); } catch (OutOfMemoryException) { }
        await bench.ExpectAsync("a turn without an outcome is running", "done", "running");
        await bench.OpenAsync();
        await bench.ExpectAsync("the host restart that recovers it has it stopped, with its start", "done", "stopped");
    }

    // Damage in this disposable database. Operators cannot edit these immutable events.
    static async Task CheckUnplannedRoomAsync(X509Certificate2 server, X509Certificate2 peer)
    {
        await using var bench = new TurnBench(server, peer, ThreeSeatPlan);
        await bench.OpenAsync();
        var room = Text(await bench.CreateAsync(), "id");
        await bench.CommandAsync("start");
        // The first seat's assessment becomes its peer reply.
        bench.Execute($"""
            DROP TRIGGER alpha_events_update;
            UPDATE alpha_events SET data=CAST(json_set(CAST(data AS TEXT),'$.Item.Kind',{(int)PeerWorkKind.Question}) AS BLOB)
            WHERE room='{room}' AND seq=(SELECT min(seq) FROM alpha_events WHERE room='{room}' AND json_extract(CAST(data AS TEXT),'$.Item') IS NOT NULL)
            """);
        await bench.StepAsync();
        var turns = (await bench.TurnsAsync()).Deserialize<TurnRow[]>(Json)!;
        Check(turns.Select(t => (t.Number, t.State, t.StartedUtc.HasValue)).SequenceEqual(
            Enumerable.Range(1, 7).Select(n => (n, n == 4 ? "stopped" : "waiting", n == 4))),
            "alpha turns: a room that left its plan still has the whole plan, with what happened to the turn that its work names");
        await bench.CommandAsync("cancel");
        bench.Execute($"UPDATE alpha_rooms SET data=CAST(json_set(CAST(data AS TEXT),'$.Revisions',json('[]')) AS BLOB) WHERE id='{room}'");
        Check((await bench.TurnsAsync()).GetArrayLength() == 0, "alpha turns: a room that the schedule cannot read is served without turns");
        await bench.CreateAsync();
        await bench.ExpectAsync("the list with that room still has the others");
    }
}
