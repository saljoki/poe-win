using System.Text.Json;
using PoeWin;

static class RunLogChecks
{
    public static void Run()
    {
        string home = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string state = Directory.CreateDirectory(Path.Combine(home, "state")).FullName;
            string view = Directory.CreateDirectory(Path.Combine(home, "operator-view")).FullName;
            var store = new RunStore(state);
            var run = store.Begin();
            for (int i = 0; i < 20; i++) run = store.Checkpoint(run, RunPhase.Testing);
            store.Recover();
            using var snapshot = JsonDocument.Parse(File.ReadAllText(Path.Combine(view, "overview.json")));
            var events = snapshot.RootElement.GetProperty("runs")[0].GetProperty("events");
            var labels = events.EnumerateArray().Select(e => e.GetProperty("message").GetString()).ToArray();
            if (labels.Length != RunDiagnostics.MaxEvents ||
                !labels.TakeLast(3).SequenceEqual(["Started repository tests", "Coordinator recovered an interrupted run", "Run failed"]))
                throw new Exception("Missing bounded coordinator history after interrupted test");
            Console.WriteLine("PASS bounded run drawer survives interrupted tests");

            // A pre-feature row and a row containing unrecognized free text.
            string time = DateTimeOffset.UtcNow.ToString("O");
            var fake = JsonSerializer.Serialize(new { id = "second", events = new object[] {
                new { at = time, code = 999, message = "sensitive" }, new { at = time, code = 4, message = "sensitive" } } });
            File.AppendAllText(Path.Combine(state, "ledger.jsonl"), "{\"id\":\"legacy\"}\n" + fake + "\n");
            store.ExportOverview();
            string body = File.ReadAllText(Path.Combine(view, "overview.json"));
            using var updated = JsonDocument.Parse(body);
            var rows = updated.RootElement.GetProperty("runs");
            if (body.Contains("sensitive") || rows[0].GetProperty("events").GetArrayLength() != 1 ||
                rows[1].GetProperty("events").GetArrayLength() != 0)
                throw new Exception("Run drawer exported unknown content or lost compatibility");
            Console.WriteLine("PASS run drawer exports only allowlisted events and accepts legacy rows");
        }
        finally { Directory.Delete(home, true); }
    }
}
