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

        foreach (var blockReference in new[] {false,true})
        {
            bool Matches(string text) => text.StartsWith("Unresolved positions from this participant:",StringComparison.Ordinal)
                && text.Contains("field-marker",StringComparison.Ordinal) || blockReference
                && text.StartsWith("Additional unresolved positions are recorded on turns ",StringComparison.Ordinal)
                || text.StartsWith("Clean synthesis\nUnresolved disagreements:",StringComparison.Ordinal);
            var combined=new Fixture(hostScreen:Matches);
            var shared=await Running(combined);
            combined.Reply=(request,_)=>{
                combined.Prompt.Render(request);
                if (request.Purpose==TurnPurpose.Synthesis)
                    return Task.FromResult(new TurnResult(TurnStatus.Success,"Clean synthesis",Usage,null,[]));
                return Task.FromResult(new TurnResult(TurnStatus.Success,"clean",Usage,null,
                    [..Enumerable.Range(1,4).Select(i=>$"field-marker {request.TurnId:D}/{i}")]));
            };
            while(await combined.Step(shared.RoomId)){}
            var mixed=await combined.Service.EventsAsync(combined.Operator,shared.RoomId,0,100,default);
            var guides=mixed.Items.Select(e=>e.Message).Where(m=>m?.Provenance=="engine.quoted-dissent").Select(m=>m!).ToArray();
            var synthesisId=combined.Calls.Single(c=>c.Purpose==TurnPurpose.Synthesis).TurnId;
            var originals=mixed.Items.Where(e=>e.Kind==EventKind.TurnCompleted && e.Turn!.TurnId!=synthesisId)
                .Select(e=>e.Turn!).ToArray();
            var originalPositions=originals.SelectMany(t=>t.Disagreements).ToHashSet();
            var summary=mixed.Items.Single(e=>e.Kind==EventKind.TurnCompleted && e.Turn?.TurnId==synthesisId).Turn!;
            check(originalPositions.Count==24 && mixed.Items.Last().Reason==RoomReasons.SynthesisRecorded &&
                summary.Disagreements.Length==16 && summary.Disagreements.Count(originalPositions.Contains)==(blockReference?16:15)
                && !summary.Disagreements.Any(Matches), "an assembled-only match completes synthesis and preserves bounded public dissent");
            check(mixed.Items.Single(e=>e.Message?.Kind==MessageKind.Synthesis).Message!.Content=="Clean synthesis",
                "an unsafe history annotation keeps the screened synthesis answer without the generated text");
            check(blockReference ? guides.Length==0 : guides.Length==2 && guides.All(m=>!Matches(m.Content)) &&
                originals.All(t=>guides.Single(m=>m.SenderId==t.AgentId).Content.Contains(t.TurnId.ToString("D"))),
                blockReference ? "a matching citation is withheld without trapping the room" : "only screened source-turn citations enter the synthesis guide");
        }

        var offline=new Fixture(hostScreen:_=>throw new IOException(HostCanary));
        await Refuses(()=>offline.Service.CreateRoomAsync(offline.Operator,Draft(offline),default),ErrorCode.Unavailable,
            "screen failure gives a safe unavailable error without recording its exception text",check);

        var constructor=typeof(Poe.Collaboration.Engine.RoomService).GetConstructors().Single();
        var screen=constructor.GetParameters().Single(p=>p.Name=="containsCredential");
        check(!screen.IsOptional,"constructing a room service requires an explicit credential screen");
        try
        {
            _=new Poe.Collaboration.Engine.RoomService(null!,null!,[],"pilot-v1",_=>false,null!);
            throw new InvalidOperationException("null credential screen accepted");
        }
        catch (ArgumentNullException e) { check(e.ParamName=="containsCredential","a null screen refuses at startup"); }
    }
}
