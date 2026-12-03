using System.Globalization;
using System.Text.Json;

namespace Poe.Collaboration.Channels;

public enum ChatChannel { Telegram, WhatsApp }
public sealed record Destination(ChatChannel Channel,string Account,string Creator);
// Write-ahead attribution for the local host. Confirm acceptance against the canonical post receipt.
public sealed record IngressAudit(ChatChannel Channel,Guid ActorId,Guid RoomId,Guid PostKey);
public enum ChannelResult { Ignored, Denied, Duplicate, Selected, Posted, Delivered, Stale, Unavailable }
public enum RoomPermission { Select, Status, Reply, ShowMessage }

internal sealed record Delivery(string Sender,string Id,long UnixTime,string Text);

internal static class Transport
{
    // These bytes come from a C11-authenticated transport for the enrolled account, never a public inbound endpoint.
    internal static Delivery? Parse(ChatChannel channel,ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is 0 or >32768) return null;
        using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions {MaxDepth=16,AllowDuplicateProperties=false});
        var root=doc.RootElement;
        if (root.ValueKind!=JsonValueKind.Object) return null;
        if (channel==ChatChannel.Telegram)
        {
            if (!root.TryGetProperty("update_id",out var update) || !update.TryGetInt64(out var updateId) || updateId<0 ||
                !root.TryGetProperty("message",out var m) || !m.TryGetProperty("message_id",out var messageId) ||
                !messageId.TryGetInt64(out var messageNumber) || messageNumber<=0 ||
                !m.TryGetProperty("from",out var from) || !m.TryGetProperty("chat",out var chat) ||
                !m.TryGetProperty("date",out var date) || !date.TryGetInt64(out var when) ||
                !from.TryGetProperty("id",out var sender) || !sender.TryGetInt64(out var senderId) || senderId<=0 ||
                !from.TryGetProperty("is_bot",out var bot) || bot.ValueKind!=JsonValueKind.False ||
                !chat.TryGetProperty("id",out var chatId) || !chatId.TryGetInt64(out var recipient) || recipient!=senderId ||
                String(chat,"type")!="private" || m.TryGetProperty("forward_origin",out _) ||
                m.TryGetProperty("forward_date",out _) || m.TryGetProperty("sender_chat",out _) || m.TryGetProperty("via_bot",out _) ||
                String(m,"text") is not {} text) return null;
            return new(senderId.ToString(CultureInfo.InvariantCulture),messageNumber.ToString(CultureInfo.InvariantCulture),when,text);
        }
        if (channel!=ChatChannel.WhatsApp || String(root,"type")!="text" || root.TryGetProperty("group_id",out _) ||
            String(root,"from") is not {} waSender || String(root,"id") is not {} id || !id.StartsWith("wamid.",StringComparison.Ordinal) ||
            id.Length is <=6 or >192 || !id.All(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '_' or '-' or '+' or '/' or '=') ||
            String(root,"timestamp") is not {} stamp || !long.TryParse(stamp,NumberStyles.None,CultureInfo.InvariantCulture,out var ts) ||
            !root.TryGetProperty("text",out var body) || String(body,"body") is not {} content) return null;
        if (root.TryGetProperty("context",out var context) &&
            (context.TryGetProperty("forwarded",out _) || context.TryGetProperty("frequently_forwarded",out _))) return null;
        return new(waSender,id,ts,content);
    }

    static string? String(JsonElement obj,string key) =>
        obj.ValueKind==JsonValueKind.Object && obj.TryGetProperty(key,out var value) && value.ValueKind==JsonValueKind.String
            ? value.GetString() : null;
}
