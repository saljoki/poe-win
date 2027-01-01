using System.Buffers.Binary;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

public static class RoomPipeFrame
{
    // The caller authenticates the peer before reading and links the turn deadline and disconnect to cancellation.
    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken cancellation) where T : IContract
    {
        cancellation.ThrowIfCancellationRequested();
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, cancellation);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0) throw new ContractException(ErrorCode.InvalidInput);
        if (length > Wire.MaxFrameBytes) throw new ContractException(ErrorCode.TooLarge);
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, cancellation);
        return Wire.Decode<T>(bytes);
    }
}

// A real client is reachable only through a SeatActivation (decision 14). ForEnrolledSeat alone
// keeps refusing with runtime.client_policy_unverified.
public sealed class WindowsTurnLauncher : ITurnLauncher
{
    readonly TimeProvider clock;
    readonly WindowsSeat? seat;
    readonly bool fixture;
    readonly Func<TurnRequest,SeatTools?,CancellationToken,Task<TurnResult>>? broker;
    readonly SeatToolTurn? tools;
    readonly bool toolStandIn;

    public WindowsTurnLauncher(TimeProvider? clock=null) => this.clock=clock??TimeProvider.System;

    WindowsTurnLauncher(WindowsSeat seat,TimeProvider? clock,bool fixture,
        Func<TurnRequest,SeatTools?,CancellationToken,Task<TurnResult>>? broker,SeatToolTurn? tools=null,bool toolStandIn=false) : this(clock)
    {
        seat.Validate(this.clock.GetUtcNow(),fixture);
        this.seat=seat;
        this.fixture=fixture;
        this.broker=broker;
        this.tools=tools;
        this.toolStandIn=toolStandIn;
    }

    public static WindowsTurnLauncher ForEnrolledSeat(WindowsSeat seat,TimeProvider? clock=null) => new(seat,clock,false,null);

    public static NativeAdapter CreateEnrolledAdapter(WindowsSeat seat,AgentRegistration registration,bool paidFallback=false,TimeProvider? clock=null)
    {
        ArgumentNullException.ThrowIfNull(seat);
        var launcher=ForEnrolledSeat(seat,clock);
        return NativeAdapter.ForUnverifiedWindowsSeat(seat.Family,registration,launcher,paidFallback,clock);
    }

    // Decision 15: the host writes a ticket, starts the seat task, authenticates the worker and its image, then sends the turn.
    public static WindowsTurnLauncher ForActivatedSeat(SeatActivation activation,TimeProvider? clock=null) => ForActivatedSeat(activation,clock,null);

    // recorder is given the worker's process before the turn is sent to it. If it throws, the turn is refused and nothing is sent.
    // Portable checks substitute request, to see what the production seat hands over.
    static WindowsTurnLauncher ForActivatedSeat(SeatActivation activation,TimeProvider? clock,SeatLaunchRecorder? recorder,SeatRequest? request=null)
    {
        ArgumentNullException.ThrowIfNull(activation);
        return new(activation.Seat,clock,false,(turn,tools,ct)=>(request??Request)(activation,turn,tools,recorder,ct));
    }

    internal delegate Task<TurnResult> SeatRequest(SeatActivation activation,TurnRequest turn,SeatTools? tools,SeatLaunchRecorder? recorder,CancellationToken ct);

    static Task<TurnResult> Request(SeatActivation activation,TurnRequest turn,SeatTools? tools,SeatLaunchRecorder? recorder,CancellationToken ct)=>
        OperatingSystem.IsWindows()
            ? SeatHost.RequestAsync(activation,turn,tools,recorder,ct)
            : Task.FromResult(Stop(TurnStatus.Denied,"runtime.containment_unverified"));

    public static NativeAdapter CreateActivatedAdapter(SeatActivation activation,AgentRegistration registration,bool paidFallback=false,TimeProvider? clock=null)
    {
        ArgumentNullException.ThrowIfNull(activation);
        return NativeAdapter.ForActivatedWindowsSeat(activation.Seat.Family,registration,ForActivatedSeat(activation,clock),paidFallback,clock);
    }

    internal static NativeAdapter CreateActivatedAdapter(SeatActivation activation,AgentRegistration registration,SeatLaunchRecorder? recorder,TimeProvider? clock,
        SeatRequest? request=null) =>
        NativeAdapter.ForActivatedWindowsSeat(activation.Seat.Family,registration,ForActivatedSeat(activation,clock,recorder,request),false,clock);

    // The activated adapter with the room tools. While SeatTools.LiveApproved is false it offers and accepts none.
    // The host's offline checks give a standIn for the Windows request. It starts no client, so it may have the tools.
    internal static NativeAdapter CreateActivatedAdapter(SeatActivation activation,AgentRegistration registration,SeatToolTurn open,TimeProvider? clock=null,
        Func<TurnRequest,SeatTools?,CancellationToken,Task<TurnResult>>? standIn=null) =>
        NativeAdapter.ForActivatedWindowsSeat(activation.Seat.Family,registration,standIn is null
            ? ForActivatedSeat(activation,clock).WithRoomTools(open)
            : new WindowsTurnLauncher(activation.Seat,clock,false,standIn,open,toolStandIn:true),false,clock,SeatTools.Allowed(standIn!=null));

    internal static WindowsTurnLauncher ForBoundaryDrill(WindowsSeat seat,Func<TurnRequest,SeatTools?,CancellationToken,Task<TurnResult>> broker) =>
        new(seat,null,true,broker??throw new ArgumentNullException(nameof(broker)));

    // Portable checks substitute the Windows request for an activated seat.
    internal static WindowsTurnLauncher ForActivationCheck(SeatActivation activation,Func<TurnRequest,CancellationToken,Task<TurnResult>> broker) =>
        new(activation.Seat,null,false,broker is null?throw new ArgumentNullException(nameof(broker)):(turn,_,ct)=>broker(turn,ct));

    // The same launcher, which opens the room tools for a turn that allows them. It is refused such a turn while SeatTools.LiveApproved is false.
    internal WindowsTurnLauncher WithRoomTools(SeatToolTurn open) => new(seat??throw new InvalidOperationException("Room tools need a seat"),clock,fixture,broker,
        open??throw new ArgumentNullException(nameof(open)));

    internal static TurnResult Stop(TurnStatus status,string code) => new(status,null,null,code,[]);

    // Endings that a stop, a deadline or a late fault must not replace on the way to whoever admitted the launch. After Unknown the client
    // may still be running. A usage limit holds the account: the admitting side records that first, then tells its own caller of the stop.
    internal static bool Kept(TurnStatus status) => status is TurnStatus.Unknown or TurnStatus.UsageLimited;

    public async Task<TurnResult> LaunchAsync(AgentRegistration registration,TurnRequest request,CancellationToken cancellation)
    {
        if (registration is null || request is null) throw new ContractException(ErrorCode.InvalidInput);
        registration.Validate();
        request.Validate();
        if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled,"runtime.cancelled");
        var remaining=request.DeadlineUtc-clock.GetUtcNow();
        if (remaining<=TimeSpan.Zero) return Stop(TurnStatus.TimedOut,"runtime.deadline");
        if (seat is null || !seat.Admits(registration,request,fixture,tools!=null && SeatTools.Allowed(fixture || toolStandIn)))
            return Stop(TurnStatus.Denied,"runtime.containment_unverified");
        if (broker is null) return Stop(TurnStatus.Denied,"runtime.client_policy_unverified");
        if (fixture && !OperatingSystem.IsWindows()) return Stop(TurnStatus.Denied,"runtime.containment_unverified");
        Task<TurnResult> Dispatch(SeatTools? mounted)=>DispatchAsync(clock,request,remaining,(turn,ct)=>broker(turn,mounted,ct),cancellation);
        return request.AllowedCapabilities.Contains(Capability.ReadOnlyTools) ? await WithToolsAsync(tools!,request,Dispatch,cancellation) : await Dispatch(null);
    }

    // Returns a result only after the turn's tools are closed: a token the client repeated in its answer opens nothing by then.
    // Tests call it directly, as they do DispatchAsync.
    internal static async Task<TurnResult> WithToolsAsync(SeatToolTurn open,TurnRequest request,Func<SeatTools,Task<TurnResult>> run,CancellationToken cancellation)
    {
        bool started=false;
        TurnResult? result=null;
        try
        {
            await open(request,async mounted=>{
                if(started)throw new InvalidOperationException("The room tools were opened twice for one turn");
                mounted.Validate();
                started=true;
                result=await run(mounted);
            },cancellation);
        }
        // Nothing was sent to the seat, or the seat has finished and its tools may still be open. An error of the run itself is not caught.
        catch(Exception) when(!started || result!=null)
        {
            if(result is null)return cancellation.IsCancellationRequested ? Stop(TurnStatus.Cancelled,"runtime.cancelled") : Stop(TurnStatus.Denied,"runtime.tools_unavailable");
            return Kept(result.Status) ? result : Stop(TurnStatus.Failed,"runtime.tools_not_closed");
        }
        return result??Stop(TurnStatus.Denied,"runtime.tools_unavailable");
    }

    // Maps a broker outcome against caller cancellation and the turn deadline. It is reached only
    // after every LaunchAsync guard has passed; tests call it directly with a stand-in broker.
    internal static async Task<TurnResult> DispatchAsync(TimeProvider clock,TurnRequest request,TimeSpan remaining,
        Func<TurnRequest,CancellationToken,Task<TurnResult>> broker,CancellationToken cancellation)
    {
        var bound=TimeSpan.FromSeconds(RoomLimits.Pilot.TurnTimeoutSeconds);
        using var deadline=new CancellationTokenSource(remaining<bound?remaining:bound,clock);
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(cancellation,deadline.Token);
        TurnResult result;
        try { result=await broker(request,linked.Token); }
        catch(OperationCanceledException) when(linked.IsCancellationRequested)
        {
            // The broker handles ambiguous writes by returning Unknown; a thrown cancellation
            // on this path means the request was never sent.
            return cancellation.IsCancellationRequested ? Stop(TurnStatus.Cancelled,"runtime.cancelled") : Stop(TurnStatus.TimedOut,"runtime.deadline");
        }
        result.Validate();
        if(Kept(result.Status)) return result;
        if(cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled,"runtime.cancelled");
        if(deadline.IsCancellationRequested || request.DeadlineUtc<=clock.GetUtcNow()) return Stop(TurnStatus.TimedOut,"runtime.deadline");
        return result;
    }
}
