using System.Text;
using System.Threading.Channels;

namespace AdditionalProviderFixtures;

// HTTP/1.1 peer on an in-memory duplex stream. It makes response bytes available only after the
// complete request arrives, so the test can inspect which bytes crossed the connection.
internal sealed class LocalHttpStream(Func<string,string?> reply, bool readable=true, bool writable=true) : Stream
{
    readonly Channel<byte[]> responses = Channel.CreateUnbounded<byte[]>();
    readonly MemoryStream pending = new();
    ReadOnlyMemory<byte> current;
    public List<string> Requests { get; } = [];
    public bool Closed { get; private set; }
    public override bool CanRead => readable && !Closed;
    public override bool CanWrite => writable && !Closed;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> bytes)
    {
        pending.Write(bytes);
        var wire = Encoding.UTF8.GetString(pending.GetBuffer(),0,(int)pending.Length);
        var headerEnd = wire.IndexOf("\r\n\r\n",StringComparison.Ordinal);
        if (headerEnd < 0) return;
        if (wire.StartsWith("POST",StringComparison.Ordinal))
        {
            var headers = wire[..headerEnd].Split("\r\n");
            var length = headers.SingleOrDefault(s => s.StartsWith("Content-Length:",StringComparison.OrdinalIgnoreCase));
            if (length != null && Encoding.UTF8.GetByteCount(wire[(headerEnd+4)..]) < int.Parse(length.Split(':')[1])) return;
            if (length == null && !wire.EndsWith("0\r\n\r\n",StringComparison.Ordinal)) return;
        }
        Requests.Add(wire);
        pending.SetLength(0);
        var data = reply(wire);
        if (data != null) responses.Writer.TryWrite(Encoding.UTF8.GetBytes(data));
    }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }
    public override int Read(byte[] buffer,int offset,int count) => ReadAsync(buffer.AsMemory(offset,count)).AsTask().GetAwaiter().GetResult();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation = default)
    {
        if (current.IsEmpty)
        {
            try { current = await responses.Reader.ReadAsync(cancellation); }
            catch(ChannelClosedException) { return 0; }
        }
        int n = Math.Min(current.Length,buffer.Length);
        current[..n].CopyTo(buffer);
        current = current[n..];
        return n;
    }
    protected override void Dispose(bool disposing)
    {
        Closed = true;
        responses.Writer.TryComplete();
        base.Dispose(disposing);
    }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
