using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Poe.Contracts;

namespace Poe.Collaboration.Channels;

// C11 owns authenticated transport, local consent, account credentials and the independent delivery worker.
public sealed class RoomChannel : IDisposable
{
    internal const int MaxAgeSeconds=300,MaxSkewSeconds=30;
    public const int MaxTextBytes=4096;
    readonly Destination destination;
    readonly Caller actor;
    readonly IRoomService rooms;
    readonly string directory;
    readonly Func<bool> enabled;
    readonly Func<Destination,Caller,Guid,RoomPermission,long?,bool> permitted;
    readonly Func<Destination,string,CancellationToken,Task> send;
    readonly Func<Destination,Caller,Message,bool>? approveExport;
    readonly FrozenDictionary<string,Guid> aliases;
    readonly bool acknowledgeCommands;
    readonly Func<IngressAudit,CancellationToken,Task>? recordIngress;
    readonly Func<IngressAudit,long,CancellationToken,Task>? confirmIngress;
    readonly TimeProvider clock;
    readonly SemaphoreSlim gate=new(1);
    Task? inFlight;
    ReceiptBook? receipts;
    Guid? selected;
    long lastSelectionTime=-1;
    bool ambiguousSelectionOrder;
    bool disposed;

    public RoomChannel(Destination destination,Caller actor,IRoomService rooms,string receiptDirectory,
        Func<Destination,Caller,Guid,RoomPermission,long?,bool> permitted,
        Func<Destination,string,CancellationToken,Task> send,Func<bool>? enabled=null,TimeProvider? clock=null,
        Func<Destination,Caller,Message,bool>? approveExport=null,
        IReadOnlyDictionary<string,Guid>? roomAliases=null,bool acknowledgeCommands=false,
        Func<IngressAudit,CancellationToken,Task>? recordIngress=null,
        Func<IngressAudit,long,CancellationToken,Task>? confirmIngress=null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(actor);
        if(!Enum.IsDefined(destination.Channel) || destination.Account is not {Length:>0 and <=128} ||
           !destination.Account.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-' or '.') ||
           destination.Creator is not {Length:>0 and <=19} || destination.Creator[0]=='0' || !destination.Creator.All(char.IsAsciiDigit) ||
           actor.ActorId==Guid.Empty || actor.ActorId==Message.SystemSenderId) throw new ArgumentException("Invalid channel enrollment");
        this.destination=destination;this.actor=actor;this.rooms=rooms??throw new ArgumentNullException(nameof(rooms));
        directory=receiptDirectory;this.permitted=permitted??throw new ArgumentNullException(nameof(permitted));
        this.send=send??throw new ArgumentNullException(nameof(send));
        aliases=(roomAliases??new Dictionary<string,Guid>()).ToFrozenDictionary(StringComparer.Ordinal);
        if(aliases.Any(entry=>!ValidAlias(entry.Key) || entry.Value==Guid.Empty))
            throw new ArgumentException("Invalid local room alias",nameof(roomAliases));
        this.acknowledgeCommands=acknowledgeCommands;this.recordIngress=recordIngress;this.confirmIngress=confirmIngress;
        this.approveExport=approveExport;this.enabled=enabled??(()=>false);this.clock=clock??TimeProvider.System;
    }

    // The host asserts authentication independently for each event. WhatsApp requires verified creator evidence.
    // Neither this status nor the actor is ever parsed from an incoming JSON body.
    public async Task<ChannelResult> ReceiveAsync(ReadOnlyMemory<byte> eventBytes,bool transportVerified,
        CancellationToken cancellation=default)
    {
        if(!transportVerified) return ChannelResult.Denied;
        if(!await gate.WaitAsync(0,cancellation))return ChannelResult.Unavailable;
        if(disposed){gate.Release();throw new ObjectDisposedException(nameof(RoomChannel));}
        try
        {
            if(inFlight is {IsCompleted:false})return ChannelResult.Unavailable;
            if(!enabled()){selected=null;return ChannelResult.Denied;}
            Delivery? message;
            try {message=Transport.Parse(destination.Channel,eventBytes);}
            catch(Exception e) when(e is JsonException or InvalidOperationException or FormatException){return ChannelResult.Ignored;}
            if(message==null)return ChannelResult.Ignored;
            if(message.Sender!=destination.Creator)return ChannelResult.Denied;
            if(!message.Text.StartsWith("/room ",StringComparison.Ordinal))return ChannelResult.Ignored;
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var ct=deadline.Token;
            ChannelResult result;
            try {result=await Execute(message,ct);}
            catch(ContractException e){result=e.Code==ErrorCode.StaleVersion ? ChannelResult.Stale : ChannelResult.Denied;}
            string? ack=result switch {
                ChannelResult.Selected=>"Room selected.",
                ChannelResult.Posted=>"Reply posted.",
                ChannelResult.Denied=>"Command refused. Check the selection and local permissions.",
                ChannelResult.Stale=>"Command expired or the room changed. Send a fresh command.",
                ChannelResult.Duplicate=>"Already received. Check the original outcome before retrying.",
                _=>null};
            if(acknowledgeCommands && ack!=null && !ct.IsCancellationRequested)
            {
                // An acknowledgement is best effort. A transport failure cannot change a committed outcome.
                try
                {
                    if(enabled()){inFlight=send(destination,ack,ct);await inFlight.WaitAsync(ct);}
                }
                catch(Exception e) when(e is not OutOfMemoryException){ObserveLateFault();}
            }
            return result;
        }
        catch(OperationCanceledException)
        {
            ObserveLateFault();
            if(cancellation.IsCancellationRequested)throw;
            return ChannelResult.Unavailable;
        }
        catch(Exception e) when(e is not OutOfMemoryException) {return ChannelResult.Unavailable;}
        finally
        {
            if(inFlight?.IsCompleted==true)inFlight=null;
            gate.Release();
        }
    }

    void ObserveLateFault()
    {
        if(inFlight is {} operation)
            _=operation.ContinueWith(static t=>{_=t.Exception;},CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously|TaskContinuationOptions.OnlyOnFaulted,TaskScheduler.Default);
    }

    // The one message asked for, posted to the whole room and short enough for a phone. The local approval step uses the
    // same rule, so an operator is never asked to approve what this bridge would refuse.
    public static bool Showable(Message item,Guid room,long sequence)=>item.RoomId==room && item.Sequence==sequence &&
        item.Visibility==Visibility.Room && item.RecipientIds.Length==0 && Encoding.UTF8.GetByteCount(item.Content)<=MaxTextBytes;

    static bool ValidAlias(string alias)=>alias.Length is >=1 and <=24 && alias[0] is >= 'a' and <= 'z' &&
        alias.All(c=>c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    async Task<ChannelResult> Execute(Delivery message,CancellationToken ct)
    {
        long now=clock.GetUtcNow().ToUnixTimeSeconds();
        if(message.UnixTime<now-MaxAgeSeconds || message.UnixTime>now+MaxSkewSeconds)return ChannelResult.Stale;
        if(Encoding.UTF8.GetByteCount(message.Text)>MaxTextBytes)return ChannelResult.Denied;
        string command=message.Text[6..];
        Guid? target=selected;
        bool implicitTarget=true;
        int space=command.IndexOf(' ');
        if(space>0 && Guid.TryParseExact(command[..space],"D",out var explicitId))
        {
            implicitTarget=false;target=explicitId;command=command[(space+1)..];
        }
        else if(command.StartsWith("select ",StringComparison.Ordinal))
        {
            target=aliases.GetValueOrDefault(command[7..]);command="select";
        }
        else if(command=="select")return ChannelResult.Denied;
        space=command.IndexOf(' ');
        string action=space<0 ? command : command[..space];
        string? argument=space<0 ? null : command[(space+1)..];
        long? sequence=null;
        if(action=="show" && long.TryParse(argument,NumberStyles.None,CultureInfo.InvariantCulture,out var seq) &&
            seq is >=1 and <=Wire.MaxExactInteger)sequence=seq;
        var permission=action switch {
            "select" when argument==null=>RoomPermission.Select,
            "status" when argument==null=>RoomPermission.Status,
            "reply" when !string.IsNullOrWhiteSpace(argument)=>RoomPermission.Reply,
            "show" when sequence.HasValue=>RoomPermission.ShowMessage,
            _=>(RoomPermission?)null};
        if(permission==null)return ChannelResult.Denied;
        byte[] key=ReceiptBook.Hash(destination.Channel.ToString(),destination.Account,destination.Creator,message.Id);
        receipts??=new(directory,destination);
        if(receipts.Claim(Convert.ToHexStringLower(key),message.UnixTime,now) is {} refusal)return refusal;
        if(permission==RoomPermission.Select)
        {
            if(message.UnixTime<lastSelectionTime)return ChannelResult.Stale;
            // Provider timestamps have one-second resolution. Two different selections in a second
            // cannot establish a safe shorthand destination until a later explicit selection.
            ambiguousSelectionOrder=message.UnixTime==lastSelectionTime && (ambiguousSelectionOrder || selected!=target);
            lastSelectionTime=message.UnixTime;
            selected=null;
        }
        if(target is not {} id || id==Guid.Empty || (permission!=RoomPermission.Select && selected!=id))return ChannelResult.Denied;
        if(permission!=RoomPermission.Select && implicitTarget && (ambiguousSelectionOrder || message.UnixTime<=lastSelectionTime))
            return ChannelResult.Stale;
        bool Authorized()=>enabled() && permitted(destination,actor,id,RoomPermission.Select,null) &&
            (permission==RoomPermission.Select || permitted(destination,actor,id,permission.Value,sequence));
        if(!Authorized())return ChannelResult.Denied;
        var room=await Track(rooms.GetRoomAsync(actor,id,ct)).WaitAsync(ct);
        room.Validate();
        if(room.RoomId!=id || room.Classification!=Classification.NonSensitive || !Authorized())return ChannelResult.Denied;
        if(permission==RoomPermission.Select){selected=id;return ChannelResult.Selected;}
        if(permission==RoomPermission.Reply)
        {
            var post=new PostMessage(room.Version,new Guid(key.AsSpan(0,16),bigEndian:true),[],MessageKind.Question,null,argument!);
            post.Validate();
            var audit=new IngressAudit(destination.Channel,actor.ActorId,id,post.IdempotencyKey);
            if(recordIngress!=null)
            {
                inFlight=recordIngress(audit,ct);await inFlight.WaitAsync(ct);
                ct.ThrowIfCancellationRequested();
                if(!Authorized())return ChannelResult.Denied;
            }
            var updated=await Track(rooms.PostMessageAsync(actor,id,post,ct)).WaitAsync(ct);
            updated.Validate();
            if(updated.RoomId!=id)return ChannelResult.Unavailable;
            if(confirmIngress!=null)
            {
                // The canonical post has committed. Keep its outcome and the original operation deadline.
                try {inFlight=confirmIngress(audit,updated.Version,ct);await inFlight.WaitAsync(ct);}
                catch(Exception e) when(e is not OutOfMemoryException){ObserveLateFault();}
            }
            return ChannelResult.Posted;
        }
        string text;
        if(permission==RoomPermission.ShowMessage)
        {
            long wanted=sequence!.Value;
            var page=await Track(rooms.MessagesAsync(actor,id,wanted-1,1,ct)).WaitAsync(ct);
            page.Validate();
            if(page.Items is not [var item] || !Showable(item,id,wanted) ||
               approveExport?.Invoke(destination,actor,item)!=true)return ChannelResult.Denied;
            text=item.Content;
        }
        else text=$"Room {id:D}: {room.State} (version {room.Version.ToString(CultureInfo.InvariantCulture)}).";
        if(!Authorized())return ChannelResult.Denied;
        inFlight=send(destination,text,ct);
        await inFlight.WaitAsync(ct);
        return ChannelResult.Delivered;
    }

    Task<T> Track<T>(Task<T> operation)
    {
        inFlight=operation;
        return operation;
    }

    // Stop the dedicated worker and drain its last call before disposing.
    public void Dispose()
    {
        if(!gate.Wait(0))throw new InvalidOperationException("Drain the channel worker before disposing it");
        try
        {
            if(inFlight is {IsCompleted:false})throw new InvalidOperationException("Drain the channel worker before disposing it");
            if(!disposed){disposed=true;receipts?.Dispose();}
        }
        finally {gate.Release();}
    }
}
