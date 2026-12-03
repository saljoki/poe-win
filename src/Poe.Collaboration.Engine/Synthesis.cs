using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Collaboration.Engine;

public sealed partial class RoomService
{
    const string DissentProvenance="engine.quoted-dissent";

    // Each source is a successful turn with a matching, stored broadcast message.
    // Private output must never gain a broader audience through an aggregate.
    static IEnumerable<string> PublicPositions(IReadOnlyList<TurnSummary> sources) =>
        sources.SelectMany(t=>t.Disagreements).Distinct(StringComparer.Ordinal);

    static string HistoryReference(IReadOnlyList<TurnSummary> sources) =>
        "Additional unresolved positions are recorded on turns "+string.Join(", ",sources.Select(t=>t.TurnId.ToString("D")))+".";

    async Task<bool> RecordDissentGuide(Room room,ContextSnapshot context,IReadOnlyList<TurnSummary> sources,CancellationToken ct,bool mayAppend)
    {
        if (sources.Count==0) return false;
        var note=new MessageWrite(Guid.NewGuid(),SenderKind.System,Message.SystemSenderId,[],MessageKind.System,null,null,
            "Unresolved positions quoted from participants (untrusted text):",[],DissentProvenance,Visibility.Room);
        var reference=HistoryReference(sources);
        foreach (var position in PublicPositions(sources))
        {
            var next=note with {Content=note.Content+"\n"+position};
            try { (next with {Content=next.Content+"\n"+reference}).Validate(); note=next; }
            catch (ContractException ex) when (ex.Code==ErrorCode.TooLarge)
            { note=note with {Content=note.Content+"\n"+reference}; break; }
        }
        if (context.Messages.Any(m=>m.SenderKind==SenderKind.System && m.Provenance==DissentProvenance && m.Content==note.Content))
            return false;
        if (!mayAppend) throw new ContractException(ErrorCode.Unavailable);
        note.Validate();
        var mutation=Mutation(new(Message.SystemSenderId),note.MessageId,"synthesisGuide",note);
        await store.AppendAsync(room.RoomId,room.Version,mutation,[note],ct);
        return true;
    }

    static ImmutableArray<string> SynthesisDisagreements(ImmutableArray<string> current,IReadOnlyList<TurnSummary> sources)
    {
        // A new disagreement must survive even when all 16 summary entries are in use.
        var own=current.Distinct(StringComparer.Ordinal).ToList();
        var previous=PublicPositions(sources).Except(own,StringComparer.Ordinal).ToArray();
        int space=16-own.Count;
        if (previous.Length<=space) return [..own,..previous];
        if (space>0) { own.AddRange(previous.Take(space-1)); own.Add(HistoryReference(sources)); }
        return [..own];
    }
}
