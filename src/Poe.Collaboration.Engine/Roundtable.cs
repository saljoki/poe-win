using System.Text;
using System.Text.Json;
using Poe.Contracts;

namespace Poe.Collaboration.Engine;

internal static class Roundtable
{
    const string Notice = "Earlier discussion messages were omitted for the context budget.";
    static int CanonicalBytes<T>(T value) where T:IContract
    {
        using var document=JsonDocument.Parse(Wire.Encode(value));
        return Encoding.UTF8.GetByteCount(document.RootElement.GetProperty("data").GetRawText());
    }

    // An array adds exactly one comma between adjacent canonical message objects.
    static readonly int EmptyBytes=CanonicalBytes(new ContextSnapshot([],false,null));
    static readonly int TruncatedBytes=CanonicalBytes(new ContextSnapshot([],true,Notice));
    static bool Fits(int count,int messageBytes,bool truncated,int budget) =>
        count<=256 && (truncated?TruncatedBytes:EmptyBytes)+messageBytes+Math.Max(0,count-1)<=budget;

    internal static async Task<bool> AdmitBrief(IAsyncEnumerable<RoomEvent> events,int budget)
    {
        int count=0,bytes=0;
        await foreach (var item in events)
        {
            if (item.Message is not {} m) continue;
            bytes+=CanonicalBytes(m);
            if (!Fits(++count,bytes,false,budget-20_480)) throw new ContractException(ErrorCode.TooLarge);
        }
        return count!=0;
    }

    // The messages a turn may see. Its context and its room tools both read them here, so neither shows what the other hides.
    // The first assessments are blind: they stop at the cutoff, before either seat's answer.
    internal static async IAsyncEnumerable<Message> Visible(IAsyncEnumerable<RoomEvent> events,Guid seat,long cutoff,TurnPurpose purpose)
    {
        await foreach (var item in events)
        {
            if (purpose==TurnPurpose.InitialAssessment && item.Sequence>=cutoff) yield break;
            if (item.Message is {} m && (m.Visibility==Visibility.Room || (m.Visibility==Visibility.Recipients &&
                (m.RecipientIds.Contains(seat) || (m.SenderKind==SenderKind.Agent && m.SenderId==seat))))) yield return m;
        }
    }

    internal static async Task<ContextSnapshot> Context(IAsyncEnumerable<RoomEvent> events,Guid seat,long cutoff,
        TurnPurpose purpose,int budget)
    {
        var brief=new List<Message>();
        var tail=new Queue<(Message Message,int Bytes)>();
        bool truncated=false;
        int bytes=0;
        await foreach (var m in Visible(events,seat,cutoff,purpose))
        {
            int size=CanonicalBytes(m);
            bytes+=size;
            if (m.Sequence<cutoff) brief.Add(m);
            else tail.Enqueue((m,size));
            while (!Fits(brief.Count+tail.Count,bytes,truncated,budget))
            {
                if (!tail.TryDequeue(out var removed)) throw new ContractException(ErrorCode.TooLarge);
                truncated=true;
                bytes-=removed.Bytes;
            }
        }
        return new([..brief,..tail.Select(item=>item.Message)],truncated,truncated?Notice:null);
    }

    internal static (TurnResult Result,MessageWrite? Message) Project(Room room,TurnRequest request,TurnResult result)
    {
        // A malformed suggestion must not suppress an otherwise valid answer. Validate
        // the result and the untrusted route separately before resolving identities.
        var answer=result with {Reply=null};
        answer.Validate();
        if (answer.Status!=TurnStatus.Success) return (answer,null);
        var route=result.Reply;
        bool invalid=false;
        if (route!=null)
        {
            // Validate the audience independently. An invisible reply target cannot change who may read the answer.
            try { (route with {ReplyTo=null}).Validate(); }
            catch (ContractException) { invalid=true; }
            invalid|=route.RecipientIds.IsDefault ||
                route.RecipientIds.Any(id=>!room.Participants.Any(p=>p.AgentId==id));
            if (invalid) { route=null; answer=answer with {DiagnosticCode="routing.invalid"}; }
            else if (route.ReplyTo is Guid reply && !request.Context.Messages.Any(m=>m.MessageId==reply))
            {
                route=route with {ReplyTo=null};
                answer=answer with {Reply=route,DiagnosticCode="routing.invalid"};
            }
            else answer=result;
        }
        var to=route?.RecipientIds??[];
        var kind=request.Purpose==TurnPurpose.Synthesis?MessageKind.Synthesis:route?.Kind??MessageKind.Proposal;
        // A rejected private address never becomes a broadcast.
        var visibility=invalid?Visibility.Operator:to.IsEmpty?Visibility.Room:Visibility.Recipients;
        var message=new MessageWrite(Guid.NewGuid(),SenderKind.Agent,request.AgentId,to,kind,route?.ReplyTo,
            request.TurnId,answer.Answer!,[],"provider",visibility);
        if (!answer.Disagreements.IsEmpty)
        {
            var annotated=message with {Content=message.Content+"\nUnresolved disagreements:\n"+string.Join('\n',answer.Disagreements)};
            try { annotated.Validate(); message=annotated; answer=answer with {Answer=annotated.Content}; }
            catch (ContractException ex) when (ex.Code==ErrorCode.TooLarge) { /* Full disagreements remain in TurnSummary. */ }
        }
        message.Validate();
        return (answer,message);
    }

    internal static string PauseReason(TurnStatus status) => status switch {
        TurnStatus.UsageLimited=>RoomReasons.UsageLimited, TurnStatus.AuthRequired=>RoomReasons.AuthRequired,
        TurnStatus.TimedOut=>RoomReasons.TimedOut, TurnStatus.Denied=>RoomReasons.Denied,
        TurnStatus.Unknown=>RoomReasons.TurnUnknown, _=>RoomReasons.TurnFailed
    };
}
