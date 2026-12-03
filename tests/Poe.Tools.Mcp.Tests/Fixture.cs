using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Tools.Mcp;

namespace ToolScenarios;

internal sealed class Fixture
{
    internal readonly TurnBinding Binding;
    internal ReadGrant Grant;
    internal readonly ReadGateway Gateway;
    internal readonly McpPeer Peer;
    internal readonly List<ReadAudit> Audit=[];
    internal static readonly string[] Tools=["fixture_read","fixture_search","room_message","room_evidence"];
    internal int Calls;
    internal Func<TurnBinding,ToolRequest,CancellationToken,Task<string?>> Reader=(_,req,_)=>Task.FromResult<string?>("read "+req.Arguments.Single().Value);

    internal Fixture(TurnBinding? binding=null,TimeProvider? time=null)
    {
        Binding=binding??new(new(Guid.NewGuid()),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),"pilot");
        Grant=new(Binding,Classification.NonSensitive,[Capability.ReadOnlyTools],[..Tools]);
        Gateway=new(Binding,()=>Grant, (b,r,ct)=>{Interlocked.Increment(ref Calls);return Reader(b,r,ct);},entry=>{lock(Audit)Audit.Add(entry);},time);
        Peer=new(Gateway);
    }
    internal Task<ToolResult> Call(ToolRequest request)=>Gateway.ExecuteAsync(Binding.Caller,request,default);
    internal ToolRequest Doc()=>Gateway.Bind("fixture_read","path","notes/readme.txt");
}

internal sealed class ManualTime : TimeProvider
{
    public Action? Expire;
    public TimeSpan Due;
    public override ITimer CreateTimer(TimerCallback callback,object? state,TimeSpan due,TimeSpan period)
    {
        Due=due; Expire=()=>callback(state);
        return System.CreateTimer(callback,state,Timeout.InfiniteTimeSpan,Timeout.InfiniteTimeSpan);
    }
}
