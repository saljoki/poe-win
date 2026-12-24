using Poe.Collaboration.Engine;
using Poe.Contracts;

namespace EngineScenarios;

// #118: the room tools of a turn read what its context was allowed to hold, and nothing else.
internal static class TurnReadChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        bool screened=false;
        var d=new Fixture(4,hostScreen:text=>screened && text=="late",capabilities:[Capability.StructuredResponse,Capability.ReadOnlyTools]);
        var engine=(RoomService)d.Service;
        async Task<Room> Now(Guid id)=>await d.Service.GetRoomAsync(d.Operator,id,default);
        async Task Post(Guid id,string text,Guid? to=null)=>await d.Service.PostMessageAsync(d.Operator,id,
            new((await Now(id)).Version,Guid.NewGuid(),to.HasValue?[to.Value]:[],MessageKind.Question,null,text),default);
        async Task<Message[]> Said(Guid id)
        {
            var all=new List<Message>();
            for (long cursor=0;;)
            {
                var page=await d.Service.EventsAsync(d.Operator,id,cursor,100,default);
                if (page.NextCursor==cursor) return [..all];
                all.AddRange(page.Items.Where(e=>e.Message!=null).Select(e=>e.Message!)); cursor=page.NextCursor;
            }
        }
        async Task<Guid> Create()=>(await d.Service.CreateRoomAsync(d.Operator,new(Guid.NewGuid(),null,"Reads",RoomMode.Roundtable,
            [new(d.A,"A"),new(d.B,"B")],RoomLimits.Pilot with {ContextBytes=32768},Classification.NonSensitive),default)).RoomId;
        async Task Command(Guid id,RoomAction action)=>await d.Service.CommandAsync(d.Operator,id,action,new((await Now(id)).Version,Guid.NewGuid()),default);
        static string Short(string text)=>text.Length>20?text[..1]:text;
        // What the turn can read of everything said in these rooms.
        async Task<string[]> Reads(TurnRequest call,CancellationToken ct,params Guid[] rooms)
        {
            var readable=new List<string>();
            foreach (var id in rooms)
                foreach (var m in await Said(id))
                    if (await engine.ReadForTurnAsync(d.Operator,call.RoomId,call.TurnId,m.MessageId,ct) is {} read)
                    {
                        if (read!=m) throw new InvalidOperationException("Another message was returned.");
                        readable.Add(Short(m.Content));
                    }
            return [..readable];
        }
        static string[] Held(TurnRequest call)=>[..call.Context.Messages.Select(m=>Short(m.Content))];
        var other=await Create(); await Post(other,"foreign");
        var r=await Create(); await Post(r,"brief"); await Post(r,"A only",d.A); d.SeedPrivate(r,"operator only");
        await Command(r,RoomAction.Start);

        var seen=new List<string[]>();
        // Checked after the turn, because the engine turns an error inside it into a failed turn.
        var inside=new List<(bool Ok,string Name)>();
        var context=new List<string[]>();
        d.Reply=async (call,ct)=>
        {
            int turn=d.Calls.Count;
            if (turn==1) await Post(r,"late");
            if (turn==4) foreach (char c in "xyz") await Post(r,new string(c,12000));
            seen.Add(await Reads(call,ct,r,other));
            context.Add(Held(call));
            if (turn==5)
            {
                screened=true;
                var late=(await Said(r)).Single(m=>m.Content=="late");
                inside.Add((await engine.ReadForTurnAsync(d.Operator,r,call.TurnId,late.MessageId,ct)==null,"text that now looks like a credential is not read, as the prompt would refuse it"));
                screened=false;
                inside.Add((await engine.ReadForTurnAsync(d.Operator,r,call.TurnId,Guid.NewGuid(),ct)==null && await engine.ReadForTurnAsync(d.Operator,r,Guid.NewGuid(),late.MessageId,ct)==null &&
                    await engine.ReadForTurnAsync(d.Operator,other,call.TurnId,late.MessageId,ct)==null && await engine.ReadForTurnAsync(d.Operator,Guid.NewGuid(),call.TurnId,late.MessageId,ct)==null,
                    "an unknown message, another turn and another room, present or not, all read as nothing"));
                bool refused=false;
                try { await engine.ReadForTurnAsync(new(Guid.NewGuid()),r,call.TurnId,late.MessageId,ct); } catch (ContractException e) when (e.Code==ErrorCode.Unauthorized) { refused=true; }
                inside.Add((refused,"only the authenticated operator's host may read for a turn"));
                async Task<bool> Permits()=>await engine.StillPermitsAsync(d.Operator,await Now(r),call,ct);
                bool before=await Permits();
                d.Permitted=false; bool denied=await Permits(); d.Permitted=true;
                d.Discover=a=>a with {Enabled=false}; bool disabled=await Permits(); d.Discover=a=>a;
                bool foreign=await engine.StillPermitsAsync(d.Operator,(await Now(r)) with {AllowedProviderIds=[Guid.NewGuid()]},call,ct);
                inside.Add((before && !denied && !disabled && !foreign && await Permits(),"a running turn stays permitted only while the policy, the registration and the room's providers allow it"));
            }
            return new(TurnStatus.Success,"T"+turn,null,null,[],turn switch {
                3=>new(MessageKind.Question,[d.B],null), 4=>new(MessageKind.Question,[Guid.NewGuid()],null), _=>null });
        };
        for (int i=0;i<6;i++) await d.Step(r);
        check(inside.Count==4,"the reads inside a turn were tried");
        foreach (var (ok,name) in inside) check(ok,name);

        bool Is(int turn,params string[] expected)=>seen[turn-1].SequenceEqual(expected);
        check(Is(1,"brief","A only") && Is(2,"brief"),"in the blind first round a seat reads the opening it was given: not its peer's answer, a directed message, an operator-only one or one posted since");
        check(Is(3,"brief","A only","late","T1","T2") && Is(4,"brief","late","T1","T2","T3"),
            "in the reply round both answers and the late message are readable, and a directed message only by its sender and recipient");
        check(seen.Take(4).Zip(context).All(turn=>turn.First.Order().SequenceEqual(turn.Second.Order())),"a turn reads exactly the messages of a context that fits");
        check(d.Calls[4].Context.Truncated && !context[4].Contains("x") && Is(5,"brief","A only","late","T1","T2","T3","x","y","z") && context[4].All(seen[4].Contains),
            "a message that the context dropped for its size is readable, and an answer with a refused route is not");
        check(Is(6,"brief","late","T1","T2","T3","x","y","z","T5"),"a seat cannot read its own answer that only the operator may see");
        var past=(await Said(r))[0];
        check((await Task.WhenAll(d.Calls.Select(c=>engine.ReadForTurnAsync(d.Operator,r,c.TurnId,past.MessageId,default)))).All(m=>m==null),"a finished turn reads nothing");
        check(d.Calls.All(c=>c.AllowedCapabilities is [Capability.ReadOnlyTools]),"an agent enrolled with the room tools is offered them, and only them");

        // The second seat fails its first assessment, and the operator posts a message and starts the room again.
        await Command(r,RoomAction.Cancel);
        var again=await Create(); await Post(again,"brief"); await Command(again,RoomAction.Start);
        var turns=new List<(TurnPurpose Purpose,string[] Read,string[] Held)>();
        d.Reply=async (call,ct)=>
        {
            turns.Add((call.Purpose,await Reads(call,ct,again),Held(call)));
            return turns.Count==2?new(TurnStatus.Failed,null,null,"provider.failure",[]):new(TurnStatus.Success,"R"+turns.Count,null,null,[]);
        };
        for (int i=0;i<2;i++) await d.Step(again);
        check((await Now(again)).State==RoomState.Paused,"the failed assessment paused the room");
        await Post(again,"steering"); await Command(again,RoomAction.Start);
        for (int i=0;i<3;i++) await d.Step(again);
        check(turns.Count==5 && turns[2].Purpose==TurnPurpose.InitialAssessment && turns[2].Read is ["brief"],
            "a first assessment that is tried again after another start reads neither its peer's answer nor a message posted since the first start");
        check(turns[2].Held is ["brief"],"the context of that second try holds neither of them");
        check(turns.Skip(3).All(t=>t.Purpose==TurnPurpose.PeerReply && t.Read is ["brief","R1","steering","R3",..] && t.Held.SequenceEqual(t.Read)),
            "in the reply round both seats read them");
    }
}
