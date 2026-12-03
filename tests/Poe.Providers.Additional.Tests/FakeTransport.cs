using Poe.Providers.Additional;
namespace AdditionalProviderFixtures;

internal sealed class FakeTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
    : LocalFixtureTransport
{
    public int Sends { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Sends++;
        return respond(request, token);
    }
}
