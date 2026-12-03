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
    readonly TimeProvider clock;
    readonly SemaphoreSlim gate=new(1);
    Task? inFlight;
    ReceiptBook? receipts;
    Guid? selected;
    bool disposed;

    public RoomChannel(Destination destination,Caller actor,IRoomService rooms,string receiptDirectory,
        Func<Destination,Caller,Guid,RoomPermission,long?,bool> permitted,
        Func<Destination,string,CancellationToken,Task> send,Func<bool>? enabled=null,TimeProvider? clock=null,
        Func<Destination,Caller,Message,bool>? approveExport=null)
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
            long now=clock.GetUtcNow().ToUnixTimeSeconds();
            if(message.UnixTime<now-MaxAgeSeconds || message.UnixTime>now+MaxSkewSeconds)return ChannelResult.Stale;
            if(Encoding.UTF8.GetByteCount(message.Text)>MaxTextBytes)return ChannelResult.Denied;
            var parts=message.Text.Split(' ',4,StringSplitOptions.None);
            if(parts.Length<3 || !Guid.TryParseExact(parts[1],"D",out var id) || id==Guid.Empty)return ChannelResult.Denied;
            var action=parts[2];long? sequence=null;
            if(action=="show" && parts.Length==4 && long.TryParse(parts[3],NumberStyles.None,CultureInfo.InvariantCulture,out var seq) &&
               seq is >=1 and <=Wire.MaxExactInteger) sequence=seq;
            var permission=action switch {
                "select" when parts.Length==3=>RoomPermission.Select,
                "status" when parts.Length==3=>RoomPermission.Status,
                "reply" when parts.Length==4 && !string.IsNullOrWhiteSpace(parts[3])=>RoomPermission.Reply,
                "show" when sequence.HasValue=>RoomPermission.ShowMessage,
                _=>(RoomPermission?)null};
            if(permission==null)return ChannelResult.Denied;

            byte[] key=ReceiptBook.Hash(destination.Channel.ToString(),destination.Account,destination.Creator,message.Id);
            receipts??=new(directory,destination);
            if(receipts.Claim(Convert.ToHexStringLower(key),message.UnixTime,now) is {} refusal) return refusal;
            if(permission==RoomPermission.Select)selected=null;
            else if(selected!=id)return ChannelResult.Denied;
            bool Authorized()=>enabled() && permitted(destination,actor,id,RoomPermission.Select,null) &&
                (permission==RoomPermission.Select || permitted(destination,actor,id,permission.Value,sequence));
            if(!Authorized())return ChannelResult.Denied;
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var ct=deadline.Token;
            var room=await Track(rooms.GetRoomAsync(actor,id,ct)).WaitAsync(ct);
            room.Validate();
            if(room.RoomId!=id || room.Classification!=Classification.NonSensitive || !Authorized())return ChannelResult.Denied;
            if(permission==RoomPermission.Select){selected=id;return ChannelResult.Selected;}
            if(permission==RoomPermission.Reply)
            {
                var post=new PostMessage(room.Version,new Guid(key.AsSpan(0,16),bigEndian:true),[],MessageKind.Question,null,parts[3]);
                post.Validate();
                var updated=await Track(rooms.PostMessageAsync(actor,id,post,ct)).WaitAsync(ct);
                updated.Validate();
                return updated.RoomId==id ? ChannelResult.Posted : ChannelResult.Unavailable;
            }
            string text;
            if(permission==RoomPermission.ShowMessage)
            {
                long wanted=sequence!.Value;
                var page=await Track(rooms.MessagesAsync(actor,id,wanted-1,1,ct)).WaitAsync(ct);
                page.Validate();
                if(page.Items is not [var item] || item.RoomId!=id || item.Sequence!=wanted || item.Visibility!=Visibility.Room ||
                   item.RecipientIds.Length!=0 || Encoding.UTF8.GetByteCount(item.Content)>MaxTextBytes ||
                   approveExport?.Invoke(destination,actor,item)!=true)return ChannelResult.Denied;
                text=item.Content;
            }
            else text=$"Room {id:D}: {room.State} (version {room.Version.ToString(CultureInfo.InvariantCulture)}).";
            if(!Authorized())return ChannelResult.Denied;
            inFlight=send(destination,text,ct);
            await inFlight.WaitAsync(ct);
            return ChannelResult.Delivered;
        }
        catch(OperationCanceledException)
        {
            // A receiver may stop waiting while the service or transport still owns the operation.
            // Keep its account lease, bound outstanding work to one, and observe a later fault.
            if(inFlight is {} operation)
                _=operation.ContinueWith(static t=>{_=t.Exception;},CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously|TaskContinuationOptions.OnlyOnFaulted,TaskScheduler.Default);
            if(cancellation.IsCancellationRequested)throw;
            return ChannelResult.Unavailable;
        }
        catch(ContractException e) {return e.Code==ErrorCode.StaleVersion ? ChannelResult.Stale : ChannelResult.Denied;}
        catch(Exception e) when(e is not OutOfMemoryException) {return ChannelResult.Unavailable;}
        finally
        {
            if(inFlight?.IsCompleted==true)inFlight=null;
            gate.Release();
        }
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
