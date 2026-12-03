using System.Collections.Immutable;
using Poe.Contracts;

namespace EngineScenarios;

internal static class HistoryChecks
{
    static Task<Room> Create(Fixture d,int rounds=3) => d.Service.CreateRoomAsync(d.Operator,new(Guid.NewGuid(),null,"Paging",
        RoomMode.Roundtable,[new(d.A,"A"),new(d.B,"B")],RoomLimits.Pilot with {ContextBytes=32768,MaxRounds=rounds},Classification.NonSensitive),default);
    static Task<Room> Post(Fixture d,Room room,string content,Guid? to=null) =>
        d.Service.PostMessageAsync(d.Operator,room.RoomId,new(room.Version,Guid.NewGuid(),to.HasValue?[to.Value]:[],
            MessageKind.Question,null,content),default);
    static Task<Room> Start(Fixture d,Room room) => d.Service.CommandAsync(d.Operator,room.RoomId,RoomAction.Start,
        new(room.Version,Guid.NewGuid()),default);

    internal static async Task Run(Action<bool,string> check)
    {
        int pages=0;
        var admission=new Fixture(2,(_,page)=>{ pages++;return page; });
        var draft=await Create(admission);
        draft=await Post(admission,draft,new string('x',13000));
        for (int i=0;i<20;i++) draft=await Post(admission,draft,"later");
        pages=0;
        bool oversized=false;
        try { await Start(admission,draft); } catch (ContractException ex) when (ex.Code==ErrorCode.TooLarge) { oversized=true; }
        check(oversized && pages==1,"oversized pre-start brief stops paging on the first excessive message");

        // The store owns its persisted records. Return a distinct transient message
        // object to measure whether the scheduler retains that page after eviction.
        bool observe=false;
        WeakReference<Message>? probe=null;
        int released=0;
        bool retained=false;
        Page<RoomEvent> Observe(long after,Page<RoomEvent> page)
        {
            if (!observe) return page;
            var records=page.Items.ToBuilder();
            for (int i=0;i<records.Count;i++)
            {
                if (records[i].Message is not {} message) continue;
                if (message.Content.StartsWith("000:",StringComparison.Ordinal))
                {
                    var copy=message with {};
                    records[i]=records[i] with { Message=copy };
                    probe=new(copy);
                }
                if (message.Content.StartsWith("088:",StringComparison.Ordinal) && probe!=null)
                {
                    GC.Collect(GC.MaxGeneration,GCCollectionMode.Forced,true,true);
                    if (probe.TryGetTarget(out _)) retained=true;
                    else released++;
                }
            }
            return page with {Items=records.ToImmutable()};
        }
        var d=new Fixture(4,Observe);
        var room=await Create(d);
        room=await Post(d,room,"pinned opening");
        await Start(d,room);
        await d.Step(room.RoomId); await d.Step(room.RoomId);
        room=await d.Service.GetRoomAsync(d.Operator,room.RoomId,default);
        for (int i=0;i<96;i++) room=await Post(d,room,$"{i:D3}:"+new string('x',4000));
        await Post(d,room,"B only",d.B);
        observe=true;
        await d.Step(room.RoomId);
        var context=d.Calls.Last().Context;
        check(released>0 && !retained,"scheduler releases evicted message objects while walking a multipage history");
        check(context.Truncated && context.Messages[0].Content=="pinned opening" &&
            context.Messages.Skip(1).All(m=>m.Content.Length>=4000) && context.Messages[^1].Content.StartsWith("095:",StringComparison.Ordinal) &&
            context.Messages.Length is >2 and <10 && !context.Messages.Any(m=>m.Content=="B only"),
            "history across small pages yields the pinned brief and the newest visible suffix within budget");

        // Simulate a store that acknowledged a guide but failed to project it.
        // A bounded retry must neither dispatch the moderator nor append another guide.
        var hidden=new HashSet<Guid>();
        Page<RoomEvent> HideGuide(long _,Page<RoomEvent> page)
        {
            var rows=page.Items.ToBuilder();
            for (int i=0;i<rows.Count;i++)
            {
                if (rows[i].Message is not {SenderKind:SenderKind.System,Provenance:"engine.quoted-dissent"} guide) continue;
                hidden.Add(guide.MessageId);
                if (hidden.Count>1) throw new InvalidOperationException("repeated synthesis guide append");
                rows[i]=rows[i] with {Kind=EventKind.ActionDecided,Message=null};
            }
            return page with {Items=rows.ToImmutable()};
        }
        var invisible=new Fixture(2,HideGuide);
        var r=await Create(invisible,1);
        r=await Post(invisible,r,"brief");
        await Start(invisible,r);
        invisible.Reply=(_,_)=>Task.FromResult(new TurnResult(TurnStatus.Success,"answer",null,null,["Open point"]));
        await invisible.Step(r.RoomId); await invisible.Step(r.RoomId);
        bool unavailable=false;
        try { await invisible.Step(r.RoomId); } catch (ContractException e) when (e.Code==ErrorCode.Unavailable) { unavailable=true; }
        check(unavailable && invisible.Calls.Count==2 && hidden.Count==1,"unprojected synthesis guide refuses after exactly one append");
    }
}
