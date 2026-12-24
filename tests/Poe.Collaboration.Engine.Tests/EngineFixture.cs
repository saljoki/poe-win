using System.Collections.Immutable;
using Poe.Contracts;
using Poe.Collaboration.Engine;
using Poe.Providers;

namespace EngineScenarios;

// Scenarios use only this driver and frozen DTOs. A host-backed test can supply
// another driver without changing the expectations or exposing store internals.
internal interface IScenarioDriver
{
    IRoomService Service { get; }
    Guid A { get; }
    Guid B { get; }
    Caller Operator { get; }
    IReadOnlyList<TurnRequest> Calls { get; }
    Func<TurnRequest,CancellationToken,Task<TurnResult>> Reply { set; }
    bool Permitted { set; }
    Func<AgentRegistration,AgentRegistration> Discover { set; }
    int FailCompletions { set; }
    bool LoseCompletionAck { set; }
    bool LoseNextTransition { set; }
    void SeedPause(Guid room,string reason);
    Task<bool> Step(Guid room,CancellationToken hostShutdown);
    DateTimeOffset Now { get; }
    void Advance(TimeSpan time);
    void Reopen(bool recover=false);
    Task<bool> Step(Guid room);
    Task<bool> HostStop(Guid room);
    void SeedPrivate(Guid room,string text);
    void ReplayLast(Guid room,bool conflict);
}
internal sealed class ManualClock : TimeProvider
{
    DateTimeOffset utc=DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow()=>utc;
    internal void Advance(TimeSpan time) => utc+=time;
}
internal sealed class Fixture : IScenarioDriver,IRoomPolicy
{
    readonly ManualClock clock=new();
    readonly MemoryStore store;
    readonly AgentRegistration[] agents;
    internal IRoomStore Store => store;
    internal RoomPrompt Prompt {get;}
    RoomService service=null!;
    readonly List<TurnRequest> calls=[];
    public IReadOnlyList<TurnRequest> Calls=>calls;
    public IRoomService Service=>service;
    public Guid A { get; }=Guid.NewGuid();
    public Guid B { get; }=Guid.NewGuid();
    public Caller Operator { get; }=new(Guid.NewGuid());
    public DateTimeOffset Now=>clock.GetUtcNow();
    public bool Permitted { get; set; }=true;
    public Func<AgentRegistration,AgentRegistration> Discover { private get; set; }=a=>a;
    public int FailCompletions { set=>store.FailCompletions=value; }
    public bool LoseCompletionAck { set=>store.LoseCompletionAck=value; }
    internal void SetHeader(Guid room,Func<Room,Room> change)=>store.SetHeader(room,change);
    public bool LoseNextTransition { set=>store.LoseNextTransition=value; }
    public void SeedPause(Guid room,string reason)=>store.SeedPause(room,reason);
    public Func<TurnRequest,CancellationToken,Task<TurnResult>> Reply { private get; set; }=
        (_,_)=>Task.FromResult(new TurnResult(TurnStatus.Success,"answer",null,null,[]));

    public Fixture(int pageSize=RoomApi.MaxPageSize,Func<long,Page<RoomEvent>,Page<RoomEvent>>? readPage=null,Func<string,bool>? hostScreen=null,
        ImmutableArray<Capability>? capabilities=null)
    {
        store=new(clock,pageSize,readPage);
        Prompt=new(hostScreen??(_=>false));
        agents=[..new[]{A,B}.Select(id=>new AgentRegistration(id,Guid.NewGuid(),"fixture",capabilities??[],"offline",true,Entitlement.Permitted))];
        Reopen();
    }
    public Task<bool> Step(Guid room,CancellationToken hostShutdown)=>service.StepAsync(Operator,room,hostShutdown);
    public void Advance(TimeSpan time)=>clock.Advance(time);
    public void Reopen(bool recover=false)
    {
        if (recover) store.RecoverIncompleteAsync(default).GetAwaiter().GetResult();
        service=new(store,this,agents.Select(a=>(a,(IProviderAdapter)new Adapter(a,this))),"pilot-v1",c=>c==Operator,Prompt.ContainsCredential,clock);
    }
    public Task<bool> Step(Guid room)=>service.StepAsync(Operator,room,default);
    internal Task SettlePending()=>service.SettlePendingAsync(Operator,default);
    public Task<bool> HostStop(Guid room)=>service.PauseForHostStopAsync(Operator,room,default);
    public void SeedPrivate(Guid room,string text)=>store.SeedPrivate(room,text);
    public void ReplayLast(Guid room,bool conflict)=>store.ReplayLast(room,conflict);
    sealed class Adapter(AgentRegistration agent,Fixture fixture) : IProviderAdapter
    {
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct)=>Task.FromResult(fixture.Discover(agent));
        public Task<ProviderHealth> HealthAsync(CancellationToken ct)=>Task.FromResult(ProviderHealth.Ready);
        public Task<TurnResult> InvokeAsync(TurnRequest request,CancellationToken ct)
        {
            request.Validate();
            fixture.calls.Add(request);
            return fixture.Reply(request,ct);
        }
    }
    public Task<PolicyDecision> AuthorizeTurnAsync(Caller c,Room r,AgentRegistration a,TurnRequest t,CancellationToken ct) =>
        Task.FromResult(Permitted?PolicyDecision.Permitted:PolicyDecision.Denied);
    public Task<PolicyDecision> AuthorizeToolAsync(Caller c,ToolRequest t,CancellationToken ct)=>Task.FromResult(PolicyDecision.Denied);
}
