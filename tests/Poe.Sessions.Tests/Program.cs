using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Sessions;

// C19 offline checks with fakes: exact-binding resume, expiry, revocation, no replay of interrupted or Unknown turns,
// crash recovery, explicit fresh fallback, context budget and privacy, private notes with provenance.
// Every check runs and is reported; any failure makes the run exit non-zero.
int passes = 0, failures = 0;
void Check(bool good, string name) { if (good) { passes++; Console.WriteLine("PASS " + name); } else { failures++; Console.WriteLine("FAIL " + name); } }
void Throws(ErrorCode code, Action action, string name)
{
    try { action(); } catch (ContractException e) when (e.Code == code) { Check(true, name); return; }
    catch (Exception e) { Console.WriteLine("  threw " + e.GetType().Name + ": " + e.Message); }
    Check(false, name);
}
// A check whose body may throw: an exception is a failure of that check, not of the run.
void Safe(Func<bool> body, string name)
{
    bool good;
    try { good = body(); } catch (Exception e) { Console.WriteLine("  threw " + e.GetType().Name + ": " + e.Message); good = false; }
    Check(good, name);
}
// A block whose setup may throw: the exception fails that block, and the remaining blocks still run.
void Section(string name, Action body)
{
    try { body(); } catch (Exception e) { failures++; Console.WriteLine("FAIL " + name + " (threw " + e.GetType().Name + ": " + e.Message + ")"); }
}
// Independent oracle for wire size: the contract's own serializer options, exactly as ContextSnapshot.Validate counts.
var wireOptions = (JsonSerializerOptions)typeof(Wire).GetField("Options", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
int WireSize(ContextSnapshot x) => JsonSerializer.SerializeToUtf8Bytes(x, wireOptions).Length;
string? StoredHandle(string path, Guid id)
{
    using var raw = new SqliteConnection("Data Source=" + path + ";Mode=ReadOnly;Pooling=False");
    raw.Open();
    using var q = raw.CreateCommand(); q.CommandText = "SELECT native_handle FROM sessions WHERE session_id = $id";
    q.Parameters.AddWithValue("$id", id.ToString("D"));
    return q.ExecuteScalar() as string;
}
string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "poe-sessions-" + Guid.NewGuid().ToString("N"))).FullName;
Guid G(string tail) => Guid.Parse("00000000-0000-4000-8000-" + tail);
var clock = new Clock();
var binding = new SessionBinding(G("0000000000b1"), "acct-owner", G("0000000000a1"), G("000000000100"), "native.codex");
var policy = new SessionPolicy(TimeSpan.FromHours(4), 8, FreshFallbackAllowed: false);
string db = Path.Combine(root, "sessions.db");

try
{
    var reg = SessionRegistry.Open(db, clock);
    var s = reg.OpenSession(binding, policy);

    // ---- First turn, then exact-binding resume ----
    var t1 = Guid.NewGuid();
    var first = reg.BeginTurn(s, binding, t1);
    Check(first is { Kind: TurnStartKind.Fresh, NativeHandle: null, Code: "session.first-turn" }, "the first turn starts a native conversation; nothing to resume yet");
    Check(reg.BeginTurn(s, binding, Guid.NewGuid()) is { Kind: TurnStartKind.Refused, Code: "session.turn-open" }, "one turn at a time per session");
    reg.CompleteTurn(s, t1, TurnEnding.Success, "native-conv-HANDLE-1");
    var t2 = Guid.NewGuid();
    var resume = reg.BeginTurn(s, binding, t2);
    Check(resume is { Kind: TurnStartKind.Resume, NativeHandle: "native-conv-HANDLE-1" } && !resume.ToString().Contains("HANDLE"),
        "the same binding resumes its own native conversation; the handle never prints");
    reg.CompleteTurn(s, t2, TurnEnding.Success, "native-conv-HANDLE-1");
    bool swapped;
    var t3 = Guid.NewGuid(); reg.BeginTurn(s, binding, t3);
    try { reg.CompleteTurn(s, t3, TurnEnding.Success, "native-conv-OTHER"); swapped = false; } catch (ContractException ex) when (ex.Code == ErrorCode.Conflict) { swapped = true; }
    Check(swapped, "a turn cannot swap the session's native conversation for another");
    reg.CompleteTurn(s, t3, TurnEnding.Success, null);

    foreach (var (name, other) in new (string, SessionBinding)[] {
        ("provider", binding with { ProviderId = G("0000000000b9") }), ("account", binding with { ProviderAccountRef = "acct-other" }),
        ("agent", binding with { AgentId = G("0000000000a9") }), ("room", binding with { RoomId = G("000000000109") }),
        ("profile", binding with { ExecutionProfile = "native.claude" }) })
        Check(reg.BeginTurn(s, other, Guid.NewGuid()) is { Kind: TurnStartKind.Refused, NativeHandle: null, Code: "session.binding-mismatch" },
            "a different " + name + " can never resume the session");
    Check(reg.BeginTurn(Guid.NewGuid(), binding, Guid.NewGuid()) is { Kind: TurnStartKind.Refused, Code: "session.unknown" },
        "an unknown session ID is refused: there is no 'latest session' lookup");

    // ---- Interrupted and Unknown turns are never replayed ----
    var u = reg.OpenSession(binding, policy);
    var ut = Guid.NewGuid(); reg.BeginTurn(u, binding, ut); reg.CompleteTurn(u, ut, TurnEnding.Success, "conv-u");
    var ut2 = Guid.NewGuid(); reg.BeginTurn(u, binding, ut2); reg.CompleteTurn(u, ut2, TurnEnding.Unknown, null);
    Check(reg.BeginTurn(u, binding, Guid.NewGuid()) is { Kind: TurnStartKind.Refused, NativeHandle: null, Code: "session.unknown-outcome" },
        "after an Unknown turn the session is never resumed");
    var c = reg.OpenSession(binding, policy);
    var ct = Guid.NewGuid(); reg.BeginTurn(c, binding, ct); reg.CompleteTurn(c, ct, TurnEnding.Success, "conv-c");
    var ct2 = Guid.NewGuid(); reg.BeginTurn(c, binding, ct2); reg.CompleteTurn(c, ct2, TurnEnding.Cancelled, null);
    Check(reg.BeginTurn(c, binding, Guid.NewGuid()) is { Kind: TurnStartKind.Refused, Code: "session.interrupted" }, "after an interrupted turn the session is never resumed");
    Throws(ErrorCode.Conflict, () => reg.CompleteTurn(c, Guid.NewGuid(), TurnEnding.Success, null), "a turn that was never admitted cannot be settled");

    // ---- Crash recovery ----
    var crash = reg.OpenSession(binding, policy);
    var cr = Guid.NewGuid(); reg.BeginTurn(crash, binding, cr); reg.CompleteTurn(crash, cr, TurnEnding.Success, "conv-crash");
    reg.BeginTurn(crash, binding, Guid.NewGuid());   // The process stops with this turn open.
    reg.Dispose();
    reg = SessionRegistry.Open(db, clock);
    Check(reg.Find(crash) is { State: SessionState.Unknown, OpenTurn: null } &&
          reg.BeginTurn(crash, binding, Guid.NewGuid()) is { Kind: TurnStartKind.Refused, Code: "session.unknown-outcome" },
        "a turn open at a crash makes the session Unknown and it is never resumed");
    Check(reg.BeginTurn(s, binding, Guid.NewGuid()) is { Kind: TurnStartKind.Resume, NativeHandle: "native-conv-HANDLE-1" },
        "a settled session survives a restart and still resumes under its binding");

    // ---- Expiry, turn limit and revocation ----
    var e = reg.OpenSession(binding, policy with { Ttl = TimeSpan.FromMinutes(30) });
    var et = Guid.NewGuid(); reg.BeginTurn(e, binding, et); reg.CompleteTurn(e, et, TurnEnding.Success, "conv-e");
    clock.Advance(TimeSpan.FromMinutes(31));
    Check(reg.BeginTurn(e, binding, Guid.NewGuid()) is { Kind: TurnStartKind.Refused, Code: "session.expired" }, "an expired session is refused");
    var lim = reg.OpenSession(binding, policy with { MaxTurns = 1 });
    var lt = Guid.NewGuid(); reg.BeginTurn(lim, binding, lt); reg.CompleteTurn(lim, lt, TurnEnding.Success, "conv-l");
    Check(reg.BeginTurn(lim, binding, Guid.NewGuid()).Code == "session.turn-limit", "the session's turn limit is enforced");
    var rv = reg.OpenSession(binding, policy);
    var rt = Guid.NewGuid(); reg.BeginTurn(rv, binding, rt); reg.CompleteTurn(rv, rt, TurnEnding.Success, "conv-r");
    reg.Revoke(rv);
    Check(reg.BeginTurn(rv, binding, Guid.NewGuid()) is { Kind: TurnStartKind.Refused, Code: "session.revoked", NativeHandle: null }, "a revoked session is refused");
    var acct1 = reg.OpenSession(binding, policy);
    var at = Guid.NewGuid(); reg.BeginTurn(acct1, binding, at); reg.CompleteTurn(acct1, at, TurnEnding.Success, "conv-a");
    var otherAcct = binding with { ProviderAccountRef = "acct-other" };
    var acct2 = reg.OpenSession(otherAcct, policy);
    Check(reg.RevokeAccount("acct-owner") >= 2 && reg.BeginTurn(acct1, binding, Guid.NewGuid()).Code == "session.revoked" &&
          reg.Find(acct2) is { State: SessionState.Active }, "revoking an account (sign-out) revokes all its sessions and no other account's");
    using (var raw = new SqliteConnection("Data Source=" + db + ";Mode=ReadOnly;Pooling=False"))
    {
        raw.Open();
        using var q = raw.CreateCommand(); q.CommandText = "SELECT count(*) FROM sessions WHERE state = 5 AND native_handle IS NOT NULL";
        Check(Convert.ToInt32(q.ExecuteScalar()) == 0, "revocation forgets the native handle at once");
    }

    // ---- Fresh fallback only when authorized ----
    var fb = reg.OpenSession(binding, policy with { FreshFallbackAllowed = true, Ttl = TimeSpan.FromMinutes(5) });
    var ft = Guid.NewGuid(); reg.BeginTurn(fb, binding, ft); reg.CompleteTurn(fb, ft, TurnEnding.Unknown, null);
    Check(reg.BeginTurn(fb, binding, Guid.NewGuid()) is { Kind: TurnStartKind.FreshFallback, NativeHandle: null, Code: "session.unknown-outcome" },
        "with explicit authorization an unresumable session falls back to a fresh turn, never to its old conversation");
    reg.Revoke(fb);
    Check(reg.BeginTurn(fb, binding, Guid.NewGuid()).Kind == TurnStartKind.Refused, "a revoked session never falls back to a fresh turn");
    Check(reg.BeginTurn(fb, binding with { AgentId = G("0000000000a9") }, Guid.NewGuid()) is { Kind: TurnStartKind.Refused, Code: "session.binding-mismatch" },
        "a binding mismatch is refused even where fresh fallback is allowed");

    Section("S1", () =>
    {
    // ---- S1: fresh fallback is distinct from an admitted first turn, and never follows Close ----
        var fbPolicy = policy with { FreshFallbackAllowed = true };
        var closed = reg.OpenSession(binding, fbPolicy);
        var clt = Guid.NewGuid(); reg.BeginTurn(closed, binding, clt); reg.CompleteTurn(closed, clt, TurnEnding.Success, "conv-closed");
        reg.Close(closed);
        Check(reg.BeginTurn(closed, binding, Guid.NewGuid()) is { Kind: TurnStartKind.Refused, NativeHandle: null, Code: "session.closed" },
            "S1: a closed session is refused even where fresh fallback is allowed");
        var fresh1 = reg.OpenSession(binding, fbPolicy);
        Check(reg.BeginTurn(fresh1, binding, Guid.NewGuid()) is { Kind: TurnStartKind.Fresh, Code: "session.first-turn" } && reg.Find(fresh1) is { State: SessionState.InTurn },
            "S1: Fresh is only the admitted first turn, and it holds the session");
        Check(reg.BeginTurn(fresh1, binding, Guid.NewGuid()) is { Kind: TurnStartKind.Refused, NativeHandle: null, Code: "session.turn-open" },
            "S1: a session in use is refused, never answered with a fallback, even where fallback is allowed");
        var fb2 = reg.OpenSession(binding, fbPolicy);
        var f2t = Guid.NewGuid(); reg.BeginTurn(fb2, binding, f2t); reg.CompleteTurn(fb2, f2t, TurnEnding.Cancelled, null);
        var fallbackTurn = Guid.NewGuid();
        var fbStart = reg.BeginTurn(fb2, binding, fallbackTurn);
        Check(fbStart is { Kind: TurnStartKind.FreshFallback, NativeHandle: null, Code: "session.interrupted" } &&
              reg.Find(fb2) is { State: SessionState.Interrupted, OpenTurn: null } &&
              reg.BeginTurn(fb2, binding, Guid.NewGuid()).Kind == TurnStartKind.FreshFallback,
            "S1: a fallback is reported as FreshFallback and admits nothing to the session");
        Throws(ErrorCode.Conflict, () => reg.CompleteTurn(fb2, fallbackTurn, TurnEnding.Success, "conv-sneak"), "S1: a fallback turn cannot be settled into the session");
        Check(StoredHandle(db, fb2) is null && reg.Find(fb2) is { State: SessionState.Interrupted },
            "S1: settling a fallback leaves no handle and no state change behind");
        var fbLim = reg.OpenSession(binding, fbPolicy with { MaxTurns = 1 });
        var flt = Guid.NewGuid(); reg.BeginTurn(fbLim, binding, flt); reg.CompleteTurn(fbLim, flt, TurnEnding.Success, "conv-fl");
        Check(reg.BeginTurn(fbLim, binding, Guid.NewGuid()) is { Kind: TurnStartKind.FreshFallback, NativeHandle: null, Code: "session.turn-limit" },
            "S1: a session at its turn limit falls back without handing out its handle");

    
    });

    Section("B2", () =>
    {
    // ---- B2: a Failed turn never records a native handle ----
        var bf = reg.OpenSession(binding, policy);
        var bft = Guid.NewGuid(); reg.BeginTurn(bf, binding, bft); reg.CompleteTurn(bf, bft, TurnEnding.Failed, "failed-conv-handle");
        var afterFail = reg.BeginTurn(bf, binding, Guid.NewGuid());
        Check(afterFail is { Kind: TurnStartKind.Fresh, NativeHandle: null, Code: "session.first-turn" } && StoredHandle(db, bf) is null,
            "B2: a failed first turn records no handle; the next turn starts fresh, never resuming the failed conversation");
        var bf2 = reg.OpenSession(binding, policy);
        var b1 = Guid.NewGuid(); reg.BeginTurn(bf2, binding, b1); reg.CompleteTurn(bf2, b1, TurnEnding.Failed, "failed-conv");
        var b2 = Guid.NewGuid(); reg.BeginTurn(bf2, binding, b2); reg.CompleteTurn(bf2, b2, TurnEnding.Success, "good-conv");
        var b3 = Guid.NewGuid();
        Check(reg.BeginTurn(bf2, binding, b3) is { Kind: TurnStartKind.Resume, NativeHandle: "good-conv" }, "B2: the first successful turn records the handle after a failure");
        reg.CompleteTurn(bf2, b3, TurnEnding.Failed, "good-conv");
        Check(reg.BeginTurn(bf2, binding, Guid.NewGuid()) is { Kind: TurnStartKind.Resume, NativeHandle: "good-conv" },
            "B2: a failed later turn keeps the session's recorded conversation");

    
    });

    Section("S2", () =>
    {
    // ---- S2: non-resumable transitions and revocation leave no stale handle or open turn ----
        foreach (var (label, ending) in new[] { ("Unknown", TurnEnding.Unknown), ("Cancelled", TurnEnding.Cancelled) })
        {
            var sx = reg.OpenSession(binding, policy);
            var x1 = Guid.NewGuid(); reg.BeginTurn(sx, binding, x1); reg.CompleteTurn(sx, x1, TurnEnding.Success, "sensitive-handle-" + label);
            var x2 = Guid.NewGuid(); reg.BeginTurn(sx, binding, x2); reg.CompleteTurn(sx, x2, ending, null);
            Check(StoredHandle(db, sx) is null, "S2: a turn ending " + label + " forgets the stored handle");
        }
        var rin = reg.OpenSession(binding, policy);
        var ri1 = Guid.NewGuid(); reg.BeginTurn(rin, binding, ri1); reg.CompleteTurn(rin, ri1, TurnEnding.Success, "conv-rin");
        var ri2 = Guid.NewGuid(); reg.BeginTurn(rin, binding, ri2);
        reg.Revoke(rin);
        Check(reg.Find(rin) is { State: SessionState.Revoked, OpenTurn: null } && StoredHandle(db, rin) is null, "S2: revoking a session mid-turn ends its open turn");
        Throws(ErrorCode.Conflict, () => reg.CompleteTurn(rin, ri2, TurnEnding.Success, "conv-rin"), "S2: a turn revoked mid-flight cannot be settled");
        Check(reg.Find(rin) is { State: SessionState.Revoked } && StoredHandle(db, rin) is null, "S2: settling a revoked turn neither revives the session nor restores its handle");
        // Defence in depth: a row revoked with its turn still recorded (as ecc2121 left it on disk) still cannot be settled.
        using (var raw = new SqliteConnection("Data Source=" + db + ";Pooling=False"))
        {
            raw.Open();
            using var w = raw.CreateCommand(); w.CommandText = "UPDATE sessions SET open_turn = $t WHERE session_id = $id";
            w.Parameters.AddWithValue("$t", ri2.ToString("D")); w.Parameters.AddWithValue("$id", rin.ToString("D"));
            w.ExecuteNonQuery();
        }
        Throws(ErrorCode.Conflict, () => reg.CompleteTurn(rin, ri2, TurnEnding.Success, "conv-rin"), "S2: only an InTurn session settles, whatever turn is recorded on disk");
        Check(reg.Find(rin) is { State: SessionState.Revoked } && StoredHandle(db, rin) is null, "S2: a revoked session is never revived by a stale open turn");
        var cin = reg.OpenSession(binding, policy);
        var ci1 = Guid.NewGuid(); reg.BeginTurn(cin, binding, ci1);
        reg.Close(cin);
        Check(reg.Find(cin) is { State: SessionState.Closed, OpenTurn: null }, "S2: closing a session mid-turn ends its open turn");
        reg.Close(rin);
        Check(reg.Find(rin) is { State: SessionState.Revoked }, "S2: closing a revoked session leaves it revoked");
        var ain = reg.OpenSession(binding with { ProviderAccountRef = "acct-signout" }, policy);
        var ai1 = Guid.NewGuid(); reg.BeginTurn(ain, binding with { ProviderAccountRef = "acct-signout" }, ai1);
        reg.RevokeAccount("acct-signout");
        Check(reg.Find(ain) is { State: SessionState.Revoked, OpenTurn: null }, "S2: revoking an account mid-turn ends its open turns");
        var crash2 = reg.OpenSession(binding, policy);
        var k1 = Guid.NewGuid(); reg.BeginTurn(crash2, binding, k1); reg.CompleteTurn(crash2, k1, TurnEnding.Success, "sensitive-handle-6");
        reg.BeginTurn(crash2, binding, Guid.NewGuid());   // The process stops with this turn open.
        reg.Dispose();
        reg = SessionRegistry.Open(db, clock);
        Check(reg.Find(crash2) is { State: SessionState.Unknown, OpenTurn: null } && StoredHandle(db, crash2) is null,
            "S2: crash recovery forgets the handle of the session it makes Unknown");

    
    });

    // ---- Context budget and privacy ----
    var room = binding.RoomId; var me = binding.AgentId; var peer = G("0000000000a2"); var third = G("0000000000a3");
    Message M(long seq, Guid sender, Visibility vis, string text, params Guid[] to) => new(Guid.NewGuid(), room, seq, SenderKind.Agent, sender, [.. to],
        MessageKind.Proposal, null, null, DateTimeOffset.UnixEpoch.AddMinutes(seq), text, [], "provider", vis);
    var transcript = new List<Message> {
        M(1, peer, Visibility.Room, "public one"), M(2, peer, Visibility.Recipients, "private to third", third),
        M(3, peer, Visibility.Recipients, "private to me", me), M(4, me, Visibility.Recipients, "mine to peer", peer),
        M(5, peer, Visibility.Room, new string('x', 3000)), M(6, peer, Visibility.Room, "latest") };
    transcript.Add(transcript[0] with { MessageId = Guid.NewGuid(), RoomId = G("000000000199"), Sequence = 7, Content = "other room" });
    var full = TranscriptCompactor.Compact(transcript, room, me, 64 * 1024);
    Check(full.Messages.Select(m => m.Content).SequenceEqual(["public one", "private to me", "mine to peer", new string('x', 3000), "latest"]) && !full.Truncated,
        "context holds only what this agent may see, from this room, in order");
    var tight = TranscriptCompactor.Compact(transcript, room, me, 2048);
    Check(tight.Truncated && tight.TruncationNotice == TranscriptCompactor.Notice && tight.Messages[^1].Content == "latest" &&
          !tight.Messages.Any(m => m.Content.StartsWith("xxx")), "a tight budget keeps the newest messages and says it omitted earlier ones");
    Check(!TranscriptCompactor.Compact(transcript, room, third, 64 * 1024).Messages.Any(m => m.Content == "private to me") &&
          TranscriptCompactor.Compact(transcript, room, third, 64 * 1024).Messages.Any(m => m.Content == "private to third"),
        "another agent's context never includes a message private to someone else");

    Section("B1/S3", () =>
    {
    // ---- B1 / S3: the budget is the contract's wire size, never more than the pilot limit ----
        var big = new List<Message> { M(1, peer, Visibility.Room, "dropped-first") };
        for (int i = 0; i < 3; i++) big.Add(M(2 + i, peer, Visibility.Room, new string('b', 16_000)));
        big.Add(M(5, peer, Visibility.Room, new string('b', 15_700)));
        Safe(() =>
        {
            var x = TranscriptCompactor.Compact(big, room, me, 65_536);
            return x.Truncated && WireSize(x) <= 65_536 && x.Messages[^1].Sequence == 5 && x.Messages.Select(m => m.Sequence).SequenceEqual(Enumerable.Range(6 - x.Messages.Length, x.Messages.Length).Select(n => (long)n));
        }, "B1: at the full pilot budget the result validates and fits, newest kept (review repro 1)");
        Throws(ErrorCode.InvalidInput, () => TranscriptCompactor.Compact(big, room, me, 100_000), "B1: a budget above the pilot context limit is refused (review repro 2)");
        Throws(ErrorCode.InvalidInput, () => TranscriptCompactor.Compact(big, room, me, 65_537), "B1: the budget limit is exactly the pilot context limit");
        Safe(() => TranscriptCompactor.Compact(big, room, me, 65_536) is { Truncated: true }, "B1: the pilot context limit itself is an accepted budget");
        // Content the default encoder escapes but the wire encoder does not, so a naive count is wrong in both directions.
        var mixed = new List<Message>();
        for (int i = 1; i <= 300; i++)
            mixed.Add(M(i, i % 3 == 0 ? me : peer, i % 5 == 0 ? Visibility.Recipients : Visibility.Room,
                (i % 2 == 0 ? "<tag> & 'q' \"dq\" é ✓ " : "plain ") + new string((char)('a' + i % 26), i % 7 * 37), i % 5 == 0 ? [me] : []));
        var visibleMixed = mixed.Where(m => TranscriptCompactor.Visible(m, me)).ToList();
        Safe(() =>
        {
            for (int budget = 1024; budget <= 65_536; budget += 61)
            {
                var x = TranscriptCompactor.Compact(mixed, room, me, budget);
                if (WireSize(x) > budget) { Console.WriteLine("  over budget at " + budget + ": " + WireSize(x)); return false; }
                int next = visibleMixed.Count - x.Messages.Length - 1;
                if (x.Truncated && next >= 0 && x.Messages.Length < 256 &&
                    WireSize(new ContextSnapshot([visibleMixed[next], .. x.Messages], true, TranscriptCompactor.Notice)) <= budget)
                { Console.WriteLine("  not tight at " + budget); return false; }
            }
            return true;
        }, "B1: across budgets the result never exceeds the budget and keeps every message that fits");
        var few = mixed.Take(40).ToList();
        Safe(() =>
        {
            var all = TranscriptCompactor.Compact(few, room, me, 65_536);
            int exact = WireSize(all);
            return !all.Truncated && TranscriptCompactor.Compact(few, room, me, exact) is { Truncated: false } x && x.Messages.Length == all.Messages.Length &&
                   TranscriptCompactor.Compact(few, room, me, exact - 1).Truncated;
        }, "B1: a budget equal to the exact wire size keeps everything; one byte less truncates");
        Throws(ErrorCode.InvalidInput, () => TranscriptCompactor.Compact(null!, room, me, 4096), "S3: a null transcript is invalid input");
        Throws(ErrorCode.InvalidInput, () => TranscriptCompactor.Compact([transcript[0], null!], room, me, 4096), "S3: a null message in the transcript is invalid input");

    
    });

    // ---- Private notes with provenance ----
    Func<string, bool> screen = v => v.Contains("SECRET-TOKEN");
    var turn = Guid.NewGuid();
    reg.AddNote(me, room, turn, "Peer prefers SQLite; revisit sizing.", [full.Messages[0].MessageId, full.Messages[1].MessageId], full, screen);
    var notes = reg.Notes(me, room);
    Check(notes.Count == 1 && notes[0].TurnId == turn && notes[0].SourceMessageIds.Count == 2, "a note keeps its turn and source messages as provenance");
    Check(reg.Notes(peer, room).Count == 0 && reg.Notes(me, G("000000000199")).Count == 0, "notes are private to their agent and room");
    Throws(ErrorCode.Denied, () => reg.AddNote(me, room, turn, "cites a message I never saw", [transcript[1].MessageId], full, screen),
        "a note cannot cite a message that was not in the agent's context");
    Throws(ErrorCode.Denied, () => reg.AddNote(me, room, turn, "key SECRET-TOKEN", [], full, screen), "a credential in a note is refused before it is stored");
    Section("B3", () =>
    {
    // B3: a context that carries someone else's private message does not let this agent cite it.
        var smuggled = new ContextSnapshot([transcript[0], transcript[1], transcript[2]], false, null);
        Throws(ErrorCode.Denied, () => reg.AddNote(me, room, turn, "I cited third's private message", [transcript[1].MessageId], smuggled, screen),
            "B3: a note cannot cite a message private to another agent, even if it is in the given context");
        Throws(ErrorCode.Denied, () => reg.AddNote(me, room, turn, "mixed citation", [transcript[0].MessageId, transcript[1].MessageId], smuggled, screen),
            "B3: one invisible source refuses the whole note");
        var elsewhere = transcript[^1];   // Room-visible, but from another room.
        Throws(ErrorCode.Denied, () => reg.AddNote(me, room, turn, "cites another room", [elsewhere.MessageId], new ContextSnapshot([elsewhere], false, null), screen),
            "B3: a note cannot cite a message from another room");
        Check(reg.Notes(me, room).Count == 1, "B3: refused notes store nothing");
        Throws(ErrorCode.InvalidInput, () => reg.AddNote(me, room, turn, "no screen", [], full, null!), "B3: a missing credential screen is invalid input");
        Throws(ErrorCode.InvalidInput, () => reg.AddNote(me, room, turn, "default context", [transcript[0].MessageId], new ContextSnapshot(default, false, null), screen),
            "B3: an uninitialized context is invalid input");
        Throws(ErrorCode.InvalidInput, () => reg.AddNote(me, room, turn, "null in context", [transcript[0].MessageId], new ContextSnapshot([null!, transcript[0]], false, null), screen),
            "B3: a context holding a null message is invalid input");
        reg.AddNote(me, room, turn, "cites my own private message", [transcript[3].MessageId], new ContextSnapshot([transcript[3]], false, null), screen);
        Throws(ErrorCode.InvalidInput, () => reg.AddNote(me, room, turn, new string('n', 3000), [], full, screen), "notes are bounded in size");
    
    });

    for (int i = reg.Notes(me, room).Count; i < SessionRegistry.MaxNotesPerAgentRoom; i++) reg.AddNote(me, room, turn, "note " + i, [], full, screen);
    Throws(ErrorCode.TooLarge, () => reg.AddNote(me, room, turn, "one too many", [], full, screen), "notes per agent and room are bounded");

    // ---- Store ownership ----
    reg.Dispose();
    string foreign = Path.Combine(root, "foreign.db");
    using (var f = new SqliteConnection("Data Source=" + foreign + ";Pooling=False")) { f.Open(); using var x = f.CreateCommand(); x.CommandText = "CREATE TABLE sessions(x TEXT);"; x.ExecuteNonQuery(); }
    bool refused;
    try { SessionRegistry.Open(foreign).Dispose(); refused = false; } catch (InvalidDataException) { refused = true; }
    Check(refused, "an unrelated database is refused before any change");
    Console.WriteLine($"{passes} session checks passed, {failures} failed");
}
finally { SqliteConnection.ClearAllPools(); try { Directory.Delete(root, true); } catch (IOException) { } }
return failures == 0 ? 0 : 1;

sealed class Clock : TimeProvider
{
    DateTimeOffset now = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan by) => now += by;
}
