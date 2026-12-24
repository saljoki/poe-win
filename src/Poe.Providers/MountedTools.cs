using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace Poe.Providers;

// Decision 23 for a turn that was started with the room tools (tools.md, "C27 mounting interface"). It names the calls the
// transcript reader may accept: the one server and the tools this turn was granted. A reader that is given none accepts
// no tool call at all, as before.
public sealed class MountedTools
{
    public const string Server = "poe";
    const string ClaudePrefix = "mcp__" + Server + "__";
    // Never two underscores together: the client separates the server from the tool with them.
    static readonly Regex Name = new(@"\A(?=.{1,64}\z)[a-z]+(?:_[a-z]+)*\z", RegexOptions.CultureInvariant);

    readonly ImmutableHashSet<string> tools;

    public MountedTools(IEnumerable<string> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        this.tools = tools.ToImmutableHashSet(StringComparer.Ordinal);
        if (this.tools.IsEmpty || this.tools.Any(tool => tool is null || !Name.IsMatch(tool)))
            throw new ArgumentException("Name the room tools this turn was granted.", nameof(tools));
    }

    internal bool Claude(string? name) =>
        name is not null && name.StartsWith(ClaudePrefix, StringComparison.Ordinal) && tools.Contains(name[ClaudePrefix.Length..]);
    internal bool Codex(string? server, string? tool) => server == Server && tool is not null && tools.Contains(tool);
}
