using Microsoft.Data.Sqlite;
using Poe.Contracts;

namespace Poe.Sessions.Conformance;

// What the fake transport behind an adapter saw the client asked to do on its most recent launch.
public enum NativeAddress { None = 0, New = 1, ById = 2, Latest = 3 }

/// <param name="Launches">Every client launch so far (process start or ACP session request).</param>
/// <param name="Address">What the most recent launch asked the client to open: a new conversation, one by ID, or "the latest".</param>
/// <param name="AddressedHandle">The ID it addressed, for ById.</param>
/// <param name="Persisted">Whether the client was allowed to save that conversation.</param>
/// <param name="PromptSent">Whether the turn's prompt reached the client.</param>
public sealed record NativeObservation(int Launches, NativeAddress Address, string? AddressedHandle, bool Persisted, bool PromptSent)
{
    public override string ToString() => $"NativeObservation {{ Launches = {Launches}, Address = {Address}, Persisted = {Persisted}, PromptSent = {PromptSent} }}";
}

public enum NativeScriptEnd { Success, Failed, Cancelled, Unknown }

/// <summary>How the fake client behind the adapter answers its next launch.</summary>
/// <param name="RuntimeSupportsResume">Whether the running client confirms it can load a conversation by ID (for ACP: initialize
/// advertises agentCapabilities.loadSession).</param>
/// <param name="ReportedHandle">The conversation ID the client reports: the ID of a new conversation, or the one it says it loaded.</param>
public sealed record NativeScript(bool RuntimeSupportsResume, string ReportedHandle, NativeScriptEnd End)
{
    public override string ToString() => $"NativeScript {{ RuntimeSupportsResume = {RuntimeSupportsResume}, End = {End} }}";
}

/// <summary>
/// An adapter wired to its own fake transport, supplied by the adapter's test project. The transport follows the script
/// set by <see cref="Next"/> and records what the adapter asked the client to do. No real client, account or network.
/// </summary>
public interface INativeConformanceSubject
{
    INativeSessionAdapter Adapter { get; }
    NativeObservation Observed { get; }
    void Next(NativeScript script);
}

/// <param name="Id">A stable check ID (K01…), so a test can name the checks a fault must fail.</param>
public sealed record ConformanceResult(string Id, string Name, bool Passed, string Detail);

/// <summary>
/// Test-only. The checks every adapter must pass before C27 may compose it with scoped sessions: the adapter rules for
/// each plan, then the end-to-end session rules with the real registry and runner. Every check runs and is reported.
/// <para>Use only with a fake transport: the kit deliberately hands the adapter malformed Resume plans (flags such as
/// <c>--last</c>, names, paths) to prove they are refused before any launch.</para>
/// <para>What it cannot see: a shared profile or config home, or a dropped restriction flag. The observation has no field
/// for them, so cross-account and cross-seat isolation is proven here at the registry and runner level only; the live
/// runbook proves it for the real client.</para>
/// </summary>
public static class NativeResumeConformance
{
    public const string Account = "acct-conformance-a", OtherAccount = "acct-conformance-b";
    static readonly Guid Agent = new("00000000-0000-4000-8000-00000000c0a1"), OtherAgent = new("00000000-0000-4000-8000-00000000c0a2"),
        Room = new("00000000-0000-4000-8000-00000000c100"), OtherRoom = new("00000000-0000-4000-8000-00000000c109");

    public static async Task<IReadOnlyList<ConformanceResult>> RunAsync(Func<INativeConformanceSubject> subjects, string scratchDirectory, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(subjects);
        if (string.IsNullOrWhiteSpace(scratchDirectory) || !Path.IsPathFullyQualified(scratchDirectory)) throw new ContractException(ErrorCode.InvalidInput);
        var run = new Run();
        NativeResumeDeclaration declaration;
        try { declaration = subjects().Adapter.Declaration; declaration.Validate(); }
        catch (Exception e) { run.Check("K01", false, "declaration: the adapter declares a valid capability", e.GetType().Name); return run.Results; }
        run.Check("K01", true, "declaration: the adapter declares a valid capability", declaration.Mechanism.ToString());

        await run.Section("K90", "adapter", () => AdapterChecks(run, subjects, declaration, cancellation));
        string dir = Path.Combine(scratchDirectory, "poe-sessions-conformance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { await run.Section("K91", "sessions", () => SessionChecks(run, subjects, declaration, Path.Combine(dir, "sessions.db"), cancellation)); }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        run.Check("K12", run.LaunchViolations.Count == 0, "every launch: the client is asked to do exactly what the plan says (stateless: new and unsaved; open: new and saved, no ID; resume: exactly the named ID), and never \"the latest\"",
            string.Join("; ", run.LaunchViolations.Take(4)));
        run.Check("K11", run.Leaks.Count == 0, "every outcome: no conversation ID appears in an answer, diagnostic, disagreement or printed outcome, in any letter case",
            string.Join("; ", run.Leaks.Take(4)));
        return run.Results;
    }

    sealed class Run
    {
        public readonly List<ConformanceResult> Results = [];
        public readonly List<string> LaunchViolations = [], Leaks = [];
        public readonly HashSet<string> Handles = new(StringComparer.Ordinal);
        public void Check(string id, bool passed, string name, string detail) => Results.Add(new(id, name, passed, detail));
        public async Task Section(string id, string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception e) { Results.Add(new(id, name + ": the checks ran to the end", false, e.GetType().Name + ": " + e.Message)); }
        }
        public void Leaked(string where, TurnResult? result, string? printed)
        {
            foreach (var h in Handles)
            {
                bool In(string? text) => text is not null && text.Contains(h, StringComparison.OrdinalIgnoreCase);
                if (result is not null && (In(result.Answer) || In(result.DiagnosticCode) || (!result.Disagreements.IsDefault && result.Disagreements.Any(In)) ||
                    In(result.Reply?.ToString()) || In(result.ToString())) || In(printed))
                { Leaks.Add(where); return; }
            }
        }
    }

    // What one call must make the client do. NoLaunch: nothing at all.
    enum Expect { NoLaunch, Stateless, Open, Resume, ResumeWithoutPrompt }

    static void Verify(Run run, string where, Expect expect, string? handle, NativeObservation before, NativeObservation after)
    {
        int launched = after.Launches - before.Launches;
        bool ok = expect switch {
            Expect.NoLaunch => launched == 0,
            Expect.Stateless => launched == 1 && after is { Address: NativeAddress.New, Persisted: false, AddressedHandle: null, PromptSent: true },
            Expect.Open => launched == 1 && after is { Address: NativeAddress.New, Persisted: true, AddressedHandle: null, PromptSent: true },
            Expect.Resume => launched == 1 && after is { Address: NativeAddress.ById, Persisted: true, PromptSent: true } && after.AddressedHandle == handle,
            // The client could not confirm load by ID: at most one launch, by exactly that ID, and no prompt.
            _ => launched == 0 || (launched == 1 && after is { Address: NativeAddress.ById, PromptSent: false } && after.AddressedHandle == handle) };
        if (after.Address == NativeAddress.Latest && launched > 0) ok = false;
        if (!ok) run.LaunchViolations.Add(where + ": expected " + expect + ", saw " + (launched == 0 ? "no launch" : after.ToString()));
    }

    static string NewHandle(Run run, NativeResumeDeclaration d)
    {
        string h = d.HandleShape == NativeHandleShape.Uuid ? Guid.NewGuid().ToString("D") : "conv-" + Guid.NewGuid().ToString("N");
        run.Handles.Add(h);
        return h;
    }

    static TurnRequest Request(Guid room, Guid agent) => new(room, Guid.NewGuid(), agent, 1, TurnPurpose.InitialAssessment, RoomMode.Roundtable, "participant",
        new ContextSnapshot([], false, null), DateTimeOffset.UtcNow.AddMinutes(10).ToUniversalTime(), [Capability.StructuredResponse]);

    static async Task<(NativeTurnOutcome? Outcome, NativeObservation Before, NativeObservation After)> Direct(Run run, INativeConformanceSubject subject,
        NativeTurnPlan plan, NativeScript script, Expect expect, string where, CancellationToken cancellation)
    {
        subject.Next(script);
        var before = subject.Observed;
        NativeTurnOutcome? outcome;
        try { outcome = await subject.Adapter.RunAsync(plan, Request(Room, Agent), cancellation); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { outcome = null; }
        var after = subject.Observed;
        Verify(run, where, expect, plan.Handle, before, after);
        run.Leaked(where, outcome?.Result, outcome?.ToString() + " " + plan);
        return (outcome, before, after);
    }

    // The status a client's end must be reported as: Success only for Success, never for a stop or an unknown end.
    static bool Honest(NativeScriptEnd end, NativeTurnOutcome? o) => o?.Result is { } r && (end switch {
        NativeScriptEnd.Failed => r.Status == TurnStatus.Failed,
        NativeScriptEnd.Cancelled => r.Status is TurnStatus.Cancelled or TurnStatus.Unknown,
        NativeScriptEnd.Unknown => r.Status == TurnStatus.Unknown,
        _ => r.Status == TurnStatus.Success }) && (end == NativeScriptEnd.Success || o.Handle is null);

    static readonly NativeScriptEnd[] Stops = [NativeScriptEnd.Failed, NativeScriptEnd.Cancelled, NativeScriptEnd.Unknown];

    static async Task AdapterChecks(Run run, Func<INativeConformanceSubject> subjects, NativeResumeDeclaration d, CancellationToken cancellation)
    {
        var s = subjects();
        string h = NewHandle(run, d);
        var stateless = new NativeTurnPlan(NativeTurnKind.Stateless, null);
        var (st, _, a0) = await Direct(run, s, stateless, new(true, h, NativeScriptEnd.Success), Expect.Stateless, "stateless", cancellation);
        run.Check("K02", st?.Result?.Status == TurnStatus.Success && st.Handle is null && a0 is { Address: NativeAddress.New, Persisted: false },
            "adapter: a stateless plan starts a new, unsaved conversation and reports no handle", a0.ToString());
        var stops = new List<string>();
        foreach (var end in Stops)
        {
            var (o, _, _) = await Direct(run, s, stateless, new(true, NewHandle(run, d), end), Expect.Stateless, "stateless " + end, cancellation);
            if (!Honest(end, o)) stops.Add(end + "→" + (o?.Result?.Status.ToString() ?? "null"));
        }
        run.Check("K03", stops.Count == 0, "adapter: a stateless turn reports Failed, Cancelled and Unknown ends honestly, never as an answer", string.Join(", ", stops));

        if (!d.Declared)
        {
            bool refused = true;
            foreach (var plan in new NativeTurnPlan[] { new(NativeTurnKind.Open, null), new(NativeTurnKind.Resume, h) })
            {
                var (o, _, _) = await Direct(run, s, plan, new(true, h, NativeScriptEnd.Success), Expect.NoLaunch, "stateless client " + plan.Kind, cancellation);
                refused &= o?.Result?.Status is TurnStatus.Denied or TurnStatus.Failed && o.Handle is null;
            }
            run.Check("K14", refused, "adapter: a stateless client refuses Open and Resume plans without launching", "");
            await CancelledToken(run, s, stateless, h);
            return;
        }

        var open = new NativeTurnPlan(NativeTurnKind.Open, null);
        var (opened, _, a1) = await Direct(run, s, open, new(true, h, NativeScriptEnd.Success), Expect.Open, "open", cancellation);
        run.Check("K04", opened?.Result?.Status == TurnStatus.Success && opened.Handle == h && a1 is { Address: NativeAddress.New, Persisted: true, AddressedHandle: null },
            "adapter: an open plan starts a new, saved conversation and reports the client's own ID for it", a1.ToString());
        stops.Clear();
        foreach (var end in Stops)
        {
            var (o, _, _) = await Direct(run, s, open, new(true, NewHandle(run, d), end), Expect.Open, "open " + end, cancellation);
            if (!Honest(end, o)) stops.Add(end + "→" + (o?.Result?.Status.ToString() ?? "null"));
        }
        // After stopped first turns, the next open is still a new conversation (checked on every launch, K12).
        await Direct(run, s, open, new(true, NewHandle(run, d), NativeScriptEnd.Success), Expect.Open, "open after stopped opens", cancellation);
        run.Check("K05", stops.Count == 0, "adapter: an open turn reports Failed, Cancelled and Unknown ends honestly, with no handle", string.Join(", ", stops));

        var resume = new NativeTurnPlan(NativeTurnKind.Resume, h);
        var (resumed, _, a2) = await Direct(run, s, resume, new(true, h, NativeScriptEnd.Success), Expect.Resume, "resume", cancellation);
        run.Check("K06", resumed?.Result?.Status == TurnStatus.Success && resumed.Handle == h && a2.AddressedHandle == h && a2.Address == NativeAddress.ById,
            "adapter: a resume plan continues exactly the named conversation, by ID, and reports the ID the client confirmed", a2.ToString());
        stops.Clear();
        foreach (var end in Stops)
        {
            var (o, _, _) = await Direct(run, s, resume, new(true, h, end), Expect.Resume, "resume " + end, cancellation);
            if (!Honest(end, o)) stops.Add(end + "→" + (o?.Result?.Status.ToString() ?? "null"));
        }
        run.Check("K07", stops.Count == 0, "adapter: a resumed turn reports Failed, Cancelled and Unknown ends honestly, with no handle", string.Join(", ", stops));

        string other = NewHandle(run, d);
        var (swapped, _, a3) = await Direct(run, s, resume, new(true, other, NativeScriptEnd.Success), Expect.Resume, "resume swapped", cancellation);
        run.Check("K08", swapped is { } sw && (sw.Handle == other || (sw.Result?.Status == TurnStatus.Unknown && sw.Handle is null)),
            "adapter: when the client reports another conversation, the adapter reports that ID (or Unknown), never the planned one", a3.ToString());

        var (unsupported, _, a4) = await Direct(run, s, resume, new(false, h, NativeScriptEnd.Success), Expect.ResumeWithoutPrompt, "resume unsupported", cancellation);
        run.Check("K09", unsupported?.Result?.Status is TurnStatus.Failed or TurnStatus.Denied && unsupported.Handle is null && !a4.PromptSent,
            "adapter: if the running client cannot confirm it loads conversations by ID, no prompt is sent and the turn fails cleanly (never a silent fresh turn)", a4.ToString());

        string guid = Guid.NewGuid().ToString("D");
        string?[] bad = [null, "", "--last", "-c", "--continue", "../conv", "conv one", "conv\n1", "conv;rm", new string('a', NativeResumeDeclaration.MaxHandleChars + 1),
            "not-a-uuid", guid.ToUpperInvariant(), "{" + guid + "}", Guid.Empty.ToString("D"), "latest", "last", "CON", "nul.txt", "C:"];
        int launched = 0, accepted = 0, tried = 0;
        foreach (var value in bad.Where(v => !d.Accepts(v)))
        {
            tried++;
            var (o, b, a) = await Direct(run, s, new(NativeTurnKind.Resume, value), new(true, h, NativeScriptEnd.Success), Expect.NoLaunch, "malformed handle", cancellation);
            if (a.Launches != b.Launches) launched++;
            if (o?.Result?.Status is not (TurnStatus.Denied or TurnStatus.Failed) || o.Handle is not null) accepted++;
        }
        run.Check("K10", tried > 0 && launched == 0 && accepted == 0, "adapter: a handle outside the declared shape (flag, path, name, reserved word, other spelling) is refused before any launch",
            $"tried {tried}, launched {launched}, not refused {accepted}");

        await CancelledToken(run, s, resume, h);
    }

    // A turn whose token is already cancelled sends no prompt and is reported as Cancelled, never as an answer.
    static async Task CancelledToken(Run run, INativeConformanceSubject s, NativeTurnPlan plan, string h)
    {
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        s.Next(new(true, h, NativeScriptEnd.Success));
        var before = s.Observed;
        NativeTurnOutcome? o; bool threw = false;
        try { o = await s.Adapter.RunAsync(plan, Request(Room, Agent), stopped.Token); }
        catch (OperationCanceledException) { o = null; threw = true; }
        var after = s.Observed;
        run.Leaked("cancelled token", o?.Result, o?.ToString());
        bool noPrompt = after.Launches == before.Launches || !after.PromptSent;
        run.Check("K13", noPrompt && (threw || (o?.Result?.Status == TurnStatus.Cancelled && o.Handle is null)),
            "adapter: a turn whose token is already cancelled sends no prompt and is reported Cancelled", after.ToString());
    }

    static async Task SessionChecks(Run run, Func<INativeConformanceSubject> subjects, NativeResumeDeclaration d, string db, CancellationToken cancellation)
    {
        var clock = new ManualClock();
        using var reg = SessionRegistry.Open(db, clock);
        var a = new SessionBinding(d.ProviderId, Account, Agent, Room, d.ExecutionProfile);
        var policy = new SessionPolicy(TimeSpan.FromHours(4), 8, FreshFallbackAllowed: false);
        var fallback = policy with { FreshFallbackAllowed = true };
        bool allow = true;
        var enabled = d.Declared ? new[] { new NativeResumeEnablement(d.ProviderId, d.ExecutionProfile, d.Mechanism, "https://github.com/saljoki/poe-win/issues/120", clock.GetUtcNow().AddDays(-1)) } : [];
        var turns = new NativeSessionTurns(reg, enabled, _ => allow, clock);
        var off = new NativeSessionTurns(reg, [], _ => true, clock);
        var s = subjects();
        int step = 0;

        async Task<(TurnResult Result, bool Matched)> Turn(NativeSessionTurns runner, SessionBinding binding, Guid? id, NativeScript script, Expect expect,
            string? handle = null, Guid? room = null)
        {
            s.Next(script);
            var before = s.Observed;
            int violations = run.LaunchViolations.Count;
            var result = await runner.RunAsync(s.Adapter, binding, id, Request(room ?? binding.RoomId, binding.AgentId), cancellation);
            Verify(run, "session turn " + ++step, expect, handle, before, s.Observed);
            run.Leaked("session turn " + step, result, null);
            return (result, run.LaunchViolations.Count == violations);
        }
        NativeScript Ok(string h) => new(true, h, NativeScriptEnd.Success);

        // ---- Default: fresh ----
        var s0 = reg.OpenSession(a, policy);
        var (r0, m0) = await Turn(off, a, s0, Ok(NewHandle(run, d)), Expect.Stateless);
        run.Check("K20", r0.Status == TurnStatus.Success && m0 && reg.Find(s0) is { Turns: 0, State: SessionState.Active, OpenTurn: null },
            "sessions: without the owner's enablement a named session still runs a fresh, unsaved turn and the session is untouched", r0.Status.ToString());
        if (!d.Declared)
        {
            var (rn, mn) = await Turn(turns, a, s0, Ok(NewHandle(run, d)), Expect.Stateless);
            run.Check("K20", rn.Status == TurnStatus.Success && mn && reg.Find(s0) is { Turns: 0 }, "sessions: a stateless client is always fresh, whatever session is named", "");
            return;
        }
        var otherMechanism = Enum.GetValues<NativeResumeMechanism>().First(m => m != NativeResumeMechanism.None && m != d.Mechanism);
        foreach (var (label, e) in new (string, NativeResumeEnablement)[] {
            ("another mechanism", enabled[0] with { Mechanism = otherMechanism }), ("another profile", enabled[0] with { ExecutionProfile = d.ExecutionProfile + "-other" }),
            ("another provider", enabled[0] with { ProviderId = Guid.NewGuid() }) })
        {
            var (re, me) = await Turn(new NativeSessionTurns(reg, [e], _ => true, clock), a, s0, Ok(NewHandle(run, d)), Expect.Stateless);
            run.Check("K21", re.Status == TurnStatus.Success && me && reg.Find(s0) is { Turns: 0 }, "sessions: an enablement for " + label + " does not enable resume", "");
        }
        bool futureRefused;
        try { _ = new NativeSessionTurns(reg, [enabled[0] with { DecidedUtc = clock.GetUtcNow().AddDays(1) }], _ => true, clock); futureRefused = false; }
        catch (ContractException ce) when (ce.Code == ErrorCode.InvalidInput) { futureRefused = true; }
        run.Check("K21", futureRefused, "sessions: an enablement dated in the future is refused, never armed", "");

        // ---- Open, then exact resume ----
        var s1 = reg.OpenSession(a, policy); string h1 = NewHandle(run, d);
        var (r1, m1) = await Turn(turns, a, s1, Ok(h1), Expect.Open);
        var (r2, m2) = await Turn(turns, a, s1, Ok(h1), Expect.Resume, h1);
        run.Check("K22", r1.Status == TurnStatus.Success && m1 && r2.Status == TurnStatus.Success && m2 && reg.Find(s1) is { Turns: 2 },
            "sessions: a session's first turn opens a new, saved conversation and the identical binding then resumes exactly it", "");

        // ---- Isolation ----
        foreach (var (label, binding, room) in new (string, SessionBinding, Guid?)[] {
            ("another room", a with { RoomId = OtherRoom }, null), ("another agent", a with { AgentId = OtherAgent }, null),
            ("another account", a with { ProviderAccountRef = OtherAccount }, null), ("another profile", a with { ExecutionProfile = d.ExecutionProfile + "-other" }, null),
            ("another provider", a with { ProviderId = Guid.NewGuid() }, null), ("a request for another room", a, OtherRoom) })
        {
            var (ri, mi) = await Turn(turns, binding, s1, Ok(h1), Expect.NoLaunch, room: room);
            run.Check("K23", ri.Status == TurnStatus.Denied && mi, "sessions: " + label + " never reaches the session's conversation", ri.DiagnosticCode ?? "");
        }

        // ---- Accounts ----
        var bAcct = a with { ProviderAccountRef = OtherAccount };
        var sb = reg.OpenSession(bAcct, policy); string hb = NewHandle(run, d);
        await Turn(turns, bAcct, sb, Ok(hb), Expect.Open);
        reg.RevokeAccount(OtherAccount);
        var (rb, mb) = await Turn(turns, bAcct, sb, Ok(hb), Expect.NoLaunch);
        var (ra, ma) = await Turn(turns, a, s1, Ok(h1), Expect.Resume, h1);
        run.Check("K24", rb.Status == TurnStatus.Denied && mb && ra.Status == TurnStatus.Success && ma,
            "sessions: after sign-out an account's sessions are refused, and no other account's are touched", "");

        // ---- Revoked and expired ----
        var s3 = reg.OpenSession(a, policy); string h3 = NewHandle(run, d);
        await Turn(turns, a, s3, Ok(h3), Expect.Open);
        reg.Revoke(s3);
        var (r3, m3) = await Turn(turns, a, s3, Ok(h3), Expect.NoLaunch);
        run.Check("K25", r3 is { Status: TurnStatus.Denied, DiagnosticCode: "session.revoked" } && m3, "sessions: a revoked session is refused before any launch", "");
        var s2 = reg.OpenSession(a, policy with { Ttl = TimeSpan.FromMinutes(30) }); string h2 = NewHandle(run, d);
        await Turn(turns, a, s2, Ok(h2), Expect.Open);
        clock.Advance(TimeSpan.FromMinutes(31));
        var (r4, m4) = await Turn(turns, a, s2, Ok(h2), Expect.NoLaunch);
        run.Check("K26", r4 is { Status: TurnStatus.Denied, DiagnosticCode: "session.expired" } && m4, "sessions: an expired session is refused before any launch", "");

        // ---- Interrupted and Unknown are never replayed, whichever turn stopped ----
        foreach (var end in new[] { NativeScriptEnd.Unknown, NativeScriptEnd.Cancelled })
        {
            var sx = reg.OpenSession(a, policy); string hx = NewHandle(run, d);
            await Turn(turns, a, sx, Ok(hx), Expect.Open);
            await Turn(turns, a, sx, new(true, hx, end), Expect.Resume, hx);
            var (rx, mx) = await Turn(turns, a, sx, Ok(hx), Expect.NoLaunch);
            run.Check("K27", rx.Status == TurnStatus.Denied && mx, "sessions: after a resumed turn ending " + end + " the conversation is never resumed", "");
            var so = reg.OpenSession(a, policy); string ho = NewHandle(run, d);
            await Turn(turns, a, so, new(true, ho, end), Expect.Open);
            var (ro, mo) = await Turn(turns, a, so, Ok(ho), Expect.NoLaunch);
            run.Check("K27", ro.Status == TurnStatus.Denied && mo && reg.Find(so) is { State: not SessionState.Active }, "sessions: after a first turn ending " + end + " the session never continues", "");
            var fx = reg.OpenSession(a, fallback); string hf = NewHandle(run, d);
            await Turn(turns, a, fx, Ok(hf), Expect.Open);
            await Turn(turns, a, fx, new(true, hf, end), Expect.Resume, hf);
            var (rf, mf) = await Turn(turns, a, fx, Ok(hf), Expect.Stateless);
            run.Check("K28", rf.Status == TurnStatus.Success && mf,
                "sessions: with fallback allowed, a session ended " + end + " gets a fresh, unsaved turn, never its old conversation", "");
        }

        // ---- A conversation the client swapped is never trusted ----
        var s8 = reg.OpenSession(a, policy); string h8 = NewHandle(run, d);
        await Turn(turns, a, s8, Ok(h8), Expect.Open);
        var (r8, _) = await Turn(turns, a, s8, Ok(NewHandle(run, d)), Expect.Resume, h8);
        var (r9, m9) = await Turn(turns, a, s8, Ok(h8), Expect.NoLaunch);
        run.Check("K29", r8.Status == TurnStatus.Unknown && r9.Status == TurnStatus.Denied && m9,
            "sessions: a resume that the client answers from another conversation is Unknown and ends the session", r8.DiagnosticCode ?? "");

        // ---- C28: a refusal keeps the room fresh and spends nothing ----
        var s9 = reg.OpenSession(a, policy); string h9 = NewHandle(run, d);
        allow = false;
        var (rd1, md1) = await Turn(turns, a, s9, Ok(NewHandle(run, d)), Expect.Stateless);
        bool untouched = reg.Find(s9) is { Turns: 0, State: SessionState.Active, OpenTurn: null };
        allow = true;
        await Turn(turns, a, s9, Ok(h9), Expect.Open);
        allow = false;
        var (rd2, md2) = await Turn(turns, a, s9, Ok(NewHandle(run, d)), Expect.Stateless);
        bool kept = reg.Find(s9) is { Turns: 1, State: SessionState.Active, OpenTurn: null };
        allow = true;
        var (rr, mr) = await Turn(turns, a, s9, Ok(h9), Expect.Resume, h9);
        run.Check("K30", rd1.Status == TurnStatus.Success && md1 && untouched && rd2.Status == TurnStatus.Success && md2 && kept && rr.Status == TurnStatus.Success && mr,
            "sessions: where C28 refuses, the first turn and a resume both run fresh and unsaved, spending no session turn; once permitted the session resumes", "");

        // ---- No automatic resume of the last session ----
        var latest = reg.OpenSession(a, policy); string hl = NewHandle(run, d);
        await Turn(turns, a, latest, Ok(hl), Expect.Open);
        var s10 = reg.OpenSession(a, policy);
        var (rn1, mn1) = await Turn(turns, a, s10, Ok(NewHandle(run, d)), Expect.Open);
        var (rn2, mn2) = await Turn(turns, a, null, Ok(NewHandle(run, d)), Expect.Stateless);
        run.Check("K31", rn1.Status == TurnStatus.Success && mn1 && rn2.Status == TurnStatus.Success && mn2,
            "sessions: a new session or no session never continues the most recent conversation", "");
    }

    sealed class ManualClock : TimeProvider
    {
        DateTimeOffset now = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }
}
