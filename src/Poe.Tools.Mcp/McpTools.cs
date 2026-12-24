using System.Text.Json;
using Poe.Contracts;

namespace Poe.Tools.Mcp;

// Definition is the tool's entry in tools/list, name included.
public sealed record McpTool(string Name,object Definition);
public sealed record McpReply(string Text,bool Failed);

// The tools behind one peer. The host makes them for a caller it has already authenticated; nothing about that caller
// comes from MCP.
public interface IMcpTools
{
    string ServerName { get; }
    int MaxFrameBytes { get; }
    // The answer to arguments that do not fit the tool.
    string InvalidCode { get; }
    // What the caller may use now, in ordinal order of name.
    Task<IReadOnlyList<McpTool>> ListAsync(CancellationToken cancellation);
    bool Has(string tool);
    // Null when the arguments do not fit. Nothing runs until the result is called.
    Func<CancellationToken,Task<McpReply>>? Bind(string tool,JsonElement? arguments);
    void Audit(string tool,string code);
}

internal sealed class ReadTools(ReadGateway gateway) : IMcpTools
{
    public string ServerName=>"poe-read-fixture";
    public int MaxFrameBytes=>8192;
    public string InvalidCode=>"read.invalid";
    public bool Has(string tool)=>ReadGateway.Parameters.ContainsKey(tool);
    public void Audit(string tool,string code)=>gateway.Audit(tool,code);

    public Task<IReadOnlyList<McpTool>> ListAsync(CancellationToken cancellation)=>Task.FromResult<IReadOnlyList<McpTool>>([..gateway.List().Select(tool=>{
        var key=ReadGateway.Parameters[tool];
        return new McpTool(tool,new {name=tool,inputSchema=new {type="object",properties=new Dictionary<string,object>{
            [key]=new {type="string",description="Nonempty, at most 256 UTF-8 bytes; no control characters."}},
            required=new[]{key},additionalProperties=false},
            annotations=new {readOnlyHint=true,destructiveHint=false,idempotentHint=true,openWorldHint=false}});
    })]);

    public Func<CancellationToken,Task<McpReply>>? Bind(string tool,JsonElement? arguments)
    {
        var parameter=ReadGateway.Parameters[tool];
        if (arguments is not { } input || !McpPeer.Shape(input,[parameter]) || !McpPeer.String(input,parameter)) return null;
        var request=gateway.Bind(tool,parameter,input.GetProperty(parameter).GetString()!);
        return async cancellation=>{
            var outcome=await gateway.ExecuteAsync(gateway.Binding.Caller,request,cancellation);
            bool failed=outcome.Status!=ToolStatus.Success;
            return new(failed?outcome.DiagnosticCode:outcome.UntrustedOutput??"",failed);
        };
    }
}
