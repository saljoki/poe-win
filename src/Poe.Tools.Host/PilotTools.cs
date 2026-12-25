using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Tools.Mcp;

namespace Poe.Tools.Host;

/// <summary>
/// The host's read-only source for the pilot: one message of a room, by id. It is called only with the turn's own bound
/// room; the reader still checks the id, room and visibility of whatever it returns. The reader does not know the turn's
/// purpose, so a source must itself leave out what the turn may not see yet.
/// </summary>
public interface IRoomReadSource
{
    Task<Message?> MessageAsync(Guid roomId, Guid messageId, CancellationToken cancellation);
}

/// <summary>
/// C16 harmless pilot tool set: room messages only. The allowlist is explicit and fixed here, so neither a grant nor
/// configuration can add room evidence, the synthetic file tools, a write, a shell or a connector to the pilot.
/// Output is bounded by the gateway (4 KiB, truncation notice included) and returned as untrusted text data.
/// </summary>
public static class PilotTools
{
    public static readonly ImmutableHashSet<string> Allowlist = ImmutableHashSet.Create(StringComparer.Ordinal, "room_message");

    /// <summary>
    /// The grant for a pilot turn: the binding's own, NonSensitive only, ReadOnlyTools, and only the requested tools that are
    /// on the allowlist. Null when none is left, so a turn with no pilot tool gets no tools at all.
    /// </summary>
    public static ReadGrant? Grant(TurnBinding binding, Classification classification, IEnumerable<Capability> capabilities, IEnumerable<string> requested)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var tools = requested.Where(Allowlist.Contains).ToImmutableHashSet(StringComparer.Ordinal);
        if (tools.IsEmpty || classification != Classification.NonSensitive) return null;
        // Only ReadOnlyTools is forwarded into the grant, whatever else the turn holds.
        return capabilities.Contains(Capability.ReadOnlyTools) ? new ReadGrant(binding, classification, [Capability.ReadOnlyTools], tools) : null;
    }

    /// <summary>
    /// The reader for the pilot: only allowlisted tools, only the turn's bound room, only messages visible to the bound
    /// agent. A private, operator-only, foreign-room or absent message all read as unavailable. Any other tool is a failed
    /// read that never reaches the source.
    /// </summary>
    public static Func<TurnBinding, ToolRequest, CancellationToken, Task<string?>> Reader(IRoomReadSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return async (binding, request, cancellation) =>
        {
            if (!Allowlist.Contains(request.ToolId) || request.RoomId != binding.RoomId)
                throw new InvalidOperationException("Not a pilot read.");
            if (request.Arguments.Count != 1 || !Guid.TryParseExact(request.Arguments.Single().Value, "D", out var id)) return null;
            var message = await source.MessageAsync(binding.RoomId, id, cancellation);
            if (message is null || message.MessageId != id) return null;
            message.Validate();
            return RoomReads.Visible(message, binding) ? message.Content : null;
        };
    }
}
