using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PoeWin;

internal sealed record ChatStatus(string? creator, long? last_poll_at, string? last_error);

internal static class WhatsApp
{
    // Task Scheduler can record a nonzero action result without relaunching
    // it. The foreground supervisor therefore owns the child restart budget.
    internal static int Supervise(Func<uint> launch, Func<TimeSpan> elapsed, Action<TimeSpan> wait, Action exhausted)
    {
        var restarts=new Queue<TimeSpan>();
        while(true)
        {
            uint result;
            try { result=launch(); }
            catch(System.ComponentModel.Win32Exception e) {result=unchecked((uint)e.NativeErrorCode);}
            var now=elapsed();
            while(restarts.Count>0 && now-restarts.Peek()>=TimeSpan.FromMinutes(10)) restarts.Dequeue();
            if(restarts.Count==5)
            {
                exhausted();
                return result==0 ? 1067 : unchecked((int)result);
            }
            wait(TimeSpan.FromSeconds(30));
            restarts.Enqueue(elapsed());
        }
    }

    // Separate this fixed one-byte advisory from the channel's creator and
    // polling receipt. Losing an advisory must not mask the CLI exit status.
    internal static void SetRestartLimit(string dir,bool exhausted)
    {
        try
        {
            using var file=new FileStream(Path.Combine(dir,"restart.status"),FileMode.Open,FileAccess.Write,FileShare.ReadWrite);
            if(file.Length!=1) return;
            file.WriteByte(exhausted?(byte)1:(byte)0);
            file.Flush(true);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) {}
    }

    internal static bool RestartLimited(string dir)
    {
        try
        {
            using var file=OperatorFile.OpenRead(Path.Combine(dir,"restart.status"),FileShare.ReadWrite);
            return file.Length==1 && file.ReadByte()==1;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) {return false;}
    }

    public static int Lease(string directory)
    {
        Directory.CreateDirectory(directory);
        using var file = new FileStream(Path.Combine(directory,"poll.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Console.WriteLine("held");
        Console.Out.Flush();
        Console.ReadLine();
        return 0;
    }

    public static string Key(string directory)
    {
        byte[] plain = Notifier.Unprotect(File.ReadAllBytes(Path.Combine(directory,"key.dpapi")));
        try
        {
            string key = Encoding.UTF8.GetString(plain);
            if (key == "replace-me" || !Regex.IsMatch(key, @"\A[A-Za-z0-9._~+/=-]{8,512}\z"))
                throw new InvalidDataException("Invalid WhatsApp key");
            return key;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static ChatStatus? Status(string dir)
    {
        try
        {
            using var f = OperatorFile.OpenRead(Path.Combine(dir,"status.json"),FileShare.ReadWrite);
            long size = f.Length;
            if (size is 0 or > 512) return null;
            byte[] bytes = new byte[(int)size];
            f.ReadExactly(bytes);
            return JsonSerializer.Deserialize<ChatStatus>(bytes);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    internal static string? Health(ChatStatus? status, long now,bool restartLimited=false) =>
        restartLimited ? "WhatsApp chat restart limit reached" : status?.last_error switch
    {
        "key rejected" => "WhatsApp key rejected",
        "poll conflict (409)" => "WhatsApp poll conflict",
        _ when status?.last_poll_at is not long seen || seen < now-300 || seen > now+120 => "WhatsApp poll stale",
        _ => null
    };

    public static bool Send(string key, string? creator, string text, HttpMessageHandler? handler=null, Action? wait=null)
    {
        if (creator == null || !Regex.IsMatch(creator,@"\Auser:[0-9]{1,32}\z")) return false;
        using var client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect=false }, handler==null);
        client.MaxResponseContentBufferSize = 16 * 1024;
        client.Timeout = TimeSpan.FromSeconds(8);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",key);
        for (int attempt=0; attempt<2; attempt++)
        {
            using var response=client.PostAsJsonAsync("https://api.whatsapp.com/agent/v1/messages",
                new { messaging_product="whatsapp", to=creator, type="text", text=new { body="Poe (Windows): "+text[..Math.Min(text.Length,Notifier.MaxText)] } }).GetAwaiter().GetResult();
            if (response.IsSuccessStatusCode) return true;
            if (attempt==1 || (int)response.StatusCode is not (429 or 503)) return false;
            if ((int)response.StatusCode == 503)
            {
                string body=response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var json=JsonDocument.Parse(body);
                    if (json.RootElement.TryGetProperty("error",out var error) && error.TryGetProperty("code",out var code) &&
                        (!code.TryGetInt32(out var value) || value!=131016)) return false;
                }
            }
            (wait ?? (() => Thread.Sleep(3000)))();
        }
        return false;
    }
}
