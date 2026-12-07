using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Poe.Memory.Host;

namespace PoeWin;

// C27 enrolls the region's primary endpoint and one distinct blob per control store out of band.
// The credential provider is host-owned. This adapter is never registered by the pilot.
internal sealed class AzureBlobMemoryWitness : IMemoryFreshness, IDisposable
{
    internal const string TokenScope = "https://storage.azure.com/.default";
    const int MaxBytes = 1024;
    readonly Uri blob;
    readonly HttpClient client;
    readonly Func<string, CancellationToken, Task<string>> getAccessToken;
    readonly TimeSpan deadline;

    internal AzureBlobMemoryWitness(string account, string container, Guid slot,
        Func<string, CancellationToken, Task<string>> getAccessToken)
        : this(account, container, slot, getAccessToken, new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false, MaxResponseHeadersLength = 8
        }, TimeSpan.FromSeconds(5)) { }

    internal AzureBlobMemoryWitness(string account, string container, Guid slot,
        Func<string, CancellationToken, Task<string>> getAccessToken, HttpMessageHandler handler, TimeSpan deadline)
    {
        if (!Regex.IsMatch(account, @"\A[a-z0-9]{3,24}\z") || container.Length is < 3 or > 63 ||
            !Regex.IsMatch(container, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z") || slot == Guid.Empty)
            throw new ArgumentException("Invalid memory witness enrollment.");
        if (deadline <= TimeSpan.Zero || deadline > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(deadline));
        this.getAccessToken = getAccessToken ?? throw new ArgumentNullException(nameof(getAccessToken));
        this.deadline = deadline;
        blob = new Uri($"https://{account}.blob.core.windows.net/{container}/{slot:N}.json");
        client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    sealed record Document(int Version, Guid Lineage, long Generation, Guid? ReservationId, string Phase);
    static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false, MaxDepth = 2
    };

    static MemoryCheckpoint Decode(ReadOnlySpan<byte> bytes)
    {
        var doc = JsonSerializer.Deserialize<Document>(bytes, Format);
        if (doc is null || doc.Version != 1) throw Unavailable();
        var phase = doc.Phase switch
        {
            "pending" => MemoryCheckpointPhase.Pending,
            "committed" => MemoryCheckpointPhase.Committed,
            _ => throw Unavailable()
        };
        var checkpoint = new MemoryCheckpoint(doc.Lineage, doc.Generation, doc.ReservationId, phase);
        return checkpoint.IsValid() ? checkpoint : throw Unavailable();
    }

    static InvalidOperationException Unavailable() => new("Independent project memory witness unavailable or changed.");

    async Task<HttpRequestMessage> Request(HttpMethod method, CancellationToken ct)
    {
        var token = await getAccessToken(TokenScope, ct).WaitAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(token) || token.Length > 32768 || !Regex.IsMatch(token, @"\A[A-Za-z0-9._~+/=-]+\z"))
            throw Unavailable();
        var request = new HttpRequestMessage(method, blob);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("x-ms-version", "2023-11-03");
        request.Headers.Add("x-ms-date", DateTimeOffset.UtcNow.ToString("r"));
        return request;
    }

    async Task<(MemoryCheckpoint? Checkpoint, EntityTagHeaderValue? Tag)> ReadCurrent(CancellationToken ct)
    {
        using var request = await Request(HttpMethod.Get, ct).ConfigureAwait(false);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return (null, null);
        var tag = response.Headers.ETag;
        if (response.StatusCode != HttpStatusCode.OK || tag is null || tag.IsWeak || tag.Tag == "*" ||
            response.Content.Headers.ContentLength > MaxBytes) throw Unavailable();
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var bytes = new byte[MaxBytes + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (count > MaxBytes) throw Unavailable();
        return (Decode(bytes.AsSpan(0, count)), tag);
    }

    public MemoryCheckpoint? Read() => WithDeadline(async ct => (await ReadCurrent(ct).ConfigureAwait(false)).Checkpoint);

    public void Advance(MemoryCheckpoint expected, MemoryCheckpoint next)
    {
        if (!expected.CanAdvanceTo(next)) throw Unavailable();
        WithDeadline(async ct =>
        {
            var (actual, tag) = await ReadCurrent(ct).ConfigureAwait(false);
            if (actual != expected || tag is null) throw Unavailable();
            using var request = await Request(HttpMethod.Put, ct).ConfigureAwait(false);
            request.Headers.IfMatch.Add(tag);
            request.Headers.Add("x-ms-blob-type", "BlockBlob");
            request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new Document(1, next.Lineage,
                next.Generation, next.ReservationId, next.Phase == MemoryCheckpointPhase.Pending ? "pending" : "committed"), Format));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.Created) throw Unavailable();
            return true;
        });
    }

    T WithDeadline<T>(Func<CancellationToken, Task<T>> operation)
    {
        using var timer = new CancellationTokenSource(deadline);
        try { return operation(timer.Token).GetAwaiter().GetResult(); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A credential provider or storage response can contain private diagnostic text.
            // C14 closes on failure and reconciles an ambiguous write by reading its reservation.
            throw Unavailable();
        }
    }

    public void Dispose() => client.Dispose();
}
