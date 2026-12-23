using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PoeWin;

public sealed record TelegramConfig(string Token, string Chat)
{
    public override string ToString() => "TelegramConfig { Chat = " + Chat + " }"; // never print the token
}

// Best-effort Telegram alerts (Linux Poe §7.3/§7.4). The bot token is machine-DPAPI
// protected in the SYSTEM-only state directory. A send never throws: an alert that fails
// must not stop the job that raised it. Messages carry only Poe's own fixed text, spec
// paths (validated by the queue) and PR URLs; never agent output.
public sealed class Notifier
{
    public const int MaxText = 3500;
    readonly string state;
    readonly HttpMessageHandler? handler;
    readonly TelegramConfig? fixedConfig;
    public Notifier(string state, HttpMessageHandler? handler = null, TelegramConfig? config = null)
    { this.state = state; this.handler = handler; fixedConfig = config; }

    public static bool Valid(TelegramConfig c) =>
        Regex.IsMatch(c.Token, @"\A[0-9]{5,16}:[A-Za-z0-9_-]{30,64}\z") &&
        Regex.IsMatch(c.Chat, @"\A(?:-?[0-9]{1,20}|@[A-Za-z][A-Za-z0-9_]{4,31})\z");

    TelegramConfig? Load()
    {
        if (fixedConfig != null) return fixedConfig;
        string path = Path.Combine(state, "telegram.dpapi");
        if (!OperatingSystem.IsWindows() || !File.Exists(path)) return null;
        byte[] plain = Unprotect(File.ReadAllBytes(path));
        try { return JsonSerializer.Deserialize<TelegramConfig>(plain) ?? throw new InvalidDataException("Empty Telegram configuration"); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    // DPAPI through crypt32 directly, so the payload needs no extra assembly.
    [StructLayout(LayoutKind.Sequential)] struct Blob { public int Size; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true)]
    static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    static extern bool CryptProtectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);
    // Machine scope: an elevated operator stores what the Rooms host account later reads.
    internal static byte[] Protect(byte[] clear)
    {
        var handle = GCHandle.Alloc(clear, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Size = clear.Length, Data = handle.AddrOfPinnedObject() };
            const int UiForbidden = 0x1, LocalMachine = 0x4;
            if (!CryptProtectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden | LocalMachine, out var output))
                throw new CryptographicException(Marshal.GetLastWin32Error());
            try
            {
                var cipher = new byte[output.Size];
                Marshal.Copy(output.Data, cipher, 0, output.Size);
                return cipher;
            }
            finally { LocalFree(output.Data); }
        }
        finally { handle.Free(); }
    }
    internal static byte[] Unprotect(byte[] cipher)
    {
        var handle = GCHandle.Alloc(cipher, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Size = cipher.Length, Data = handle.AddrOfPinnedObject() };
            const int UiForbidden = 0x1;
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out var output))
                throw new CryptographicException(Marshal.GetLastWin32Error());
            try
            {
                var plain = new byte[output.Size];
                Marshal.Copy(output.Data, plain, 0, output.Size);
                unsafe { new Span<byte>((void*)output.Data, output.Size).Clear(); }
                return plain;
            }
            finally { LocalFree(output.Data); }
        }
        finally { handle.Free(); }
    }

    public bool Send(string text)
    {
        bool telegram = SendTelegram(text);
        string dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(state))!, "whatsapp");
        if (!File.Exists(Path.Combine(state,"chat.sid"))) return telegram;
        try
        {
            bool sent = WhatsApp.Send(WhatsApp.Key(dir), WhatsApp.Status(dir)?.creator, text, handler);
            if (!sent) Console.Error.WriteLine("WhatsApp alert not delivered");
            return sent || telegram;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("WhatsApp alert not sent: " + ex.GetType().Name);
            return telegram;
        }
    }

    bool SendTelegram(string text)
    {
        try
        {
            var config = Load();
            if (config == null) return false;
            if (!Valid(config)) throw new InvalidDataException("Invalid Telegram configuration");
            if (text.Length > MaxText) text = text[..MaxText] + "…";
            using var http = handler == null ? new HttpClient() : new HttpClient(handler, false);
            http.Timeout = TimeSpan.FromSeconds(8);
            using var response = http.PostAsJsonAsync($"https://api.telegram.org/bot{config.Token}/sendMessage",
                new { chat_id = config.Chat, text = "Poe (Windows): " + text, link_preview_options = new { is_disabled = true } }).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode) throw new HttpRequestException("Telegram returned " + (int)response.StatusCode);
            return true;
        }
        catch (Exception ex)
        {
            // Never echo the URL: it contains the bot token.
            Console.Error.WriteLine("Telegram alert not sent: " + ex.GetType().Name);
            return false;
        }
    }
}
