using System.Text.Json;

namespace EngineScenarios;

// A local test vocabulary. No wire DTOs, real agents, host state, timers or network.
internal sealed class Clock
{
    internal DateTimeOffset Now { get; private set; } = DateTimeOffset.UnixEpoch;
    internal void Advance(TimeSpan span)
    {
        if (span < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(span));
        Now += span;
    }
}
internal sealed record Note(long Number, string Key, string Speaker, string Text, string? To, bool OperatorOnly=false,string? Dissent=null);
internal sealed record Script(string Result="success",string Answer="Visible answer",string? To=null,
    string? InReplyTo=null,string? Dissent=null,int? InputTokens=null,int? OutputTokens=null);
internal sealed record Dispatch(string Room,int Slot,string Seat,string Phase,int Round,DateTimeOffset Due,byte[] Context);
internal sealed record Receipt(int Slot,string Result,int? InputTokens,int? OutputTokens,string? Dissent, string? Visible=null, string? To=null, string? InReplyTo=null);

internal sealed class Journal(string room, int rounds=3, int turns=7, int contextBytes=65536, bool synthesize=true)
{
    internal string Name { get; }=room;
    internal int Rounds { get; }=rounds is >=1 and <=3 ? rounds : throw new ArgumentOutOfRangeException(nameof(rounds));
    internal int Turns { get; }=turns is >=1 and <=7 ? turns : throw new ArgumentOutOfRangeException(nameof(turns));
    internal int Bytes { get; }=contextBytes is >=1 and <=65536 ? contextBytes : throw new ArgumentOutOfRangeException(nameof(contextBytes));
    internal bool Synthesize { get; }=synthesize;
    internal string State="draft", Reason="created";
    internal long InitialCutoff;
    internal DateTimeOffset? Started;
    internal readonly List<Note> Notes=[];
    internal readonly List<Receipt> Receipts=[];
    internal readonly List<string> Trace=[];
    internal int? Claim;
    internal string Post(string speaker,string text,string? to=null,bool operatorOnly=false,string? dissent=null)
    {
        if (to!=null && to is not ("A" or "B")) throw new ArgumentException("Recipient outside room");
        var note=new Note(Notes.Count+1,Name+"-"+(Notes.Count+1),speaker,text,to,operatorOnly,dissent);
        Notes.Add(note);
        return note.Key;
    }
    internal void Transition(string state,string reason)
    {
        State=state;Reason=reason;Trace.Add(state+"/"+reason);
    }
    internal void Resolve(Receipt receipt)
    {
        var previous=Receipts.SingleOrDefault(r=>r.Slot==receipt.Slot);
        if (previous!=null)
        {
            if (previous!=receipt) throw new InvalidOperationException("Conflicting result");
            return;
        }
        if (Claim!=receipt.Slot) throw new InvalidOperationException("Unclaimed result");
        if (receipt.Visible!=null) Post(receipt.Slot%2==0?"A":"B",receipt.Visible,receipt.To,dissent:receipt.Dissent);
        Receipts.Add(receipt); Claim=null;Trace.Add("complete/"+receipt.Result);
    }
}

internal sealed class ScriptedProvider
{
    internal readonly List<Dispatch> Calls=[];
    internal Func<Dispatch,Script> Reply { get; set; } = _ => new();
    internal Script Invoke(Dispatch call)
    {
        Calls.Add(call);
        return Reply(call);
    }
}
internal sealed class SimulatedLoss : Exception;

internal sealed class Session(Clock clock,ScriptedProvider provider,params Journal[] rooms)
{
    internal bool Permitted=true;
    internal void Start(Journal j)
    {
        if (!rooms.Contains(j) || j.State is not ("draft" or "paused") || j.Claim!=null ||
            rooms.Any(other=>other!=j && other.State=="running"))
            throw new InvalidOperationException("Room cannot start");
        if (j.State=="paused" && (j.Reason!="operatorPause" || j.Receipts.LastOrDefault()?.Result=="cancelled"))
            throw new InvalidOperationException("The interrupted turn requires operator review");
        if (j.Started==null)
        {
            j.Started=clock.Now; j.InitialCutoff=j.Notes.Count;
        }
        j.Transition("running","operatorStart");
    }
    internal void Stop(Journal j,bool cancel)
    {
        if (j.State is not ("running" or "paused")) throw new InvalidOperationException("Room cannot stop");
        j.Transition(cancel?"cancelled":"paused",cancel?"operatorCancel":"operatorPause");
    }
    internal static void Recover(Journal j)
    {
        if (j.Claim is not {} slot) return;
        j.Resolve(new(slot,"unknown",null,null,null));
        if (j.State!="cancelled") j.Transition("paused","unknown");
    }
    internal bool Step(Journal j)
    {
        if (!rooms.Contains(j) || j.State!="running" || j.Claim!=null) return false;
        if (!Permitted) { j.Transition("paused","policyDenied"); return false; }
        var end=j.Started!.Value.AddHours(1);
        if (clock.Now>=end) { j.Transition("paused","roomDeadline"); return false; }
        int slot=j.Receipts.Count, regular=2*j.Rounds;
        if (slot>=Math.Min(j.Turns,regular+(j.Synthesize?1:0))) { j.Transition("completed","turnPlanFinished");return false; }
        bool synthesis=slot==regular;
        string seat=slot%2==0?"A":"B", phase=synthesis?"synthesis":slot<2?"initial":"peer";
        var visible=j.Notes.Where(note=>(slot>=2 || note.Number<=j.InitialCutoff) && !note.OperatorOnly &&
            (note.To==null || note.To==seat || note.Speaker==seat)).ToList();
        var snapshot=Bounded(visible,j.Bytes);
        if (snapshot==null) { j.Transition("paused","contextBudget");return false; }
        var due=clock.Now.AddMinutes(12);
        if (end<due) due=end;
        var call=new Dispatch(j.Name,slot,seat,phase,Math.Min(slot/2+1,j.Rounds),due,snapshot.Value.Bytes);
        j.Claim=slot;j.Trace.Add("claim/"+slot);
        var answer=provider.Invoke(call); // Simulated process death deliberately leaves this one claim unresolved.
        string result=answer.Result;
        if (j.State=="cancelled" || j.State=="paused") result="cancelled";
        else if (clock.Now>=due) result="timedOut";
        else if (result=="success" && (answer.To!=null && answer.To is not ("A" or "B") ||
            answer.InReplyTo!=null && !snapshot.Value.Included.Contains(answer.InReplyTo))) result="denied";
        else if (result is not ("success" or "authRequired" or "usageLimited" or "timedOut" or "cancelled" or "denied" or "failed" or "unknown")) result="failed";
        // This fake has one atomic completion boundary. Other tests own real storage and process termination.
        j.Resolve(result=="success"
            ? new(slot,result,answer.InputTokens,answer.OutputTokens,answer.Dissent,answer.Answer,answer.To,answer.InReplyTo)
            : new(slot,result,answer.InputTokens,answer.OutputTokens,null));
        if (j.State!="running") return true;
        if (result!="success") j.Transition(result=="failed"?"failed":"paused",result);
        else if (slot+1>=Math.Min(j.Turns,regular+(j.Synthesize?1:0))) j.Transition("completed",synthesis?"synthesisRecorded":"turnPlanFinished");
        return true;
    }

    static (byte[] Bytes,HashSet<string> Included)? Bounded(List<Note> notes,int cap)
    {
        // Reserve the notice and metadata. Preserve a contiguous chronological suffix;
        // omit whole messages rather than slicing a multibyte character.
        byte[] Pack(int first) => JsonSerializer.SerializeToUtf8Bytes(new {
            omitted=first==0?null:"Earlier messages omitted for the context budget.",
            messages=notes.Skip(first).Select(n=>new { sequence=n.Number,key=n.Key,speaker=n.Speaker,to=n.To,content=n.Text,unresolved=n.Dissent })
        });
        for (int first=0;first<=notes.Count;first++)
        {
            var frame=Pack(first);
            if (frame.Length<=cap) return (frame,notes.Skip(first).Select(n=>n.Key).ToHashSet());
        }
        return null;
    }
}
