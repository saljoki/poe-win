using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;

namespace Poe.Rooms.BoundaryFixture;

// Creates the real package's default-off configuration only on an empty disposable runner.
[SupportedOSPlatform("windows")]
internal sealed class SeatDrillHost : IDisposable
{
    readonly string root;
    CngKey? key;
    X509Certificate2? server,client;
    Process? host;
    HttpClient? http;
    internal string Config=>Path.Combine(root,"rooms","pilot.json");
    internal string Database=>Path.Combine(root,"rooms","data","rooms.sqlite");
    internal string KeyFile {get; private set;}="";
    internal string Pin=>server!.GetCertHashString(HashAlgorithmName.SHA256);
    internal int Port {get; private set;}
    SeatDrillHost(string root)=>this.root=root;

    internal static async Task<SeatDrillHost> Start(string image)
    {
        string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"PoeWin");
        if (Directory.Exists(root) || File.Exists(root)) throw new IOException("Packaged API fixture requires an empty Windows VM.");
        Directory.CreateDirectory(root);
        var fixture=new SeatDrillHost(root);
        try { await fixture.Initialize(image);return fixture; }
        catch { fixture.Dispose();throw; }
    }

    async Task Initialize(string image)
    {
        using var identity=WindowsIdentity.GetCurrent();
        var acl=new DirectorySecurity();acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new FileSystemAccessRule(identity.User!,FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        new DirectoryInfo(Path.GetDirectoryName(Config)!).Create(acl);
        new DirectoryInfo(Path.GetDirectoryName(Database)!).Create(acl);
        using var reserve=new TcpListener(IPAddress.Loopback,0);
        reserve.Start();Port=((IPEndPoint)reserve.LocalEndpoint).Port;reserve.Stop();
        var settings=new CngKeyCreationParameters {Provider=CngProvider.MicrosoftSoftwareKeyStorageProvider,KeyUsage=CngKeyUsages.Signing};
        settings.Parameters.Add(new CngProperty("Length",BitConverter.GetBytes(2048),CngPropertyOptions.None));
        key=CngKey.Create(CngAlgorithm.Rsa,"Poe.Rooms.Test."+Guid.NewGuid().ToString("N"),settings);
        KeyFile=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Microsoft","Crypto","Keys",key.UniqueName!);
        using (var known=File.OpenRead(KeyFile)) Program.Require(known.Length>0,"operator located persistent fixture TLS private key");
        using var rsa=new RSACng(key);
        server=MakeCertificate(true,rsa);
        using (var store=new X509Store(StoreName.My,StoreLocation.CurrentUser)) {store.Open(OpenFlags.ReadWrite);store.Add(server);}
        using var clientRsa=RSA.Create(2048);using var generated=MakeCertificate(false,clientRsa);
        client=X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx),null,X509KeyStorageFlags.UserKeySet);
        File.WriteAllText(Config,JsonSerializer.Serialize(new {Enabled=true,Port,ServerCertificate=Pin,OperatorCertificate=client.GetCertHashString(HashAlgorithmName.SHA256)}));
        host=Process.Start(new ProcessStartInfo(image,"rooms"){UseShellExecute=false,WorkingDirectory=AppContext.BaseDirectory,CreateNoWindow=true})
            ??throw new IOException("No packaged host handle");
        var handler=new SocketsHttpHandler {UseProxy=false,AllowAutoRedirect=false};
        handler.SslOptions.ClientCertificates=new(){client};
        handler.SslOptions.CertificateChainPolicy=new X509ChainPolicy {TrustMode=X509ChainTrustMode.CustomRootTrust,RevocationMode=X509RevocationMode.NoCheck};
        handler.SslOptions.CertificateChainPolicy.CustomTrustStore.Add(server);
        http=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(5)};
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string last="none";
        while(!timeout.IsCancellationRequested)
        {
            if(host.HasExited)throw new InvalidOperationException("Packaged Rooms host exit "+host.ExitCode);
            try {await Healthy();Program.Require(true,"authenticated operator reached the packaged Rooms API");return;}
            catch(HttpRequestException e){last=$"{e.HttpRequestError}/{e.GetBaseException().HResult:X8}";}
            catch(TaskCanceledException){last="connection-timeout";}
            await Task.Delay(200);
        }
        throw new IOException("Packaged Rooms API readiness timed out ("+last+")");
    }

    static X509Certificate2 MakeCertificate(bool isServer,RSA rsa)
    {
        var request=new CertificateRequest(isServer?"CN=Rooms disposable seat server":"CN=Rooms disposable seat client",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature,true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection {new(isServer?"1.3.6.1.5.5.7.3.1":"1.3.6.1.5.5.7.3.2")},true));
        var san=new SubjectAlternativeNameBuilder();san.AddIpAddress(IPAddress.Loopback);request.CertificateExtensions.Add(san.Build());
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
    }

    internal async Task Healthy()
    {
        using var doc=JsonDocument.Parse(await http!.GetByteArrayAsync($"https://127.0.0.1:{Port}/api/v1/collaboration/agents"));
        if(doc.RootElement.GetProperty("data").GetProperty("items").GetArrayLength()!=2)throw new InvalidDataException("Authenticated operator lost Rooms API access");
    }

    public void Dispose()
    {
        if(host!=null){if(!host.HasExited){host.Kill();host.WaitForExit();}host.Dispose();}
        http?.Dispose();client?.Dispose();
        if(server!=null){using var store=new X509Store(StoreName.My,StoreLocation.CurrentUser);store.Open(OpenFlags.ReadWrite);store.Remove(server);server.Dispose();}
        if(key!=null){key.Delete();key.Dispose();}
        string data=Path.GetDirectoryName(Database)!;
        if(Directory.Exists(data)){
            foreach(string name in new[]{"rooms.sqlite","rooms.sqlite-shm","rooms.sqlite-wal","rooms.sqlite-journal","rooms.lock"})File.Delete(Path.Combine(data,name));
            Directory.Delete(data);
        }
        if(Directory.Exists(Path.GetDirectoryName(Config))){File.Delete(Config);Directory.Delete(Path.GetDirectoryName(Config)!);}
        Directory.Delete(root);
    }
}
