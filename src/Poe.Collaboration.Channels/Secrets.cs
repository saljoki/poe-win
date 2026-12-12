using System.Security.Cryptography;
using System.Text;

namespace Poe.Collaboration.Channels;

// The name under which the host keeps one Rooms transport credential. It names the channel and the nonsecret account,
// never the credential itself, and is distinct from every existing lane's credential (the alert bot, the chat agent).
public sealed record ChannelSecretName(ChatChannel Channel, string Account)
{
    public string Name => "poe-rooms-" + Channel.ToString().ToLowerInvariant() + "-" + Account;

    internal bool Valid() => Enum.IsDefined(Channel) && Account is { Length: >= 1 and <= 128 } &&
        Account.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');
}

/// <summary>
/// One transport credential in memory: a Telegram bot token or a WhatsApp agent API key. It has no value-based equality,
/// formatting or serialization, and Dispose zeroes it. Only this assembly's transports read it, once per request.
/// </summary>
public sealed class ChannelSecret : IDisposable
{
    public const int MaxLength = 1024;
    readonly char[] value;
    bool disposed;

    public ChannelSecret(ReadOnlySpan<char> value)
    {
        // The message never includes the value.
        if (value.Length is 0 or > MaxLength) throw new ArgumentException("A channel credential of 1 to 1024 characters is required");
        this.value = value.ToArray();
    }

    // For an IChannelSecretStore implementation that protects the value at rest. The caller zeroes the array after use.
    public byte[] ExportUtf8()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return Encoding.UTF8.GetBytes(value);
    }

    // Lowercase hex SHA-256 of the UTF-8 value. Used only to recognise a reserved lane's credential or a rejected one.
    public string Digest()
    {
        byte[] bytes = ExportUtf8();
        try { return Convert.ToHexStringLower(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal string Reveal()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return new string(value);
    }

    public override string ToString() => "ChannelSecret(redacted)";

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Array.Clear(value);
    }
}

/// <summary>
/// The host's protected credential store for Rooms transports (C27 implements it; on Windows, machine DPAPI in a
/// directory readable only by SYSTEM, administrators and the Rooms worker identity). It never logs, exports or returns
/// another lane's credential. A transport reads the credential on every request, so Delete is an immediate revocation.
/// </summary>
public interface IChannelSecretStore
{
    // The credential for exactly this name, or null when it is absent, deleted or unreadable.
    ChannelSecret? Read(ChannelSecretName name);
    // Replaces the credential atomically and protects it at rest.
    void Write(ChannelSecretName name, ChannelSecret secret);
    // True when a credential was removed.
    bool Delete(ChannelSecretName name);
}
