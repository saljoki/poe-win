using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Poe.Collaboration.Channels;

// An in-memory transport for one enrolled account. It cannot reach Telegram, WhatsApp or any network.
internal sealed class FakeTransport(ChatChannel channel, string account, bool live = false) : IChannelTransport
{
    readonly object gate = new();
    readonly Queue<InboundEvent> inbox = new();
    readonly List<(string To, string Text)> sent = [];
    public ChatChannel Channel => channel;
    public string Account => account;
    public bool Live => live;
    public volatile bool FailSend, FailReceive, HangReceive, NullBatch, OversizeBatch, LyingBatch, ThrowingBatch, HangingBatch;
    // Valid-looking events a lying batch yields beyond its reported Count.
    public Func<int, byte[]>? LyingEvent;
    public TaskCompletionSource? HangSend;
    public int Receives;

    public void Enqueue(byte[] bytes, bool verified = true) { lock (gate) inbox.Enqueue(new(bytes, verified)); }
    public IReadOnlyList<(string To, string Text)> Sent { get { lock (gate) return [.. sent]; } }

    public async Task<IReadOnlyList<InboundEvent>> ReceiveAsync(CancellationToken cancellation)
    {
        Interlocked.Increment(ref Receives);
        if (FailReceive) throw new IOException("synthetic receive outage");
        // A transport that ignores cancellation entirely.
        if (HangReceive) await new TaskCompletionSource().Task;
        if (NullBatch) return null!;
        if (OversizeBatch) return Enumerable.Repeat(new InboundEvent(new byte[] { 1 }, true), ChannelWorker.MaxBatch + 1).ToList();
        if (LyingBatch) return new Rogue<InboundEvent>(1, () => Enumerable.Range(0, ChannelWorker.MaxBatch + 6).Select(i => new InboundEvent(LyingEvent!(i), true)));
        if (ThrowingBatch) return new Rogue<InboundEvent>(1, Rogue<InboundEvent>.Throwing);
        if (HangingBatch) return new Rogue<InboundEvent>(1, Rogue<InboundEvent>.Hanging);
        var batch = new List<InboundEvent>();
        lock (gate) while (batch.Count < ChannelWorker.MaxBatch && inbox.TryDequeue(out var next)) batch.Add(next);
        if (batch.Count == 0) await Task.Delay(5, cancellation);
        return batch;
    }

    public Task SendAsync(string creator, string text, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (FailSend) throw new IOException("synthetic send outage");
        if (HangSend is { } hang) return hang.Task;
        lock (gate) sent.Add((creator, text));
        return Task.CompletedTask;
    }
}

// A plug-in result that lies: it reports one Count and enumerates something else, or throws, or never finishes.
internal sealed class Rogue<T>(int count, Func<IEnumerable<T>> items) : IReadOnlyList<T>
{
    // Released at the end of the run so no hung enumerator thread outlives the suite.
    internal static readonly SemaphoreSlim Gate = new(0);
    public int Count => count;
    public T this[int index] => throw new NotSupportedException("indexer not offered");
    public IEnumerator<T> GetEnumerator() => items().GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    internal static IEnumerable<T> Throwing()
    {
        yield return default!;
        throw new InvalidOperationException("synthetic enumerator fault");
    }
    internal static IEnumerable<T> Hanging()
    {
        Gate.Wait();
        yield break;
    }
}

// Native-shaped Telegram Bot API updates and WhatsApp inbound messages built from the checked-in fixtures.
internal sealed class Frames(ChatChannel kind, ManualClock clock, string account)
{
    readonly string seed = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", kind.ToString().ToLowerInvariant() + ".json"));
    int next = 5000;
    public string Creator => kind == ChatChannel.Telegram ? "123456789" : "15550102030";
    public Destination Destination => new(kind, account, Creator);

    public (byte[] Bytes, string Key) Make(string text, int? id = null, string? sender = null, long? at = null)
    {
        var obj = JsonNode.Parse(seed)!.AsObject();
        int n = id ?? next++;
        string providerId;
        if (kind == ChatChannel.Telegram)
        {
            var m = obj["message"]!;
            obj["update_id"] = n + 100; m["message_id"] = n; m["date"] = at ?? clock.Now; m["text"] = text;
            if (sender != null) { m["from"]!["id"] = long.Parse(sender); m["chat"]!["id"] = long.Parse(sender); }
            providerId = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        else
        {
            providerId = "wamid.FIXTURE" + n;
            obj["id"] = providerId; obj["timestamp"] = (at ?? clock.Now).ToString(System.Globalization.CultureInfo.InvariantCulture);
            obj["text"]!["body"] = text;
            if (sender != null) obj["from"] = sender;
        }
        string key = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { kind.ToString(), account, Creator, providerId })));
        return (JsonSerializer.SerializeToUtf8Bytes(obj), key);
    }
}
