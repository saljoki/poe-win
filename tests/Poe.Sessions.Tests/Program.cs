using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Sessions;

// C19 offline checks with fakes: exact-binding resume, expiry, revocation, no replay of interrupted or Unknown turns,
// crash recovery, explicit fresh fallback, context budget and privacy, private notes with provenance.
int passes = 0;
void Check(bool good, string name) { if (!good) throw new InvalidOperationException("FAIL " + name); passes++; Console.WriteLine("PASS " + name); }
void Throws(ErrorCode code, Action action, string name)
{
    try { action(); } catch (ContractException e) when (e.Code == code) { Check(true, name); return; }
    Check(false, name);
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
    Check(reg.BeginTurn(fb, binding, Guid.NewGuid()) is { Kind: TurnStartKind.Fresh, NativeHandle: null, Code: "session.unknown-outcome" },
        "with explicit authorization an unresumable session falls back to a fresh turn, never to its old conversation");
    reg.Revoke(fb);
    Check(reg.BeginTurn(fb, binding, Guid.NewGuid()).Kind == TurnStartKind.Refused, "a revoked session never falls back to a fresh turn");
    Check(reg.BeginTurn(fb, binding with { AgentId = G("0000000000a9") }, Guid.NewGuid()) is { Kind: TurnStartKind.Refused, Code: "session.binding-mismatch" },
        "a binding mismatch is refused even where fresh fallback is allowed");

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
    Throws(ErrorCode.InvalidInput, () => reg.AddNote(me, room, turn, new string('n', 3000), [], full, screen), "notes are bounded in size");
    for (int i = 1; i < SessionRegistry.MaxNotesPerAgentRoom; i++) reg.AddNote(me, room, turn, "note " + i, [], full, screen);
    Throws(ErrorCode.TooLarge, () => reg.AddNote(me, room, turn, "one too many", [], full, screen), "notes per agent and room are bounded");

    // ---- Store ownership ----
    reg.Dispose();
    string foreign = Path.Combine(root, "foreign.db");
    using (var f = new SqliteConnection("Data Source=" + foreign + ";Pooling=False")) { f.Open(); using var x = f.CreateCommand(); x.CommandText = "CREATE TABLE sessions(x TEXT);"; x.ExecuteNonQuery(); }
    bool refused;
    try { SessionRegistry.Open(foreign).Dispose(); refused = false; } catch (InvalidDataException) { refused = true; }
    Check(refused, "an unrelated database is refused before any change");
    Console.WriteLine($"{passes} session checks passed");
}
finally { SqliteConnection.ClearAllPools(); try { Directory.Delete(root, true); } catch (IOException) { } }

sealed class Clock : TimeProvider
{
    DateTimeOffset now = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan by) => now += by;
}
