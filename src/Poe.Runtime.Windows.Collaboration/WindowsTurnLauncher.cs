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
    readonly Func<TurnRequest,CancellationToken,Task<TurnResult>>? broker;

    public WindowsTurnLauncher(TimeProvider? clock=null) => this.clock=clock??TimeProvider.System;

    WindowsTurnLauncher(WindowsSeat seat,TimeProvider? clock,bool fixture,Func<TurnRequest,CancellationToken,Task<TurnResult>>? broker) : this(clock)
    {
        seat.Validate(this.clock.GetUtcNow(),fixture);
        this.seat=seat;
        this.fixture=fixture;
        this.broker=broker;
    }

    public static WindowsTurnLauncher ForEnrolledSeat(WindowsSeat seat,TimeProvider? clock=null) => new(seat,clock,false,null);

    public static NativeAdapter CreateEnrolledAdapter(WindowsSeat seat,AgentRegistration registration,bool paidFallback=false,TimeProvider? clock=null)
    {
        ArgumentNullException.ThrowIfNull(seat);
        var launcher=ForEnrolledSeat(seat,clock);
        return NativeAdapter.ForUnverifiedWindowsSeat(seat.Family,registration,launcher,paidFallback,clock);
    }

    // Decision 15: the host writes a ticket, starts the seat task, authenticates the worker and its image, then sends the turn.
    public static WindowsTurnLauncher ForActivatedSeat(SeatActivation activation,TimeProvider? clock=null)
    {
        ArgumentNullException.ThrowIfNull(activation);
        return new(activation.Seat,clock,false,(turn,ct)=>OperatingSystem.IsWindows()
            ? SeatHost.RequestAsync(activation,turn,ct)
            : Task.FromResult(Stop(TurnStatus.Denied,"runtime.containment_unverified")));
    }

    public static NativeAdapter CreateActivatedAdapter(SeatActivation activation,AgentRegistration registration,bool paidFallback=false,TimeProvider? clock=null)
    {
        ArgumentNullException.ThrowIfNull(activation);
        return NativeAdapter.ForActivatedWindowsSeat(activation.Seat.Family,registration,ForActivatedSeat(activation,clock),paidFallback,clock);
    }

    internal static WindowsTurnLauncher ForBoundaryDrill(WindowsSeat seat,Func<TurnRequest,CancellationToken,Task<TurnResult>> broker) =>
        new(seat,null,true,broker??throw new ArgumentNullException(nameof(broker)));

    // Portable checks substitute the Windows request for an activated seat.
    internal static WindowsTurnLauncher ForActivationCheck(SeatActivation activation,Func<TurnRequest,CancellationToken,Task<TurnResult>> broker) =>
        new(activation.Seat,null,false,broker??throw new ArgumentNullException(nameof(broker)));

    internal static TurnResult Stop(TurnStatus status,string code) => new(status,null,null,code,[]);

    public async Task<TurnResult> LaunchAsync(AgentRegistration registration,TurnRequest request,CancellationToken cancellation)
    {
        if (registration is null || request is null) throw new ContractException(ErrorCode.InvalidInput);
        registration.Validate();
        request.Validate();
        if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled,"runtime.cancelled");
        var remaining=request.DeadlineUtc-clock.GetUtcNow();
        if (remaining<=TimeSpan.Zero) return Stop(TurnStatus.TimedOut,"runtime.deadline");
        if (seat is null || !seat.Admits(registration,request,fixture))
            return Stop(TurnStatus.Denied,"runtime.containment_unverified");
        if (broker is null) return Stop(TurnStatus.Denied,"runtime.client_policy_unverified");
        if (fixture && !OperatingSystem.IsWindows()) return Stop(TurnStatus.Denied,"runtime.containment_unverified");
        return await DispatchAsync(clock,request,remaining,broker,cancellation);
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
        if(result.Status==TurnStatus.Unknown) return result;
        if(cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled,"runtime.cancelled");
        if(deadline.IsCancellationRequested || request.DeadlineUtc<=clock.GetUtcNow()) return Stop(TurnStatus.TimedOut,"runtime.deadline");
        return result;
    }
}
