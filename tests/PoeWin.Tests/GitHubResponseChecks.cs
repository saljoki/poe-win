using System.Net;
using PoeWin;

internal static class GitHubResponseChecks
{
    sealed class FixedResponse(HttpStatusCode status,string? header,string? value) : HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request,CancellationToken token)
        {
            var response=new HttpResponseMessage(status);
            if (header!=null) response.Headers.Add(header,value!);
            return response;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token) =>
            Task.FromResult(Send(request,token));
    }

    internal static void Run(Action<bool,string> check)
    {
        var target=new Target("fixture/repo","main",["src"],@"C:\Tools\test.exe",[]);
        void Expect(HttpStatusCode status,string? header,string? value,Action<GitHubRepository> read,Type expected,string name)
        {
            using var http=new HttpClient(new FixedResponse(status,header,value));
            try { read(new GitHubRepository(http,target)); }
            catch(HttpRequestException ex)
            {
                check(ex.GetType()==expected,name);
                return;
            }
            throw new Exception("Missing GitHub failure: "+name);
        }
        Expect(HttpStatusCode.Forbidden,"X-RateLimit-Remaining","0",r=>r.VerifyAccess(),typeof(GitHubRateLimit),
            "exhausted GitHub quota on repository preflight is recognized");
        Expect(HttpStatusCode.Forbidden,"Retry-After","20",r=>r.Snapshot("main"),typeof(GitHubRateLimit),
            "GitHub backoff during a resource operation is recognized");
        Expect(HttpStatusCode.TooManyRequests,null,null,r=>r.VerifyAccess(),typeof(GitHubRateLimit),
            "GitHub 429 is recognized without a header");
        Expect(HttpStatusCode.Forbidden,"X-RateLimit-Remaining","3",r=>r.Snapshot("main"),typeof(RepositoryUnavailable),
            "a non-throttled GitHub permission refusal remains a repository access issue");
        Expect(HttpStatusCode.NotFound,null,null,r=>r.VerifyAccess(),typeof(RepositoryUnavailable),
            "a missing repository is distinguished from a missing resource");
        Expect(HttpStatusCode.NotFound,null,null,r=>r.Snapshot("main"),typeof(HttpRequestException),
            "a missing base branch is an ordinary repository operation failure");
        using var missing=new HttpClient(new FixedResponse(HttpStatusCode.NotFound,null,null));
        var repository=new GitHubRepository(missing,target);
        var entry=new QueueEntry("repo","fixture","specs/example.md",new string('a',40),DateTimeOffset.UnixEpoch);
        check(!repository.SpecCurrent(entry),"a deliberately optional missing spec still resolves as absent");
    }
}
