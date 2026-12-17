using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Poe.Providers;

public enum AttendedLoginState { Subscription, SignedOut, Unverified }

// What the vendor's own login probe says, reduced to what an attended seat needs. Plan is a short vendor code; AccountKey is
// a keyed digest of the vendor organisation ID, never the ID itself. Nothing else from the probe output is kept.
public sealed record AttendedLogin(AttendedLoginState State, string? Plan, DateTimeOffset? EndsUtc, string? AccountKey)
{
    internal static readonly AttendedLogin Unverified = new(AttendedLoginState.Unverified, null, null, null);
    internal static readonly AttendedLogin SignedOut = new(AttendedLoginState.SignedOut, null, null, null);
}

// #190: the non-model login probe of an attended seat, run before every turn. docs/collaboration/desktop-providers.md cites the
// sources. Claude Code: `claude auth status --json` prints JSON and exits 0 when logged in, 1 when not (CLI reference). Codex:
// `codex login status` prints one line on stderr and exits 0 for any stored login, API keys included, and 1 when there is
// none (codex-rs/cli/src/login.rs, run_login_status, rust-v0.173.0). Anything else is Unverified and refuses the turn.
public static class AttendedLoginProbe
{
    public const int MaxBytes = 16 * 1024;
    static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 8 };
    static readonly UTF8Encoding Strict = new(false, true);
    static readonly Regex PlanShape = new(@"\A[a-z][a-z0-9_]{0,31}\z", RegexOptions.CultureInvariant);
    static readonly Regex Instant = new(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|[+-][0-9]{2}:[0-9]{2})\z",
        RegexOptions.CultureInvariant);
    static readonly Regex OrgShape =new(@"\A[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z", RegexOptions.CultureInvariant);

    // Fields that name a credential, or a sign-in that the client may use in place of the subscription (the documented
    // credential order puts profiles and keys above /login). Any of them present and not false refuses; apiKeySource may
    // also be the exact word "none", which is how the client reports that no key is in use.
    internal static readonly string[] ClaudeRefusedFields =
        ["apiKeySource", "consoleProfileSignInOffered", "gatewaySignInOffered", "hybridSignInOffered", "forcedLoginMethod", "allowedProviders"];

    public static IReadOnlyList<string> Arguments(NativeFamily family) => family switch {
        NativeFamily.Claude => ["auth", "status", "--json"],
        NativeFamily.Codex => ["login", "status"],
        _ => throw new ArgumentOutOfRangeException(nameof(family))
    };

    // accountKeySecret keys the organisation digest, so the digest cannot be linked across seats or host runs.
    public static AttendedLogin Read(NativeFamily family, int exitCode, ReadOnlySpan<byte> stdout, ReadOnlySpan<byte> stderr,
        bool overflow, ReadOnlySpan<byte> accountKeySecret)
    {
        if (overflow || stdout.Length > MaxBytes || stderr.Length > MaxBytes) return AttendedLogin.Unverified;
        string output, error;
        try { output = Strict.GetString(stdout); error = Strict.GetString(stderr); }
        catch (DecoderFallbackException) { return AttendedLogin.Unverified; }
        return family switch {
            NativeFamily.Claude => Claude(exitCode, output, accountKeySecret),
            NativeFamily.Codex => Codex(exitCode, output, error),
            _ => AttendedLogin.Unverified
        };
    }

    static AttendedLogin Claude(int exitCode, string output, ReadOnlySpan<byte> secret)
    {
        if (exitCode is not (0 or 1)) return AttendedLogin.Unverified;
        try
        {
            using var document = JsonDocument.Parse(output, Options);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("loggedIn", out var loggedIn) ||
                loggedIn.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return AttendedLogin.Unverified;
            if (exitCode == 1) return loggedIn.GetBoolean() ? AttendedLogin.Unverified : AttendedLogin.SignedOut;
            if (!loggedIn.GetBoolean()) return AttendedLogin.Unverified;
            if (Text(root, "authMethod") != "claude.ai" || Text(root, "apiProvider") != "firstParty") return AttendedLogin.Unverified;
            foreach (var name in ClaudeRefusedFields)
                if (root.TryGetProperty(name, out var field) && field.ValueKind is not (JsonValueKind.False or JsonValueKind.Null) &&
                    !(name == "apiKeySource" && field.ValueKind == JsonValueKind.String && field.ValueEquals("none")))
                    return AttendedLogin.Unverified;
            if (Text(root, "subscriptionType") is not { } plan || !PlanShape.IsMatch(plan)) return AttendedLogin.Unverified;
            if (Text(root, "orgId") is not { } org || !OrgShape.IsMatch(org) || secret.Length < 16) return AttendedLogin.Unverified;
            // From v2.1.318 the field is present: a time, or null when the client does not know. Unknown is not enough.
            if (Text(root, "loginExpiresAt") is not { } ends || !Instant.IsMatch(ends) ||
                !DateTimeOffset.TryParse(ends, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var endsUtc))
                return AttendedLogin.Unverified;
            var key = Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(org.ToLowerInvariant()))).ToLowerInvariant();
            return new(AttendedLoginState.Subscription, plan, endsUtc.ToUniversalTime(), key);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        { return AttendedLogin.Unverified; }
    }

    static string? Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // The whole of stderr must be the one line; stdout must be empty. An API-key login prints a masked key on its line, which
    // this never keeps or repeats.
    static AttendedLogin Codex(int exitCode, string output, string error)
    {
        if (output.Length != 0) return AttendedLogin.Unverified;
        string line = error.EndsWith("\r\n", StringComparison.Ordinal) ? error[..^2] : error.EndsWith('\n') ? error[..^1] : error;
        if (line.Contains('\n') || line.Contains('\r')) return AttendedLogin.Unverified;
        if (exitCode == 0 && line == "Logged in using ChatGPT") return new(AttendedLoginState.Subscription, "chatgpt", null, null);
        if (exitCode == 1 && line == "Not logged in") return AttendedLogin.SignedOut;
        return AttendedLogin.Unverified;
    }
}
