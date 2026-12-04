using System.Collections.Immutable;
using Poe.Contracts;

namespace Poe.Collaboration.Engine;

public sealed partial class RoomService
{
    internal const string DissentProvenance="engine.quoted-dissent";

    // Each source is a successful turn with a matching, stored broadcast message.
    // Private output must never gain a broader audience through an aggregate.
    static IEnumerable<string> PublicPositions(IReadOnlyList<TurnSummary> sources) =>
        sources.SelectMany(t=>t.Disagreements).Distinct(StringComparer.Ordinal);

    static string HistoryReference(IReadOnlyList<TurnSummary> sources) =>
        "Additional unresolved positions are recorded on turns "+string.Join(", ",sources.Select(t=>t.TurnId.ToString("D")))+".";

    async Task<bool> RecordDissentGuide(Room room,ContextSnapshot context,IReadOnlyList<TurnSummary> sources,CancellationToken ct,bool mayAppend)
    {
        if (sources.Count==0) return false;
        var notes=ImmutableArray.CreateBuilder<MessageWrite>();
        foreach (var group in sources.GroupBy(turn=>turn.AgentId))
        {
            var turns=group.ToArray();
            var reference=HistoryReference(turns);
            var note=new MessageWrite(Guid.NewGuid(),SenderKind.Agent,group.Key,[],MessageKind.Review,null,null,
                "Unresolved positions from this participant:",[],DissentProvenance,Visibility.Room);
            foreach (var position in PublicPositions(turns))
            {
                var next=note with {Content=note.Content+"\n"+position};
                // Two seats share the 20 KiB reserve. Leave room for source references and message metadata.
                if (Wire.Encode(next with {Content=next.Content+"\n"+reference}).Length>8192)
                { note=note with {Content=note.Content+"\n"+reference}; break; }
                note=next;
            }
            // The quoted words can be safe separately but sensitive when joined. Keep the
            // original turns authoritative and screen the citation before sharing it too.
            if (Sensitive(note.Content))
            {
                if (Sensitive(reference)) continue;
                note=note with {Content=reference};
            }
            if (!context.Messages.Any(m=>m.SenderKind==SenderKind.Agent && m.SenderId==group.Key &&
                m.Provenance==DissentProvenance && m.Content==note.Content))
                notes.Add(note);
        }
        if (notes.Count==0) return false;
        if (!mayAppend) throw new ContractException(ErrorCode.Unavailable);
        var batch=new Inventory<MessageWrite>(notes.ToImmutable());
        var mutation=Mutation(new(Message.SystemSenderId),Guid.NewGuid(),"synthesisGuide",batch);
        await store.AppendAsync(room.RoomId,room.Version,mutation,[..batch.Items],ct);
        return true;
    }

    ImmutableArray<string> SynthesisDisagreements(ImmutableArray<string> current,IReadOnlyList<TurnSummary> sources)
    {
        // A new disagreement must survive even when all 16 summary entries are in use.
        var own=current.Distinct(StringComparer.Ordinal).ToList();
        var previous=PublicPositions(sources).Except(own,StringComparer.Ordinal).ToArray();
        int space=16-own.Count;
        if (previous.Length<=space) return [..own,..previous];
        if (space>0)
        {
            var reference=HistoryReference(sources);
            if (Sensitive(reference)) own.AddRange(previous.Take(space));
            else { own.AddRange(previous.Take(space-1)); own.Add(reference); }
        }
        return [..own];
    }
}
