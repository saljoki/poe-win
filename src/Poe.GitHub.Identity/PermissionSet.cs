using System.Collections.Immutable;
using System.Text.Json;

namespace Poe.GitHub.Identity;

// The GitHub App permissions this broker can ever hold, each with the highest level it accepts. Contents is read only on
// purpose: GitHub asks for Contents write to merge a pull request, move a ref or change a file, so a token from here can
// do none of those whatever a caller asks. Administration, Workflows, Actions, Deployments, Secrets and the rest have no
// entry and cannot be enrolled.
public sealed class PermissionSet : IEquatable<PermissionSet>
{
    const string Metadata = "metadata", Read = "read", Write = "write";
    static readonly ImmutableSortedDictionary<string, string> Highest = new Dictionary<string, string>
    {
        [Metadata] = Read, ["contents"] = Read, ["statuses"] = Read, ["checks"] = Read, ["issues"] = Write, ["pull_requests"] = Write
    }.ToImmutableSortedDictionary(StringComparer.Ordinal);

    readonly ImmutableSortedDictionary<string, string> levels;
    PermissionSet(ImmutableSortedDictionary<string, string> levels) => this.levels = levels;

    // Entries are "name:level". Metadata read is always added: GitHub gives it to every app with a repository permission.
    public static PermissionSet Of(params IEnumerable<string> entries) =>
        TryParse(string.Join(',', entries), out var set) ? set! : throw new ArgumentException("Unsupported GitHub permission.");

    internal static bool TryParse(string? text, out PermissionSet? set)
    {
        set = null;
        if (text is null || text.Length > 512) return false;
        var levels = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        levels[Metadata] = Read;
        foreach (string entry in text.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = entry.Split(':');
            if (parts.Length != 2 || !Allowed(parts[0], parts[1], Highest)) return false;
            if (levels.TryGetValue(parts[0], out var already) && already != parts[1]) return false;
            levels[parts[0]] = parts[1];
        }
        set = new(levels.ToImmutable());
        return true;
    }

    static bool Allowed(string name, string level, ImmutableSortedDictionary<string, string> limit) =>
        limit.TryGetValue(name, out var highest) && (level == highest || level == Read && highest == Write);

    internal bool Covers(PermissionSet needed) => needed.levels.All(p => Allowed(p.Key, p.Value, levels));

    // What GitHub says an app or token holds. An unknown name or level (such as admin) is wider than anything allowed.
    internal static bool Within(JsonElement granted, PermissionSet limit) => granted.ValueKind == JsonValueKind.Object &&
        granted.EnumerateObject().All(p => p.Value.ValueKind == JsonValueKind.String && Allowed(p.Name, p.Value.GetString()!, limit.levels));

    // A token must hold exactly what was asked for. Only the implied metadata read may go unmentioned.
    internal bool Matches(JsonElement granted) => Within(granted, this) &&
        levels.All(p => granted.TryGetProperty(p.Key, out var level) ? level.GetString() == p.Value : p.Key == Metadata);

    internal IReadOnlyDictionary<string, string> Wire => levels;
    public bool Equals(PermissionSet? other) => other is not null && ToString() == other.ToString();
    public override bool Equals(object? obj) => Equals(obj as PermissionSet);
    public override int GetHashCode() => ToString().GetHashCode(StringComparison.Ordinal);
    public override string ToString() => string.Join(',', levels.Select(p => p.Key + ":" + p.Value));
}
