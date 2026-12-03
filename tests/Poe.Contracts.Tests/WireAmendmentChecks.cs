using System.Collections.Immutable;
using System.Text;
using System.Text.Encodings.Web;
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
        const int cap=16_384;
        check(Wire.MaxTextBytes==cap,"visible text cap is exactly 16,384 canonical JSON string bytes excluding quotes");
        (string Field,Func<string,IContract> Make)[] fields=[
            ("Message.Content",s=>message with {Content=s}),
            ("MessageWrite.Content",s=>write with {Content=s}),
            ("PostMessage.Content",s=>post with {Content=s}),
            ("TurnResult.Answer",s=>result with {Answer=s})
        ];
        foreach (var (field,make) in fields)
            refuses(ErrorCode.InvalidInput,()=>make("a\ud800b").Validate(),field+" rejects malformed UTF-16 before canonical encoding");
        // Known wire widths are independent of the contract validator. Padding supplies the
        // final four bytes for repeated emoji (12) and U+0001 (6), which do not divide the cap.
        foreach (var (name,unit,width) in new[]{
            ("letters","a",1), ("Urdu","اردو",8), ("CJK","中文",6), ("punctuation","<'+\"",5),
            ("quote","\"",2), ("emoji","😀",12), ("U+0001","\u0001",6)})
        {
            string atLimit=string.Concat(Enumerable.Repeat(unit,cap/width))+new string('x',cap%width);
            int encodedLength=JsonEncodedText.Encode(atLimit,JavaScriptEncoder.UnsafeRelaxedJsonEscaping).EncodedUtf8Bytes.Length;
            check(encodedLength==cap,name+" boundary fixture has exactly 16,384 encoded bytes excluding JSON quotes");
            var single=request.Context with {Messages=[message with {Content=atLimit}]};
            check(SnapshotSize(single)<=20_480,"one full "+name+" message and its snapshot metadata fit in 20,480 bytes");
            foreach (var (field,make) in fields)
            {
                make(atLimit).Validate();
                check(true,field+" accepts exactly 16,384 canonical bytes of "+name);
                refuses(ErrorCode.TooLarge,()=>make(atLimit+"x").Validate(),field+" rejects exactly 16,385 canonical bytes of "+name);
                if (name is "quote" or "emoji" or "U+0001")
                    refuses(ErrorCode.TooLarge,()=>make(atLimit+unit).Validate(),field+" rejects one extra "+name+" unit after 16,384 encoded bytes");
            }
            if (name is "quote" or "emoji" or "U+0001")
            {
                string raw=string.Concat(Enumerable.Repeat(unit,cap/Encoding.UTF8.GetByteCount(unit)));
                check(Encoding.UTF8.GetByteCount(raw)==cap,name+" raw-size fixture contains exactly 16,384 UTF-8 bytes");
                foreach (var (field,make) in fields)
                    refuses(ErrorCode.TooLarge,()=>make(raw).Validate(),field+" rejects 16,384 raw UTF-8 bytes of "+name);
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
