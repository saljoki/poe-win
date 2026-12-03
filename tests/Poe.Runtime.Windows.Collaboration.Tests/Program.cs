using System.Buffers.Binary;

namespace Poe.Rooms.BoundaryFixture;

internal static class Program
{
    static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 0) { await PortableChecks(); return 0; }
            if (args is ["--disposable-windows"] && OperatingSystem.IsWindows())
            {
                await WindowsChecks.Run();
                return 0;
            }
            Console.Error.WriteLine("Use no arguments for portable checks. --disposable-windows requires an elevated disposable Windows machine.");
            return 2;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"FAIL {e.GetType().Name}: {e.Message}");
            return 1;
        }
    }

    // Fixture transport only. The frozen contracts and runtime can replace
    // this reader without changing the malformed/fragmented input corpus.
    internal const int FrameLimit = 64 * 1024;
    internal static async Task<byte[]> ReadFrame(Stream stream, CancellationToken cancel)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, cancel);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > FrameLimit) throw new InvalidDataException("Invalid fixture frame length");
        byte[] payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancel);
        return payload;
    }

    static byte[] Frame(int declared, int provided)
    {
        byte[] frame = new byte[4 + provided];
        BinaryPrimitives.WriteInt32LittleEndian(frame, declared);
        return frame;
    }

    sealed class Fragmented(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancel = default) =>
            base.ReadAsync(destination[..Math.Min(3, destination.Length)], cancel);
    }

    static async Task PortableChecks()
    {
        foreach (int size in new[] {1, FrameLimit})
        {
            byte[] frame = Frame(size, size);
            frame[^1] = 123;
            using var stream = new Fragmented(frame);
            byte[] payload = await ReadFrame(stream, CancellationToken.None);
            Require(payload.Length == size && payload[^1] == 123 && stream.Position == frame.Length, "fragmented frame at size " + size);
        }
        foreach (int size in new[] {0, -1, FrameLimit + 1, int.MaxValue})
        {
            using var stream = new Fragmented(Frame(size, 1));
            try { await ReadFrame(stream, CancellationToken.None); }
            catch (InvalidDataException) { Require(stream.Position == 4, "refuse length " + size + " before reading payload"); continue; }
            throw new Exception("Accepted invalid frame length");
        }
        foreach (byte[] bytes in new[] {new byte[3], Frame(4, 3)})
        {
            using var stream = new Fragmented(bytes);
            try { await ReadFrame(stream, CancellationToken.None); }
            catch (EndOfStreamException) { Console.WriteLine("PASS truncated " + (bytes.Length == 3 ? "header" : "body")); continue; }
            throw new Exception("Accepted truncated frame");
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var input = new Fragmented(Frame(1, 1));
        try { await ReadFrame(input, cancelled.Token); }
        catch (OperationCanceledException) { Require(input.Position == 0, "cancelled read consumes no bytes"); return; }
        throw new Exception("Read from a cancelled channel");
    }

    internal static void Require(bool passed, string check)
    {
        if (!passed) throw new InvalidDataException(check);
        Console.WriteLine("PASS " + check);
    }
}
