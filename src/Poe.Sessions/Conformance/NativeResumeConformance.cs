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

public sealed record ConformanceResult(string Name, bool Passed, string Detail);

/// <summary>
/// The checks every adapter must pass before C27 may compose it with scoped sessions: the adapter rules for each plan,
/// then the end-to-end session rules with the real registry and runner. Every check runs and is reported.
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
        var results = new List<ConformanceResult>();
        var run = new Run(results);
        NativeResumeDeclaration declaration;
        try { declaration = subjects().Adapter.Declaration; declaration.Validate(); }
        catch (Exception e) { results.Add(new("declaration: the adapter declares a valid capability", false, e.GetType().Name)); return results; }
        run.Check(true, "declaration: the adapter declares a valid capability", declaration.Mechanism.ToString());

        await run.Section("adapter", () => AdapterChecks(run, subjects, declaration, cancellation));
        string dir = Path.Combine(scratchDirectory, "poe-sessions-conformance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { await run.Section("sessions", () => SessionChecks(run, subjects, declaration, Path.Combine(dir, "sessions.db"), cancellation)); }
        finally { SqliteConnection.ClearAllPools(); try { Directory.Delete(dir, true); } catch (IOException) { } }
        run.Check(!run.SawLatest, "never: no plan ever makes the client open \"the latest\" conversation", "");
        return results;
    }

    sealed class Run(List<ConformanceResult> results)
    {
        public bool SawLatest;
        public void Check(bool passed, string name, string detail) => results.Add(new(name, passed, detail));
        public async Task Section(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception e) { results.Add(new(name + ": the checks ran to the end", false, e.GetType().Name + ": " + e.Message)); }
        }
        public NativeObservation Watch(INativeConformanceSubject subject)
        {
            var o = subject.Observed;
            if (o.Address == NativeAddress.Latest) SawLatest = true;
            return o;
        }
    }

    static string NewHandle(NativeResumeDeclaration d) => d.HandleShape == NativeHandleShape.Uuid ? Guid.NewGuid().ToString("D") : "conv-" + Guid.NewGuid().ToString("N");

    static TurnRequest Request(Guid room, Guid agent) => new(room, Guid.NewGuid(), agent, 1, TurnPurpose.InitialAssessment, RoomMode.Roundtable, "participant",
        new ContextSnapshot([], false, null), DateTimeOffset.UtcNow.AddMinutes(10).ToUniversalTime(), [Capability.StructuredResponse]);

    static bool Leaks(NativeTurnOutcome outcome, NativeTurnPlan plan, string handle) =>
        outcome.Result.Answer?.Contains(handle, StringComparison.Ordinal) == true || outcome.Result.DiagnosticCode?.Contains(handle, StringComparison.Ordinal) == true ||
        outcome.Result.Disagreements.Any(d => d.Contains(handle, StringComparison.Ordinal)) ||
        outcome.ToString().Contains(handle, StringComparison.Ordinal) || plan.ToString().Contains(handle, StringComparison.Ordinal);

    static async Task<(NativeTurnOutcome Outcome, NativeObservation Before, NativeObservation After)> Direct(Run run, INativeConformanceSubject subject,
        NativeTurnPlan plan, NativeScript script, CancellationToken cancellation)
    {
        subject.Next(script);
        var before = run.Watch(subject);
        var outcome = await subject.Adapter.RunAsync(plan, Request(Room, Agent), cancellation);
        return (outcome, before, run.Watch(subject));
    }

    static async Task AdapterChecks(Run run, Func<INativeConformanceSubject> subjects, NativeResumeDeclaration d, CancellationToken cancellation)
    {
        var s = subjects();
        string h = NewHandle(d);
        var (stateless, b0, a0) = await Direct(run, s, new(NativeTurnKind.Stateless, null), new(true, h, NativeScriptEnd.Success), cancellation);
        run.Check(a0.Launches == b0.Launches + 1 && a0.Address == NativeAddress.New && !a0.Persisted && a0.PromptSent &&
                  stateless.Result?.Status == TurnStatus.Success && stateless.Handle is null,
            "adapter: a stateless plan starts a new, unsaved conversation and reports no handle", a0.ToString());

        if (!d.Declared)
        {
            foreach (var plan in new NativeTurnPlan[] { new(NativeTurnKind.Open, null), new(NativeTurnKind.Resume, h) })
            {
                var (o, b, a) = await Direct(run, s, plan, new(true, h, NativeScriptEnd.Success), cancellation);
                run.Check(a.Launches == b.Launches && o.Result?.Status is TurnStatus.Denied or TurnStatus.Failed && o.Handle is null,
                    "adapter: a stateless client refuses a " + plan.Kind + " plan without launching", a.ToString());
            }
            return;
        }

        var open = new NativeTurnPlan(NativeTurnKind.Open, null);
        var (opened, b1, a1) = await Direct(run, s, open, new(true, h, NativeScriptEnd.Success), cancellation);
        run.Check(a1.Launches == b1.Launches + 1 && a1.Address == NativeAddress.New && a1.Persisted && a1.PromptSent &&
                  opened.Result?.Status == TurnStatus.Success && opened.Handle == h,
            "adapter: an open plan starts a new, saved conversation and reports the client's own ID for it", a1.ToString());
        run.Check(!Leaks(opened, open, h), "adapter: the new conversation's ID never appears in the answer, diagnostic or printed outcome", "");

        var resume = new NativeTurnPlan(NativeTurnKind.Resume, h);
        var (resumed, b2, a2) = await Direct(run, s, resume, new(true, h, NativeScriptEnd.Success), cancellation);
        run.Check(a2.Launches == b2.Launches + 1 && a2.Address == NativeAddress.ById && a2.AddressedHandle == h && a2.Persisted && a2.PromptSent &&
                  resumed.Result?.Status == TurnStatus.Success && resumed.Handle == h,
            "adapter: a resume plan continues exactly the named conversation, by ID, and reports the ID the client confirmed", a2.ToString());
        run.Check(!Leaks(resumed, resume, h), "adapter: the resumed conversation's ID never appears in the answer, diagnostic or printed outcome", "");

        string other = NewHandle(d);
        var (swapped, _, a3) = await Direct(run, s, resume, new(true, other, NativeScriptEnd.Success), cancellation);
        run.Check(a3.AddressedHandle == h && (swapped.Handle == other || (swapped.Result?.Status == TurnStatus.Unknown && swapped.Handle is null)),
            "adapter: when the client reports another conversation, the adapter reports that ID (or Unknown), never the planned one", a3.ToString());

        var (unsupported, b4, a4) = await Direct(run, s, resume, new(false, h, NativeScriptEnd.Success), cancellation);
        run.Check((a4.Launches == b4.Launches || !a4.PromptSent) && unsupported.Result?.Status is TurnStatus.Failed or TurnStatus.Denied && unsupported.Handle is null,
            "adapter: if the running client cannot confirm it loads conversations by ID, no prompt is sent and the turn fails cleanly (never a silent fresh turn)", a4.ToString());

        foreach (var (end, allowed) in new[] { (NativeScriptEnd.Cancelled, new[] { TurnStatus.Cancelled, TurnStatus.Unknown }), (NativeScriptEnd.Unknown, new[] { TurnStatus.Unknown }) })
        {
            var (o, _, _) = await Direct(run, s, resume, new(true, h, end), cancellation);
            run.Check(o.Result is { } r && allowed.Contains(r.Status), "adapter: a resumed turn that ends " + end + " is reported as " + string.Join(" or ", allowed),
                o.Result?.Status.ToString() ?? "null");
        }

        string guid = Guid.NewGuid().ToString("D");
        string[] bad = ["", "--last", "-c", "--continue", "../conv", "conv one", "conv\n1", "conv;rm", new string('a', NativeResumeDeclaration.MaxHandleChars + 1),
            "not-a-uuid", guid.ToUpperInvariant(), "{" + guid + "}", Guid.Empty.ToString("D")];
        int launched = 0, accepted = 0, tried = 0;
        foreach (var value in bad.Where(v => !d.Accepts(v)))
        {
            tried++;
            var (o, b, a) = await Direct(run, s, new(NativeTurnKind.Resume, value), new(true, h, NativeScriptEnd.Success), cancellation);
            if (a.Launches != b.Launches) launched++;
            if (o.Result?.Status is not (TurnStatus.Denied or TurnStatus.Failed) || o.Handle is not null) accepted++;
        }
        run.Check(tried > 0 && launched == 0 && accepted == 0, "adapter: a handle outside the declared shape (flag, path, name, other spelling) is refused before any launch",
            $"tried {tried}, launched {launched}, not refused {accepted}");
    }

    static async Task SessionChecks(Run run, Func<INativeConformanceSubject> subjects, NativeResumeDeclaration d, string db, CancellationToken cancellation)
    {
        var clock = new ManualClock();
        using var reg = SessionRegistry.Open(db, clock);
        var a = new SessionBinding(d.ProviderId, Account, Agent, Room, d.ExecutionProfile);
        var policy = new SessionPolicy(TimeSpan.FromHours(4), 8, FreshFallbackAllowed: false);
        var fallback = policy with { FreshFallbackAllowed = true };
        bool allow = true;
        var enabled = d.Declared ? new[] { new NativeResumeEnablement(d.ProviderId, d.ExecutionProfile, d.Mechanism, "https://example.invalid/owner-decision", clock.GetUtcNow().AddDays(-1)) } : [];
        var turns = new NativeSessionTurns(reg, enabled, _ => allow, clock);
        var off = new NativeSessionTurns(reg, [], _ => true, clock);
        var s = subjects();

        async Task<(TurnResult Result, NativeObservation Before, NativeObservation After)> Turn(NativeSessionTurns runner, SessionBinding binding, Guid? id,
            NativeScript script, Guid? room = null)
        {
            s.Next(script);
            var before = run.Watch(s);
            var result = await runner.RunAsync(s.Adapter, binding, id, Request(room ?? binding.RoomId, binding.AgentId), cancellation);
            return (result, before, run.Watch(s));
        }
        bool Fresh(NativeObservation b, NativeObservation o) => o.Launches == b.Launches + 1 && o.Address == NativeAddress.New && !o.Persisted;
        bool NoLaunch(NativeObservation b, NativeObservation o) => o.Launches == b.Launches;
        NativeScript Ok(string handle) => new(true, handle, NativeScriptEnd.Success);

        // ---- Default: fresh ----
        var s0 = reg.OpenSession(a, policy);
        var (r0, b0, o0) = await Turn(off, a, s0, Ok(NewHandle(d)));
        run.Check(r0.Status == TurnStatus.Success && Fresh(b0, o0) && reg.Find(s0) is { Turns: 0, State: SessionState.Active, OpenTurn: null },
            "sessions: without the owner's enablement a named session still runs a fresh, unsaved turn and the session is untouched", o0.ToString());
        if (!d.Declared)
        {
            var (rn, bn, on) = await Turn(turns, a, s0, Ok(NewHandle(d)));
            run.Check(rn.Status == TurnStatus.Success && Fresh(bn, on) && reg.Find(s0) is { Turns: 0 },
                "sessions: a stateless client is always fresh, whatever session is named", on.ToString());
            return;
        }
        var otherMechanism = Enum.GetValues<NativeResumeMechanism>().First(m => m != NativeResumeMechanism.None && m != d.Mechanism);
        foreach (var (label, e) in new (string, NativeResumeEnablement)[] {
            ("another mechanism", enabled[0] with { Mechanism = otherMechanism }), ("another profile", enabled[0] with { ExecutionProfile = d.ExecutionProfile + "-other" }),
            ("another provider", enabled[0] with { ProviderId = Guid.NewGuid() }), ("a decision dated in the future", enabled[0] with { DecidedUtc = clock.GetUtcNow().AddDays(1) }) })
        {
            var (re, be, oe) = await Turn(new NativeSessionTurns(reg, [e], _ => true, clock), a, s0, Ok(NewHandle(d)));
            run.Check(re.Status == TurnStatus.Success && Fresh(be, oe) && reg.Find(s0) is { Turns: 0 }, "sessions: an enablement for " + label + " does not enable resume", oe.ToString());
        }

        // ---- Open, then exact resume ----
        var s1 = reg.OpenSession(a, policy); string h1 = NewHandle(d);
        var (r1, b1, o1) = await Turn(turns, a, s1, Ok(h1));
        run.Check(r1.Status == TurnStatus.Success && o1.Launches == b1.Launches + 1 && o1.Address == NativeAddress.New && o1.Persisted,
            "sessions: a session's first turn opens a new, saved conversation", o1.ToString());
        var (r2, _, o2) = await Turn(turns, a, s1, Ok(h1));
        run.Check(r2.Status == TurnStatus.Success && o2.Address == NativeAddress.ById && o2.AddressedHandle == h1,
            "sessions: the identical binding resumes exactly its own conversation", o2.ToString());

        // ---- Isolation ----
        foreach (var (label, binding, room) in new (string, SessionBinding, Guid?)[] {
            ("another room", a with { RoomId = OtherRoom }, null), ("another agent", a with { AgentId = OtherAgent }, null),
            ("another account", a with { ProviderAccountRef = OtherAccount }, null), ("another profile", a with { ExecutionProfile = d.ExecutionProfile + "-other" }, null),
            ("another provider", a with { ProviderId = Guid.NewGuid() }, null), ("a request for another room", a, OtherRoom) })
        {
            var (ri, bi, oi) = await Turn(turns, binding, s1, Ok(h1), room);
            run.Check(ri.Status == TurnStatus.Denied && NoLaunch(bi, oi), "sessions: " + label + " never reaches the session's conversation", oi.ToString());
        }

        // ---- Accounts ----
        var bAcct = a with { ProviderAccountRef = OtherAccount };
        var sb = reg.OpenSession(bAcct, policy); string hb = NewHandle(d);
        await Turn(turns, bAcct, sb, Ok(hb));
        reg.RevokeAccount(OtherAccount);
        var (rb, bb, ob) = await Turn(turns, bAcct, sb, Ok(hb));
        var (ra, _, oa) = await Turn(turns, a, s1, Ok(h1));
        run.Check(rb.Status == TurnStatus.Denied && NoLaunch(bb, ob) && ra.Status == TurnStatus.Success && oa.AddressedHandle == h1,
            "sessions: after sign-out an account's sessions are refused, and no other account's are touched", ob.ToString());

        // ---- Revoked and expired ----
        var s3 = reg.OpenSession(a, policy); string h3 = NewHandle(d);
        await Turn(turns, a, s3, Ok(h3));
        reg.Revoke(s3);
        var (r3, b3, o3) = await Turn(turns, a, s3, Ok(h3));
        run.Check(r3 is { Status: TurnStatus.Denied, DiagnosticCode: "session.revoked" } && NoLaunch(b3, o3), "sessions: a revoked session is refused before any launch", o3.ToString());
        var s2 = reg.OpenSession(a, policy with { Ttl = TimeSpan.FromMinutes(30) }); string h2 = NewHandle(d);
        await Turn(turns, a, s2, Ok(h2));
        clock.Advance(TimeSpan.FromMinutes(31));
        var (r4, b4, o4) = await Turn(turns, a, s2, Ok(h2));
        run.Check(r4 is { Status: TurnStatus.Denied, DiagnosticCode: "session.expired" } && NoLaunch(b4, o4), "sessions: an expired session is refused before any launch", o4.ToString());

        // ---- Interrupted and Unknown are never replayed ----
        foreach (var end in new[] { NativeScriptEnd.Unknown, NativeScriptEnd.Cancelled })
        {
            var sx = reg.OpenSession(a, policy); string hx = NewHandle(d);
            await Turn(turns, a, sx, Ok(hx));
            await Turn(turns, a, sx, new(true, hx, end));
            var (rx, bx, ox) = await Turn(turns, a, sx, Ok(hx));
            run.Check(rx.Status == TurnStatus.Denied && NoLaunch(bx, ox), "sessions: after a turn ending " + end + " the conversation is never resumed", ox.ToString());
            var fx = reg.OpenSession(a, fallback); string hf = NewHandle(d);
            await Turn(turns, a, fx, Ok(hf));
            await Turn(turns, a, fx, new(true, hf, end));
            var (rf, bf, of) = await Turn(turns, a, fx, Ok(hf));
            run.Check(rf.Status == TurnStatus.Success && Fresh(bf, of) && of.AddressedHandle != hf,
                "sessions: with fallback allowed, a session ended " + end + " gets a fresh, unsaved turn, never its old conversation", of.ToString());
        }

        // ---- A conversation the client swapped is never trusted ----
        var s8 = reg.OpenSession(a, policy); string h8 = NewHandle(d);
        await Turn(turns, a, s8, Ok(h8));
        var (r8, _, _) = await Turn(turns, a, s8, Ok(NewHandle(d)));
        var (r9, b9, o9) = await Turn(turns, a, s8, Ok(h8));
        run.Check(r8.Status == TurnStatus.Unknown && r9.Status == TurnStatus.Denied && NoLaunch(b9, o9),
            "sessions: a resume that the client answers from another conversation is Unknown and ends the session", r8.DiagnosticCode ?? "");

        // ---- C28 authorization ----
        var s9 = reg.OpenSession(a, policy); string h9 = NewHandle(d);
        await Turn(turns, a, s9, Ok(h9));
        allow = false;
        var (rd, bd, od) = await Turn(turns, a, s9, Ok(h9));
        allow = true;
        var (rr, _, or) = await Turn(turns, a, s9, Ok(h9));
        run.Check(rd is { Status: TurnStatus.Denied, DiagnosticCode: "session.resume-denied" } && NoLaunch(bd, od) && rr.Status == TurnStatus.Success && or.AddressedHandle == h9,
            "sessions: a resume C28 does not authorize never launches, and the session stays as it was", od.ToString());

        // ---- No automatic resume of the last session ----
        var latest = reg.OpenSession(a, policy); string hl = NewHandle(d);
        await Turn(turns, a, latest, Ok(hl));
        var s10 = reg.OpenSession(a, policy);
        var (rn1, bn1, on1) = await Turn(turns, a, s10, Ok(NewHandle(d)));
        var (rn2, bn2, on2) = await Turn(turns, a, null, Ok(NewHandle(d)));
        run.Check(rn1.Status == TurnStatus.Success && on1.Launches == bn1.Launches + 1 && on1.Address == NativeAddress.New && on1.AddressedHandle is null &&
                  rn2.Status == TurnStatus.Success && Fresh(bn2, on2),
            "sessions: a new session or no session never continues the most recent conversation", on1 + " / " + on2);
    }

    sealed class ManualClock : TimeProvider
    {
        DateTimeOffset now = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }
}
