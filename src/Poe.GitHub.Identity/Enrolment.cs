using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Poe.GitHub.Identity;

[Flags]
public enum AgentRoles { Builder = 1, Reviewer = 2 }

// One agent, one GitHub App, one installation, one repository. AgentId is the actor id the host authenticates; it comes
// from the owner, never from the agent. PublicKey is the app key's public half (base64 SubjectPublicKeyInfo), so a signer
// holding another app's key is caught before anything is sent.
public sealed record Enrolment(
    Guid AgentId,
    long Revision,
    long AppId,
    string ClientId,
    long InstallationId,
    long BotUserId,
    string BotLogin,
    long RepositoryId,
    string Repository,
    PermissionSet Ceiling,
    AgentRoles Roles,
    string PublicKey)
{
    // The same fingerprint GitHub shows beside the key in the app's settings: base64 of the SHA-256 of the public key.
    public string KeyFingerprint => Convert.ToBase64String(SHA256.HashData(Convert.FromBase64String(PublicKey)));

    internal string Owner => Repository[..Repository.IndexOf('/')];

    internal void Validate()
    {
        if (AgentId == Guid.Empty || Revision < 1 || AppId < 1 || InstallationId < 1 || BotUserId < 1 || RepositoryId < 1 ||
            Ceiling is null || Roles == 0 || (Roles & ~(AgentRoles.Builder | AgentRoles.Reviewer)) != 0 ||
            !Names.ClientId(ClientId) || !Names.BotLogin(BotLogin) || !Names.Repository(Repository) || !Names.PublicKey(PublicKey))
            throw new Refusal(Codes.EnrolmentInvalid);
        if (Names.ForbiddenRepository(Repository)) throw new Refusal(Codes.RepositoryForbidden);
    }
}

// Commit metadata for work an agent wrote. It is self-declared by whoever makes the commit: it links the commit to the
// bot's profile and proves nothing. Only the API actor on a pull request, comment or review is authenticated.
public sealed record BotCommitIdentity(string Name, string Email)
{
    public static BotCommitIdentity For(Enrolment enrolment)
    {
        ArgumentNullException.ThrowIfNull(enrolment);
        return new(enrolment.BotLogin, string.Create(CultureInfo.InvariantCulture, $"{enrolment.BotUserId}+{enrolment.BotLogin}@users.noreply.github.com"));
    }
}

internal static class Names
{
    static readonly Regex Client = Exactly("[A-Za-z0-9._-]{8,64}");
    static readonly Regex Bot = Exactly(@"[a-z0-9](?:[a-z0-9-]{0,98}[a-z0-9])?\[bot\]");
    static readonly Regex Repo = Exactly("[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_-][A-Za-z0-9._-]{0,99}");
    // Agent branches only. poe/ belongs to the overnight publisher, which must never find a pull request it did not open.
    static readonly Regex Agent = Exactly("(?:feature|claude|codex|antigravity)/[A-Za-z0-9][A-Za-z0-9._/-]{0,150}");
    static readonly Regex Ref = Exactly("[A-Za-z0-9][A-Za-z0-9._/-]{0,150}");
    static readonly Regex Hex40 = Exactly("[0-9a-f]{40}");
    static readonly Regex Hex64 = Exactly("[0-9a-f]{64}");
    static Regex Exactly(string pattern) => new(@"\A(?:" + pattern + @")\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // A client id is public. A token pasted in its place would be kept in the store.
    public static bool ClientId(string? value) => value is not null && Client.IsMatch(value) && !TextRules.LooksSecret(value);
    public static bool BotLogin(string? value) => value is not null && Bot.IsMatch(value);
    public static bool Sha(string? value) => value is not null && Hex40.IsMatch(value);
    public static bool Digest(string? value) => value is not null && Hex64.IsMatch(value);
    public static bool AgentBranch(string? value) => value is not null && Agent.IsMatch(value) && Segments(value);
    public static bool Branch(string? value) => value is not null && Ref.IsMatch(value) && Segments(value);

    public static bool Repository(string? value) => value is not null && Repo.IsMatch(value) && !value.Contains("..", StringComparison.Ordinal) &&
        !value.EndsWith('.') && !value.EndsWith(".git", StringComparison.OrdinalIgnoreCase);

    // Git's own rules for a ref name, segment by segment.
    static bool Segments(string value) => !value.Contains("..", StringComparison.Ordinal) && value.Split('/').All(part =>
        part.Length > 0 && !part.StartsWith('.') && !part.EndsWith('.') && !part.EndsWith(".lock", StringComparison.OrdinalIgnoreCase));

    // The repositories every other module refuses too (Poe.Connectors, Poe.Engineering.Collaboration).
    public static bool ForbiddenRepository(string value) => value.Equals("saljoki/poe", StringComparison.OrdinalIgnoreCase) ||
        string.Concat(value.Where(char.IsAsciiLetterOrDigit)).Contains("myako", StringComparison.OrdinalIgnoreCase);

    public static bool PublicKey(string? value)
    {
        if (value is null || value.Length > 2048) return false;
        try
        {
            byte[] bytes = Convert.FromBase64String(value);
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(bytes, out int read);
            // One spelling per key: the uniqueness of a key rests on comparing its fingerprint.
            return read == bytes.Length && rsa.KeySize >= 2048 && rsa.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(bytes);
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { return false; }
    }
}

internal static class Digest
{
    // SHA-256 of a JSON array of strings, so no two different lists of fields share a digest.
    public static string Of(string kind, params string?[] fields) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes<string?[]>([kind, .. fields])));

    [return: NotNullIfNotNull(nameof(value))]
    public static string? Text(long? value) => value?.ToString(CultureInfo.InvariantCulture);
    public static bool Same(string? left, string? right) => left is not null && right is not null &&
        CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(left), System.Text.Encoding.UTF8.GetBytes(right));
}
