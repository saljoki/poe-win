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

    public static ContextSnapshot Compact(IEnumerable<Message> transcript, Guid roomId, Guid agentId, int budgetBytes, int maxMessages = 256)
    {
        if (agentId == Guid.Empty || roomId == Guid.Empty || budgetBytes < 1024 || maxMessages is < 1 or > 256) throw new ContractException(ErrorCode.InvalidInput);
        var visible = transcript.Where(m => m.RoomId == roomId && Visible(m, agentId)).OrderBy(m => m.Sequence).ToList();
        var kept = new LinkedList<Message>();
        int bytes = Encoding.UTF8.GetByteCount(Notice);
        for (int i = visible.Count - 1; i >= 0 && kept.Count < maxMessages; i--)
        {
            int size = JsonSerializer.SerializeToUtf8Bytes(visible[i]).Length;
            if (bytes + size > budgetBytes) break;
            bytes += size;
            kept.AddFirst(visible[i]);
        }
        bool truncated = kept.Count < visible.Count;
        var snapshot = new ContextSnapshot([.. kept], truncated, truncated ? Notice : null);
        snapshot.Validate();
        return snapshot;
    }
}
