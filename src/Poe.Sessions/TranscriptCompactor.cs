using System.Text;
using System.Text.Json;
using Poe.Contracts;

namespace Poe.Sessions;

// Builds the context for one agent from the room transcript: only messages that agent may see, newest kept, within a
// byte budget. Deterministic, so the same transcript and budget give the same context. A session resume never widens
// this: the native conversation may remember earlier turns, but new room content still arrives only through here.
public static class TranscriptCompactor
{
    public const string Notice = "Earlier room messages were omitted to fit the context budget.";

    public static bool Visible(Message m, Guid agentId) =>
        m.Visibility == Visibility.Room ||
        (m.Visibility == Visibility.Recipients && (m.RecipientIds.Contains(agentId) || (m.SenderKind == SenderKind.Agent && m.SenderId == agentId)));

    /// <summary>
    /// The budget is counted in the bytes the contract itself counts: the snapshot as it goes on the wire. It may not exceed
    /// the pilot context limit, so the result always validates and is never larger than the budget.
    /// </summary>
    public static ContextSnapshot Compact(IEnumerable<Message> transcript, Guid roomId, Guid agentId, int budgetBytes, int maxMessages = 256)
    {
        if (transcript is null || agentId == Guid.Empty || roomId == Guid.Empty || budgetBytes < 1024 || budgetBytes > RoomLimits.Pilot.ContextBytes ||
            maxMessages is < 1 or > 256) throw new ContractException(ErrorCode.InvalidInput);
        var visible = new List<Message>();
        foreach (var m in transcript)
        {
            if (m is null) throw new ContractException(ErrorCode.InvalidInput);
            if (m.RoomId == roomId && Visible(m, agentId)) visible.Add(m);
        }
        visible = [.. visible.OrderBy(m => m.Sequence)];

        // A snapshot on the wire is its empty frame plus each message's own wire bytes, with a comma between messages.
        // Newest first, a contiguous run is kept while it fits.
        var kept = new List<(Message Message, int Bytes)>();
        long bytes = WireBytes(new ContextSnapshot([], false, null));
        for (int i = visible.Count - 1; i >= 0 && kept.Count < maxMessages; i--)
        {
            int size = WireBytes(visible[i]) + (kept.Count > 0 ? 1 : 0);
            if (bytes + size > budgetBytes) break;
            bytes += size;
            kept.Add((visible[i], size));
        }
        bool truncated = kept.Count < visible.Count;
        if (truncated)
        {
            // The notice makes the frame larger, so drop the oldest kept messages until it fits as well.
            bytes += WireBytes(new ContextSnapshot([], true, Notice)) - WireBytes(new ContextSnapshot([], false, null));
            while (kept.Count > 0 && bytes > budgetBytes) { bytes -= kept[^1].Bytes; kept.RemoveAt(kept.Count - 1); }
        }
        var snapshot = new ContextSnapshot([.. Enumerable.Reverse(kept).Select(k => k.Message)], truncated, truncated ? Notice : null);
        snapshot.Validate();
        return snapshot;
    }

    // The value's bytes exactly as the contract serializes it: Wire.Encode frames it in an envelope, and the "data" member
    // is the value itself.
    static int WireBytes<T>(T value) where T : IContract
    {
        using var envelope = JsonDocument.Parse(Wire.Encode(value));
        return Encoding.UTF8.GetByteCount(envelope.RootElement.GetProperty("data").GetRawText());
    }
}
