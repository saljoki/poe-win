using System.Text;
using System.Text.Json;

namespace Poe.Rooms.ProviderFixtures;

// An oracle for these synthetic examples; real adapter conformance after C01
// must feed the same subprocess observations to the implementation under test.
internal static class Transcript
{
    internal static Program.Observation Read(string provider,string text)
    {
        var failure=new Program.Observation("failed",true);
        try
        {
            string[] lines=text.Split('\n',StringSplitOptions.RemoveEmptyEntries);
            var options=new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 };
            string? answer;
            JsonElement terminal;
            if (provider=="claude")
            {
                if (lines.Length!=1) return failure;
                using var doc=JsonDocument.Parse(lines[0],options);
                terminal=doc.RootElement.Clone();
                if (terminal.GetProperty("type").GetString()!="result" || terminal.GetProperty("subtype").GetString()!="success"
                    || terminal.GetProperty("is_error").GetBoolean()) return failure;
                answer=terminal.GetProperty("result").GetString();
            }
            else
            {
                string[] order=["thread.started","turn.started","item.completed","turn.completed"];
                if (lines.Length!=order.Length) return failure;
                answer=null;
                terminal=default;
                for (int i=0;i<order.Length;i++)
                {
                    using var doc=JsonDocument.Parse(lines[i],options);
                    var row=doc.RootElement;
                    if (row.GetProperty("type").GetString()!=order[i]) return failure;
                    if (order[i]=="item.completed")
                    {
                        var item=row.GetProperty("item");
                        if (item.GetProperty("type").GetString()!="agent_message") return failure;
                        answer=item.GetProperty("text").GetString();
                    }
                    if (order[i]=="turn.completed") terminal=row.Clone();
                }
            }
            if (string.IsNullOrWhiteSpace(answer) || Encoding.UTF8.GetByteCount(answer)>65536) return failure;
            long? input=null,output=null;
            if (terminal.TryGetProperty("usage",out var usage) && usage.ValueKind!=JsonValueKind.Null)
            {
                if (usage.TryGetProperty("input_tokens",out var i) && i.ValueKind!=JsonValueKind.Null) input=i.GetInt64();
                if (usage.TryGetProperty("output_tokens",out var o) && o.ValueKind!=JsonValueKind.Null) output=o.GetInt64();
                if (input is <0 or >9_007_199_254_740_991L || output is <0 or >9_007_199_254_740_991L) return failure;
            }
            return new("success",true,answer,input,output);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        { return failure; }
    }
}
