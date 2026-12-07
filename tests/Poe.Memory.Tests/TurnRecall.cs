using System.Text;
using System.Text.Json;
using Poe.Contracts;
using Poe.Memory;
using static MemoryScenarios.MemoryFixture;

namespace MemoryScenarios;

internal static class TurnRecall
{
    internal static void Run(Action<bool,string> check)
    {
        using var fixture=new MemoryFixture();
        var memory=fixture.Service;
        var room=RoomFor("alpha","room-A",2);
        var grant=new AgentRegistration(Id("alice"),Id("mock-a"),"synthetic",[],"fixture",true,Entitlement.Permitted);
        var owner=fixture.Register(new("alpha","room-A","owner","",2,true));
        Guid agent=memory.RegisterAgent(room,grant,Classification.Restricted);
        Candidate Promote(string name,int level)
        {
            var source=new Source(name,"alpha","room-A",1,name+" witness",SourceChannel.Visible,level);
            fixture.Observe(source);
            var note=new Candidate(Guid.NewGuid(),NoteKind.Evidence,Id(name),1,0,source.Text,grant.ProviderId,false,
                DateOnly.FromDayNumber(10),DateOnly.FromDayNumber(20));
            memory.Promote(owner,memory.Approve(owner,note),note);
            return note;
        }
        var low=Promote("public",0);
        var high=Promote("restricted",2);
        var turn=new TurnRequest(room.RoomId,Guid.NewGuid(),grant.AgentId,1,TurnPurpose.InitialAssessment,room.Mode,"author",
            new([],false,null),DateTimeOffset.UnixEpoch.AddHours(1),[]);
        byte[]? Recall(Guid? session=null,TurnRequest? request=null,Room? current=null,AgentRegistration? registration=null,
            Classification clearance=Classification.Restricted,string query="witness") =>
            memory.ContextForTurn(session??agent,request??turn,current??room,registration??grant,clearance,query);
        Packet Packet(byte[]? bytes)=>Wire.Decode<Packet>(bytes??throw new Exception("Missing memory packet"));
        void Denied(Func<byte[]?> read,string label)
        {
            try { read(); } catch (UnauthorizedAccessException) { check(true,label); return; }
            throw new Exception("Allowed "+label);
        }

        var granted=Packet(Recall());
        check(granted.Items.Count==2 && granted.Items.All(i=>i.Trust=="untrusted") &&
            granted.Items.Any(i=>i.Note==high.Note && i.SourceRoom==room.RoomId) && turn.Context.Messages.IsEmpty,
            "turn recall returns approved, attributed evidence separately from the transcript");
        bool OnlyPublic(byte[]? bytes)=>Packet(bytes).Items is [{ } item] && item.Note==low.Note;
        check(OnlyPublic(Recall(clearance:Classification.NonSensitive)),"a fresh clearance downgrade immediately hides restricted evidence");
        check(OnlyPublic(Recall(current:room with { Classification=Classification.NonSensitive })),"a lower current room classification limits recall");
        var lowHandle=memory.RegisterAgent(room,grant,Classification.NonSensitive);
        check(OnlyPublic(Recall(session:lowHandle)),"new host clearance cannot raise the handle's original grant");

        var otherProject=RoomFor("beta","room-B",2);
        var otherHandle=memory.RegisterAgent(otherProject,grant,Classification.Restricted);
        check(Packet(Recall(session:otherHandle,current:otherProject,request:turn with { RoomId=otherProject.RoomId })).Items.Count==0,
            "a fully authorized turn in a different project cannot recall this project's evidence");
        var otherProvider=grant with { ProviderId=Id("mock-b") };
        var otherSeat=memory.RegisterAgent(room,otherProvider,Classification.Restricted);
        check(Packet(Recall(session:otherSeat,registration:otherProvider)).Items.Count==0,
            "a fully authorized alternate provider cannot recall evidence approved for the original provider");

        Denied(()=>Recall(session:owner),"an operator handle cannot retrieve turn context");
        Denied(()=>Recall(current:room with { ProjectId=Id("beta") }),"a matching room and agent in another project cannot reuse the handle");
        var otherRoom=room with { RoomId=Id("room-B") };
        Denied(()=>Recall(current:otherRoom,request:turn with { RoomId=otherRoom.RoomId }),"a handle cannot follow the same agent into another room");
        Denied(()=>Recall(request:turn with { RoomId=otherRoom.RoomId }),"a turn from another room cannot use the current grant");
        Denied(()=>Recall(request:turn with { AgentId=Id("bob") }),"a different turn agent cannot use the registered agent");
        Denied(()=>Recall(request:turn with { AgentId=Id("bob"),Role="reviewer" },registration:grant with { AgentId=Id("bob") }),
            "another valid participant and turn cannot reuse the grant");
        Denied(()=>Recall(registration:grant with { ProviderId=Id("mock-b") }),"another permitted provider cannot reuse the grant");
        Denied(()=>Recall(registration:grant with { Enabled=false }),"a disabled seat loses recall");
        Denied(()=>Recall(registration:grant with { PolicyStatus=Entitlement.Denied }),"withdrawn provider entitlement denies recall");
        Denied(()=>Recall(current:room with { AllowedProviderIds=[Id("mock-b")] }),"withdrawn room provider permission denies recall");
        Denied(()=>Recall(current:room with { Participants=[new(Id("replacement"),"author"),room.Participants[1]] }),
            "removed room participation denies recall");
        Denied(()=>Recall(current:room with { State=RoomState.Paused }),"a paused room cannot supply a live turn grant");
        Denied(()=>Recall(request:turn with { Role="another role" }),"a changed current role denies a stale turn");
        Denied(()=>Recall(request:turn with { Mode=RoomMode.Debate }),"a different room mode denies a stale turn");
        memory.Revoke(lowHandle);
        Denied(()=>Recall(session:lowHandle),"fresh projections cannot resurrect a revoked handle");

        var limited=room with { Limits=room.Limits with { ContextBytes=32768 } };
        Message Row(long seq,string text)=>new(Guid.NewGuid(),room.RoomId,seq,SenderKind.Operator,Id("owner"),[],
            MessageKind.Question,null,null,DateTimeOffset.UnixEpoch,text,[],"operator",Visibility.Room);
        var first=Row(1,new string('م',8120)+"\"");
        var second=Row(2,"x");
        TurnRequest Filled(int count)=>turn with { Context=new([first,second with { Content="x"+new string('a',count) }],false,null) };
        using var json=JsonDocument.Parse(Wire.Encode(Filled(0).Context));
        int transcriptBytes=Encoding.UTF8.GetByteCount(json.RootElement.GetProperty("data").GetRawText());
        TurnRequest Leaving(int available)=>Filled(limited.Limits.ContextBytes-transcriptBytes-available);
        byte[] expected=memory.Context(agent,"restricted",65536);
        byte[]? At(int available)=>Recall(current:limited,request:Leaving(available),query:"restricted");
        check(At(expected.Length) is {} exact && exact.SequenceEqual(expected),"exact remaining UTF-8 bytes fit the whole untrusted packet");
        var clipped=Packet(At(expected.Length-1));
        check(clipped.Truncated && clipped.Items.Count==0,"one byte less omits the complete snippet");
        int envelope=Wire.Encode(new Packet([],false)).Length;
        check(At(envelope) is {} minimal && minimal.Length<=envelope && Packet(minimal).Truncated &&
            At(envelope-1)==null && At(0)==null,"an empty envelope fits at its boundary; a full transcript gets no memory packet");
        try { At(-1); throw new Exception("Allowed transcript above room limit"); }
        catch (ContractException e) when (e.Code==ErrorCode.TooLarge) { check(true,"an oversized transcript is refused before memory retrieval"); }
    }
}
