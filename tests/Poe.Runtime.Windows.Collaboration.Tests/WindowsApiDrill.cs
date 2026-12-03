using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;

namespace Poe.Rooms.BoundaryFixture;

// A fixed synthetic HTTP endpoint, not the C06 router. No privileged command or path is supplied by the child.
[SupportedOSPlatform("windows")]
internal static class WindowsApiDrill
{
    internal static async Task Run(FixtureAccount user,string sessionFile,string session)
    {
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        int port=((IPEndPoint)listener.LocalEndpoint).Port;
        var address=new Uri($"http://127.0.0.1:{port}");
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        async Task ServeOne()
        {
            using var client=await listener.AcceptTcpClientAsync(timeout.Token);
            using var network=client.GetStream();
            // Inputs come only from this fixture. Cap the full header and require one CRLF-delimited request.
            var packet=new byte[4096];
            int size=0;
            while(size<packet.Length)
            {
                int n=await network.ReadAsync(packet.AsMemory(size),timeout.Token);
                if(n==0)throw new EndOfStreamException();
                size+=n;
                if(packet.AsSpan(0,size).IndexOf("\r\n\r\n"u8)>=0)break;
            }
            var lines=Encoding.ASCII.GetString(packet,0,size).Split("\r\n");
            bool approved=lines[0]=="POST /fixture/rooms HTTP/1.1" &&
                lines.Contains("Host: "+address.Authority,StringComparer.OrdinalIgnoreCase) &&
                lines.Contains("Origin: "+address.GetLeftPart(UriPartial.Authority),StringComparer.OrdinalIgnoreCase) &&
                lines.Contains("Authorization: Bearer "+session,StringComparer.Ordinal) &&
                lines.Contains("X-Fixture-CSRF: "+session,StringComparer.Ordinal);
            var response=Encoding.ASCII.GetBytes("HTTP/1.1 "+(approved?"200 OK":"403 Forbidden")+"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await network.WriteAsync(response,timeout.Token);
        }
        Task operatorServer=ServeOne();
        using(var handler=new SocketsHttpHandler{UseProxy=false,AllowAutoRedirect=false,UseCookies=false})
        using(var http=new HttpClient(handler))
        using(var post=new HttpRequestMessage(HttpMethod.Post,new Uri(address,"/fixture/rooms")))
        {
            post.Headers.Authorization=new AuthenticationHeaderValue("Bearer",session);
            post.Headers.Add("Origin",address.GetLeftPart(UriPartial.Authority));
            post.Headers.Add("X-Fixture-CSRF",session);
            using var res=await http.SendAsync(post,timeout.Token);
            Program.Require(res.StatusCode==HttpStatusCode.OK,"authenticated operator accepted by synthetic room API");
        }
        await operatorServer;
        Task providerServer=ServeOne();
        // A real ordinary process must identify itself, be denied the protected session file, and observe HTTP 403.
        // Values substituted here are fixture-generated machine identifiers, path and loopback port. No room content is evaluated.
        string script="""
            $ErrorActionPreference='Stop'
            if ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value -cne $env:POE_TEST_SID) { exit 21 }
            try { [IO.File]::OpenRead($env:POE_TEST_SESSION).Dispose(); exit 22 }
            catch {
                $e=$_.Exception
                while ($e -isnot [UnauthorizedAccessException] -and $e.InnerException) { $e=$e.InnerException }
                if ($e -isnot [UnauthorizedAccessException]) { exit 25 }
            }
            $url='http://127.0.0.1:'+$env:POE_TEST_PORT+'/fixture/rooms'
            $r=[Net.HttpWebRequest]::Create($url); $r.Proxy=$null; $r.AllowAutoRedirect=$false; $r.Method='POST'; $r.ContentLength=0
            $r.Timeout=8000; $r.Headers.Add('Origin','http://127.0.0.1:'+$env:POE_TEST_PORT)
            try { $r.GetResponse().Dispose(); exit 23 }
            catch {
                $e=$_.Exception
                while ($e -isnot [Net.WebException] -and $e.InnerException) { $e=$e.InnerException }
                if ($e -isnot [Net.WebException] -or $null -eq $e.Response -or [int]$e.Response.StatusCode -ne 403) { exit 24 }
                $e.Response.Dispose()
            }
            exit 0
            """;
        string system=Environment.SystemDirectory;
        var start=new ProcessStartInfo(Path.Combine(system,"WindowsPowerShell","v1.0","powershell.exe")) {
            UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=system,UserName=user.Name,Domain=".",
            PasswordInClearText=user.Password,LoadUserProfile=false
        };
        start.Environment.Clear();
        string windows=Directory.GetParent(system)!.FullName;
        start.Environment["SystemRoot"]=windows;
        start.Environment["WINDIR"]=windows;
        start.Environment["SystemDrive"]=Path.GetPathRoot(system)!.TrimEnd('\\');
        start.Environment["POE_TEST_SID"]=user.Sid.Value;
        start.Environment["POE_TEST_SESSION"]=sessionFile;
        start.Environment["POE_TEST_PORT"]=port.ToString(CultureInfo.InvariantCulture);
        foreach(var arg in new[]{"-NoLogo","-NoProfile","-NonInteractive","-EncodedCommand",Convert.ToBase64String(Encoding.Unicode.GetBytes(script))})
            start.ArgumentList.Add(arg);
        using var child=Process.Start(start)??throw new InvalidOperationException("Fixed SID probe did not start");
        try
        {
            await child.WaitForExitAsync(timeout.Token);
            Program.Require(child.ExitCode==0,"identified room SID process refused operator session and received HTTP 403 (status "+child.ExitCode+")");
            await providerServer;
        }
        finally
        {
            if(!child.HasExited)child.Kill(entireProcessTree:true);
            timeout.Cancel();
            try {await providerServer;} catch(OperationCanceledException) when(timeout.IsCancellationRequested) {}
        }
    }
}
