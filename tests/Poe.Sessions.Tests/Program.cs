using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Sessions;
using Poe.Sessions.Conformance;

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
byte[] Bytes(string path)
{
    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    var bytes = new byte[file.Length];
    file.ReadExactly(bytes);
    return bytes;
}
bool Readable(string path, string conversation) => new[] { path, path + "-wal" }.Where(File.Exists).Any(f => Bytes(f).AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(conversation)) >= 0);
// Another connection in the middle of reading the sessions, until the returned action is called.
Action Reading(string path)
{
    var raw = new SqliteConnection("Data Source=" + path + ";Pooling=False");
    raw.Open();
    var query = raw.CreateCommand(); query.CommandText = "SELECT native_handle FROM sessions";
    var row = query.ExecuteReader();
    if (!row.Read()) throw new InvalidOperationException("Nothing to read.");
    return () => { row.Dispose(); query.Dispose(); raw.Dispose(); };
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
    Check(reg.RevokeAccount("acct-owner") is { Sessions: >= 2, Erased: true } && reg.BeginTurn(acct1, binding, Guid.NewGuid()).Code == "session.revoked" &&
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

    Section("erased", () =>
    {
        foreach (bool each in new[] { true, false })
        {
            string path = Path.Combine(root, $"erased-{each}.db");
            using var registry = SessionRegistry.Open(path, clock);
            var open = Enumerable.Range(0, 120).Select(_ =>
            {
                Guid id = registry.OpenSession(binding, policy), turn = Guid.NewGuid();
                string conversation = Guid.NewGuid().ToString("D");
                registry.BeginTurn(id, binding, turn);
                registry.CompleteTurn(id, turn, TurnEnding.Success, conversation);
                return (Id: id, Conversation: conversation);
            }).ToArray();
            int OnDisk() => open.Count(s => Readable(path, s.Conversation));
            int before = OnDisk();
            bool erased = each ? open.All(s => registry.Revoke(s.Id) == new SessionsEnded(1, true)) : registry.CloseAll() == new SessionsEnded(120, true);
            Check(before == 120 && erased && OnDisk() == 0, $"no ended conversation ID can be read from the files while they are open ({(each ? "one at a time" : "all at once")})");
        }
    });

    // A turn that ends the conversation erases its ID there and then, without waiting for the session to be closed.
    foreach (var ending in new[] { TurnEnding.Unknown, TurnEnding.Cancelled, TurnEnding.Failed })
        Section("erased by its turn: " + ending, () =>
        {
            string path = Path.Combine(root, $"turn-{ending}.db"), conversation = Guid.NewGuid().ToString("D");
            using var registry = SessionRegistry.Open(path, clock);
            Guid id = registry.OpenSession(binding, policy), turn = Guid.NewGuid();
            registry.BeginTurn(id, binding, turn);
            registry.CompleteTurn(id, turn, TurnEnding.Success, conversation);
            registry.BeginTurn(id, binding, turn = Guid.NewGuid());
            bool before = Readable(path, conversation);
            registry.CompleteTurn(id, turn, ending, null);
            Check(before && Readable(path, conversation) == (ending == TurnEnding.Failed),
                ending == TurnEnding.Failed ? "a failed turn keeps the conversation ID it may resume" : $"a turn that ends {ending} leaves no conversation ID in the files");
        });

    // Another connection that is still reading keeps the write-ahead log, and the ID in it, alive. The session ends all the
    // same, nothing claims the ID is erased, and every later chance tries again.
    foreach (var (name, state, refusal, end) in new (string, SessionState, string, Func<SessionRegistry, Guid, Guid, SessionsEnded?>)[]
    {
        ("closing", SessionState.Closed, "session.closed", (r, id, _) => r.Close(id)),
        ("closing all", SessionState.Closed, "session.closed", (r, _, _) => r.CloseAll()),
        ("revoking", SessionState.Revoked, "session.revoked", (r, id, _) => r.Revoke(id)),
        ("revoking the account", SessionState.Revoked, "session.revoked", (r, _, _) => r.RevokeAccount(binding.ProviderAccountRef)),
        ("an Unknown turn", SessionState.Unknown, "session.unknown-outcome", (r, id, turn) => { r.CompleteTurn(id, turn, TurnEnding.Unknown, null); return null; }),
        ("a cancelled turn", SessionState.Interrupted, "session.interrupted", (r, id, turn) => { r.CompleteTurn(id, turn, TurnEnding.Cancelled, null); return null; }),
    })
        foreach (string finish in new[] { "the same call", "a retry", "a new start" })
            Section($"erased later: {name}, {finish}", () =>
            {
                string folder = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName, path = Path.Combine(folder, "s.db");
                string conversation = Guid.NewGuid().ToString("D");
                using var registry = SessionRegistry.Open(path, clock);
                Guid id = registry.OpenSession(binding, policy), turn = Guid.NewGuid();
                registry.BeginTurn(id, binding, turn);
                registry.CompleteTurn(id, turn, TurnEnding.Success, conversation);
                registry.BeginTurn(id, binding, turn = Guid.NewGuid());
                bool Refused(SessionRegistry r) => r.Find(id)?.State == state && r.BeginTurn(id, binding, Guid.NewGuid()) is { Kind: TurnStartKind.Refused, NativeHandle: null } start && start.Code == refusal;

                var reader = Reading(path);
                var ended = end(registry, id, turn);
                Check(ended is null or { Sessions: 1, Erased: false } && Refused(registry) && Readable(path, conversation),
                    $"{name} while the file is being read ends the session and does not claim the ID is erased");
                // The process stops here: what is on disk is all the next start has.
                string copy = Path.Combine(folder, "copy.db");
                foreach (string suffix in new[] { "", "-wal" }) File.WriteAllBytes(copy + suffix, Bytes(path + suffix));
                Check(!registry.EraseForgotten() && registry.CloseAll() is { Sessions: 0 or 1, Erased: false } && Readable(path, conversation),
                    $"after {name}, trying again while the file is still being read still says so");
                reader();
                if (finish == "a new start")
                {
                    Check(Readable(copy, conversation), $"after {name}, a crash leaves the ID in the files");
                    using var next = SessionRegistry.Open(copy, clock);
                    Check(!Readable(copy, conversation) && Refused(next) && next.EraseForgotten(), $"after {name}, the next start erases the ID and resumes nothing");
                    return;
                }
                bool erased = finish == "a retry" ? registry.EraseForgotten() : registry.CloseAll() is { Erased: true };
                Check(erased && !Readable(path, conversation), $"after {name}, {finish} erases the ID once nobody reads the file");
            });
    // A caller repeats the call until the ID is erased. Only the first call ended anything.
    foreach (var (name, state, end) in new (string, SessionState, Func<SessionRegistry, Guid, SessionsEnded>)[]
    {
        ("closing", SessionState.Closed, (r, id) => r.Close(id)), ("closing all", SessionState.Closed, (r, _) => r.CloseAll()),
        ("revoking", SessionState.Revoked, (r, id) => r.Revoke(id)), ("revoking the account", SessionState.Revoked, (r, _) => r.RevokeAccount(binding.ProviderAccountRef)),
    })
        Section("counted once: " + name, () =>
        {
            string path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".db"), conversation = Guid.NewGuid().ToString("D");
            using var registry = SessionRegistry.Open(path, clock);
            Guid id = registry.OpenSession(binding, policy), turn = Guid.NewGuid();
            registry.BeginTurn(id, binding, turn);
            registry.CompleteTurn(id, turn, TurnEnding.Success, conversation);
            var reader = Reading(path);
            SessionsEnded first = end(registry, id), again = end(registry, id);
            reader();
            var last = end(registry, id);
            Check(first == new SessionsEnded(1, false) && again == new SessionsEnded(0, false) && last == new SessionsEnded(0, true) && !Readable(path, conversation) &&
                registry.Find(id)?.State == state, $"{name} again counts no session, and still erases the ID once it can");

            var open = registry.OpenSession(binding, policy);
            var closed = registry.OpenSession(binding, policy);
            registry.Close(closed);
            var ended = end(registry, name == "closing" ? open : closed);
            Check(ended == new SessionsEnded(name == "revoking" ? 0 : 1, true) &&
                registry.Find(closed)?.State == state, $"{name} does not count a session that was closed before" + (state == SessionState.Revoked ? ", but revokes it" : ""));
        });
    Section("a locked file", () =>
    {
        string path = Path.Combine(root, "locked.db");
        using var registry = SessionRegistry.Open(path, clock);
        var id = registry.OpenSession(binding, policy);
        using var other = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        other.Open();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using (other.BeginTransaction())
        {
            bool refused = false;
            try { registry.Close(id); } catch (SqliteException e) { refused = e.SqliteErrorCode == 5; }
            Check(refused && watch.Elapsed < TimeSpan.FromSeconds(15) && registry.Find(id) is { State: SessionState.Active }, "an ending that another writer blocks gives up after a short wait and ends nothing");
        }
        Check(registry.Close(id) == new SessionsEnded(1, true), "it ends the session once the file is free");
    });
    Section("erase fails", () =>
    {
        // Any other failure of the checkpoint, here a statement still open on the registry's own connection, is reported the same way.
        string path = Path.Combine(root, "erase-fails.db"), conversation = Guid.NewGuid().ToString("D");
        using var registry = SessionRegistry.Open(path, clock);
        Guid id = registry.OpenSession(binding, policy), turn = Guid.NewGuid();
        registry.BeginTurn(id, binding, turn);
        registry.CompleteTurn(id, turn, TurnEnding.Success, conversation);
        var own = (SqliteConnection)typeof(SessionRegistry).GetField("connection", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(registry)!;
        own.DefaultTimeout = 1;
        using (var query = own.CreateCommand())
        {
            query.CommandText = "SELECT key FROM meta";
            using var row = query.ExecuteReader();
            Check(row.Read() && registry.Close(id) == new SessionsEnded(1, false) && registry.Find(id) is { State: SessionState.Closed },
                "an ending whose erasure fails still ends the session and says so");
        }
        Check(registry.Close(id) is { Erased: true } && !Readable(path, conversation), "the next ending erases it");
    });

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

    // ==== Native resume capability, owner enablement and the adapter conformance kit ====
    var claudeLike = new NativeResumeDeclaration(G("0000000000b1"), "native.claude", NativeResumeMechanism.ClaudeResumeById, NativeHandleShape.Uuid);
    var acpLike = new NativeResumeDeclaration(G("0000000000b2"), "native.grok", NativeResumeMechanism.AcpSessionLoad, NativeHandleShape.Opaque);
    var ollamaLike = NativeResumeDeclaration.Stateless(G("0000000000b3"), "local.ollama");
    var decisionAt = clock.GetUtcNow().AddDays(-1);
    var claudeEnabled = new NativeResumeEnablement(claudeLike.ProviderId, claudeLike.ExecutionProfile, claudeLike.Mechanism, "https://github.com/saljoki/poe-win/issues/120", decisionAt);

    Section("capability", () =>
    {
        Check(!NativeResumeGate.Enabled(claudeLike, [], clock.GetUtcNow()), "capability: a declared mechanism alone does not enable resume (default fresh)");
        Check(NativeResumeGate.Enabled(claudeLike, [claudeEnabled], clock.GetUtcNow()), "capability: the declaration and the owner's exact enablement together enable resume");
        Check(!NativeResumeGate.Enabled(ollamaLike, [claudeEnabled with { ProviderId = ollamaLike.ProviderId, ExecutionProfile = ollamaLike.ExecutionProfile }], clock.GetUtcNow()),
            "capability: a stateless client is never enabled, whatever the owner enables");
        Check(!NativeResumeGate.Enabled(claudeLike, [claudeEnabled with { ExecutionProfile = "NATIVE.CLAUDE" }], clock.GetUtcNow()), "capability: profiles match exactly (case-sensitive)");
        Throws(ErrorCode.InvalidInput, () => NativeResumeGate.Enabled(claudeLike, [claudeEnabled with { DecidedUtc = clock.GetUtcNow().AddSeconds(1) }], clock.GetUtcNow()),
            "capability: an enablement dated after now is refused, never armed for later");
        Throws(ErrorCode.InvalidInput, () => NativeResumeGate.Enabled(claudeLike, [claudeEnabled with { DecidedUtc = default }], clock.GetUtcNow()),
            "capability: an enablement with no date is malformed (G9)");
        Throws(ErrorCode.InvalidInput, () => NativeResumeGate.Enabled(claudeLike, [claudeEnabled with { DecidedUtc = NativeResumeEnablement.EarliestDecision.AddTicks(-1) }], clock.GetUtcNow()),
            "capability: an enablement dated before C19 is malformed");
        Check(NativeResumeGate.Enabled(claudeLike, [claudeEnabled with { DecidedUtc = NativeResumeEnablement.EarliestDecision }], clock.GetUtcNow()) &&
              NativeResumeGate.Enabled(claudeLike, [claudeEnabled with { DecidedUtc = clock.GetUtcNow() }], clock.GetUtcNow()),
            "capability: the earliest decision date and a decision made now are both accepted");
        foreach (var bad in new[] { "https://x/decision", "https://localhost/decision", "https://127.0.0.1/decision", "https://[::1]/decision", "https://owner.localhost/d",
            "https://user:pw@github.com/d", "https://github.com/d ecision", "https://github.com/d\necision", "https://github.com:8443/decision",
            "https://printer.local/decision", "https://corp.internal/decision", "file:///C:/decision", "https://github.com/\u0001" })
            Throws(ErrorCode.InvalidInput, () => NativeResumeGate.Enabled(claudeLike, [claudeEnabled with { DecisionRef = bad }], clock.GetUtcNow()),
                "capability: an enablement's decision reference is a public https page (refuses " + bad.Replace("\n", "\\n").Replace("\u0001", "\\u0001") + ")");
        Throws(ErrorCode.InvalidInput, () => NativeResumeGate.Enabled(claudeLike, [claudeEnabled with { Mechanism = NativeResumeMechanism.None }], clock.GetUtcNow()),
            "capability: an enablement of 'None' is malformed");
        Throws(ErrorCode.InvalidInput, () => NativeResumeGate.Enabled(claudeLike, [claudeEnabled with { DecisionRef = "http://github.com/saljoki/poe-win/issues/120" }], clock.GetUtcNow()),
            "capability: an enablement must cite its owner decision over https");
        Throws(ErrorCode.InvalidInput, () => NativeResumeGate.Enabled(claudeLike, [claudeEnabled with { DecidedUtc = new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.FromHours(5)) }], clock.GetUtcNow()),
            "capability: an enablement date must be UTC");
        Throws(ErrorCode.InvalidInput, () => NativeResumeGate.Enabled(claudeLike, [null!], clock.GetUtcNow()), "capability: a null enablement is malformed");
        Throws(ErrorCode.InvalidInput, () => NativeResumeGate.Enabled(claudeLike with { Mechanism = (NativeResumeMechanism)99 }, [], clock.GetUtcNow()),
            "capability: an undefined mechanism is malformed");
        string u = Guid.NewGuid().ToString("D");
        Check(claudeLike.Accepts(u) && !claudeLike.Accepts(u.ToUpperInvariant()) && !claudeLike.Accepts("{" + u + "}") && !claudeLike.Accepts(Guid.Empty.ToString("D")) &&
              !claudeLike.Accepts("auth-refactor") && !claudeLike.Accepts("--continue") && !claudeLike.Accepts(null) && !claudeLike.Accepts(u + "\n"),
            "capability: a UUID client accepts only the canonical lower-case form, never a name, flag or other spelling");
        Check(acpLike.Accepts("sess_01HZX.9:a-b") && !acpLike.Accepts("-sess") && !acpLike.Accepts("sess 1") && !acpLike.Accepts("../sess") && !acpLike.Accepts("") &&
              !acpLike.Accepts(new string('s', 257)) && acpLike.Accepts(new string('s', 256)) && !acpLike.Accepts("séss"),
            "capability: an opaque client accepts only bounded ASCII IDs starting with a letter or digit");
        Check(new[] { "latest", "LAST", "Continue", "recent", "new", "con", "NUL.txt", "com1", "lpt9:x", "conin$", "C:", "c:foo" }.All(v => !acpLike.Accepts(v)) &&
              acpLike.Accepts("latest-1") && acpLike.Accepts("console") && acpLike.Accepts("c1:foo"),
            "capability: an opaque handle is never a 'latest/last/continue' word, a Windows device name or a drive");
        Check(!ollamaLike.Accepts("abc") && !ollamaLike.Accepts(Guid.NewGuid().ToString("D")), "capability: a stateless declaration accepts no handle at all");
        string ser = System.Text.Json.JsonSerializer.Serialize(new NativeTurnPlan(NativeTurnKind.Resume, "SECRET-HANDLE")) +
                     System.Text.Json.JsonSerializer.Serialize(new NativeTurnOutcome(new(TurnStatus.Success, "a", null, null, []), "SECRET-HANDLE")) +
                     System.Text.Json.JsonSerializer.Serialize(new TurnStart(TurnStartKind.Resume, "SECRET-HANDLE", "session.resume"));
        Check(!ser.Contains("SECRET"), "capability: plans, outcomes and turn starts never serialize their handle");
        Check(!new NativeTurnPlan(NativeTurnKind.Resume, "SECRET-HANDLE").ToString().Contains("SECRET") &&
              !new NativeTurnOutcome(new(TurnStatus.Success, "a", null, null, []), "SECRET-HANDLE").ToString().Contains("SECRET"),
            "capability: plans and outcomes never print their handle");
    });

    // The kit must pass every correct reference adapter and catch every broken one.
    foreach (var (label, decl) in new[] { ("UUID client", claudeLike), ("opaque ACP client", acpLike), ("stateless client", ollamaLike) })
    {
        try
        {
            var results = await NativeResumeConformance.RunAsync(() => new FakeNativeClient(decl), root);
            foreach (var r in results.Where(r => !r.Passed)) Console.WriteLine("  " + label + " failed: " + r.Name + " (" + r.Detail + ")");
            Check(results.Count >= (decl.Declared ? 30 : 7) && results.All(r => r.Passed), "kit: the reference " + label + " passes all " + results.Count + " conformance checks");
        }
        catch (Exception ex) { Console.WriteLine("  threw " + ex.GetType().Name + ": " + ex.Message); Check(false, "kit: the reference " + label + " passes"); }
    }
    // Each fault must fail exactly the kit checks that exist to catch it (and may fail others): deleting or weakening any
    // of those checks makes this self-test fail.
    var faultCatchers = new (Fault Fault, NativeResumeDeclaration Decl, string[] Ids)[] {
        (Fault.OpenUsesLatest, claudeLike, ["K04", "K12", "K22", "K31"]),
        (Fault.ResumeUsesLatest, claudeLike, ["K06", "K12", "K22", "K24", "K30"]),
        (Fault.ResumeOpensNew, claudeLike, ["K06", "K12", "K22", "K24", "K30"]),
        (Fault.PersistsStateless, claudeLike, ["K02", "K12", "K20", "K21", "K28", "K30", "K31"]),
        (Fault.HandleOnStateless, claudeLike, ["K02", "K20", "K21", "K28", "K30", "K31"]),
        (Fault.SilentFreshWhenUnsupported, acpLike, ["K09", "K12"]),
        (Fault.AcceptsMalformed, claudeLike, ["K10", "K12"]),
        (Fault.AcceptsMalformed, acpLike, ["K10", "K12"]),
        (Fault.ClaimsPlannedHandle, acpLike, ["K08", "K12", "K29"]),
        (Fault.LeaksHandle, claudeLike, ["K11"]),
        (Fault.StatelessAcceptsResume, ollamaLike, ["K12", "K14"]),
        (Fault.PersistsStateless, ollamaLike, ["K02", "K12", "K20"]),
        (Fault.CancelledAsSuccess, claudeLike, ["K07", "K12", "K27", "K28"]),
        (Fault.OpenReportsNothing, claudeLike, ["K04", "K12", "K22", "K24", "K26", "K29", "K30", "K31"]),
        (Fault.OpenCancelledAsSuccess, claudeLike, ["K05", "K12", "K27"]),
        (Fault.OpenUnknownAsSuccess, acpLike, ["K05", "K12", "K27"]),
        (Fault.OpenUnknownAsFailed, claudeLike, ["K05", "K12", "K27"]),
        (Fault.OpenRecoversInterruptedById, acpLike, ["K04", "K12", "K31"]),
        (Fault.StatelessUnknownAsSuccess, claudeLike, ["K03"]),
        (Fault.StatelessUnknownAsSuccess, ollamaLike, ["K03"]),
        (Fault.StatelessCancelledAsSuccess, ollamaLike, ["K03"]),
        (Fault.FailedAsSuccess, claudeLike, ["K03", "K05", "K07"]),
        (Fault.LeaksHandleInDiagnosticOnStop, acpLike, ["K11"]),
        (Fault.LeaksHandleWhenRuntimeUnsupported, claudeLike, ["K11"]),
        (Fault.IgnoresCancelledToken, claudeLike, ["K13"]),
        (Fault.IgnoresCancelledToken, ollamaLike, ["K13"]),
        (Fault.ResumeCancelledAsFailed, claudeLike, ["K07", "K12", "K27", "K28"]),
        (Fault.ResumeUnknownAsCancelled, acpLike, ["K07"]) };
    foreach (var (fault, decl, ids) in faultCatchers)
    {
        try
        {
            var results = await NativeResumeConformance.RunAsync(() => new FakeNativeClient(decl, fault), root);
            var failed = results.Where(r => !r.Passed).Select(r => r.Id).ToHashSet();
            var missed = ids.Where(id => !failed.Contains(id)).ToList();
            Console.WriteLine("  " + fault + " on " + decl.ExecutionProfile + " fails " + string.Join(",", failed.Order()) + (missed.Count > 0 ? "; NOT " + string.Join(",", missed) : ""));
            Check(missed.Count == 0, "kit: catches a broken adapter (" + fault + ", " + decl.ExecutionProfile + ") with checks " + string.Join(",", ids));
        }
        catch (Exception ex) { Console.WriteLine("  threw " + ex.GetType().Name + ": " + ex.Message); Check(false, "kit: catches " + fault); }
    }
    Throws(ErrorCode.InvalidInput, () => NativeResumeConformance.RunAsync(() => new FakeNativeClient(claudeLike), "relative/dir").GetAwaiter().GetResult(),
        "kit: the scratch directory must be a full path");

    // ==== The runner's own guards, beyond the kit ====
    string runnerDb = Path.Combine(root, "runner.db");
    var rreg = SessionRegistry.Open(runnerDb, clock);
    var rb = new SessionBinding(claudeLike.ProviderId, "acct-owner", G("0000000000a1"), G("000000000100"), claudeLike.ExecutionProfile);
    ResumeAuthorization? asked = null;
    bool permit = true;
    var runner = new NativeSessionTurns(rreg, [claudeEnabled], q => { asked = q; return permit; }, clock);
    TurnRequest Req(ContextSnapshot? ctx = null) => new(rb.RoomId, Guid.NewGuid(), rb.AgentId, 1, TurnPurpose.InitialAssessment, RoomMode.Roundtable, "participant",
        ctx ?? new ContextSnapshot([], false, null), DateTimeOffset.UtcNow.AddMinutes(5).ToUniversalTime(), [Capability.StructuredResponse]);
    async Task<(TurnResult R, FakeNativeClient F)> Go(Guid? sid, NativeScript script, Fault fault = Fault.None, TurnRequest? request = null, FakeNativeClient? fake = null)
    {
        var f = fake ?? new FakeNativeClient(claudeLike, fault);
        f.Next(script);
        return (await runner.RunAsync(f, rb, sid, request ?? Req()), f);
    }
    string Uh() => Guid.NewGuid().ToString("D");
    async Task<(Guid Id, string Handle)> Opened(SessionPolicy? p = null)
    {
        var id = rreg.OpenSession(rb, p ?? policy); string h = Uh();
        await Go(id, new(true, h, NativeScriptEnd.Success));
        return (id, h);
    }

    try
    {
        // Resume never widens context: the adapter receives exactly the request's context.
        var (cs, ch) = await Opened();
        var ctx = TranscriptCompactor.Compact(transcript, room, me, 64 * 1024);
        var creq = Req(ctx);
        var (crs, cf) = await Go(cs, new(true, ch, NativeScriptEnd.Success), request: creq);
        Check(crs.Status == TurnStatus.Success && cf.Seen.Count == 1 && cf.Seen[0].Kind == NativeTurnKind.Resume && ReferenceEquals(cf.Seen[0].Context, ctx),
            "runner: a resumed turn carries exactly the compacted context, nothing more");
        Check(asked is { } q && q.Handle is { Revision: 1 } hv && hv.SessionId == cs && hv.RoomId == rb.RoomId && hv.AgentId == rb.AgentId &&
              hv.ExpiresUtc == rreg.Find(cs)!.ExpiresUtc && q.Binding == rb && q.TurnId == creq.TurnId && q.Handle.ToString() is var t && !t.Contains(ch),
            "runner: C28 is asked for this very turn with the contract session handle for this room, agent and expiry (revision 1), never the native handle");
        // A request carrying another agent's private message is refused before any launch.
        var smuggle = new ContextSnapshot([transcript[1]], false, null);
        var sf = new FakeNativeClient(claudeLike);
        Throws(ErrorCode.InvalidInput, () => runner.RunAsync(sf, rb, cs, Req(smuggle)).GetAwaiter().GetResult(),
            "runner: a context holding another agent's private message is refused before any launch");
        Check(sf.Observed.Launches == 0 && rreg.Find(cs) is { State: SessionState.Active, OpenTurn: null }, "runner: that refusal neither launches nor holds the session");

        // Adapter faults are Unknown and end the session.
        var (xs, xh) = await Opened();
        var xf = new FakeNativeClient(claudeLike) { Override = (_, _) => throw new IOException("pipe broke") };
        var (xr, _) = await Go(xs, new(true, xh, NativeScriptEnd.Success), fake: xf);
        Check(xr is { Status: TurnStatus.Unknown, DiagnosticCode: "session.adapter-fault" } && rreg.Find(xs) is { State: SessionState.Unknown } && StoredHandle(runnerDb, xs) is null,
            "runner: an adapter that throws mid-turn is Unknown and the session is never resumed");
        var (ns, nh) = await Opened();
        var (nr, _) = await Go(ns, new(true, nh, NativeScriptEnd.Success), fake: new FakeNativeClient(claudeLike) { Override = (_, _) => Task.FromResult<NativeTurnOutcome?>(null) });
        var (vs, vh) = await Opened();
        var (vr, _) = await Go(vs, new(true, vh, NativeScriptEnd.Success),
            fake: new FakeNativeClient(claudeLike) { Override = (_, _) => Task.FromResult<NativeTurnOutcome?>(new(new(TurnStatus.Success, null, null, null, []), vh)) });
        Check(nr is { Status: TurnStatus.Unknown, DiagnosticCode: "session.adapter-invalid" } && vr is { Status: TurnStatus.Unknown, DiagnosticCode: "session.adapter-invalid" } &&
              rreg.Find(ns) is { State: SessionState.Unknown } && rreg.Find(vs) is { State: SessionState.Unknown },
            "runner: a missing or contract-invalid outcome is Unknown and ends the session");

        // A successful open must name its conversation in the declared shape.
        var os1 = rreg.OpenSession(rb, policy);
        var (or1, _) = await Go(os1, new(true, Uh(), NativeScriptEnd.Success), Fault.OpenReportsNothing);
        var os2 = rreg.OpenSession(rb, policy);
        var (or2, _) = await Go(os2, new(true, "auth-refactor", NativeScriptEnd.Success));
        Check(or1 is { Status: TurnStatus.Unknown, DiagnosticCode: "session.handle-unconfirmed" } && or2 is { Status: TurnStatus.Unknown, DiagnosticCode: "session.handle-invalid" } &&
              StoredHandle(runnerDb, os1) is null && StoredHandle(runnerDb, os2) is null && rreg.Find(os2) is { State: SessionState.Unknown },
            "runner: an open without a confirmed ID, or with a name in place of an ID, records nothing and ends the session");
        var (us, uh) = await Opened();
        var (ur, _) = await Go(us, new(true, uh, NativeScriptEnd.Success),
            fake: new FakeNativeClient(claudeLike) { Override = (_, _) => Task.FromResult<NativeTurnOutcome?>(new(new(TurnStatus.Success, "ok", null, null, []), null)) });
        Check(ur is { Status: TurnStatus.Unknown, DiagnosticCode: "session.handle-unconfirmed" } && rreg.Find(us) is { State: SessionState.Unknown },
            "runner: a resumed success the client did not confirm is Unknown");

        // Endings: a timeout interrupts, a failure keeps the recorded conversation.
        var (ts, th) = await Opened();
        var (tr, _) = await Go(ts, new(true, th, NativeScriptEnd.Success),
            fake: new FakeNativeClient(claudeLike) { Override = (_, _) => Task.FromResult<NativeTurnOutcome?>(new(new(TurnStatus.TimedOut, null, null, null, []), null)) });
        Check(tr.Status == TurnStatus.TimedOut && rreg.Find(ts) is { State: SessionState.Interrupted } && StoredHandle(runnerDb, ts) is null,
            "runner: a turn stopped by its deadline interrupts the session; it is never resumed");
        var (fs, fh) = await Opened();
        await Go(fs, new(true, fh, NativeScriptEnd.Failed));
        var (fr, ff) = await Go(fs, new(true, fh, NativeScriptEnd.Success));
        Check(fr.Status == TurnStatus.Success && ff.Observed.AddressedHandle == fh, "runner: a failed resumed turn keeps the session's own conversation");
        foreach (var status in new[] { TurnStatus.AuthRequired, TurnStatus.UsageLimited, TurnStatus.Denied })
        {
            var (ks, kh) = await Opened();
            await Go(ks, new(true, kh, NativeScriptEnd.Success), fake: new FakeNativeClient(claudeLike) {
                Override = (plan, _) => Task.FromResult<NativeTurnOutcome?>(new(new(status, null, null, null, []), plan.Handle)) });
            Check(rreg.Find(ks) is { State: SessionState.Active } && StoredHandle(runnerDb, ks) == kh, "runner: " + status + " keeps the recorded conversation and records no other");
        }

        // A throwing or refusing policy never lets a resume through; the session is unchanged.
        var (ps, ph) = await Opened();
        var throwing = new NativeSessionTurns(rreg, [claudeEnabled], _ => throw new InvalidOperationException("policy down"), clock);
        var pf = new FakeNativeClient(claudeLike); pf.Next(new(true, ph, NativeScriptEnd.Success));
        var pr = await throwing.RunAsync(pf, rb, ps, Req());
        int turnsBefore = rreg.Find(ps)!.Turns;
        Check(pr.Status == TurnStatus.Success && pf.Observed is { Launches: 1, Address: NativeAddress.New, Persisted: false } &&
              rreg.Find(ps) is { State: SessionState.Active, OpenTurn: null } p2 && p2.Turns == turnsBefore && StoredHandle(runnerDb, ps) == ph,
            "runner: a policy that throws authorizes nothing: the turn is fresh and unsaved and the session exactly as it was");

        // A stateless turn that reports a saved conversation broke its plan.
        var (sr, _) = await Go(null, new(true, Uh(), NativeScriptEnd.Success), Fault.HandleOnStateless);
        Check(sr is { Status: TurnStatus.Unknown, DiagnosticCode: "session.stateless-handle" }, "runner: a stateless turn that reports a saved conversation is Unknown");

        // Revocation while the turn runs: the answer is the turn's, but nothing is recorded and the session stays revoked.
        var rv2 = rreg.OpenSession(rb, policy);
        var (rr2, _) = await Go(rv2, new(true, Uh(), NativeScriptEnd.Success), fake: new FakeNativeClient(claudeLike) {
            Override = (_, _) => { rreg.RevokeAccount("acct-owner"); return Task.FromResult<NativeTurnOutcome?>(new(new(TurnStatus.Success, "ok", null, null, []), Uh())); } });
        Check(rr2.Status == TurnStatus.Success && rreg.Find(rv2) is { State: SessionState.Revoked } && StoredHandle(runnerDb, rv2) is null,
            "runner: an account signed out mid-turn records nothing and stays revoked");

        // Binding must describe the request and the adapter.
        var mf = new FakeNativeClient(acpLike);
        var mr = await runner.RunAsync(mf, rb, null, Req());
        Check(mr is { Status: TurnStatus.Denied, DiagnosticCode: "session.binding-request-mismatch" } && mf.Observed.Launches == 0,
            "runner: a binding for another provider or profile than the adapter's is refused, even for a fresh turn");
        var af = new FakeNativeClient(claudeLike);
        var ar = await runner.RunAsync(af, rb with { AgentId = G("0000000000a9") }, null, Req());
        Check(ar is { Status: TurnStatus.Denied } && af.Observed.Launches == 0, "runner: a binding for another agent than the request's is refused before launch");
        Throws(ErrorCode.InvalidInput, () => new NativeSessionTurns(rreg, [claudeEnabled with { DecisionRef = "not a url" }], _ => true, clock), "runner: malformed enablements are refused at construction");
        // An adapter for another provider, or another profile, never resumes a session bound to this one, even where the
        // owner enabled both.
        var otherProvider = claudeLike with { ProviderId = G("0000000000b9") };
        var otherProfile = claudeLike with { ExecutionProfile = "native.claude-2" };
        var both = new NativeSessionTurns(rreg, [claudeEnabled, claudeEnabled with { ProviderId = otherProvider.ProviderId },
            claudeEnabled with { ExecutionProfile = otherProfile.ExecutionProfile }], _ => true, clock);
        foreach (var (label, decl) in new[] { ("provider", otherProvider), ("profile", otherProfile) })
        {
            var (bs, bh) = await Opened();
            var bf = new FakeNativeClient(decl); bf.Next(new(true, bh, NativeScriptEnd.Success));
            var br = await both.RunAsync(bf, rb, bs, Req());
            Check(br is { Status: TurnStatus.Denied, DiagnosticCode: "session.binding-request-mismatch" } && bf.Observed.Launches == 0 &&
                  rreg.Find(bs) is { State: SessionState.Active, OpenTurn: null },
                "runner: an adapter for another " + label + " never resumes this binding's session, even where both are enabled");
        }
        // ---- Review 6250755886: B4 survivors and notes ----
        {
            // R4b: the runner compares profiles exactly.
            var pc = new FakeNativeClient(claudeLike);
            var pcr = await runner.RunAsync(pc, rb with { ExecutionProfile = "NATIVE.CLAUDE" }, null, Req());
            Check(pcr is { Status: TurnStatus.Denied, DiagnosticCode: "session.binding-request-mismatch" } && pc.Observed.Launches == 0,
                "runner: a binding whose profile differs only in letter case is refused before launch");
            // R9b: a resumed opaque conversation is confirmed only by the identical ID.
            var acpEnabled = new NativeResumeEnablement(acpLike.ProviderId, acpLike.ExecutionProfile, acpLike.Mechanism, "https://github.com/saljoki/poe-win/issues/120", decisionAt);
            var acpRunner = new NativeSessionTurns(rreg, [acpEnabled], _ => true, clock);
            var ab = new SessionBinding(acpLike.ProviderId, "acct-owner", rb.AgentId, rb.RoomId, acpLike.ExecutionProfile);
            var asn = rreg.OpenSession(ab, policy); string ah = "conv-abc" + Guid.NewGuid().ToString("N");
            var af1 = new FakeNativeClient(acpLike); af1.Next(new(true, ah, NativeScriptEnd.Success));
            await acpRunner.RunAsync(af1, ab, asn, Req());
            af1.Next(new(true, ah.ToUpperInvariant(), NativeScriptEnd.Success));
            var acr = await acpRunner.RunAsync(af1, ab, asn, Req());
            Check(acr is { Status: TurnStatus.Unknown, DiagnosticCode: "session.handle-mismatch" } && rreg.Find(asn) is { State: SessionState.Unknown },
                "runner: a resume the client confirms with a differently-cased ID is Unknown");
            // N1: a new conversation whose ID another session already holds (in any letter case) is never recorded.
            var al1 = rreg.OpenSession(ab, policy); var al2 = rreg.OpenSession(ab, policy); string alh = "conv-alias" + Guid.NewGuid().ToString("N");
            var alf = new FakeNativeClient(acpLike); alf.Next(new(true, alh, NativeScriptEnd.Success));
            await acpRunner.RunAsync(alf, ab, al1, Req());
            alf.Next(new(true, alh.ToUpperInvariant(), NativeScriptEnd.Success));
            var alr = await acpRunner.RunAsync(alf, ab, al2, Req());
            Check(alr is { Status: TurnStatus.Unknown, DiagnosticCode: "session.handle-aliased" } && StoredHandle(runnerDb, al2) is null &&
                  rreg.Find(al2) is { State: SessionState.Unknown } && StoredHandle(runnerDb, al1) == alh,
                "runner: an open that reports a conversation another session holds is Unknown and records nothing");
            // R15b / R15d: the v1 path also settles invalid outcomes and throws as Unknown.
            var (sv, _) = await Go(null, new(true, Uh(), NativeScriptEnd.Success),
                fake: new FakeNativeClient(claudeLike) { Override = (_, _) => Task.FromResult<NativeTurnOutcome?>(new(new(TurnStatus.Success, null, null, null, []), null)) });
            var (sn, _) = await Go(null, new(true, Uh(), NativeScriptEnd.Success), fake: new FakeNativeClient(claudeLike) { Override = (_, _) => Task.FromResult<NativeTurnOutcome?>(null) });
            var (sx, _) = await Go(null, new(true, Uh(), NativeScriptEnd.Success), fake: new FakeNativeClient(claudeLike) { Override = (_, _) => throw new IOException("pipe") });
            Check(sv is { Status: TurnStatus.Unknown, DiagnosticCode: "session.adapter-invalid" } && sn is { Status: TurnStatus.Unknown, DiagnosticCode: "session.adapter-invalid" } &&
                  sx is { Status: TurnStatus.Unknown, DiagnosticCode: "session.adapter-fault" },
                "runner: on the fresh path too, an invalid or missing outcome and an adapter throw are Unknown");
            // N4: nothing launches for a stopped turn or a passed deadline, and the session is untouched.
            var (ns2, nh2) = await Opened();
            int nt = rreg.Find(ns2)!.Turns;
            using var stopped = new CancellationTokenSource(); stopped.Cancel();
            var nf = new FakeNativeClient(claudeLike); nf.Next(new(true, nh2, NativeScriptEnd.Success));
            var nr1 = await runner.RunAsync(nf, rb, ns2, Req(), stopped.Token);
            var late = Req() with { DeadlineUtc = clock.GetUtcNow().AddSeconds(-1) };
            var nr2 = await runner.RunAsync(nf, rb, ns2, late);
            var nr3 = await runner.RunAsync(nf, rb, null, late);
            var ig = new FakeNativeClient(claudeLike, Fault.IgnoresCancelledToken); ig.Next(new(true, nh2, NativeScriptEnd.Success));
            var nr4 = await runner.RunAsync(ig, rb, null, Req(), stopped.Token);
            var nr5 = await runner.RunAsync(ig, rb, ns2, Req(), stopped.Token);
            Check(nr4.Status == TurnStatus.Cancelled && nr5.Status == TurnStatus.Cancelled && ig.Observed.Launches == 0,
                "runner: an already-cancelled turn is never handed to an adapter, even one that ignores its token");
            Check(nr1.Status == TurnStatus.Cancelled && nr2.Status == TurnStatus.TimedOut && nr3.Status == TurnStatus.TimedOut && nf.Observed.Launches == 0 &&
                  rreg.Find(ns2) is { State: SessionState.Active, OpenTurn: null } nv && nv.Turns == nt,
                "runner: a turn already cancelled or past its deadline never launches and leaves the session as it was");
            // A token cancelled while C28 answers: the admitted turn is handed back, uncounted.
            using var during = new CancellationTokenSource();
            var dRunner = new NativeSessionTurns(rreg, [claudeEnabled], _ => { during.Cancel(); return true; }, clock);
            var df2 = new FakeNativeClient(claudeLike); df2.Next(new(true, nh2, NativeScriptEnd.Success));
            var dr2 = await dRunner.RunAsync(df2, rb, ns2, Req(), during.Token);
            Check(dr2.Status == TurnStatus.Cancelled && df2.Observed.Launches == 0 && rreg.Find(ns2) is { State: SessionState.Active, OpenTurn: null } dv && dv.Turns == nt,
                "runner: a turn cancelled while C28 answers never launches and spends nothing");
            // N5: a diagnostic carrying the conversation ID is redacted.
            var (rs, rh) = await Opened();
            var (rr, _) = await Go(rs, new(true, rh, NativeScriptEnd.Success), fake: new FakeNativeClient(claudeLike) {
                Override = (plan, _) => Task.FromResult<NativeTurnOutcome?>(new(new(TurnStatus.Failed, null, null, "client.error." + plan.Handle!.ToUpperInvariant(), []), null)) });
            Check(rr is { Status: TurnStatus.Failed, DiagnosticCode: "session.diagnostic-redacted" }, "runner: a diagnostic that carries the conversation ID is redacted");
            // B6/T20b: an open whose diagnostic carries the newly reported ID.
            var os6 = rreg.OpenSession(rb, policy); string oh6 = Uh();
            var (or6, _) = await Go(os6, new(true, oh6, NativeScriptEnd.Success), fake: new FakeNativeClient(claudeLike) {
                Override = (_, _) => Task.FromResult<NativeTurnOutcome?>(new(new(TurnStatus.Success, "ok", null, "client.opened." + oh6, []), oh6)) });
            Check(or6 is { Status: TurnStatus.Success, DiagnosticCode: "session.diagnostic-redacted" } && StoredHandle(runnerDb, os6) == oh6,
                "runner: an open whose diagnostic carries the new conversation's ID is redacted (and still recorded)");
            // Answers and dissents never carry a conversation ID out either.
            var (ms, mh) = await Opened();
            var (mr6, _) = await Go(ms, new(true, mh, NativeScriptEnd.Success), fake: new FakeNativeClient(claudeLike) {
                Override = (plan, _) => Task.FromResult<NativeTurnOutcome?>(new(new(TurnStatus.Success, "see " + plan.Handle!.ToUpperInvariant() + " done", null, null, ["dissent " + plan.Handle]), plan.Handle)) });
            Check(mr6.Status == TurnStatus.Success && mr6.Answer == "see " + new string('*', mh.Length) + " done" && mr6.Disagreements.Single() == "dissent " + new string('*', mh.Length),
                "runner: a conversation ID in an answer or dissent is masked, in any letter case");
            // B6/T10b: the deadline passes while C28 answers: handed back uncounted, nothing launches.
            var (ds6, dh6) = await Opened();
            int dt6 = rreg.Find(ds6)!.Turns;
            var dreq = Req() with { DeadlineUtc = clock.GetUtcNow().AddMinutes(1) };
            var slow = new NativeSessionTurns(rreg, [claudeEnabled], _ => { clock.Advance(TimeSpan.FromMinutes(2)); return true; }, clock);
            var df6 = new FakeNativeClient(claudeLike); df6.Next(new(true, dh6, NativeScriptEnd.Success));
            var dr6 = await slow.RunAsync(df6, rb, ds6, dreq);
            Check(dr6 is { Status: TurnStatus.TimedOut, DiagnosticCode: "session.deadline-passed" } && df6.Observed.Launches == 0 &&
                  rreg.Find(ds6) is { State: SessionState.Active, OpenTurn: null } d6v && d6v.Turns == dt6,
                "runner: a deadline that passes while C28 answers launches nothing and spends no turn");
        }

        // ---- Review 6246745574 / 6250755886 blockers ----
        {
            int asks = 0; bool allowB = false; Action? during = null;
            var b = new NativeSessionTurns(rreg, [claudeEnabled], q => { asks++; during?.Invoke(); return allowB; }, clock);
            async Task<(TurnResult R, FakeNativeClient F)> GoB(Guid? sid, string h, CancellationToken token = default)
            {
                var f = new FakeNativeClient(claudeLike); f.Next(new(true, h, NativeScriptEnd.Success));
                return (await b.RunAsync(f, rb, sid, Req(), token), f);
            }
            // B1: the first, saved turn is put to C28; a refusal keeps the turn fresh and unsaved.
            var b1 = rreg.OpenSession(rb, policy);
            var (b1r, b1f) = await GoB(b1, Uh());
            Check(asks == 1 && b1r.Status == TurnStatus.Success && b1f.Observed is { Launches: 1, Address: NativeAddress.New, Persisted: false } &&
                  StoredHandle(runnerDb, b1) is null && rreg.Find(b1) is { Turns: 0, State: SessionState.Active, OpenTurn: null },
                "B1: C28 is asked before a session's first, saved turn; refused, the turn is fresh and unsaved and the session untouched");
            // B2: a refusal or a throwing policy never spends a turn.
            allowB = true;
            var b2 = rreg.OpenSession(rb, policy with { MaxTurns = 2 }); string b2h = Uh();
            await GoB(b2, b2h);
            allowB = false; await GoB(b2, b2h); await GoB(b2, b2h);
            during = () => throw new InvalidOperationException("policy down"); await GoB(b2, b2h); during = null;
            allowB = true;
            var (b2r, b2f) = await GoB(b2, b2h);
            Check(b2r.Status == TurnStatus.Success && b2f.Observed.AddressedHandle == b2h && rreg.Find(b2) is { Turns: 2 },
                "B2: C28 refusals and throws spend no turn: the session still resumes within its turn limit");
            // B3: the session is re-checked after C28 answers and before anything launches.
            foreach (var (label, act, after) in new (string, Action<Guid>, SessionState)[] { ("revoked", id => rreg.Revoke(id), SessionState.Revoked),
                ("closed", id => rreg.Close(id), SessionState.Closed), ("signed out", _ => rreg.RevokeAccount("acct-owner"), SessionState.Revoked),
                ("expired", _ => clock.Advance(TimeSpan.FromMinutes(11)), SessionState.Active) })
            {
                var b3 = rreg.OpenSession(rb, policy with { Ttl = TimeSpan.FromMinutes(10) }); string b3h = Uh();
                await GoB(b3, b3h);
                during = () => act(b3);
                var (b3r, b3f) = await GoB(b3, b3h);
                during = null;
                Check(b3r.Status == TurnStatus.Denied && b3f.Observed.Launches == 0 && rreg.Find(b3) is { OpenTurn: null, Turns: 1 } b3v && b3v.State == after &&
                      (after == SessionState.Active || StoredHandle(runnerDb, b3) is null),
                    "B3: a session " + label + " while C28 answers is never launched");
            }
        }
        // Aliasing is atomic: two first turns, on two registry connections to the same file, report the same new ID at the
        // same moment. In every round exactly one records it; the other is Unknown and records nothing.
        {
            var regB = SessionRegistry.Open(runnerDb, clock);
            try
            {
                var runA = new NativeSessionTurns(rreg, [claudeEnabled], _ => true, clock);
                var runB = new NativeSessionTurns(regB, [claudeEnabled], _ => true, clock);
                int rounds = 0, good = 0;
                for (int round = 0; round < 25; round++, rounds++)
                {
                    string shared = Uh();
                    var sa = rreg.OpenSession(rb, policy); var sb2 = rreg.OpenSession(rb, policy);
                    using var gateBoth = new Barrier(2);
                    FakeNativeClient Racer() => new(claudeLike) { Override = (_, _) => Task.Run(() =>
                    {
                        gateBoth.SignalAndWait(TimeSpan.FromSeconds(10));
                        return (NativeTurnOutcome?)new NativeTurnOutcome(new(TurnStatus.Success, "ok", null, null, []), shared);
                    }) };
                    var ta = Task.Run(() => runA.RunAsync(Racer(), rb, sa, Req()));
                    var tb = Task.Run(() => runB.RunAsync(Racer(), rb, sb2, Req()));
                    var results = await Task.WhenAll(ta, tb);
                    var stored = new[] { StoredHandle(runnerDb, sa), StoredHandle(runnerDb, sb2) };
                    int winners = results.Count(r => r.Status == TurnStatus.Success);
                    var loser = results.SingleOrDefault(r => r.Status != TurnStatus.Success);
                    var loserId = results[0].Status == TurnStatus.Success ? sb2 : sa;
                    if (winners == 1 && loser is { Status: TurnStatus.Unknown, DiagnosticCode: "session.handle-aliased" } &&
                        stored.Count(h => h == shared) == 1 && stored.Count(h => h is null) == 1 && rreg.Find(loserId) is { State: SessionState.Unknown, OpenTurn: null })
                        good++;
                    else Console.WriteLine("  round " + round + ": winners " + winners + ", stored " + stored.Count(h => h == shared));
                }
                Check(good == rounds, "runner: two first turns racing to record the same new conversation: exactly one wins, the other is Unknown (" + good + "/" + rounds + " rounds)");
            }
            finally { regB.Dispose(); }
        }
        // The registry's public settlement refuses aliasing too: Conflict, and the turn is settled Unknown.
        {
            var ra1 = rreg.OpenSession(rb, policy); var ra2 = rreg.OpenSession(rb, policy); string rah = "conv-" + Guid.NewGuid().ToString("N");
            var rt1 = Guid.NewGuid(); rreg.BeginTurn(ra1, rb, rt1); rreg.CompleteTurn(ra1, rt1, TurnEnding.Success, rah);
            var rt2 = Guid.NewGuid(); rreg.BeginTurn(ra2, rb, rt2);
            Throws(ErrorCode.Conflict, () => rreg.CompleteTurn(ra2, rt2, TurnEnding.Success, rah.ToUpperInvariant()),
                "registry: settling a turn with a conversation another session records is a Conflict");
            Check(rreg.Find(ra2) is { State: SessionState.Unknown, OpenTurn: null } && StoredHandle(runnerDb, ra2) is null && StoredHandle(runnerDb, ra1) == rah,
                "registry: that turn is settled Unknown, records nothing, and the other session keeps its conversation");
        }
        // Antigravity 6258852860 B1: whatever C28 answers, the re-check and stop checks run before the fresh fallback too.
        foreach (var (label, code, status, during2) in new (string, string?, TurnStatus, Func<Guid, CancellationTokenSource, bool>)[] {
            ("revoked, C28 refusing", "session.revoked", TurnStatus.Denied, (id, _) => { rreg.Revoke(id); return false; }),
            ("cancelled, C28 throwing OperationCanceledException", "session.stopped-before-launch", TurnStatus.Cancelled, (_, cts) => { cts.Cancel(); throw new OperationCanceledException(); }),
            ("past its deadline, C28 refusing", "session.deadline-passed", TurnStatus.TimedOut, (_, _) => { clock.Advance(TimeSpan.FromMinutes(2)); return false; }) })
        {
            var (ag, agh) = await Opened();
            int agt = rreg.Find(ag)!.Turns;
            using var agc = new CancellationTokenSource();
            var agr = new NativeSessionTurns(rreg, [claudeEnabled], _ => during2(ag, agc), clock);
            var agf = new FakeNativeClient(claudeLike, Fault.IgnoresCancelledToken); agf.Next(new(true, agh, NativeScriptEnd.Success));
            var agres = await agr.RunAsync(agf, rb, ag, Req() with { DeadlineUtc = clock.GetUtcNow().AddMinutes(1) }, agc.Token);
            Check(agres.Status == status && agres.DiagnosticCode == code && agf.Observed.Launches == 0 && rreg.Find(ag) is { OpenTurn: null } agv && agv.Turns == agt,
                "runner: a session " + label + " gets no fresh fallback: " + status + ", nothing launches, no turn spent");
        }
        // Antigravity 6258852860 B2: an empty or malformed handle on any outcome never throws, never redacts falsely, and settles the turn.
        foreach (var status in new[] { TurnStatus.Failed, TurnStatus.Cancelled, TurnStatus.Unknown, TurnStatus.TimedOut, TurnStatus.Success })
        {
            var es = rreg.OpenSession(rb, policy);
            TurnResult? er = null; Exception? ex2 = null;
            try
            {
                (er, _) = await Go(es, new(true, Uh(), NativeScriptEnd.Success), fake: new FakeNativeClient(claudeLike) {
                    Override = (_, _) => Task.FromResult<NativeTurnOutcome?>(new(new(status, status == TurnStatus.Success ? "ok" : null, null, "provider.timeout", ["some dissent"]), "")) });
            }
            catch (Exception thrown) { ex2 = thrown; }
            Check(ex2 is null && er is { Status: TurnStatus.Unknown, DiagnosticCode: "session.handle-invalid" } && rreg.Find(es) is { OpenTurn: null, State: SessionState.Unknown },
                "runner: an open ending " + status + " with an empty handle is Unknown, settled, and never throws");
        }
        // B3 for the first, saved turn: a session revoked or closed while C28 answers is never opened.
        foreach (var (label, act) in new (string, Action<Guid>)[] { ("revoked", id => rreg.Revoke(id)), ("closed", id => rreg.Close(id)) })
        {
            var os3 = rreg.OpenSession(rb, policy);
            var ot = new NativeSessionTurns(rreg, [claudeEnabled], _ => { act(os3); return true; }, clock);
            var of3 = new FakeNativeClient(claudeLike); of3.Next(new(true, Uh(), NativeScriptEnd.Success));
            var or3 = await ot.RunAsync(of3, rb, os3, Req());
            Check(or3.Status == TurnStatus.Denied && of3.Observed.Launches == 0 && rreg.Find(os3) is { Turns: 0, OpenTurn: null } && StoredHandle(runnerDb, os3) is null,
                "runner: a session " + label + " while C28 answers its first turn is never opened");
        }
        // Defence in depth: the session's record changed underneath while C28 answered (another writer, or by hand).
        foreach (var (label, sql) in new[] { ("binding", "UPDATE sessions SET fingerprint = lower(hex(randomblob(32))) WHERE session_id = $id"),
            ("recorded conversation", "UPDATE sessions SET native_handle = '" + Uh() + "' WHERE session_id = $id") })
        {
            var (ts2, th2) = await Opened();
            var tamper = new NativeSessionTurns(rreg, [claudeEnabled], _ =>
            {
                using var raw = new SqliteConnection("Data Source=" + runnerDb + ";Pooling=False");
                raw.Open();
                using var w = raw.CreateCommand(); w.CommandText = sql; w.Parameters.AddWithValue("$id", ts2.ToString("D")); w.ExecuteNonQuery();
                return true;
            }, clock);
            var tf = new FakeNativeClient(claudeLike); tf.Next(new(true, th2, NativeScriptEnd.Success));
            var tr2 = await tamper.RunAsync(tf, rb, ts2, Req());
            Check(tr2.Status == TurnStatus.Denied && tf.Observed.Launches == 0, "runner: a session whose " + label + " changed while C28 answered is never launched");
        }
        // Defence in depth: a recorded handle outside the declared shape (written by another build or by hand) never leaves.
        var (ds, _) = await Opened();
        using (var raw = new SqliteConnection("Data Source=" + runnerDb + ";Pooling=False"))
        {
            raw.Open();
            using var w = raw.CreateCommand(); w.CommandText = "UPDATE sessions SET native_handle = '--continue' WHERE session_id = $id";
            w.Parameters.AddWithValue("$id", ds.ToString("D"));
            w.ExecuteNonQuery();
        }
        var df = new FakeNativeClient(claudeLike, Fault.AcceptsMalformed); df.Next(new(true, "--continue", NativeScriptEnd.Success));
        var dr = await runner.RunAsync(df, rb, ds, Req());
        Check(dr is { Status: TurnStatus.Denied, DiagnosticCode: "session.handle-invalid" } && df.Observed.Launches == 0 &&
              rreg.Find(ds) is { State: SessionState.Unknown } && StoredHandle(runnerDb, ds) is null,
            "runner: a stored handle outside the declared shape is never handed to the adapter, and the session never resumes");
    }
    catch (Exception ex) { failures++; Console.WriteLine("FAIL runner section (threw " + ex.GetType().Name + ": " + ex.Message + ")"); }
    rreg.Dispose();

    // ==== Context budget and privacy acceptance ====
    Section("context acceptance", () =>
    {

        var opMsg = M(10, peer, Visibility.Operator, "operator-only note");
        var fromOperator = new Message(Guid.NewGuid(), room, 11, SenderKind.Operator, me, [peer], MessageKind.Proposal, null, null,
            DateTimeOffset.UnixEpoch.AddMinutes(11), "operator to peer", [], "operator", Visibility.Recipients);
        var withOp = transcript.Concat([opMsg, fromOperator]).ToList();
        var cx = TranscriptCompactor.Compact(withOp, room, me, 64 * 1024);
        Check(!cx.Messages.Any(m => m.Visibility == Visibility.Operator) && !cx.Messages.Any(m => m.Content == "operator to peer"),
            "context: operator-only messages, and messages to others from a non-agent sender sharing this agent's ID, never reach the agent");
        // The contract's own privacy rule is the oracle: every compacted context is a valid turn request for that agent.
        var rng = new Random(120);
        Guid[] agents = [me, peer, third, G("0000000000a4")];
        Guid[] rooms = [room, G("000000000199")];
        int requests = 0; bool allValid = true;
        for (int trial = 0; trial < 40 && allValid; trial++)
        {
            var mixed = new List<Message>();
            for (int i = 1; i <= 60; i++)
            {
                var vis = (Visibility)rng.Next(3);
                var to = agents.Where(_ => rng.Next(3) == 0).Take(2).ToArray();
                if (vis == Visibility.Recipients && to.Length == 0) to = [agents[rng.Next(agents.Length)]];
                mixed.Add(new(Guid.NewGuid(), rooms[rng.Next(2)], i, (SenderKind)rng.Next(2), agents[rng.Next(agents.Length)], vis == Visibility.Recipients ? [.. to] : [],
                    MessageKind.Proposal, null, null, DateTimeOffset.UnixEpoch.AddMinutes(i), "m" + i + new string('z', rng.Next(400)), [], "provider", vis));
            }
            foreach (var agent in agents)
            {
                var snap = TranscriptCompactor.Compact(mixed, room, agent, 1024 + rng.Next(64 * 1024 - 1024));
                try { new TurnRequest(room, Guid.NewGuid(), agent, 1, TurnPurpose.InitialAssessment, RoomMode.Roundtable, "p", snap, DateTimeOffset.UtcNow.AddMinutes(1).ToUniversalTime(), []).Validate(); requests++; }
                catch (ContractException) { allValid = false; Console.WriteLine("  invalid context for agent at trial " + trial); }
            }
        }
        Check(allValid && requests == 160, "context: across 160 random transcripts and budgets, each agent's context passes the contract's own turn-request privacy rule");
        var shuffled = transcript.OrderBy(_ => rng.Next()).ToList();
        var a1 = TranscriptCompactor.Compact(transcript, room, me, 2048); var a2 = TranscriptCompactor.Compact(shuffled, room, me, 2048);
        Check(a1.Messages.SequenceEqual(a2.Messages) && a1.Truncated == a2.Truncated && a1.TruncationNotice == a2.TruncationNotice,
            "context: compaction is deterministic and independent of transcript order");
        var dup = new List<Message> { M(1, peer, Visibility.Room, "one"), M(1, peer, Visibility.Room, "same sequence") };
        Throws(ErrorCode.InvalidInput, () => TranscriptCompactor.Compact(dup, room, me, 4096), "context: a transcript with a repeated sequence is refused, never sent");
        var many = Enumerable.Range(1, 300).Select(i => M(i, peer, Visibility.Room, "s")).ToList();
        Check(TranscriptCompactor.Compact(many, room, me, 64 * 1024) is { Truncated: true } x1 && x1.Messages.Length is > 10 and <= 256 && x1.Messages[^1].Sequence == 300 &&
              TranscriptCompactor.Compact(many, room, me, 64 * 1024, 10) is { Messages.Length: 10, Truncated: true } x2 && x2.Messages[^1].Sequence == 300 && x2.Messages[0].Sequence == 291,
            "context: the message cap keeps the newest and says earlier ones were omitted");
        Throws(ErrorCode.InvalidInput, () => TranscriptCompactor.Compact(many, room, me, 64 * 1024, 0), "context: a message cap below 1 is refused");
        Throws(ErrorCode.InvalidInput, () => TranscriptCompactor.Compact(many, room, me, 64 * 1024, 257), "context: a message cap above the contract's 256 is refused");
        Throws(ErrorCode.InvalidInput, () => TranscriptCompactor.Compact(many, room, me, 1023), "context: a budget below 1 KiB is refused");
        Throws(ErrorCode.InvalidInput, () => TranscriptCompactor.Compact(many, room, Guid.Empty, 4096), "context: an empty agent ID is refused");
    });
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
