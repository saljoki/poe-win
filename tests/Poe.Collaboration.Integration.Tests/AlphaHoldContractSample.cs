using System.Text.Json;
using System.Text.Json.Nodes;

// #177: the dashboard's contract with the #199 hold routes. AlphaHostHoldChecks records the real route's JSON for named
// cases. Each must have the shape (property names, value kinds and HTTP status) of the committed sample that
// tests/Poe.Collaboration.Web.Tests/alpha.test.mjs parses with the dashboard's validators, so a change on either side
// fails one of the two suites. POE_ALPHA_HOLD_SAMPLE=<file> writes this run's JSON there instead of comparing, to refresh
// the sample after a reviewed contract change.
internal static class AlphaHoldContractSample
{
    internal static readonly string[] Names =
        ["usageHeld", "earlyReset", "usageRelease", "usageReleased", "staleRelease", "signInNotReady", "signInRelease", "unknownHeld",
         "unknownRelease", "seatRelease", "everyProvider"];
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    static readonly Dictionary<string, JsonObject> Recorded = new(StringComparer.Ordinal);
    static readonly HashSet<string> Exact = new(StringComparer.Ordinal)
        { "status", "code", "provider", "availability", "usageHold", "reason", "releasable", "blockedReason", "signInConfirmed" };

    internal static void Record(string name, int status, JsonElement data, object? request = null)
    {
        if (!Names.Contains(name) || Recorded.ContainsKey(name)) throw new InvalidOperationException("FAIL contract sample recorded twice: " + name);
        var entry = new JsonObject { ["status"] = status };
        if (request is not null) entry["request"] = JsonSerializer.SerializeToNode(request, Json);
        entry["data"] = JsonNode.Parse(data.GetRawText());
        Recorded[name] = entry;
    }

    internal static void Check()
    {
        var missing = Names.Where(n => !Recorded.ContainsKey(n)).ToArray();
        if (missing.Length != 0) throw new InvalidOperationException("FAIL contract sample cases not recorded: " + string.Join(", ", missing));
        var actual = new JsonObject();
        foreach (var name in Names) actual[name] = Recorded[name].DeepClone();
        Recorded.Clear();
        if (Environment.GetEnvironmentVariable("POE_ALPHA_HOLD_SAMPLE") is { Length: > 0 } target)
        {
            File.WriteAllText(target, actual.ToJsonString(Json) + "\n");
            Console.WriteLine("PASS hold recovery: wrote the dashboard contract sample to " + target);
            return;
        }
        string file = Path.Combine(AppContext.BaseDirectory, "fixtures", "account-holds.json");
        using var committed = JsonDocument.Parse(File.ReadAllText(file));
        using var observed = JsonDocument.Parse(actual.ToJsonString());
        var problem = Mismatch(committed.RootElement, observed.RootElement, "$");
        if (problem is not null) throw new InvalidOperationException("FAIL hold recovery: the route no longer matches the dashboard contract sample at " + problem);
        Console.WriteLine("PASS hold recovery: list, release and error JSON match the dashboard contract sample (" + Names.Length + " cases)");
    }

    // Same property names everywhere, the same kind for every value that is not null in both, the same status and codes,
    // and lists of the same length compared item by item.
    static string? Mismatch(JsonElement expected, JsonElement actual, string path)
    {
        if (expected.ValueKind == JsonValueKind.Null || actual.ValueKind == JsonValueKind.Null) return null;
        if (Kind(expected) != Kind(actual)) return $"{path}: {Kind(expected)} expected, {Kind(actual)} found";
        switch (expected.ValueKind)
        {
            case JsonValueKind.Object:
                var names = expected.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
                var found = actual.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
                if (!names.SequenceEqual(found)) return $"{path}: properties [{string.Join(",", names)}] expected, [{string.Join(",", found)}] found";
                foreach (var name in names)
                {
                    var (e, a) = (expected.GetProperty(name), actual.GetProperty(name));
                    // The values the dashboard maps to fixed text or decisions must match too, not only their kind.
                    if (Exact.Contains(name) && e.GetRawText() != a.GetRawText()) return $"{path}.{name}: {e.GetRawText()} expected, {a.GetRawText()} found";
                    if (Mismatch(e, a, path + "." + name) is { } inner) return inner;
                }
                return null;
            case JsonValueKind.Array:
                // The recorded flows are deterministic, so every list has the same length and order as in the sample.
                if (expected.GetArrayLength() != actual.GetArrayLength())
                    return $"{path}: {expected.GetArrayLength()} items expected, {actual.GetArrayLength()} found";
                for (int i = 0; i < expected.GetArrayLength(); i++)
                    if (Mismatch(expected[i], actual[i], $"{path}[{i}]") is { } item) return item;
                return null;
            default:
                return null;
        }
    }

    static string Kind(JsonElement e) => e.ValueKind is JsonValueKind.True or JsonValueKind.False ? "boolean" : e.ValueKind.ToString();
}
