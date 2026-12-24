using System.Threading.Channels;

namespace Poe.Runtime.Remote.Tests;

// Two connected in-memory streams. Each direction can be held, blocked, cut, truncated or altered, which is everything a
// network can do to the bytes. Nothing here opens a socket.
internal sealed class Duplex
{
    internal readonly Pipe ToWorker = new(), ToHost = new();
    internal readonly Stream Host, Worker;
    internal Duplex()
    {
        Host = new End(ToHost, ToWorker);
        Worker = new End(ToWorker, ToHost);
        ToWorker.OnCut = ToHost.OnCut = Cut;
    }

    // Both directions die and whatever was in flight is lost.
    internal void Cut() { ToWorker.Abort(); ToHost.Abort(); }

    internal sealed class Pipe
    {
        readonly Channel<byte[]> chunks = Channel.CreateUnbounded<byte[]>();
        readonly object gate = new();
        readonly List<byte[]> parked = [];
        readonly CancellationTokenSource aborted = new();
        TaskCompletionSource? blocked;
        byte[] rest = [];
        bool held;
        internal Action? OnCut;
        // Rewrites each written chunk. May drop, repeat, change or reorder.
        internal Func<byte[], IEnumerable<byte[]>>? Tamper;
        // Delivers this many more bytes, then cuts the connection.
        internal long? CutAfter;
        // Ignores the caller's token, like a stream with no cancellation support.
        internal bool Deaf;
        internal long Written { get; private set; }
        // A writer is waiting because of Block.
        internal volatile bool Waiting;

        internal void Hold() { lock (gate) held = true; }
        internal void Release()
        {
            lock (gate)
            {
                held = false;
                foreach (var chunk in parked) chunks.Writer.TryWrite(chunk);
                parked.Clear();
            }
        }
        // Writers wait, as they do when the reader's window is full.
        internal void Block() { lock (gate) blocked = new(TaskCreationOptions.RunContinuationsAsynchronously); }

        internal async Task WriteAsync(byte[] chunk, CancellationToken token)
        {
            Task? wait;
            lock (gate) wait = blocked?.Task;
            if (wait is not null) { Waiting = true; await wait.WaitAsync(Deaf ? CancellationToken.None : token); }
            if (aborted.IsCancellationRequested) throw new IOException("cut");
            bool cut = false;
            lock (gate)
            {
                Written += chunk.Length;
                foreach (var each in Tamper?.Invoke(chunk) ?? [chunk])
                {
                    var part = each;
                    if (CutAfter is { } left)
                    {
                        if (part.Length >= left) { part = part[..(int)left]; cut = true; }
                        CutAfter = left - part.Length;
                    }
                    if (part.Length > 0) { if (held) parked.Add(part); else chunks.Writer.TryWrite(part); }
                    if (cut) break;
                }
            }
            if (cut) { Close(); OnCut!(); throw new IOException("cut"); }
        }

        internal async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
        {
            while (rest.Length == 0)
            {
                try
                {
                    if (Deaf) rest = await chunks.Reader.ReadAsync(CancellationToken.None);
                    else
                    {
                        using var either = CancellationTokenSource.CreateLinkedTokenSource(token, aborted.Token);
                        rest = await chunks.Reader.ReadAsync(either.Token);
                    }
                }
                catch (ChannelClosedException) { return 0; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new IOException("cut"); }
            }
            int count = Math.Min(buffer.Length, rest.Length);
            rest.AsMemory(0, count).CopyTo(buffer);
            rest = rest[count..];
            return count;
        }

        // An orderly end: what was already sent still arrives.
        internal void Close() => chunks.Writer.TryComplete();
        internal void Abort() { Close(); aborted.Cancel(); lock (gate) blocked?.TrySetException(new IOException("cut")); }
    }

    sealed class End(Pipe incoming, Pipe outgoing) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => incoming.ReadAsync(buffer, token);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => incoming.ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => new(outgoing.WriteAsync(buffer.ToArray(), token));
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => outgoing.WriteAsync(buffer.AsSpan(offset, count).ToArray(), token);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { outgoing.Close(); if (!incoming.Deaf) incoming.Abort(); }
    }
}
