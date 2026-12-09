using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using Poe.Contracts;

namespace Poe.Collaboration.Engine;

/// <summary>One coordinator per leased host. The host authenticates callers and owns the pump.</summary>
public sealed partial class RoomService : IRoomService
{
    readonly IRoomStore store;
    readonly IRoomPolicy policy;
    readonly Func<Caller,bool> authenticated;
    readonly ImmutableDictionary<Guid,(AgentRegistration Registration,IProviderAdapter Adapter)> agents;
    readonly TimeProvider clock;
    readonly Func<string,bool> containsCredential;
    readonly string policyVersion;
    readonly SemaphoreSlim gate=new(1,1);
    readonly Dictionary<Guid,ActiveTurn> activeTurns = [];
    readonly int maxConcurrentRooms;
    readonly bool fixtureOnly;

    public RoomService(IRoomStore store,IRoomPolicy policy,IEnumerable<(AgentRegistration Registration,IProviderAdapter Adapter)> registrations,
        string policyVersion,Func<Caller,bool> authenticated,Func<string,bool> containsCredential,TimeProvider? clock=null)
        : this(store,policy,registrations,policyVersion,authenticated,containsCredential,clock,1,false) { }

    /// <summary>Opts host-enrolled synthetic text fixtures into concurrent dispatch. The store owns durable
    /// admission and resource reservations. The host may call StepAsync concurrently for separately admitted rooms.</summary>
    public static RoomService CreateForFixtureConcurrency(IRoomStore store,IRoomPolicy policy,
        IEnumerable<(AgentRegistration Registration,IProviderAdapter Adapter)> registrations,string policyVersion,
        Func<Caller,bool> authenticated,Func<string,bool> containsCredential,int maxConcurrentRooms,
        Func<Guid,Guid,bool> enrolledSeat,TimeProvider? clock=null)
    {
        ArgumentNullException.ThrowIfNull(enrolledSeat);
        var service = new RoomService(store,policy,registrations,policyVersion,authenticated,containsCredential,clock,maxConcurrentRooms,true);
        if (service.agents.Values.Any(entry => !enrolledSeat(entry.Registration.AgentId,entry.Registration.ProviderId)))
            throw new ContractException(ErrorCode.Denied);
        return service;
    }

    RoomService(IRoomStore store,IRoomPolicy policy,IEnumerable<(AgentRegistration Registration,IProviderAdapter Adapter)> registrations,
        string policyVersion,Func<Caller,bool> authenticated,Func<string,bool> containsCredential,TimeProvider? clock,
        int maxConcurrentRooms,bool fixtureOnly)
    {
        if (maxConcurrentRooms is <1 or >8) throw new ArgumentOutOfRangeException(nameof(maxConcurrentRooms));
        this.maxConcurrentRooms=maxConcurrentRooms;
        this.fixtureOnly=fixtureOnly;
        this.store=store; this.policy=policy; this.authenticated=authenticated;
        this.containsCredential=containsCredential ?? throw new ArgumentNullException(nameof(containsCredential));
        this.policyVersion=policyVersion; this.clock=clock??TimeProvider.System;
        agents=registrations.ToImmutableDictionary(a=>a.Registration.AgentId);
        foreach (var (registration,adapter) in agents.Values)
        {
            registration.Validate();
            ArgumentNullException.ThrowIfNull(adapter);
            if (fixtureOnly && !IsConcurrentFixture(registration)) throw new ContractException(ErrorCode.Denied);
        }
    }

    static bool IsConcurrentFixture(AgentRegistration agent) =>
        agent.ExecutionProfile=="fixture.synthetic" && agent.Enabled && agent.PolicyStatus==Entitlement.Permitted &&
        agent.Capabilities is [Capability.StructuredResponse];

    void Authorize(Caller caller)
    {
        if (caller is null || caller.ActorId==Guid.Empty || !authenticated(caller))
            throw new ContractException(ErrorCode.Unauthorized);
    }
    bool Sensitive(string value)
    {
        try { return containsCredential(value); }
        catch (Exception e) when (e is not OutOfMemoryException) { throw new ContractException(ErrorCode.Unavailable); }
    }

    static MutationIdentity Mutation(Caller caller,Guid key,string operation,IContract input) =>
        new(caller.ActorId,key,operation,Convert.ToHexStringLower(SHA256.HashData(Wire.Encode(input))));

    public Task<Inventory<AgentRegistration>> ListAgentsAsync(Caller caller,Guid? afterId,int limit,CancellationToken cancellation)
    {
        Authorize(caller); cancellation.ThrowIfCancellationRequested(); RoomApi.ValidatePage(0,limit);
        if (afterId==Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        return Task.FromResult(new Inventory<AgentRegistration>([..agents.Values.Select(entry=>entry.Registration)
            .Where(a=>afterId==null || a.AgentId.CompareTo(afterId.Value)>0).OrderBy(a=>a.AgentId).Take(limit)]));
    }
    public Task<Inventory<Room>> ListRoomsAsync(Caller caller,Guid? afterId,int limit,CancellationToken cancellation)
    {
        Authorize(caller); RoomApi.ValidatePage(0,limit);
        if (afterId==Guid.Empty) throw new ContractException(ErrorCode.InvalidInput);
        return store.ListAsync(afterId,limit,cancellation);
    }
    public Task<Room> GetRoomAsync(Caller caller,Guid roomId,CancellationToken cancellation)
    { Authorize(caller); return store.GetAsync(roomId,cancellation); }

    public Task<Room> CreateRoomAsync(Caller caller,CreateRoom input,CancellationToken cancellation)
    {
        Authorize(caller);
        if (input==null) throw new ContractException(ErrorCode.InvalidInput);
        input.Validate();
        if (input.Mode!=RoomMode.Roundtable || input.Classification!=Classification.NonSensitive ||
            input.Participants.Any(p=>!agents.ContainsKey(p.AgentId))) throw new ContractException(ErrorCode.Denied);
        if (Sensitive(input.Title) || input.Participants.Any(p=>Sensitive(p.Role))) throw new ContractException(ErrorCode.Denied);
        var room=new Room(Guid.NewGuid(),input.ProjectId,input.Title,input.Mode,RoomState.Draft,1,clock.GetUtcNow(),
            input.Participants,input.Limits,input.Classification,policyVersion,Visibility.Room,
            [..input.Participants.Select(p=>agents[p.AgentId].Registration.ProviderId).Distinct()]);
        room.Validate();
        return store.CreateAsync(caller,input,room,cancellation);
    }

    public Task<Page<RoomEvent>> EventsAsync(Caller caller,Guid roomId,long after,int limit,CancellationToken cancellation)
    { Authorize(caller); RoomApi.ValidatePage(after,limit); return store.ReadAsync(roomId,after,limit,cancellation); }

    public async Task<Page<Message>> MessagesAsync(Caller caller,Guid roomId,long after,int limit,CancellationToken cancellation)
    {
        var page=await EventsAsync(caller,roomId,after,limit,cancellation);
        return new([..page.Items.Where(e=>e.Message!=null).Select(e=>e.Message!)],page.NextCursor);
    }

    async IAsyncEnumerable<RoomEvent> History(Room room,[EnumeratorCancellation] CancellationToken ct)
    {
        long cursor=0;
        while (cursor<room.Version)
        {
            var page=await store.ReadAsync(room.RoomId,cursor,RoomApi.MaxPageSize,ct);
            page.Validate();
            if (page.NextCursor<=cursor || page.Items.Any(e=>e.RoomId!=room.RoomId || e.Sequence<=cursor))
                throw new ContractException(ErrorCode.Unavailable);
            foreach (var item in page.Items)
            {
                if (item.Sequence>room.Version) yield break;
                yield return item;
            }
            cursor=page.NextCursor;
        }
    }

    async Task<bool> HasMessage(Room room,Guid id,CancellationToken ct)
    {
        await foreach (var item in History(room,ct))
            if (item.Message?.MessageId==id) return true;
        return false;
    }

    public async Task<Room> CommandAsync(Caller caller,Guid roomId,RoomAction action,RoomCommand input,CancellationToken cancellation)
    {
        Authorize(caller);
        if (input==null) throw new ContractException(ErrorCode.InvalidInput);
        input.Validate();
        if (!Enum.IsDefined(action)) throw new ContractException(ErrorCode.InvalidInput);
        var id=Mutation(caller,input.IdempotencyKey,action.ToString().ToLowerInvariant(),input);
        await gate.WaitAsync(cancellation);
        try
        {
            var room=await store.GetAsync(roomId,cancellation);
            if (room.Version!=input.ExpectedVersion)
                return await store.AppendAsync(roomId,input.ExpectedVersion,id,[],cancellation);
            var opening=room.State==RoomState.Draft && action==RoomAction.Start;
            bool hasBrief=opening && await Roundtable.AdmitBrief(History(room,cancellation),room.Limits.ContextBytes);
            // The store enforces host occupancy atomically across rooms.
            var change=RoomTransitions.ApplyOperator(room.State,action,hasBrief,false);
            var saved=await store.AppendAsync(roomId,input.ExpectedVersion,id,[change],cancellation);
            if (action!=RoomAction.Start && activeTurns.TryGetValue(roomId,out var turn))
                turn.Interrupt();
            return saved;
        }
        finally { gate.Release(); }
    }
    public async Task<Room> PostMessageAsync(Caller caller,Guid roomId,PostMessage input,CancellationToken cancellation)
    {
        Authorize(caller);
        if (input==null) throw new ContractException(ErrorCode.InvalidInput);
        input.Validate();
        if (Sensitive(input.Content)) throw new ContractException(ErrorCode.Denied);
        var mutation=Mutation(caller,input.IdempotencyKey,"postMessage",input);
        await gate.WaitAsync(cancellation);
        try
        {
            var room=await store.GetAsync(roomId,cancellation);
            if (room.Version!=input.ExpectedVersion)
                return await store.AppendAsync(roomId,input.ExpectedVersion,mutation,[],cancellation);
            RoomTransitions.RequirePost(room.State);
            if (input.RecipientIds.Any(id=>!room.Participants.Any(p=>p.AgentId==id)) ||
                (input.ReplyTo.HasValue && !await HasMessage(room,input.ReplyTo.Value,cancellation)))
                throw new ContractException(ErrorCode.InvalidInput);
            var write=new MessageWrite(Guid.NewGuid(),SenderKind.Operator,caller.ActorId,input.RecipientIds,input.Kind,
                input.ReplyTo,null,input.Content,[],"operator",input.RecipientIds.IsEmpty?Visibility.Room:Visibility.Recipients);
            write.Validate();
            return await store.AppendAsync(roomId,input.ExpectedVersion,mutation,[write],cancellation);
        }
        finally { gate.Release(); }
    }
}
