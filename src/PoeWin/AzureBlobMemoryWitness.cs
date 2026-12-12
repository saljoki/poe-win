using System.Globalization;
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

    MemoryCheckpoint? lastCheckpoint;
    EntityTagHeaderValue? lastTag;
    int busy;
    bool rewound;

    internal static SocketsHttpHandler PrivateTransport() => new()
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false, MaxResponseHeadersLength = 8
    };

    // Optional enrollment for an Azure VM with a system-assigned managed identity.
    // No ambient environment, proxy or alternate authority supplies this credential.
    internal static AzureBlobMemoryWitness ForAzureVm(string account, string container, Guid slot, Guid systemAssignedPrincipalId) =>
        new(account, container, slot, new VmStorageCredential(VmIdentity.Client, TimeProvider.System, systemAssignedPrincipalId).GetAsync);

    static class VmIdentity
    {
        internal static readonly HttpClient Client = new(PrivateTransport()) { Timeout = Timeout.InfiniteTimeSpan };
    }

    // One cache per explicitly enrolled witness. A timed-out caller may leave a refresh in flight.
    internal sealed class VmStorageCredential(HttpClient client, TimeProvider clock, Guid systemAssignedPrincipalId)
    {
        static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);
        const string StorageResource = "https://storage.azure.com/";
        readonly Uri tokenEndpoint = systemAssignedPrincipalId == Guid.Empty
            ? throw new ArgumentException("A managed identity principal must be enrolled.", nameof(systemAssignedPrincipalId))
            : new Uri("http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=" +
                Uri.EscapeDataString(StorageResource) + "&object_id=" + systemAssignedPrincipalId.ToString("D"));
        readonly SemaphoreSlim refresh = new(1, 1);
        string? cached;
        DateTimeOffset issuedAt, refreshAt;
        long issuedTimestamp;

        internal async Task<string> GetAsync(string scope, CancellationToken token)
        {
            if (scope != TokenScope) throw Unavailable();
            await refresh.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var now = clock.GetUtcNow();
                if (cached is not null && now >= issuedAt && now < refreshAt &&
                    clock.GetElapsedTime(issuedTimestamp) < refreshAt - issuedAt)
                    return cached;
                cached = null;
                using var request = new HttpRequestMessage(HttpMethod.Get, tokenEndpoint);
                request.Headers.Add("Metadata", "true");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK) throw Unavailable();
                await response.Content.LoadIntoBufferAsync(65536, token).ConfigureAwait(false);
                using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
                var root = json.RootElement;
                if (root.GetProperty("resource").GetString() != StorageResource || root.GetProperty("token_type").GetString() != "Bearer")
                    throw Unavailable();
                var bearer = ValidToken(root.GetProperty("access_token").GetString());
                token.ThrowIfCancellationRequested();
                if (!root.TryGetProperty("expires_on", out var expiry)) return bearer;

                if (expiry.ValueKind is not (JsonValueKind.Number or JsonValueKind.String) ||
                    !long.TryParse(expiry.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
                    seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds()) throw Unavailable();
                var expiresAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
                now = clock.GetUtcNow();
                if (expiresAt <= now) throw Unavailable();
                if (expiresAt - now > RefreshMargin)
                {
                    issuedAt = now;
                    issuedTimestamp = clock.GetTimestamp();
                    refreshAt = expiresAt - RefreshMargin;
                    cached = bearer;
                }
                return bearer;
            }
            finally { refresh.Release(); }
        }
    }

    internal AzureBlobMemoryWitness(string account, string container, Guid slot,
        Func<string, CancellationToken, Task<string>> getAccessToken)
        : this(account, container, slot, getAccessToken, PrivateTransport(), TimeSpan.FromSeconds(5)) { }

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

    sealed record LegacyDocument(int Version, Guid Lineage, long Generation, Guid? ReservationId, string Phase);
    sealed record Document(int Version, Guid Lineage, long Generation, Guid? ReservationId, string Phase,
        long? PredecessorGeneration, Guid? PredecessorReservationId, Guid? AbandonmentId);
    static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false, MaxDepth = 2
    };

    static MemoryCheckpointPhase DecodePhase(string phase) => phase switch
    {
        "pending" => MemoryCheckpointPhase.Pending,
        "committed" => MemoryCheckpointPhase.Committed,
        _ => throw Unavailable()
    };

    static MemoryCheckpoint Decode(ReadOnlySpan<byte> bytes)
    {
        var root = JsonSerializer.Deserialize<JsonElement>(bytes, Format);
        MemoryCheckpoint checkpoint;
        switch (root.GetProperty("version").GetInt32())
        {
            case 1:
                var legacy = root.Deserialize<LegacyDocument>(Format) ?? throw Unavailable();
                checkpoint = new(legacy.Lineage, legacy.Generation, legacy.ReservationId, DecodePhase(legacy.Phase));
                break;
            case 2:
                var doc = root.Deserialize<Document>(Format) ?? throw Unavailable();
                var phase = DecodePhase(doc.Phase);
                if (phase == MemoryCheckpointPhase.Pending && doc.PredecessorGeneration is null) throw Unavailable();
                checkpoint = new(doc.Lineage, doc.Generation, doc.ReservationId, phase,
                    doc.PredecessorGeneration, doc.PredecessorReservationId, doc.AbandonmentId);
                break;
            default:
                throw Unavailable();
        }
        return checkpoint.IsValid() ? checkpoint : throw Unavailable();
    }

    static InvalidOperationException Unavailable() => new("Independent project memory witness unavailable or changed.");

    static string ValidToken(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 32768 || !Regex.IsMatch(token, @"\A[A-Za-z0-9._~+/=-]+\z"))
            throw Unavailable();
        return token;
    }

    async Task<HttpRequestMessage> Request(HttpMethod method, CancellationToken ct)
    {
        var token = ValidToken(await getAccessToken(TokenScope, ct).WaitAsync(ct).ConfigureAwait(false));
        var request = new HttpRequestMessage(method, blob);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("x-ms-version", "2023-11-03");
        request.Headers.Add("x-ms-date", DateTimeOffset.UtcNow.ToString("r"));
        return request;
    }

    Task<HttpResponseMessage> SendStorageRequest(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    static EntityTagHeaderValue StrongTag(HttpResponseMessage response)
    {
        if (!response.Headers.NonValidated.TryGetValues("ETag", out var values) || values.Count != 1 ||
            !EntityTagHeaderValue.TryParse(values.First(), out var tag) || tag.IsWeak || tag.Tag == "*")
            throw Unavailable();
        return tag;
    }

    async Task<(MemoryCheckpoint? Checkpoint, EntityTagHeaderValue? Tag)> ReadCurrent(CancellationToken ct)
    {
        using var request = await Request(HttpMethod.Get, ct).ConfigureAwait(false);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        using var response = await SendStorageRequest(request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return (null, null);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > MaxBytes) throw Unavailable();
        var tag = StrongTag(response);
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var bytes = new byte[MaxBytes + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (count > MaxBytes) throw Unavailable();
        ct.ThrowIfCancellationRequested();
        var current = Decode(bytes.AsSpan(0, count));
        if (lastCheckpoint is { } prior && (prior.Lineage != current.Lineage || current.Generation < prior.Generation ||
            (current.Generation == prior.Generation && (current == prior ? !tag.Equals(lastTag) : !prior.CanAdvanceTo(current)))))
        {
            // Honest transitions never rewrite an identical checkpoint. Keep the refusal sticky
            // for this live adapter, even if an administrator changes the blob again.
            rewound = true;
            throw Unavailable();
        }
        lastCheckpoint = current;
        lastTag = tag;
        return (current, tag);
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
            request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new Document(2, next.Lineage,
                next.Generation, next.ReservationId, next.Phase == MemoryCheckpointPhase.Pending ? "pending" : "committed",
                next.PredecessorGeneration, next.PredecessorReservationId, next.AbandonmentId), Format));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await SendStorageRequest(request, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.Created) throw Unavailable();
            var writtenTag = StrongTag(response);
            if (writtenTag.Equals(tag)) throw Unavailable();
            // A restored copy of this write has different evidence even before the host's first read-back.
            lastCheckpoint = next;
            lastTag = writtenTag;
            return true;
        });
    }

    T WithDeadline<T>(Func<CancellationToken, Task<T>> operation)
    {
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) throw Unavailable();
        using var timer = new CancellationTokenSource(deadline);
        var cancellation = timer.Token;
        // A misbehaving credential source or handler may block before returning a Task.
        // Limit an adapter to one outstanding operation, including after its caller times out.
        var work = Task.Run(async () =>
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (rewound) throw Unavailable();
                return await operation(cancellation).ConfigureAwait(false);
            }
            finally { Volatile.Write(ref busy, 0); }
        });
        _ = work.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try { return work.WaitAsync(cancellation).GetAwaiter().GetResult(); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A credential provider or storage response can contain private diagnostic text.
            // C14 closes on failure and reconciles an ambiguous write by reading its reservation.
            throw Unavailable();
        }
    }

    public void Dispose() => client.Dispose();
}
