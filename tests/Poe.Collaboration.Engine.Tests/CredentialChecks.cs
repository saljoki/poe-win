using System.Text;
using Poe.Contracts;

namespace EngineScenarios;

internal static class CredentialChecks
{
    const string HostCanary="fixture-host-screen-value";
    static readonly string Xai="xai-"+new string('d',24);
    static readonly string Google="AIza"+new string('d',35);
    static readonly TokenUsage Usage=new(12,3);

    static CreateRoom Draft(Fixture f) => new(Guid.NewGuid(),null,"Research",RoomMode.Roundtable,
        [new(f.A,"author"),new(f.B,"critic")],RoomLimits.Pilot,Classification.NonSensitive);

    static async Task Refuses(Func<Task> action,ErrorCode code,string label,Action<bool,string> check)
    {
        try { await action(); }
        catch(ContractException error) when(error.Code==code) {check(error.Message==code.ToString(),label);return;}
        throw new InvalidOperationException(label);
    }

    static async Task<Room> Start(Fixture f,Room room) =>
        await f.Service.CommandAsync(f.Operator,room.RoomId,RoomAction.Start,new(room.Version,Guid.NewGuid()),default);

    static async Task<Room> Running(Fixture f)
    {
        var room=await f.Service.CreateRoomAsync(f.Operator,Draft(f),default);
        room=await f.Service.PostMessageAsync(f.Operator,room.RoomId,new(room.Version,Guid.NewGuid(),[],MessageKind.Question,null,"Compare the approaches."),default);
        return await Start(f,room);
    }

    internal static async Task Run(Action<bool,string> check)
    {
        var f=new Fixture(hostScreen:text=>text.Contains(HostCanary,StringComparison.Ordinal));
        var candidate=Draft(f);
        await Refuses(()=>f.Service.CreateRoomAsync(f.Operator,candidate with {Title=HostCanary},default),ErrorCode.Denied,
            "room title is screened before creation",check);
        await Refuses(()=>f.Service.CreateRoomAsync(f.Operator,candidate with {Participants=[new(f.A,"author"),new(f.B,Google)]},default),ErrorCode.Denied,
            "every role is screened before creation",check);
        check((await f.Service.ListRoomsAsync(f.Operator,null,20,default)).Items.IsEmpty,"rejected titles and roles produce no room or receipt");
        var room=await f.Service.CreateRoomAsync(f.Operator,candidate,default);
        var key=Guid.NewGuid();
        foreach(var text in new[]{HostCanary,Xai,Google})
        {
            await Refuses(()=>f.Service.PostMessageAsync(f.Operator,room.RoomId,new(room.Version,key,[f.B],MessageKind.Question,null,text),default),
                ErrorCode.Denied,"credential-shaped operator message is denied without echo",check);
        }
        check((await f.Service.GetRoomAsync(f.Operator,room.RoomId,default)).Version==room.Version &&
            (await f.Service.MessagesAsync(f.Operator,room.RoomId,0,100,default)).Items.IsEmpty,
            "refused operator messages leave room version and history unchanged");
        room=await f.Service.PostMessageAsync(f.Operator,room.RoomId,new(room.Version,key,[],MessageKind.Question,null,"Clean replacement"),default);
        room=await Start(f,room);
        f.Reply=(request,_)=>{
            check(f.Prompt.Render(request).Contains("Clean replacement",StringComparison.Ordinal),"a corrected operator brief renders on a later turn");
            return Task.FromResult(new TurnResult(TurnStatus.Success,"Clean answer",Usage,null,[]));
        };
        check(await f.Step(room.RoomId),"a clean post can reuse the rejected post key");

        foreach(var field in new[]{"answer","direct answer","disagreement","failed disagreement","diagnostic","adapter refusal","annotated answer"})
        {
            var test=new Fixture(hostScreen:text=>text.Contains(HostCanary,StringComparison.Ordinal) ||
                (field=="annotated answer" && text.Contains("Answer\nUnresolved disagreements:\nPosition",StringComparison.Ordinal)));
            var active=await Running(test);
            var response=new TurnResult(TurnStatus.Success,"Answer",Usage,null,[]);
            response=field switch {
                "answer"=>response with {Answer=Xai},
                "direct answer"=>response with {Answer=HostCanary,Reply=new(MessageKind.Review,[test.B],null)},
                "disagreement"=>response with {Disagreements=["Ordinary",Google]},
                "failed disagreement"=>new(TurnStatus.Failed,null,Usage,"upstream.failure",[Xai]),
                "diagnostic"=>response with {DiagnosticCode=Xai},
                "adapter refusal"=>new(TurnStatus.Denied,null,Usage,"reply.sensitive",[]),
                _=>response with {Disagreements=["Position"]}
            };
            test.Reply=(_,_)=>Task.FromResult(response);
            await test.Step(active.RoomId);
            var page=await test.Service.EventsAsync(test.Operator,active.RoomId,0,100,default);
            var settled=page.Items.Single(e=>e.Kind==EventKind.TurnCompleted).Turn!;
            check(settled.Status==TurnStatus.Failed && settled.DiagnosticCode=="reply.sensitive" && settled.Disagreements.IsEmpty &&
                settled.Usage==Usage && page.Items.Last().Reason==RoomReasons.TurnFailed &&
                page.Items.Count(e=>e.Kind==EventKind.MessagePosted)==1,field+" retains only the failed-turn evidence and measured usage");
            string wire=Encoding.UTF8.GetString(Wire.Encode(page));
            check(!wire.Contains(Xai) && !wire.Contains(Google) && !wire.Contains(HostCanary),field+" leaves no sensitive bytes in the event stream");
            test.Reopen(recover:true);
            var paused=await test.Service.GetRoomAsync(test.Operator,active.RoomId,default);
            await Start(test,paused);
            test.Reply=(request,_)=>{
                string prompt=test.Prompt.Render(request);
                if(prompt.Contains(Xai) || prompt.Contains(Google) || prompt.Contains(HostCanary)) throw new InvalidOperationException("contaminated prompt");
                return Task.FromResult(new TurnResult(TurnStatus.Success,"clean",Usage,null,[]));
            };
            while(await test.Step(active.RoomId)){}
            var done=await test.Service.GetRoomAsync(test.Operator,active.RoomId,default);
            check(done.State==RoomState.Completed && test.Calls.Count==8,field+" can resume, render and finish after recovery");
        }

        var combined=new Fixture(hostScreen:text=>text.StartsWith("Unresolved positions from this participant:",StringComparison.Ordinal) &&
            text.Contains("field-marker",StringComparison.Ordinal));
        var shared=await Running(combined);
        combined.Reply=(_,_)=>Task.FromResult(new TurnResult(TurnStatus.Success,"clean",Usage,null,["field-marker"]));
        while(await combined.Step(shared.RoomId)){}
        var mixed=await combined.Service.EventsAsync(combined.Operator,shared.RoomId,0,100,default);
        check(mixed.Items.Last().Reason==RoomReasons.PolicyDenied && mixed.Items.All(e=>e.Message?.Provenance!="engine.quoted-dissent"),
            "a predicate matching only a derived quotation blocks the entire guide batch");

        var offline=new Fixture(hostScreen:_=>throw new IOException(HostCanary));
        await Refuses(()=>offline.Service.CreateRoomAsync(offline.Operator,Draft(offline),default),ErrorCode.Unavailable,
            "screen failure gives a safe unavailable error without recording its exception text",check);

        var missing=new Fixture();
        var header=await Running(missing);
        missing.ScreenConfigured=false;missing.Reopen();
        await Refuses(()=>missing.Service.PostMessageAsync(missing.Operator,header.RoomId,new(header.Version,Guid.NewGuid(),[],MessageKind.Question,null,"sample"),default),
            ErrorCode.Unavailable,"an unconfigured write boundary fails closed",check);
        await Refuses(()=>missing.Step(header.RoomId),ErrorCode.Unavailable,"an unconfigured pump refuses before dispatch",check);
        check(missing.Calls.Count==0,"an unconfigured pump issues zero provider calls");
    }
}
