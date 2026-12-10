using System.Net;
using System.Text;
using Poe.Collaboration.Channels;

// An in-memory HTTP provider. It never opens a socket: every request is answered from a per-method script, and an
// unscripted request fails the check that made it. Requests are recorded with their method, URI, headers and body.
internal sealed class FakeHttp : HttpMessageHandler
{
    internal sealed record Seen(HttpMethod Method, Uri Uri, string Body, string? ContentType, IReadOnlyDictionary<string, string> Headers)
    {
        // The last path segment: getMe, getUpdates, sendMessage, updates, messages, statuses.
        public string Name => Uri.AbsolutePath[(Uri.AbsolutePath.LastIndexOf('/') + 1)..];
    }

    readonly object gate = new();
    readonly Dictionary<string, Queue<Func<CancellationToken, Task<HttpResponseMessage>>>> script = new(StringComparer.Ordinal);
    readonly List<Seen> seen = [];
    public int Unscripted;

    public IReadOnlyList<Seen> Requests { get { lock (gate) return [.. seen]; } }
    public int Count(string name) { lock (gate) return seen.Count(s => s.Name == name); }
    public void Clear() { lock (gate) { seen.Clear(); script.Clear(); Unscripted = 0; } }

    public FakeHttp On(string name, Func<CancellationToken, Task<HttpResponseMessage>> reply)
    {
        lock (gate)
        {
            if (!script.TryGetValue(name, out var queue)) script[name] = queue = new();
            queue.Enqueue(reply);
        }
        return this;
    }

    public FakeHttp On(string name, int status, string body, Action<HttpResponseMessage>? tweak = null) =>
        On(name, _ => Task.FromResult(Response(status, body, tweak)));

    public FakeHttp Hang(string name) => On(name, async ct => { await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); });
    public FakeHttp Throw(string name, Exception e) => On(name, _ => Task.FromException<HttpResponseMessage>(e));

    internal static HttpResponseMessage Response(int status, string body, Action<HttpResponseMessage>? tweak = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status);
        if (status != 204) response.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        tweak?.Invoke(response);
        return response;
    }

    // A streamed body with no Content-Length, so only the reader's own cap can stop it.
    internal static HttpResponseMessage Streamed(int status, string body)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StreamContent(new Unseekable(Encoding.UTF8.GetBytes(body))) };
        response.Content.Headers.ContentLength = null;
        return response;
    }

    sealed class Unseekable(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        var item = new Seen(request.Method, request.RequestUri!, body, request.Content?.Headers.ContentType?.ToString(), headers);
        Func<CancellationToken, Task<HttpResponseMessage>>? reply;
        lock (gate)
        {
            seen.Add(item);
            reply = script.TryGetValue(item.Name, out var queue) && queue.TryDequeue(out var next) ? next : null;
            if (reply is null) Unscripted++;
        }
        if (reply is null) throw new InvalidOperationException("unscripted request");
        return await reply(cancellationToken);
    }
}

// The host's protected credential store, in memory. It counts reads so a check can prove a credential is read per request.
internal sealed class MemorySecrets : IChannelSecretStore
{
    readonly Dictionary<string, string> values = new(StringComparer.Ordinal);
    public int Reads;
    public bool Fail;
    public Exception? FailWith;
    // Called with the read count before each read: lets a check change the store between two reads with no await between.
    public Action<int>? OnRead;
    public ChannelSecret? Read(ChannelSecretName name)
    {
        Reads++;
        OnRead?.Invoke(Reads);
        if (FailWith is { } e) throw e;
        if (Fail) throw new IOException("synthetic secret store outage");
        lock (values) return values.TryGetValue(name.Name, out var v) ? new ChannelSecret(v) : null;
    }
    public void Write(ChannelSecretName name, ChannelSecret secret)
    {
        byte[] bytes = secret.ExportUtf8();
        try { lock (values) values[name.Name] = Encoding.UTF8.GetString(bytes); }
        finally { Array.Clear(bytes); }
    }
    public bool Delete(ChannelSecretName name) { lock (values) return values.Remove(name.Name); }
    public void Put(ChannelSecretName name, string value) { lock (values) values[name.Name] = value; }
}
