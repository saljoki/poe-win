using System.Collections.Immutable;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Poe.Contracts;

public interface IContract { void Validate(); }

// The last two codes are v2 only (C26): a v1 ApiError never carries them, so v1 readers see exactly the v1 set.
public enum ErrorCode { InvalidInput, UnsupportedVersion, TooLarge, Unauthorized, Denied, NotFound, StaleVersion, Conflict, Unavailable, InvalidState, HostBusy,
    UnsupportedCapability, StaleRevision }
public sealed class ContractException(ErrorCode code) : Exception(code.ToString())
{
    public ErrorCode Code { get; } = code;
}

// Only Decode / Encode implement the versioned boundary. Domain callers can also
// validate constructed values before crossing an in-process trust boundary.
public static class Wire
{
    public const int Version = 1;
    public const int MaxTextBytes = 16_384;
    public const int MaxFrameBytes = 1 << 20;
    public const long MaxExactInteger = 9_007_199_254_740_991L;
    private sealed record Envelope<T>(int SchemaVersion, T Data);
    internal static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 32,
        Converters = { new UtcTimestampConverter(), new WireEnumConverterFactory() }
    };

    public static byte[] Encode<T>(T value) where T : IContract
    {
        if (value is null) throw new ContractException(ErrorCode.InvalidInput);
        value.Validate();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope<object>(Version,value), Options);
        if (bytes.Length > MaxFrameBytes) throw new ContractException(ErrorCode.TooLarge);
        return bytes;
    }

    public static T Decode<T>(ReadOnlySpan<byte> bytes) where T : IContract
    {
        if (bytes.Length > MaxFrameBytes) throw new ContractException(ErrorCode.TooLarge);
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope<JsonElement>>(bytes, Options);
            if (envelope == null) throw new ContractException(ErrorCode.InvalidInput);
            if (envelope.SchemaVersion != Version) throw new ContractException(ErrorCode.UnsupportedVersion);
            var value = envelope.Data.Deserialize<T>(Options);
            if (value == null) throw new ContractException(ErrorCode.InvalidInput);
            value.Validate();
            return value;
        }
        catch (JsonException) { throw new ContractException(ErrorCode.InvalidInput); }
    }
}

// The framework string-enum reader also accepts comma-separated names and
// whitespace. Protocol tokens must identify exactly one declared value.
internal sealed class WireEnumConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type type) => type.IsEnum;
    public override JsonConverter CreateConverter(Type type,JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(typeof(WireEnumConverter<>).MakeGenericType(type))!;
}

internal sealed class WireEnumConverter<T> : JsonConverter<T> where T : struct,Enum
{
    private static readonly Dictionary<string,T> Values = Enum.GetValues<T>().ToDictionary(
        item=>JsonNamingPolicy.CamelCase.ConvertName(item.ToString()),StringComparer.Ordinal);
    public override T Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options) =>
        reader.TokenType==JsonTokenType.String && Values.TryGetValue(reader.GetString()!,out var value)
            ? value : throw new JsonException("Unknown contract enum token");
    public override void Write(Utf8JsonWriter writer,T value,JsonSerializerOptions options)
    {
        if (!Enum.IsDefined(value)) throw new ContractException(ErrorCode.InvalidInput);
        writer.WriteStringValue(JsonNamingPolicy.CamelCase.ConvertName(value.ToString()));
    }
}

internal sealed class UtcTimestampConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)
    {
        if (reader.TokenType!=JsonTokenType.String || reader.GetString() is not { } text ||
            !(text.EndsWith('Z') || text.EndsWith("+00:00",StringComparison.Ordinal)) ||
            !reader.TryGetDateTimeOffset(out var value) || value.Offset!=TimeSpan.Zero)
            throw new JsonException("Expected an explicit UTC timestamp");
        return value;
    }
    public override void Write(Utf8JsonWriter writer,DateTimeOffset value,JsonSerializerOptions options)
    {
        Check.Utc(value);
        writer.WriteStringValue(value.UtcDateTime);
    }
}

internal static class Check
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static T Required<T>(T? value) where T : class => value ?? throw new ContractException(ErrorCode.InvalidInput);
    internal static void Require(bool condition)
    {
        if (!condition) throw new ContractException(ErrorCode.InvalidInput);
    }
    internal static void Text(string value,int max)
    {
        Require(!string.IsNullOrWhiteSpace(value));
        try { if (Utf8.GetByteCount(value)>max) throw new ContractException(ErrorCode.TooLarge); }
        catch (EncoderFallbackException) { throw new ContractException(ErrorCode.InvalidInput); }
    }
    internal static void MessageText(string value)
    {
        // Validate UTF-16 and use raw UTF-8 as a lower bound before allocating the escaped bytes.
        Text(value,Wire.MaxTextBytes);
        var encoded=JsonEncodedText.Encode(value,Wire.Options.Encoder);
        if (encoded.EncodedUtf8Bytes.Length>Wire.MaxTextBytes) throw new ContractException(ErrorCode.TooLarge);
    }
    internal static void Code(string value)
    {
        Text(value,128);
        Require(value.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'));
    }
    internal static void Id(Guid id) => Require(id!=Guid.Empty);
    internal static void Utc(DateTimeOffset instant) => Require(instant!=default && instant.Offset==TimeSpan.Zero);
    internal static void List<T>(ImmutableArray<T> items,int max)
    {
        Require(!items.IsDefault);
        if (items.Length>max) throw new ContractException(ErrorCode.TooLarge);
        Require(items.All(item=>item is not null));
    }
    internal static void Ids(ImmutableArray<Guid> ids,int max)
    {
        List(ids,max);
        Require(ids.All(id=>id!=Guid.Empty) && ids.Distinct().Count()==ids.Length);
    }
}
