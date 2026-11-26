using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PoeWin;

public sealed record TelegramConfig(string Token, string Chat);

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
        byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.LocalMachine);
        try { return JsonSerializer.Deserialize<TelegramConfig>(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public bool Send(string text)
    {
        try
        {
            var config = Load();
            if (config == null) return false;
            if (!Valid(config)) throw new InvalidDataException("Invalid Telegram configuration");
            if (text.Length > MaxText) text = text[..MaxText] + "…";
            using var http = handler == null ? new HttpClient() : new HttpClient(handler, false);
            http.Timeout = TimeSpan.FromSeconds(15);
            using var response = http.PostAsJsonAsync($"https://api.telegram.org/bot{config.Token}/sendMessage",
                new { chat_id = config.Chat, text = "Poe (Windows): " + text, disable_web_page_preview = true }).GetAwaiter().GetResult();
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
