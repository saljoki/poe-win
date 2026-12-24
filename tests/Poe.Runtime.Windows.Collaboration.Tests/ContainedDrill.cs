using Poe.Contracts;
using Poe.Providers;
using Poe.Providers.Google;
using Poe.Providers.Grok;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

// What a drill turn needs to know about its seat, whichever launcher it goes through. No secret is in either seat.
internal sealed record DrillSeat(WindowsSeat? Native,ContainedSeat? Contained)
{
    internal string Name=>Native?.Family.ToString()??Contained!.Provider.ToString();
    internal Guid AgentId=>Native?.AgentId??Contained!.AgentId;
    internal string Executable=>Native?.Executable??Contained!.Executable;
    internal SeatLimits Limits=>Native?.Limits??Contained!.Limits;
}

// The digests of the staged stand-in, which take the place of the pin a reviewed commit would compile in.
internal sealed record ContainedEnrollment(string HostSid,ContainedSeat Seat,string Sha256,string Sha512)
{
    internal IContainedClient Client()=>new PinnedClient(Seat.Provider,Sha256,Sha512);
}

// The package's own launch checks against a pin of the checks' own. Nothing outside these checks starts a contained client.
internal sealed class PinnedClient(NativeSeatProvider provider,string sha256,string sha512) : IContainedClient
{
    internal const string Model="stand-in-model";
    public IContainedPlan? Prepare(string executable,string home,string turnDirectory,string prompt,out string? refusal)
    {
        if(provider==NativeSeatProvider.Grok)
            return GrokLaunch.Prepare(executable,home,turnDirectory,new GrokClientPin("1.0.0",sha256,Model),out refusal) is {} grok ? new GrokPlan(grok,prompt) : null;
        return AntigravityLaunch.Prepare(executable,home,turnDirectory,prompt,new AntigravityClientPin("1.0.0",sha256,sha512),out refusal) is {} plan
            ? new AntigravityPlan(plan) : null;
    }
}

internal static class ContainedDrill
{
    // The Antigravity adapter takes its one reviewed model and no other.
    internal static ContainedSeat Seat(NativeSeatProvider provider,string sid,string executable,DateTimeOffset consent)=>new(provider,Guid.NewGuid(),Guid.NewGuid(),
        provider==NativeSeatProvider.Antigravity?AntigravityInvocation.Model:"fixture-model",sid,executable,consent,new());

    // The seat's own adapter in front of the launcher, on its fixture route, as a room would call it.
    internal static IProviderAdapter Adapter(ContainedSeat seat,ITurnLauncher launcher,TimeProvider? clock=null,ISeatUsageHold? hold=null)
    {
        var registration=new AgentRegistration(seat.AgentId,seat.ProviderId,seat.ModelId,[Capability.StructuredResponse],"fixture."+seat.Name,true,Entitlement.Permitted);
        return seat.Provider==NativeSeatProvider.Grok
            ? new GrokAdapter(registration,room=>new GrokRoomPolicy(room,true,true),launcher,clock,hold is null?null:new NativeSeats.GrokHoldView(hold))
            : new AntigravityAdapter(registration,room=>new AntigravityRoomPolicy(room,true,true),launcher,clock,hold is null?null:new NativeSeats.AntigravityHoldView(hold));
    }

    internal static string Role(string mode)=>mode switch {"complete"=>ContainedStandIn.Complete,"orphan" or "held-folder"=>ContainedStandIn.Orphan,"tool-call"=>ContainedStandIn.Tool,
        "ignored-cancel"=>ContainedStandIn.Deaf,"ignored-tool-call"=>ContainedStandIn.DeafTool,_=>ContainedStandIn.Hold};

    internal static (TurnStatus Status,string? Code) Expected(ContainedSeat seat,string mode)=>mode switch {
        "complete" or "orphan"=>(TurnStatus.Success,null),
        "tool-call"=>(TurnStatus.Failed,seat.Provider==NativeSeatProvider.Grok?GrokAcp.ToolCall:AntigravityTranscript.ToolCall),
        "cancel"=>(TurnStatus.Cancelled,null),
        "deadline"=>(TurnStatus.TimedOut,null),
        // Grok was asked to stop and never said that it had. Its tree is gone, but what it used is not known.
        "ignored-cancel"=>(TurnStatus.Unknown,"grok.cancel-unconfirmed"),
        "ignored-tool-call"=>(TurnStatus.Unknown,GrokAcp.ToolCall),
        _=>throw new ArgumentOutOfRangeException(nameof(mode))};
}
