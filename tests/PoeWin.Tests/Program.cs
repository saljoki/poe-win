using System.Text.Json;
using PoeWin;

var dir = Directory.CreateTempSubdirectory().FullName;
try
{
    var store = new RunStore(dir);
    using (store.Lock())
    {
        try { using var second = store.Lock(); throw new Exception("Concurrent supervisor acquired the lock"); }
        catch (IOException) { }
    }
    string ledger = Path.Combine(dir, "ledger.jsonl");
    File.WriteAllText(ledger, "{torn");
    var run = store.Begin();
    store.Finish(run, "ok", "<fixture passed>");
    var lines = File.ReadAllLines(ledger);
    Check(lines.Length == 2 && lines[0] == "{torn", "torn row isolated");
    using var record = JsonDocument.Parse(lines[1]);
    Check(record.RootElement.GetProperty("id").GetString() == run.Id &&
        record.RootElement.GetProperty("tests").GetString() == "pass", "compatible ledger row");
    Check(File.ReadAllText(store.Dashboard).Contains("&lt;fixture passed&gt;"), "dashboard escapes ledger text");

    var interrupted = store.Begin();
    store.Recover();
    Check(File.ReadAllLines(ledger).Last().Contains("Supervisor interrupted"), "interrupted run recorded");
    using (var tail = File.OpenWrite(ledger)) tail.SetLength(tail.Length - 1);
    var replay = interrupted with { Ended = DateTimeOffset.UtcNow, Status = "fail", Summary = "interrupted" };
    File.WriteAllText(Path.Combine(dir, "current.json"), JsonSerializer.Serialize(replay,
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));
    store.Recover();
    Check(File.ReadAllLines(ledger).Length == 3 && store.Current() == null, "journal replay deduplicates by run ID");

    Check(File.ReadAllBytes(ledger)[^1] == (byte)'\n', "replay durably terminates complete JSON");

    var finalized = store.Begin() with { Ended = DateTimeOffset.UtcNow, Status = "ok", Summary = "finished before crash" };
    File.WriteAllText(Path.Combine(dir, "current.json"), JsonSerializer.Serialize(finalized,
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));
    store.Recover();
    Check(File.ReadAllLines(ledger).Last().Contains("finished before crash"), "preserve durable outcome before append");
    Console.WriteLine("PASS exclusive supervisor lock");
}
finally { Directory.Delete(dir, true); }

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}
