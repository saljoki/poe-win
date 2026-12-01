using System.Net.Http.Headers;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PoeWin;

internal sealed record ChatStatus(string? creator, long? last_poll_at, string? last_error);

internal static class WhatsApp
{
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

    [DllImport("kernel32", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32", SetLastError=true)]
    static extern uint GetFileType(SafeFileHandle file);
    [DllImport("kernel32", SetLastError=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoHandle info);
    [StructLayout(LayoutKind.Sequential)]
    struct FileInfoHandle
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    static FileStream OpenStatus(string path)
    {
        if (!OperatingSystem.IsWindows()) return File.OpenRead(path);
        // SYSTEM reads a single chat-writable file in an administrator-owned parent.
        // Inspect the object we opened, even if the chat account added a reparse tag.
        var handle=CreateFileW(path,0x80000000,3,IntPtr.Zero,3,0x00200000,IntPtr.Zero);
        if (handle.IsInvalid || GetFileType(handle)!=1 || !GetFileInformationByHandle(handle,out var info) ||
            (info.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory))!=0 || info.Links!=1)
        {
            handle.Dispose();
            throw new IOException("Unsafe or missing chat status file");
        }
        return new FileStream(handle,FileAccess.Read);
    }

    internal static ChatStatus? Status(string dir)
    {
        try
        {
            using var f = OpenStatus(Path.Combine(dir,"status.json"));
            if (f.Length is 0 or > 512) return null;
            byte[] bytes = new byte[(int)f.Length];
            f.ReadExactly(bytes);
            return JsonSerializer.Deserialize<ChatStatus>(bytes);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    internal static string? Health(ChatStatus? status, long now) => status?.last_error switch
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
