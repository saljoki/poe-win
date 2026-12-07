using System.Net;
using System.Net.Http.Json;
using Poe.Providers.Additional;
namespace AdditionalProviderFixtures;

internal sealed class FakeTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond,
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? inventory=null)
    : LocalFixtureTransport
{
    public int Sends { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Sends++;
        if (request.Method!=HttpMethod.Get) return respond(request, token);
        if (inventory!=null) return inventory(request, token);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {Content=JsonContent.Create(new {
            models=new[]{new {name=LocalProvider.Model,model=LocalProvider.Model,digest=new string('a',64)}}
        })});
    }
}
