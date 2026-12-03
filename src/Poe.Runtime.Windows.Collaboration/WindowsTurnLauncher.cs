using System.Buffers.Binary;
using Poe.Contracts;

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

// A real provider stays disabled until C05 proves and independently reviews all controls on its installed identity.
// This public implementation has no process factory, executable argument, or fallback provider.
public sealed class WindowsTurnLauncher(TimeProvider? clock = null) : ITurnLauncher
{
    public Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation)
    {
        if (registration is null || request is null) throw new ContractException(ErrorCode.InvalidInput);
        registration.Validate();
        request.Validate();
        TurnResult result;
        if (cancellation.IsCancellationRequested)
            result = new(TurnStatus.Cancelled, null, null, "runtime.cancelled", []);
        else if (request.DeadlineUtc <= (clock ?? TimeProvider.System).GetUtcNow())
            result = new(TurnStatus.TimedOut, null, null, "runtime.deadline", []);
        else
            result = new(TurnStatus.Denied, null, null, "runtime.containment_unverified", []);
        return Task.FromResult(result);
    }
}
