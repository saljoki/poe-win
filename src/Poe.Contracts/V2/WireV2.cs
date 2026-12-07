using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Poe.Contracts.V2;

// A v2 contract value. Requires is the set of capabilities a reader must understand to interpret this value safely;
// it is derived from the value itself, written into the envelope, and checked against the reader's supported set.
public interface IContractV2 : IContract
{
    ImmutableArray<string> Requires { get; }
}

// Namespaced capability codes. They are strings rather than an enum so that a reader can name, and refuse, a
// capability it does not know. Sets are canonical: sorted by ordinal, distinct.
public static class Capabilities
{
    public const string TurnText = "turn.text", TurnStructured = "turn.structured", TurnStream = "turn.stream",
        ToolsRead = "tools.read", ToolsWrite = "tools.write", MemoryProjectRead = "memory.project.read",
        MemoryPersonalRead = "memory.personal.read", SessionResume = "session.resume", ArtifactsRead = "artifacts.read",
        ParticipantsN = "rooms.participants.n", LimitsExtended = "rooms.limits.extended", StrategiesV2 = "rooms.strategies",
        // Aligned with C28 (#136): exporting an artifact out of Poe, delegating a bounded sub-task to a peer, and network
        // egress to a named destination. Each is its own capability; none is implied by a read capability.
        ArtifactsExport = "artifacts.export", Delegation = "rooms.delegation", NetworkEgress = "network.egress";
    public const int MaxSet = 16;

    // Everything this contract version defines. A reader that implements all of v2.0 supports exactly these.
    public static readonly ImmutableArray<string> Defined = [ArtifactsExport, ArtifactsRead, MemoryPersonalRead, MemoryProjectRead, NetworkEgress,
        Delegation, LimitsExtended, ParticipantsN, StrategiesV2, SessionResume, ToolsRead, ToolsWrite, TurnStream, TurnStructured, TurnText];

    static readonly Regex Shape = new(@"\A[a-z][a-z0-9-]*(\.[a-z][a-z0-9-]*)+\z", RegexOptions.CultureInvariant);

    internal static void Code(string code)
    {
        Check.Require(code is { Length: > 2 and <= 64 } && Shape.IsMatch(code));
    }

    internal static void Set(ImmutableArray<string> set, int max = MaxSet)
    {
        Check.List(set, max);
        foreach (string code in set) Code(code);
        for (int i = 1; i < set.Length; i++) Check.Require(string.CompareOrdinal(set[i - 1], set[i]) < 0);
    }

    public static ImmutableArray<string> Canonical(IEnumerable<string> codes) => [.. codes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
}

// The v2 boundary. The envelope is { schemaVersion: 2, data: { requires: [...], value: {...} } }. The top level keeps
// exactly v1's two members, so the unchanged v1 reader reaches its version check and refuses every v2 frame with
// UnsupportedVersion rather than InvalidInput.
public static class WireV2
{
    public const int Version = 2;
    sealed record Envelope<T>(int SchemaVersion, Body<T> Data);
    sealed record Body<T>(ImmutableArray<string> Requires, T Value);

    public static byte[] Encode<T>(T value) where T : IContractV2
    {
        if (value is null) throw new ContractException(ErrorCode.InvalidInput);
        value.Validate();
        var requires = value.Requires;
        Capabilities.Set(requires);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope<object>(Version, new Body<object>(requires, value)), Wire.Options);
        if (bytes.Length > Wire.MaxFrameBytes) throw new ContractException(ErrorCode.TooLarge);
        return bytes;
    }

    // supported: the capabilities this reader implements. A frame that requires anything else is refused before its
    // data is interpreted. The declared requirement must equal what the data actually needs, so a writer cannot hide one.
    public static T Decode<T>(ReadOnlySpan<byte> bytes, IReadOnlySet<string> supported) where T : IContractV2
    {
        ArgumentNullException.ThrowIfNull(supported);
        if (bytes.Length > Wire.MaxFrameBytes) throw new ContractException(ErrorCode.TooLarge);
        // The version decides first, so a v1 or future frame is reported as UnsupportedVersion rather than as a shape error.
        if (WireVersion.Peek(bytes) != Version) throw new ContractException(ErrorCode.UnsupportedVersion);
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope<JsonElement>>(bytes, Wire.Options) ?? throw new ContractException(ErrorCode.InvalidInput);
            if (envelope.SchemaVersion != Version) throw new ContractException(ErrorCode.UnsupportedVersion);
            var body = envelope.Data ?? throw new ContractException(ErrorCode.InvalidInput);
            Capabilities.Set(body.Requires);
            if (body.Requires.Any(code => !supported.Contains(code))) throw new ContractException(ErrorCode.UnsupportedCapability);
            Check.Require(body.Value.ValueKind == JsonValueKind.Object);
            var value = body.Value.Deserialize<T>(Wire.Options) ?? throw new ContractException(ErrorCode.InvalidInput);
            value.Validate();
            Check.Require(value.Requires.SequenceEqual(body.Requires, StringComparer.Ordinal));
            return value;
        }
        catch (JsonException) { throw new ContractException(ErrorCode.InvalidInput); }
    }

    // A reader that implements every capability of v2.0.
    public static readonly IReadOnlySet<string> AllDefined = Capabilities.Defined.ToHashSet(StringComparer.Ordinal);
}

// For a reader that accepts both versions: which envelope is this? Returns the declared version (a positive integer
// token; int.MaxValue for one beyond int range), or throws InvalidInput when the version is missing or not such a token.
public static class WireVersion
{
    public static int Peek(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > Wire.MaxFrameBytes) throw new ContractException(ErrorCode.TooLarge);
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 32 });
            using var document = JsonDocument.ParseValue(ref reader);
            // Check the JSON kind first: TryGetInt32 throws on a string, boolean, null, object or array.
            // Classify the raw token, never a converted value: only a plain positive integer ([1-9][0-9]*) is a version.
            // A fraction, exponent, sign or leading zero is malformed however it would round.
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("schemaVersion", out var version) && version.ValueKind == JsonValueKind.Number)
            {
                string token = version.GetRawText();
                if (token.Length > 0 && token[0] is >= '1' and <= '9' && token.All(char.IsAsciiDigit))
                    return int.TryParse(token, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int number) ? number : int.MaxValue;
            }
        }
        catch (JsonException) { }
        throw new ContractException(ErrorCode.InvalidInput);
    }
}

// Deterministic digests: SHA-256, lowercase hex, over the canonical compact encoding (Wire.Options) of
// { schemaVersion: 2, kind, data }. The kind separates domains, so equal fields of different types never collide.
public static class Digest
{
    public static string Of(string kind, object data)
    {
        Check.Code(kind);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { SchemaVersion = WireV2.Version, Kind = kind, Data = data }, Wire.Options);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    internal static void Hex(string value) =>
        Check.Require(Check.Required(value).Length == 64 && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'));
}
