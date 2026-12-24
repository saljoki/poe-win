using System.Buffers.Text;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Poe.GitHub.Identity;

// Signs for one app. The private key stays behind this interface: on Windows a non-exportable CNG key or a key vault can
// implement it, and nothing in the broker can ask for the key itself.
public interface IAppKeySigner
{
    // Base64 SubjectPublicKeyInfo of the key it signs with.
    string PublicKey { get; }
    // RSASSA-PKCS1-v1_5 with SHA-256 over the given bytes.
    ValueTask<byte[]> SignAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation);
}

// Supplied by the host from protected storage. Null means the agent has no key, and the broker refuses: there is no other
// credential it would try.
public interface IAppKeyStore
{
    IAppKeySigner? Find(Guid agentId);
}

// A signer over an RSA key the host already opened (RSACng for a non-exportable Windows key).
public sealed class RsaAppKeySigner : IAppKeySigner
{
    readonly RSA key;
    public RsaAppKeySigner(RSA key)
    {
        ArgumentNullException.ThrowIfNull(key);
        this.key = key;
        PublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }

    public string PublicKey { get; }
    public ValueTask<byte[]> SignAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (key) return new(key.SignData(data.Span, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }
    public override string ToString() => nameof(RsaAppKeySigner);
}

// A JWT or installation token. It can be put on a request and nothing else: no property, ToString, debugger view or
// serialiser shows it. A class, not a record, because a record prints its members.
[DebuggerDisplay("[redacted]")]
internal sealed class SecretValue(string value)
{
    readonly string value = value;
    public void Authorise(HttpRequestMessage request) => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", value);
    public override string ToString() => "[redacted]";

    // GitHub's installation tokens are opaque: about 520 characters since October 2026, 40 before. Only what a header can
    // carry and a sane length are checked.
    public static bool Usable(string? token) => token is { Length: >= 20 and <= 4096 } && token.All(c => c is > ' ' and < '\x7f');
}

internal static class AppJwt
{
    // GitHub allows at most ten minutes and recommends dating the token 60 seconds back for clock drift.
    static readonly TimeSpan Backdate = TimeSpan.FromSeconds(60), Life = TimeSpan.FromMinutes(10);

    public static async Task<SecretValue> CreateAsync(Enrolment agent, IAppKeyStore keys, DateTimeOffset now, CancellationToken cancellation)
    {
        IAppKeySigner signer = Open(agent, keys);
        long issued = (now - Backdate).ToUnixTimeSeconds();
        byte[] header = JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" });
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { iat = issued, exp = issued + (long)Life.TotalSeconds, iss = agent.ClientId });
        string unsigned = Base64Url.EncodeToString(header) + "." + Base64Url.EncodeToString(payload);
        byte[] data = System.Text.Encoding.ASCII.GetBytes(unsigned), signature;
        try { signature = await signer.SignAsync(data, cancellation).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception) { throw new Refusal(Codes.KeyFailed); }   // a signer's message may describe the key
        // Checked against the enrolled key, not the signer's word for it, before anything leaves the machine.
        using var enrolled = RSA.Create();
        enrolled.ImportSubjectPublicKeyInfo(Convert.FromBase64String(agent.PublicKey), out _);
        if (signature is null || !enrolled.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw new Refusal(Codes.KeyMismatch);
        return new(unsigned + "." + Base64Url.EncodeToString(signature));
    }

    public static IAppKeySigner Open(Enrolment agent, IAppKeyStore keys)
    {
        IAppKeySigner? signer;
        string? publicKey;
        try { signer = keys.Find(agent.AgentId); publicKey = signer?.PublicKey; }
        catch (Exception) { throw new Refusal(Codes.KeyFailed); }
        if (signer is null) throw new Refusal(Codes.KeyMissing);
        if (publicKey != agent.PublicKey) throw new Refusal(Codes.KeyMismatch);
        return signer;
    }
}
