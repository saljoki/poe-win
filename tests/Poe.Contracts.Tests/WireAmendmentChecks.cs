using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Poe.Contracts;

namespace Poe.Contracts.Tests;

internal static class WireAmendmentChecks
{
    static T Fixture<T>(string name) where T:IContract =>
        Wire.Decode<T>(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures",name+".json")));

    static int SnapshotSize(ContextSnapshot context)
    {
        using var document=JsonDocument.Parse(Wire.Encode(context));
        return Encoding.UTF8.GetByteCount(document.RootElement.GetProperty("data").GetRawText());
    }

    internal static void Run(Action<bool,string> check,Action<ErrorCode,Action,string> refuses)
    {
        var request=Fixture<TurnRequest>("turn-request");
        var message=request.Context.Messages.Single();
        var post=Fixture<PostMessage>("post-message");
        var result=Fixture<TurnResult>("turn-result");
        var write=new MessageWrite(MessageId:message.MessageId,SenderId:message.SenderId,SenderKind:message.SenderKind,
            RecipientIds:message.RecipientIds,Kind:message.Kind,ReplyTo:message.ReplyTo,TurnId:message.TurnId,
            Content:message.Content,Artifacts:message.Artifacts,Provenance:message.Provenance,Visibility:message.Visibility);
        check(Wire.MaxTextBytes==16_384,"visible text cap is exactly 16,384 UTF-8 bytes");
        foreach (var (name,pattern) in new[]{("Urdu","اردو"),("CJK","中文"),("punctuation","<'+\"")})
        {
            int bytes=Encoding.UTF8.GetByteCount(pattern);
            string content=string.Concat(Enumerable.Repeat(pattern,16_384/bytes))+new string('x',16_384%bytes);
            check(Encoding.UTF8.GetByteCount(content)==16_384 &&
                SnapshotSize(request.Context with {Messages=[message with {Content=content}]})<=65_536,
                name+" content of 16,384 UTF-8 bytes fits a whole message in context");
            (string Field,Func<string,IContract> Make)[] fields=[
                ("Message.Content",s=>message with {Content=s}),
                ("MessageWrite.Content",s=>write with {Content=s}),
                ("PostMessage.Content",s=>post with {Content=s}),
                ("TurnResult.Answer",s=>result with {Answer=s})
            ];
            foreach (var (field,make) in fields)
            {
                make(content).Validate();
                check(true,field+" accepts 16,384 UTF-8 bytes of "+name);
                refuses(ErrorCode.TooLarge,()=>make(content+"x").Validate(),field+" rejects 16,385 UTF-8 bytes of "+name);
            }
        }
        // Measure only the serialized context object. Each individual message stays well below its own cap.
        var baseline=request.Context with {
            Messages=Enumerable.Range(1,4).Select(i=>message with {Sequence=i,Content="x"}).ToImmutableArray()
        };
        int padding=65_536-SnapshotSize(baseline);
        var full=baseline with {Messages=baseline.Messages.Select((m,i)=>m with {
            Content=new string('x',1+padding/4+(i<padding%4?1:0)) }).ToImmutableArray()};
        check(SnapshotSize(full)==65_536,"serialized context permits exactly 65,536 bytes including all metadata");
        var overflow=full with {Messages=full.Messages.SetItem(0,full.Messages[0] with {Content=full.Messages[0].Content+"x"})};
        refuses(ErrorCode.TooLarge,overflow.Validate,"serialized context rejects 65,537 bytes even when every message is valid");

        var unicode=Fixture<ToolRequest>("tool-unicode");
        var decision=Fixture<ActionDecision>("decision-unicode");
        // Known answers were independently computed in Python from the ordered compact UTF-8 envelope.
        const string expected="7fc3088905b17daefa92e36df1a15578aaa9dd12c3f9bf9fe9560312086f28f1";
        check(unicode.Arguments["text"]=="éا中😀<>&'+\"\\\n" && unicode.ComputeDigest()==expected && decision.RequestSha256==expected &&
            unicode.RoomId==decision.RoomId && unicode.TurnId==decision.TurnId && unicode.IdempotencyKey==decision.IdempotencyKey,
            "Unicode tool and decision match the independent SHA-256 known answer");
        string encoded=Encoding.UTF8.GetString(Wire.Encode(unicode));
        check(encoded.Contains("""éا中\uD83D\uDE00<>&'+\"\\\n""",StringComparison.Ordinal),
            "canonical encoder preserves BMP letters and HTML-sensitive punctuation and escapes JSON syntax and the surrogate pair");

        refuses(ErrorCode.InvalidInput,()=>(request with {Context=null!}).Validate(),"in-process null turn context raises typed InvalidInput");
        refuses(ErrorCode.InvalidInput,()=>Wire.Encode<TurnRequest>(null!),"null top-level encoding raises typed InvalidInput");
        refuses(ErrorCode.InvalidInput,()=>(unicode with {Arguments=null!}).ComputeDigest(),"null tool arguments raise typed InvalidInput before hashing");
        var invalid=request with {AllowedCapabilities=[Capability.NativeSessionResume]};
        refuses(ErrorCode.InvalidInput,invalid.Validate,"v1 cannot grant native session resume to a turn");
        var registration=Fixture<Inventory<AgentRegistration>>("agents").Items[0] with {Capabilities=[Capability.NativeSessionResume]};
        registration.Validate();
        check(true,"provider registration may advertise reserved native session resume");
        var old=JsonNode.Parse(Wire.Encode(result))!;
        old["data"]!["sessionRef"]="prior-session";
        refuses(ErrorCode.InvalidInput,()=>Wire.Decode<TurnResult>(Encoding.UTF8.GetBytes(old.ToJsonString())),
            "sessionRef is rejected as an unknown TurnResult fixture member");
        var directed=message with {SenderKind=SenderKind.Operator,SenderId=request.AgentId,RecipientIds=[Guid.Parse("00000000-0000-4000-8000-00000000000e")]};
        refuses(ErrorCode.InvalidInput,()=>(request with {Context=request.Context with {Messages=[directed]}}).Validate(),
            "matching an operator sender UUID does not grant an unrelated agent directed content");
    }
}
