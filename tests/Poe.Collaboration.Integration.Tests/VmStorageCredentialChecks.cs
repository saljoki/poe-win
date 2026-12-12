using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using PoeWin;

internal static class VmStorageCredentialChecks
{
    internal static readonly Guid PrincipalId = new("6b4c31b4-d468-44b3-aba7-bc83de4d630a");

    sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Utc = DateTimeOffset.UnixEpoch.AddDays(30000);
        internal long Ticks;
        public override DateTimeOffset GetUtcNow() => Utc;
        public override long GetTimestamp() => Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        internal void Advance(TimeSpan interval)
        {
            Utc += interval;
            Ticks += interval.Ticks;
        }
    }

    sealed class Identity(Clock clock, Guid availablePrincipal) : HttpMessageHandler
    {
        internal int Calls;
        internal Func<object?> Expiry = () => clock.Utc.AddHours(1).ToUnixTimeSeconds().ToString();
        internal TaskCompletionSource? Hold;
        internal bool Fail;
        internal Func<int, string> Bearer = n => "fixture-" + n;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            int sequence = Interlocked.Increment(ref Calls);
            var expected = "http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01" +
                "&resource=https%3A%2F%2Fstorage.azure.com%2F&object_id=" + availablePrincipal.ToString("D");
            if (request.RequestUri?.AbsoluteUri != expected) return new(HttpStatusCode.BadRequest);
            if (Hold is { } hold) await hold.Task.WaitAsync(cancellation);
            if (Fail) return new(HttpStatusCode.ServiceUnavailable);
            var fields = new Dictionary<string, object>
            {
                ["resource"] = "https://storage.azure.com/", ["token_type"] = "Bearer",
                ["access_token"] = Bearer(sequence)
            };
            if (Expiry() is { } expiry) fields["expires_on"] = expiry;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(fields) };
        }
    }

    static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }

    static void Refuses(Func<string> read, string name)
    {
        try { read(); }
        catch (InvalidOperationException e) when (e.Message == "Independent project memory witness unavailable or changed.")
        { Check(true, name); return; }
        throw new InvalidOperationException("Expected refusal: " + name);
    }

    internal static void CheckHostSelector(ProjectMemoryDeployment deployment)
    {
        // Inspect the actual factory without contacting IMDS or Storage.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var factoryType = typeof(Func<ProjectMemoryDeployment, AzureBlobMemoryWitness>);
        var factory = typeof(ProjectMemoryOperations).GetFields(flags).Single(f => f.FieldType == factoryType);
        var open = (Func<ProjectMemoryDeployment, AzureBlobMemoryWitness>)factory.GetValue(ProjectMemoryOperations.AzureVm)!;
        using var witness = open(deployment);
        var token = (Delegate)typeof(AzureBlobMemoryWitness).GetField("getAccessToken", flags)!.GetValue(witness)!;
        var endpoint = typeof(AzureBlobMemoryWitness.VmStorageCredential).GetField("tokenEndpoint", flags)!;
        Check(((Uri)endpoint.GetValue(token.Target)!).Query.EndsWith("&object_id=" + deployment.SystemAssignedPrincipalId.ToString("D"),
            StringComparison.Ordinal), "host requests the enrollment principal rather than the VM ID");
    }

    internal static void Run()
    {
        const string scope = AzureBlobMemoryWitness.TokenScope;
        using var firstVm = AzureBlobMemoryWitness.ForAzureVm("poefixture", "witness-check", Guid.NewGuid(), PrincipalId);
        var nextPrincipal = Guid.NewGuid();
        using var nextVm = AzureBlobMemoryWitness.ForAzureVm("poefixture", "witness-check", Guid.NewGuid(), nextPrincipal);
        var credentialField = typeof(AzureBlobMemoryWitness).GetField("getAccessToken", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var firstTarget = ((Delegate)credentialField.GetValue(firstVm)!).Target;
        var nextTarget = ((Delegate)credentialField.GetValue(nextVm)!).Target;
        Check(firstTarget is AzureBlobMemoryWitness.VmStorageCredential && nextTarget is AzureBlobMemoryWitness.VmStorageCredential &&
            !ReferenceEquals(firstTarget, nextTarget), "production VM enrollments each own a distinct in-memory storage credential");
        var endpoint = typeof(AzureBlobMemoryWitness.VmStorageCredential).GetField("tokenEndpoint", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Check(((Uri)endpoint.GetValue(firstTarget)!).Query.EndsWith("&object_id=" + PrincipalId.ToString("D"), StringComparison.Ordinal) &&
            ((Uri)endpoint.GetValue(nextTarget)!).Query.EndsWith("&object_id=" + nextPrincipal.ToString("D"), StringComparison.Ordinal),
            "the production witness factory binds each token endpoint to its independently supplied principal");

        var clock = new Clock();
        var identity = new Identity(clock, PrincipalId);
        using var http = new HttpClient(identity);
        var source = new AzureBlobMemoryWitness.VmStorageCredential(http, clock, PrincipalId);
        string Get() => source.GetAsync(scope, default).GetAwaiter().GetResult();
        Check(Get() == "fixture-1", "VM identity fetches the first storage token");
        clock.Advance(TimeSpan.FromMinutes(55) - TimeSpan.FromSeconds(1));
        Check(Get() == "fixture-1" && identity.Calls == 1, "VM storage token is reused up to the refresh boundary");
        Refuses(() => source.GetAsync("other", default).GetAwaiter().GetResult(), "warm VM token cannot serve a different scope");
        Check(identity.Calls == 1, "wrong scope on a warm VM token sends no metadata request");

        clock.Advance(TimeSpan.FromSeconds(1));
        identity.Fail = true;
        Refuses(Get, "refresh failure at the five-minute boundary cannot return the old VM token");
        identity.Fail = false;
        identity.Expiry = () => clock.Utc.AddHours(1).ToUnixTimeSeconds();
        Check(Get() == "fixture-3" && Get() == "fixture-3", "successful numeric IMDS expiry replaces the old VM token");
        clock.Ticks += TimeSpan.FromMinutes(55).Ticks;
        Check(Get() == "fixture-4", "monotonic age forces VM token refresh while the wall clock is stalled");
        clock.Utc -= TimeSpan.FromMinutes(1);
        Check(Get() == "fixture-5", "a rewound wall clock refreshes the VM token");

        var separate = new AzureBlobMemoryWitness.VmStorageCredential(http, clock, PrincipalId);
        string Other() => separate.GetAsync(scope, default).GetAwaiter().GetResult();
        identity.Expiry = () => null;
        Check(Other() == "fixture-6" && Other() == "fixture-7", "a separate enrollment fetches its own token and an undated token is used once");
        identity.Expiry = () => clock.Utc.AddMinutes(3).ToUnixTimeSeconds();
        Check(Other() == "fixture-8" && Other() == "fixture-9", "a still-valid near-expiry VM token is never cached");
        identity.Expiry = () => clock.Utc.ToUnixTimeSeconds();
        Refuses(Other, "already expired VM token is refused");
        identity.Expiry = () => "invalid";
        Refuses(Other, "malformed VM token expiry is refused");

        clock.Utc += TimeSpan.FromHours(2);
        identity.Expiry = () => clock.Utc.AddHours(1).ToUnixTimeSeconds();
        Check(Get() == "fixture-12", "a forward UTC jump refreshes a VM token even if monotonic time has not advanced");
        identity.Bearer = _ => "bad fixture token";
        Refuses(Other, "an invalid IMDS bearer cannot enter the token cache");
        identity.Bearer = n => "fixture-" + n;
        Check(Other() == "fixture-14" && Other() == "fixture-14", "a corrected IMDS response is fetched and cached after a malformed token");

        var concurrent = new AzureBlobMemoryWitness.VmStorageCredential(http, clock, PrincipalId);
        identity.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = concurrent.GetAsync(scope, default);
        using var cancel = new CancellationTokenSource();
        var cancelled = concurrent.GetAsync(scope, cancel.Token);
        cancel.Cancel();
        try { cancelled.GetAwaiter().GetResult(); throw new InvalidOperationException("Cancelled VM waiter succeeded"); }
        catch (OperationCanceledException) { }
        var second = concurrent.GetAsync(scope, default);
        int beforeRelease = identity.Calls;
        identity.Hold.SetResult();
        Check(first.GetAwaiter().GetResult() == second.GetAwaiter().GetResult() && identity.Calls == beforeRelease &&
            identity.Calls == 15, "concurrent token requests share one refresh and a cancelled waiter cannot interrupt it");

        var expired = new AzureBlobMemoryWitness.VmStorageCredential(http, clock, PrincipalId);
        identity.Expiry = () => clock.Utc.AddSeconds(-1).ToUnixTimeSeconds();
        Refuses(() => expired.GetAsync(scope, default).GetAwaiter().GetResult(), "a past IMDS expiry is refused as well as expiry at the current instant");

        var otherPrincipal = Guid.NewGuid();
        var enrolledIdentity = new Identity(clock, otherPrincipal);
        using var otherHttp = new HttpClient(enrolledIdentity);
        var wrongPrincipal = new AzureBlobMemoryWitness.VmStorageCredential(otherHttp, clock, PrincipalId);
        Refuses(() => wrongPrincipal.GetAsync(scope, default).GetAwaiter().GetResult(),
            "IMDS refuses an unavailable enrolled principal even when another managed identity is present");
        Check(enrolledIdentity.Calls == 1, "a refused principal is never retried using the default VM identity");
        var rightPrincipal = new AzureBlobMemoryWitness.VmStorageCredential(otherHttp, clock, otherPrincipal);
        Check(rightPrincipal.GetAsync(scope, default).GetAwaiter().GetResult() == "fixture-2",
            "the independently enrolled principal selects its own managed identity");
        try
        {
            _ = new AzureBlobMemoryWitness.VmStorageCredential(otherHttp, clock, Guid.Empty);
            throw new InvalidOperationException("VM credential accepted an empty managed identity principal");
        }
        catch (ArgumentException) { Check(enrolledIdentity.Calls == 2, "an empty principal refuses enrollment before IMDS"); }
    }
}
