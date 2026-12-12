using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Poe.Contracts;

namespace Poe.Collaboration.Web.Features.Memory;

/// <summary>
/// Loopback-only, authenticated, CSRF-protected HTTP endpoints for the C29 personal &amp; project memory management UI.
/// Feature is DISABLED by default: unless <see cref="MemoryFeatureOptions.Enabled"/> is explicitly true,
/// every memory endpoint fails closed with HTTP 403 (denied).
/// </summary>
public static class MemoryEndpoints
{
    public const string MemoryApiPrefix = RoomApi.Prefix + "/memory";
    const int MaxRequestBytes = 65536;

    static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    static readonly HashSet<string> RootEnvelopeKeys = ["schemaVersion", "data"];
    static readonly HashSet<string> ConsentKeys = ["idempotencyKey", "granted"];
    static readonly HashSet<string> CreateNoteKeys = [
        "idempotencyKey", "noteId", "scope", "kind", "title", "body", "topicKey",
        "classification", "validUntil", "retainUntil", "disclosureMode", "allowedProviderIds",
        "provenanceKind", "explicitOperatorApproval", "sourceRoomId", "sourceMessageId", "externalAccountSource"
    ];
    static readonly HashSet<string> UpdateNoteKeys = [
        "expectedVersion", "title", "body", "topicKey", "classification",
        "validUntil", "retainUntil", "disclosureMode", "allowedProviderIds"
    ];
    static readonly HashSet<string> ResolveConflictKeys = [
        "idempotencyKey", "winningExpectedVersion", "supersededNotes", "reason", "updatedWinningBody"
    ];
    static readonly HashSet<string> SupersededNoteKeys = ["noteId", "expectedVersion"];
    static readonly HashSet<string> DisclosureKeys = [
        "idempotencyKey", "providerId", "allowed", "maxClassification", "allowedKinds", "expiresUtcDay"
    ];
    static readonly HashSet<string> RevokeKeys = ["idempotencyKey"];
    static readonly HashSet<string> ExportKeys = ["scope"];

    public static void MapMemoryFeature(
        this IEndpointRouteBuilder endpoints,
        Uri origin,
        IMemoryManagementService service,
        Func<HttpContext, ValueTask<Caller?>> authenticate,
        MemoryFeatureOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(authenticate);
        WorkspaceEndpoints.ValidateLoopbackOrigin(origin);

        var featureOptions = options ?? MemoryFeatureOptions.Default;

        var group = endpoints.MapGroup(MemoryApiPrefix);
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var request = http.Request;
            WorkspaceEndpoints.ApplySecurityHeaders(http);

            try
            {
                if (http.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer) ||
                    !string.Equals(request.Host.Value, origin.Authority, StringComparison.OrdinalIgnoreCase) ||
                    request.Scheme != origin.Scheme)
                    throw new ContractException(ErrorCode.Denied);

                if (await authenticate(http) is not { } caller ||
                    caller.ActorId == Guid.Empty ||
                    caller.ActorId == Message.SystemSenderId)
                    throw new ContractException(ErrorCode.Unauthorized);

                bool isMutation = HttpMethods.IsPost(request.Method) ||
                                  HttpMethods.IsPut(request.Method) ||
                                  HttpMethods.IsDelete(request.Method);
                if (isMutation && (request.Headers.Origin.Count != 1 ||
                    request.Headers.Origin[0] != origin.GetLeftPart(UriPartial.Authority) ||
                    request.Headers["X-Poe-Operator"].Count != 1 ||
                    request.Headers["X-Poe-Operator"][0] != "1"))
                    throw new ContractException(ErrorCode.Denied);

                if (!featureOptions.Enabled)
                    return Error(ErrorCode.Denied, "memory.feature_disabled");

                http.Items[typeof(Caller)] = caller;
                return await next(context);
            }
            catch (ContractException error) { return Error(error.Code); }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { throw; }
            catch (Exception) { return Error(ErrorCode.Unavailable); }
        });

        group.MapGet("/state", async (HttpContext h) =>
        {
            var state = await service.GetStateAsync(Actor(h), h.RequestAborted);
            return Envelope(state);
        });

        group.MapPost("/consent", async (HttpContext h) =>
        {
            using var doc = await ReadEnvelopeAsync(h);
            var data = doc.RootElement.GetProperty("data");
            RejectUnknownKeys(data, ConsentKeys);
            var req = new MemoryConsentUpdateRequest(
                IdempotencyKey: RequireGuid(data, "idempotencyKey"),
                Granted: RequireBool(data, "granted"));
            var result = await service.SetConsentAsync(Actor(h), req, h.RequestAborted);
            return Envelope(result);
        });

        group.MapGet("/notes", async (HttpContext h) =>
        {
            string scope = RequireScope(SingleRequiredQuery(h, "scope"));
            string? query = SingleOptionalQuery(h, "q");
            if (query is not null && query.Length > 128)
                throw new ContractException(ErrorCode.InvalidInput);

            bool conflictsOnly = false;
            string? cf = SingleOptionalQuery(h, "conflictsOnly");
            if (!string.IsNullOrEmpty(cf))
            {
                if (!bool.TryParse(cf, out conflictsOnly))
                    throw new ContractException(ErrorCode.InvalidInput);
            }

            var notes = await service.SearchNotesAsync(Actor(h), scope, string.IsNullOrWhiteSpace(query) ? null : query, conflictsOnly, h.RequestAborted);
            return Envelope(notes);
        });

        group.MapGet("/notes/{id}", async (HttpContext h, string id) =>
        {
            Guid noteId = ParseId(id);
            string scope = RequireScope(SingleRequiredQuery(h, "scope"));
            var note = await service.InspectNoteAsync(Actor(h), scope, noteId, h.RequestAborted);
            if (note is null) return Error(ErrorCode.NotFound);
            return Envelope(note);
        });

        group.MapPost("/notes", async (HttpContext h) =>
        {
            using var doc = await ReadEnvelopeAsync(h);
            var data = doc.RootElement.GetProperty("data");
            RejectUnknownKeys(data, CreateNoteKeys);

            string scope = RequireScope(RequireString(data, "scope"));
            if (scope != "personal")
                throw new ContractException(ErrorCode.Denied);

            string? externalSource = OptionalString(data, "externalAccountSource");
            if (!string.IsNullOrWhiteSpace(externalSource))
                throw new ContractException(ErrorCode.Denied);

            bool explicitApproval = RequireBool(data, "explicitOperatorApproval");
            if (!explicitApproval)
                throw new ContractException(ErrorCode.InvalidInput);

            var validUntil = RequireDate(data, "validUntil", out DateOnly validDate);
            var retainUntil = RequireDate(data, "retainUntil", out DateOnly retainDate);
            if (retainDate < validDate)
                throw new ContractException(ErrorCode.InvalidInput);

            string disclosureMode = RequireAllowedValue(RequireString(data, "disclosureMode"), ["localOnly", "approvedProvidersOnly"]);
            var allowedProviders = OptionalGuidArray(data, "allowedProviderIds");
            if (disclosureMode == "localOnly" && !allowedProviders.IsEmpty)
                throw new ContractException(ErrorCode.InvalidInput);

            string provKind = RequireAllowedValue(RequireString(data, "provenanceKind"), ["operatorDirect", "approvedRoomExcerpt", "approvedDecision"]);
            Guid? sourceRoomId = OptionalGuid(data, "sourceRoomId");
            Guid? sourceMessageId = OptionalGuid(data, "sourceMessageId");
            if (provKind == "operatorDirect" && (sourceRoomId is not null || sourceMessageId is not null))
                throw new ContractException(ErrorCode.InvalidInput);
            if (provKind != "operatorDirect" && (sourceRoomId is null || sourceMessageId is null))
                throw new ContractException(ErrorCode.InvalidInput);

            var req = new MemoryCreateNoteRequest(
                IdempotencyKey: RequireGuid(data, "idempotencyKey"),
                NoteId: RequireGuid(data, "noteId"),
                Scope: scope,
                Kind: RequireAllowedValue(RequireString(data, "kind"), ["note", "decision", "preference"]),
                Title: RequireString(data, "title"),
                Body: RequireString(data, "body"),
                TopicKey: OptionalString(data, "topicKey"),
                Classification: RequireAllowedValue(RequireString(data, "classification"), ["nonSensitive", "private", "restricted"]),
                ValidUntil: validUntil,
                RetainUntil: retainUntil,
                DisclosureMode: disclosureMode,
                AllowedProviderIds: allowedProviders,
                ProvenanceKind: provKind,
                ExplicitOperatorApproval: explicitApproval,
                SourceRoomId: sourceRoomId,
                SourceMessageId: sourceMessageId,
                ExternalAccountSource: null);

            var created = await service.CreateNoteAsync(Actor(h), req, h.RequestAborted);
            return Envelope(created, 201);
        });

        group.MapPut("/notes/{id}", async (HttpContext h, string id) =>
        {
            Guid noteId = ParseId(id);
            using var doc = await ReadEnvelopeAsync(h);
            var data = doc.RootElement.GetProperty("data");
            RejectUnknownKeys(data, UpdateNoteKeys);

            var validUntil = RequireDate(data, "validUntil", out DateOnly validDate);
            var retainUntil = RequireDate(data, "retainUntil", out DateOnly retainDate);
            if (retainDate < validDate)
                throw new ContractException(ErrorCode.InvalidInput);

            string disclosureMode = RequireAllowedValue(RequireString(data, "disclosureMode"), ["localOnly", "approvedProvidersOnly"]);
            var allowedProviders = OptionalGuidArray(data, "allowedProviderIds");
            if (disclosureMode == "localOnly" && !allowedProviders.IsEmpty)
                throw new ContractException(ErrorCode.InvalidInput);

            var req = new MemoryUpdateNoteRequest(
                ExpectedVersion: RequirePositiveLong(data, "expectedVersion"),
                Title: RequireString(data, "title"),
                Body: RequireString(data, "body"),
                TopicKey: OptionalString(data, "topicKey"),
                Classification: RequireAllowedValue(RequireString(data, "classification"), ["nonSensitive", "private", "restricted"]),
                ValidUntil: validUntil,
                RetainUntil: retainUntil,
                DisclosureMode: disclosureMode,
                AllowedProviderIds: allowedProviders);

            var updated = await service.UpdateNoteAsync(Actor(h), noteId, req, h.RequestAborted);
            return Envelope(updated);
        });

        group.MapDelete("/notes/{id}", async (HttpContext h, string id) =>
        {
            Guid noteId = ParseId(id);
            if (h.Request.Headers["X-Poe-Confirm-Delete"].Count != 1 ||
                h.Request.Headers["X-Poe-Confirm-Delete"][0] != "1")
                throw new ContractException(ErrorCode.Denied);

            string rawVersion = SingleRequiredQuery(h, "expectedVersion");
            if (!long.TryParse(rawVersion, NumberStyles.None, CultureInfo.InvariantCulture, out long expectedVersion) ||
                expectedVersion is < 1 or >= Wire.MaxExactInteger)
                throw new ContractException(ErrorCode.InvalidInput);

            var result = await service.DeleteNoteAsync(Actor(h), noteId, expectedVersion, h.RequestAborted);
            return Envelope(result);
        });

        group.MapPost("/notes/{id}/resolve-conflict", async (HttpContext h, string id) =>
        {
            Guid winningNoteId = ParseId(id);
            using var doc = await ReadEnvelopeAsync(h);
            var data = doc.RootElement.GetProperty("data");
            RejectUnknownKeys(data, ResolveConflictKeys);

            if (!data.TryGetProperty("supersededNotes", out var supEl) || supEl.ValueKind != JsonValueKind.Array)
                throw new ContractException(ErrorCode.InvalidInput);

            var seen = new HashSet<Guid> { winningNoteId };
            var superseded = ImmutableArray.CreateBuilder<MemorySupersededVersionDto>();
            foreach (var item in supEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new ContractException(ErrorCode.InvalidInput);
                RejectUnknownKeys(item, SupersededNoteKeys);
                Guid supId = RequireGuid(item, "noteId");
                if (!seen.Add(supId))
                    throw new ContractException(ErrorCode.InvalidInput);
                superseded.Add(new MemorySupersededVersionDto(
                    NoteId: supId,
                    ExpectedVersion: RequirePositiveLong(item, "expectedVersion")));
                if (superseded.Count > 32)
                    throw new ContractException(ErrorCode.InvalidInput);
            }
            if (superseded.Count == 0)
                throw new ContractException(ErrorCode.InvalidInput);

            var req = new MemoryResolveConflictRequest(
                IdempotencyKey: RequireGuid(data, "idempotencyKey"),
                WinningExpectedVersion: RequirePositiveLong(data, "winningExpectedVersion"),
                SupersededNotes: superseded.ToImmutable(),
                Reason: RequireString(data, "reason"),
                UpdatedWinningBody: OptionalString(data, "updatedWinningBody"));

            var resolved = await service.ResolveConflictAsync(Actor(h), winningNoteId, req, h.RequestAborted);
            return Envelope(resolved);
        });

        group.MapGet("/disclosures", async (HttpContext h) =>
        {
            var rules = await service.ListDisclosuresAsync(Actor(h), h.RequestAborted);
            return Envelope(rules);
        });

        group.MapPost("/disclosures", async (HttpContext h) =>
        {
            using var doc = await ReadEnvelopeAsync(h);
            var data = doc.RootElement.GetProperty("data");
            RejectUnknownKeys(data, DisclosureKeys);

            bool allowed = RequireBool(data, "allowed");
            var kinds = OptionalStringArray(data, "allowedKinds", ["note", "decision", "preference"]);
            if (allowed && kinds.IsEmpty)
                throw new ContractException(ErrorCode.InvalidInput);

            var req = new MemoryDisclosureUpdateRequest(
                IdempotencyKey: RequireGuid(data, "idempotencyKey"),
                ProviderId: RequireGuid(data, "providerId"),
                Allowed: allowed,
                MaxClassification: RequireAllowedValue(RequireString(data, "maxClassification"), ["nonSensitive", "private", "restricted"]),
                AllowedKinds: kinds,
                ExpiresUtcDay: RequireDate(data, "expiresUtcDay", out _));

            var rule = await service.SetDisclosureAsync(Actor(h), req, h.RequestAborted);
            return Envelope(rule);
        });

        group.MapPost("/disclosures/{providerId}/revoke", async (HttpContext h, string providerId) =>
        {
            Guid id = ParseId(providerId);
            using var doc = await ReadEnvelopeAsync(h);
            var data = doc.RootElement.GetProperty("data");
            RejectUnknownKeys(data, RevokeKeys);
            var req = new MemoryRevokeRequest(RequireGuid(data, "idempotencyKey"));
            var rule = await service.RevokeDisclosureAsync(Actor(h), id, req, h.RequestAborted);
            return Envelope(rule);
        });

        group.MapPost("/disclosures/revoke-all", async (HttpContext h) =>
        {
            using var doc = await ReadEnvelopeAsync(h);
            var data = doc.RootElement.GetProperty("data");
            RejectUnknownKeys(data, RevokeKeys);
            var req = new MemoryRevokeRequest(RequireGuid(data, "idempotencyKey"));
            var result = await service.RevokeAllDisclosuresAsync(Actor(h), req, h.RequestAborted);
            return Envelope(result);
        });

        group.MapPost("/export", async (HttpContext h) =>
        {
            using var doc = await ReadEnvelopeAsync(h);
            var data = doc.RootElement.GetProperty("data");
            RejectUnknownKeys(data, ExportKeys);
            string scope = RequireScope(RequireString(data, "scope"));
            if (scope != "personal")
                throw new ContractException(ErrorCode.Denied);

            var exported = await service.ExportAsync(Actor(h), new MemoryExportRequest(scope), h.RequestAborted);
            return Envelope(exported);
        });
    }

    static Caller Actor(HttpContext h) => (Caller)h.Items[typeof(Caller)]!;

    static Guid ParseId(string value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty
            ? id
            : throw new ContractException(ErrorCode.InvalidInput);

    static string SingleRequiredQuery(HttpContext h, string key)
    {
        if (!h.Request.Query.TryGetValue(key, out var values) || values.Count != 1 || string.IsNullOrEmpty(values[0]))
            throw new ContractException(ErrorCode.InvalidInput);
        return values[0]!;
    }

    static string? SingleOptionalQuery(HttpContext h, string key)
    {
        if (!h.Request.Query.TryGetValue(key, out var values))
            return null;
        if (values.Count != 1)
            throw new ContractException(ErrorCode.InvalidInput);
        return values[0];
    }

    static string RequireScope(string scope) =>
        scope is "personal" or "project"
            ? scope
            : throw new ContractException(ErrorCode.InvalidInput);

    static IResult Error(ErrorCode code, string? detail = null)
    {
        string camel = char.ToLowerInvariant(code.ToString()[0]) + code.ToString()[1..];
        return Envelope(new MemoryError(camel, detail ?? code.ToString()), RoomApi.HttpStatus(code));
    }

    static IResult Envelope<T>(T data, int status = 200)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new MemoryEnvelope<T>(1, data), JsonOptions);
        return new RawJsonResult(bytes, status);
    }

    sealed record RawJsonResult(byte[] Bytes, int Status) : IResult
    {
        public async Task ExecuteAsync(HttpContext h)
        {
            h.Response.StatusCode = Status;
            h.Response.ContentType = "application/json; charset=utf-8";
            await h.Response.Body.WriteAsync(Bytes, h.RequestAborted);
        }
    }

    static async Task<JsonDocument> ReadEnvelopeAsync(HttpContext h)
    {
        if (!h.Request.HasJsonContentType()) throw new ContractException(ErrorCode.InvalidInput);
        if (h.Request.ContentLength > MaxRequestBytes) throw new ContractException(ErrorCode.TooLarge);

        using var content = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await h.Request.Body.ReadAsync(buffer, h.RequestAborted)) > 0)
        {
            if (content.Length + read > MaxRequestBytes)
                throw new ContractException(ErrorCode.TooLarge);
            content.Write(buffer, 0, read);
        }

        byte[] payloadBytes = content.ToArray();
        try
        {
            RejectDuplicateJsonProperties(payloadBytes);
            var doc = JsonDocument.Parse(payloadBytes, new JsonDocumentOptions { MaxDepth = 32 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                doc.Dispose();
                throw new ContractException(ErrorCode.InvalidInput);
            }
            RejectUnknownKeys(root, RootEnvelopeKeys);
            if (!root.TryGetProperty("schemaVersion", out var ver) ||
                ver.ValueKind != JsonValueKind.Number ||
                !ver.TryGetInt32(out int sv))
            {
                doc.Dispose();
                throw new ContractException(ErrorCode.InvalidInput);
            }
            if (sv != 1)
            {
                doc.Dispose();
                throw new ContractException(ErrorCode.UnsupportedVersion);
            }
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                doc.Dispose();
                throw new ContractException(ErrorCode.InvalidInput);
            }
            return doc;
        }
        catch (JsonException)
        {
            throw new ContractException(ErrorCode.InvalidInput);
        }
    }

    static void RejectDuplicateJsonProperties(ReadOnlySpan<byte> utf8Json)
    {
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = 32 });
        var objectKeyStacks = new Stack<HashSet<string>>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.StartObject)
            {
                objectKeyStacks.Push(new HashSet<string>(StringComparer.Ordinal));
            }
            else if (reader.TokenType == JsonTokenType.EndObject)
            {
                if (objectKeyStacks.Count > 0) objectKeyStacks.Pop();
            }
            else if (reader.TokenType == JsonTokenType.PropertyName)
            {
                string name = reader.GetString()!;
                if (objectKeyStacks.Count > 0 && !objectKeyStacks.Peek().Add(name))
                    throw new ContractException(ErrorCode.InvalidInput);
            }
        }
    }

    static void RejectUnknownKeys(JsonElement obj, HashSet<string> allowed)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (!allowed.Contains(prop.Name))
                throw new ContractException(ErrorCode.InvalidInput);
        }
    }

    static Guid RequireGuid(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.String ||
            !Guid.TryParseExact(el.GetString(), "D", out var id) || id == Guid.Empty)
            throw new ContractException(ErrorCode.InvalidInput);
        return id;
    }

    static Guid? OptionalGuid(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind == JsonValueKind.Null)
            return null;
        if (el.ValueKind != JsonValueKind.String || !Guid.TryParseExact(el.GetString(), "D", out var id) || id == Guid.Empty)
            throw new ContractException(ErrorCode.InvalidInput);
        return id;
    }

    static bool RequireBool(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ContractException(ErrorCode.InvalidInput);
        return el.GetBoolean();
    }

    static long RequirePositiveLong(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Number ||
            !el.TryGetInt64(out long value) || value is < 1 or >= Wire.MaxExactInteger)
            throw new ContractException(ErrorCode.InvalidInput);
        return value;
    }

    static string RequireString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.String)
            throw new ContractException(ErrorCode.InvalidInput);
        string val = el.GetString()!;
        if (string.IsNullOrWhiteSpace(val))
            throw new ContractException(ErrorCode.InvalidInput);
        return val;
    }

    static string? OptionalString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind == JsonValueKind.Null)
            return null;
        if (el.ValueKind != JsonValueKind.String)
            throw new ContractException(ErrorCode.InvalidInput);
        string? val = el.GetString();
        return string.IsNullOrWhiteSpace(val) ? null : val;
    }

    static string RequireAllowedValue(string value, string[] allowed)
    {
        if (!allowed.Contains(value, StringComparer.Ordinal))
            throw new ContractException(ErrorCode.InvalidInput);
        return value;
    }

    static string RequireDate(JsonElement obj, string prop, out DateOnly parsed)
    {
        string raw = RequireString(obj, prop);
        if (!DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
            throw new ContractException(ErrorCode.InvalidInput);
        return raw;
    }

    static ImmutableArray<Guid> OptionalGuidArray(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind == JsonValueKind.Null)
            return ImmutableArray<Guid>.Empty;
        if (el.ValueKind != JsonValueKind.Array)
            throw new ContractException(ErrorCode.InvalidInput);
        var builder = ImmutableArray.CreateBuilder<Guid>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Guid.TryParseExact(item.GetString(), "D", out var id) || id == Guid.Empty)
                throw new ContractException(ErrorCode.InvalidInput);
            builder.Add(id);
            if (builder.Count > 32)
                throw new ContractException(ErrorCode.InvalidInput);
        }
        return builder.ToImmutable();
    }

    static ImmutableArray<string> OptionalStringArray(JsonElement obj, string prop, string[] allowed)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind == JsonValueKind.Null)
            return ImmutableArray<string>.Empty;
        if (el.ValueKind != JsonValueKind.Array)
            throw new ContractException(ErrorCode.InvalidInput);
        var builder = ImmutableArray.CreateBuilder<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new ContractException(ErrorCode.InvalidInput);
            string val = item.GetString()!;
            if (!allowed.Contains(val, StringComparer.Ordinal))
                throw new ContractException(ErrorCode.InvalidInput);
            builder.Add(val);
            if (builder.Count > 8)
                throw new ContractException(ErrorCode.InvalidInput);
        }
        return builder.ToImmutable();
    }
}
