using System.Text;
using System.Text.Json;
using Poe.Contracts;

namespace Poe.Collaboration.Engine;

internal static class Roundtable
{
    const string Notice = "Earlier discussion messages were omitted for the context budget.";
    internal static bool Fits(ContextSnapshot context,int budget)
    {
        try
        {
            using var json=JsonDocument.Parse(Wire.Encode(context));
            return Encoding.UTF8.GetByteCount(json.RootElement.GetProperty("data").GetRawText())<=budget;
        }
        catch (ContractException ex) when (ex.Code==ErrorCode.TooLarge) { return false; }
    }

    internal static void AdmitBrief(IEnumerable<Message> messages,int budget)
    {
        // Include headers and all pre-start messages, even when one seat cannot see them.
        var brief=new ContextSnapshot([..messages.Take(257)],false,null);
        if (!Fits(brief,budget-20_480)) throw new ContractException(ErrorCode.TooLarge);
    }

    internal static ContextSnapshot Context(IEnumerable<Message> messages,Guid room,Guid seat,long cutoff,
        TurnPurpose purpose,int budget)
    {
        var brief=new List<Message>();
        var tail=new Queue<Message>();
        bool omitted=false;
        foreach (var m in messages)
        {
            if (m.RoomId!=room) throw new ContractException(ErrorCode.InvalidInput);
            bool visible=m.Visibility==Visibility.Room || (m.Visibility==Visibility.Recipients &&
                (m.RecipientIds.Contains(seat) || (m.SenderKind==SenderKind.Agent && m.SenderId==seat)));
            if (!visible) continue;
            if (m.Sequence<cutoff) brief.Add(m);
            else if (purpose!=TurnPurpose.InitialAssessment)
            {
                tail.Enqueue(m);
                if (tail.Count>256) { tail.Dequeue(); omitted=true; }
            }
        }
        ContextSnapshot Pack(int skip,bool truncated) =>
            new([..brief,..tail.Skip(skip)],truncated,truncated?Notice:null);
        var candidate=Pack(0,omitted);
        if (Fits(candidate,budget)) return candidate;
        // The metadata is constant once truncated. Find the longest eligible suffix.
        int lo=0,hi=tail.Count;
        while (lo<hi)
        {
            int mid=lo+(hi-lo)/2;
            if (Fits(Pack(mid,true),budget)) hi=mid; else lo=mid+1;
        }
        candidate=Pack(lo,true);
        if (!Fits(candidate,budget)) throw new ContractException(ErrorCode.TooLarge);
        return candidate;
    }

    internal static DateTimeOffset RunningDeadline(Room room,IReadOnlyList<RoomEvent> history)
    {
        TimeSpan remaining=TimeSpan.FromSeconds(room.Limits.RoomTimeoutSeconds);
        DateTimeOffset? running=null;
        foreach (var e in history.Where(e=>e.Kind==EventKind.StateChanged))
        {
            if (running.HasValue) remaining-=e.CreatedUtc-running.Value;
            running=e.State==RoomState.Running ? e.CreatedUtc : null;
        }
        return (running??throw new ContractException(ErrorCode.InvalidState))+remaining;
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
            try { route.Validate(); }
            catch (ContractException) { invalid=true; }
            invalid|=route.RecipientIds.IsDefault ||
                route.RecipientIds.Any(id=>!room.Participants.Any(p=>p.AgentId==id)) ||
                (route.ReplyTo.HasValue && !request.Context.Messages.Any(m=>m.MessageId==route.ReplyTo));
        }
        if (invalid) { route=null; answer=answer with {DiagnosticCode="routing.invalid"}; }
        else answer=result;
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
        TurnStatus.Unknown=>RoomReasons.RecoveredUnknown, _=>RoomReasons.TurnFailed
    };
}
