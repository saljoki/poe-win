using System.Buffers.Binary;
using Poe.Contracts;

namespace Poe.Runtime.Linux;

internal static class TurnFrame
{
    internal static async Task<T> ReadAsync<T>(Stream source, CancellationToken ct) where T : IContract
    {
        var header = new byte[sizeof(int)];
        await source.ReadExactlyAsync(header, ct);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size <= 0) throw new ContractException(ErrorCode.InvalidInput);
        if (size > Wire.MaxFrameBytes) throw new ContractException(ErrorCode.TooLarge);
        var body = new byte[size];
        await source.ReadExactlyAsync(body, ct);
        return Wire.Decode<T>(body);
    }

    internal static async Task WriteAsync<T>(Stream destination, T value, CancellationToken ct) where T : IContract
    {
        var body = Wire.Encode(value);
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await destination.WriteAsync(header, ct);
        await destination.WriteAsync(body, ct);
        await destination.FlushAsync(ct);
    }
}
