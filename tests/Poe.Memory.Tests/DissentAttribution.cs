using System.Text.Json;
using EngineScenarios;
using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Memory;
using Poe.Providers;

namespace MemoryScenarios;

internal static class DissentAttribution
{
    internal static async Task Run(Action<bool,string> check)
    {
        var engine=new Fixture();
        var prompt=new RoomPrompt(_=>false);
        const string position="Review the <img src=x onerror=alert(1)> passage.";
        engine.Reply=(request,_) =>
        {
            if (request.Purpose==TurnPurpose.Synthesis)
            {
                using var rendered=JsonDocument.Parse(prompt.Render(request));
                check(rendered.RootElement.GetProperty("messages").EnumerateArray().Any(m=>
                    m.GetProperty("content").GetString()!.Contains(position) && m.GetProperty("trust").GetString()=="untrusted"),
                    "the synthesis sees the quoted dissent only as untrusted input");
            }
            return Task.FromResult(new TurnResult(TurnStatus.Success,"Direct statement",null,null,
                request.AgentId==engine.A && request.Purpose==TurnPurpose.InitialAssessment ? [position] : []));
        };
        var service=engine.Service;
        var room=await service.CreateRoomAsync(engine.Operator,new(Guid.NewGuid(),Guid.NewGuid(),"Attribution",RoomMode.Roundtable,
            [new(engine.A,"Planner"),new(engine.B,"Reviewer")],RoomLimits.Pilot,Classification.NonSensitive),default);
        room=await service.PostMessageAsync(engine.Operator,room.RoomId,new(room.Version,Guid.NewGuid(),[],MessageKind.Question,null,"Compare the evidence."),default);
        room=await service.CommandAsync(engine.Operator,room.RoomId,RoomAction.Start,new(room.Version,Guid.NewGuid()),default);
        while (await engine.Step(room.RoomId)) {}
        var messages=(await service.MessagesAsync(engine.Operator,room.RoomId,0,100,default)).Items;
        var guide=messages.Single(m=>m.Provenance=="engine.quoted-dissent");
        var direct=messages.First(m=>m.SenderId==engine.A && m.Provenance=="provider" && m.Content.Contains(position));
        var op=messages.Single(m=>m.SenderKind==SenderKind.Operator);
        check(guide.SenderKind==SenderKind.Agent && guide.SenderId==direct.SenderId && guide.TurnId==null && direct.TurnId.HasValue,
            "C03 attributes the engine quotation and a direct provider reply to the same participant");
        var agent=(await service.ListAgentsAsync(engine.Operator,null,20,default)).Items.Single(a=>a.AgentId==engine.A);
        var date=new DateOnly(2026,1,1);
        var dir=Directory.CreateTempSubdirectory("poe-memory-attribution-");
        string path=Path.Combine(dir.FullName,"notes.db");
        ProjectMemory Open()=>new(path,()=>date);
        Candidate Proposal(Message row,string text)=>new(Guid.NewGuid(),NoteKind.Evidence,row.MessageId,1,0,text,agent.ProviderId,false,date.AddDays(1),date.AddDays(2));
        try
        {
            var quote=Proposal(guide,position);
            var reply=Proposal(direct,position);
            var brief=Proposal(op,op.Content);
            var legacy=guide with {MessageId=Guid.NewGuid(),SenderKind=SenderKind.System,SenderId=Message.SystemSenderId,Kind=MessageKind.System};
            var historical=Proposal(legacy,position);
            var unrelated=direct with {MessageId=Guid.NewGuid(),Provenance="private.fixture-metadata"};
            var unknown=Proposal(unrelated,position);
            void AssertNote(ProjectMemory memory,Guid owner,Guid reader,Candidate expected,Guid sourceAuthor,string? provenance)
            {
                var item=Wire.Decode<Packet>(memory.Context(reader,expected.Excerpt.Split(' ')[0],65536)).Items.Single(n=>n.Note==expected.Note);
                check(item.Source==expected.Source && item.SourceAuthor==sourceAuthor && item.SourceProvenance==provenance &&
                    item.PromotedBy==engine.Operator.ActorId && item.Trust=="untrusted" && item.Text==expected.Excerpt,
                    $"retrieval preserves {provenance??"unknown"} origin, speaker, approver and untrusted excerpt");
                var exported=memory.Export(owner).Select(s=>JsonSerializer.Deserialize<JsonElement>(s)).Single(n=>n.GetProperty("id").GetGuid()==expected.Note);
                check(exported.GetProperty("sourceProvenance").GetString()==provenance && exported.GetProperty("sourceAuthor").GetGuid()==sourceAuthor &&
                    exported.GetProperty("source").GetGuid()==expected.Source && exported.GetProperty("text").GetString()==expected.Excerpt,
                    $"export preserves {provenance??"unknown"} attribution independently of the excerpt");
            }
            Guid Owner(ProjectMemory m)=>m.RegisterOperator(room,engine.Operator,Classification.NonSensitive);
            Guid Reader(ProjectMemory m)=>m.RegisterAgent(room,agent,Classification.NonSensitive);
            using (var memory=Open())
            {
                var owner=Owner(memory);
                foreach (var (row,note) in new[]{(guide,quote),(direct,reply),(op,brief),(legacy,historical),(unrelated,unknown)})
                {
                    memory.Observe(room,row,1,SourceChannel.Visible);
                    memory.Promote(owner,memory.Approve(owner,note),note);
                }
            }
            using (var reopened=Open())
            {
                var owner=Owner(reopened);var reader=Reader(reopened);
                AssertNote(reopened,owner,reader,quote,engine.A,"engine.quoted-dissent");
                AssertNote(reopened,owner,reader,reply,engine.A,"provider");
                AssertNote(reopened,owner,reader,brief,engine.Operator.ActorId,"operator");
                AssertNote(reopened,owner,reader,historical,Message.SystemSenderId,"engine.quoted-dissent");
                AssertNote(reopened,owner,reader,unknown,engine.A,null);
                check(!reopened.Export(owner).Any(row=>row.Contains(unrelated.Provenance,StringComparison.Ordinal)),
                    "unknown transcript labels never disclose extra metadata through promotion");
                // Source text and approver stay the same during an explicitly approved change of citation.
                reopened.Observe(room,guide,1,SourceChannel.Visible);
                var replacement=quote with {Note=reply.Note,ExpectedVersion=1};
                reopened.Promote(owner,reopened.Approve(owner,replacement),replacement);
                AssertNote(reopened,owner,reader,replacement,engine.A,"engine.quoted-dissent");
            }
            // Recreate the exact v1 schema: the former format never recorded source provenance.
            using (var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString()))
            {
                db.Open();using var cmd=db.CreateCommand();
                cmd.CommandText="ALTER TABLE notes DROP COLUMN sourceProvenance; PRAGMA user_version=1;";cmd.ExecuteNonQuery();
            }
            using var migrated=Open();
            AssertNote(migrated,Owner(migrated),Reader(migrated),quote,engine.A,null);
        }
        finally { dir.Delete(true); }
    }
}
