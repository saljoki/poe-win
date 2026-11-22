using System.Net;
using System.Text;
using System.Text.Json;

namespace PoeWin;

public sealed record Run(string Id, DateTimeOffset Started, DateTimeOffset? Ended, string Status, string Summary);

public sealed class RunStore(string state)
{
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    string Journal => Path.Combine(state, "current.json");
    string Ledger => Path.Combine(state, "ledger.jsonl");
    public string Dashboard => Path.Combine(state, "dashboard.html");
    public string CancelPath(string id) => Path.Combine(state, "cancel-" + id);
    public FileStream Lock() => new(Path.Combine(state, "supervisor.lock"), FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None);

    public Run? Current()
    {
        try
        {
            using var stream = new FileStream(Journal, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<Run>(stream, Json) ?? throw new InvalidDataException("Empty run journal");
        }
        catch (FileNotFoundException) { return null; }
    }

    internal static void Atomic(string path, string value)
    {
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(Encoding.UTF8.GetBytes(value));
                output.Flush(true);
            }
            File.Move(tmp, path, true);
        }
        finally { File.Delete(tmp); }
    }

    public Run Begin()
    {
        if (Current() != null) throw new InvalidOperationException("Recover the current run first");
        var now = DateTimeOffset.UtcNow;
        string id;
        do { id = $"build-fixture-{now.ToLocalTime():yyyyMMdd-HHmm}-{Guid.NewGuid().ToString("N")[..4]}"; }
        while (Rows().Any(row => Id(row) == id));
        var run = new Run(id, now, null, "running", "Fixture started");
        Atomic(Journal, JsonSerializer.Serialize(run, Json));
        return run;
    }

    static string? Id(JsonElement row) =>
        row.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;

    IEnumerable<JsonElement> Rows()
    {
        if (!File.Exists(Ledger)) yield break;
        using var input = new FileStream(Ledger, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(input);
        while (reader.ReadLine() is string line)
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }
            using (doc)
                if (doc.RootElement.ValueKind == JsonValueKind.Object) yield return doc.RootElement.Clone();
        }
    }

    public void Recover()
    {
        var run = Current();
        if (run != null)
            Finish(run, "fail", "Supervisor interrupted before completion");
    }

    public void Finish(Run run, string status, string summary)
    {
        if (run.Ended == null)
        {
            run = run with { Ended = DateTimeOffset.UtcNow, Status = status, Summary = summary };
            Atomic(Journal, JsonSerializer.Serialize(run, Json));
        }
        bool recorded = Rows().Any(r => Id(r) == run.Id);
        using (var output = new FileStream(Ledger, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
        {
            if (output.Length > 0)
            {
                output.Seek(-1, SeekOrigin.End);
                if (output.ReadByte() != '\n') output.WriteByte((byte)'\n');
            }
            if (!recorded)
            {
                var record = new {
                    run.Id, job = "build", repo = "fixture", spec = "fixture", key = "fixture:fixture",
                    agent = "fixture", mode = "new", run.Started, run.Ended,
                    duration_s = Math.Max(0, (long)(run.Ended.Value - run.Started).TotalSeconds),
                    run.Status, branch = (string?)null, pr = (object?)null,
                    tests = run.Status switch { "ok" => "pass", "paused" => "none", _ => "fail" }, diff = (object?)null, verdict = (string?)null,
                    run.Summary, log_dir = run.Id
                };
                output.Write(JsonSerializer.SerializeToUtf8Bytes(record, Json));
                output.WriteByte((byte)'\n');
            }
            output.Flush(true);
        }
        Render();
        File.Delete(CancelPath(run.Id));
        File.Delete(Journal);
    }

    public void Render()
    {
        static string Cell(JsonElement r, string key) => r.TryGetProperty(key, out var val)
            ? WebUtility.HtmlEncode(val.ToString()) : "";
        var rows = Rows().TakeLast(50).Reverse().Select(r =>
            $"<tr><td>{Cell(r,"id")}</td><td>{Cell(r,"status")}</td><td>{Cell(r,"summary")}</td></tr>");
        Atomic(Dashboard, "<!doctype html><html lang=en><meta charset=utf-8><title>Poe runs</title>" +
            "<h1>Recent Poe runs</h1><table><thead><tr><th>Run</th><th>Status</th><th>Result</th></tr></thead>" +
            "<tbody>" + string.Join("\n", rows) + "</tbody></table></html>");
    }
}
