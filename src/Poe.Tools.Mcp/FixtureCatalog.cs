using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Tools.Mcp;

// Trusted, finite synthetic inputs only. Path and query are literal map keys/text.
public sealed class FixtureCatalog
{
    readonly ImmutableDictionary<(Guid Project,string Path),string> files;
    readonly ImmutableDictionary<(Guid Room,Guid Id),Message> messages;
    readonly ImmutableDictionary<(Guid Room,Guid Id),string> evidence;

    public FixtureCatalog(IEnumerable<(Guid Project,string Path,string Text)> files,IEnumerable<Message> messages,
        IEnumerable<(Guid Room,Guid Id,string Text)> evidence)
    {
        this.files=files.ToImmutableDictionary(x=>(x.Project,x.Path),x=>x.Text);
        this.messages=messages.ToImmutableDictionary(x=>(x.RoomId,x.MessageId));
        foreach (var m in this.messages.Values) m.Validate();
        this.evidence=evidence.ToImmutableDictionary(x=>(x.Room,x.Id),x=>x.Text);
    }

    public Task<string?> ReadAsync(TurnBinding binding,ToolRequest request,CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var value=request.Arguments.Single().Value;
        string? answer=null;
        switch(request.ToolId)
        {
            case "fixture_read": answer=files.GetValueOrDefault((binding.ProjectId,value)); break;
            case "fixture_search": answer=string.Join('\n',files.Where(p=>p.Key.Project==binding.ProjectId &&
                p.Value.Contains(value,StringComparison.OrdinalIgnoreCase)).Select(p=>p.Key.Path).Order(StringComparer.Ordinal).Take(20)); break;
            case "room_message" when Guid.TryParseExact(value,"D",out var id):
                if (messages.TryGetValue((binding.RoomId,id),out var m) && RoomReads.Visible(m,binding)) answer=m.Content;
                break;
            case "room_evidence" when Guid.TryParseExact(value,"D",out var id):
                answer=evidence.GetValueOrDefault((binding.RoomId,id)); break;
        }
        return Task.FromResult(answer);
    }
}

// The room-message visibility rule shared by the synthetic catalog and the C16 pilot reader: a message of the bound room
// that is either a room broadcast, or directed to (or sent by) the bound agent. Anything else reads as absent.
public static class RoomReads
{
    public static bool Visible(Message m,TurnBinding binding) =>
        m.RoomId==binding.RoomId && (m.Visibility==Visibility.Room || (m.Visibility==Visibility.Recipients &&
        (m.RecipientIds.Contains(binding.AgentId) || (m.SenderKind==SenderKind.Agent && m.SenderId==binding.AgentId))));
}
