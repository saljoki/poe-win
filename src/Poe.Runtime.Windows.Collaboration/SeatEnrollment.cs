using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

// Written by install\Enable-RoomSeats.ps1 to rooms-seat-<family>\seat.json. The host and the seat
// can read it; neither can change it. It holds no secret.
internal sealed record SeatEnrollment(string Family, Guid AgentId, Guid ProviderId, string ModelId, string AccountSid, string HostSid,
    string Executable, string ExecutableSha256, string? Script, string? ScriptSha256, string Image, DateTimeOffset EnrolledUtc)
{
    internal const int MaxBytes = 4096;
    internal const string FileName = "seat.json", TicketName = "ticket.json";
    static readonly JsonSerializerOptions Strict = new() {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, RespectNullableAnnotations = true
    };

    internal NativeFamily NativeFamily => Family switch {
        "claude" => NativeFamily.Claude, "codex" => NativeFamily.Codex, _ => throw new InvalidDataException("Unknown seat family")
    };

    internal static SeatEnrollment Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Seat enrolment record exceeds 4096 bytes.");
        SeatEnrollment? record;
        try { record = JsonSerializer.Deserialize<SeatEnrollment>(bytes, Strict); }
        catch (JsonException) { throw new InvalidDataException("Invalid seat enrolment record."); }
        if (record is null) throw new InvalidDataException("Invalid seat enrolment record.");
        _ = record.NativeFamily;
        return record;
    }

    // The worker's own view of its seat. Operator consent is checked by the host from pilot.json;
    // the worker validates the enrolled executable with the enrolment time in its place.
    internal WindowsSeat Seat(SeatLimits? limits = null) =>
        new(NativeFamily, AgentId, ProviderId, ModelId, AccountSid, Executable, ExecutableSha256, EnrolledUtc, limits ?? new(), Script, ScriptSha256);
}

internal sealed record SeatTicket(string Pipe, DateTimeOffset ExpiresUtc)
{
    static readonly Regex PipeName = new(@"\APoeRooms\.[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(13);
    internal const int MaxBytes = 512;
    static readonly JsonSerializerOptions Strict = new() {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, RespectNullableAnnotations = true
    };

    internal byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(this, Strict);

    internal static SeatTicket Parse(ReadOnlySpan<byte> bytes, DateTimeOffset now)
    {
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Seat ticket too large.");
        SeatTicket? ticket;
        try { ticket = JsonSerializer.Deserialize<SeatTicket>(bytes, Strict); }
        catch (JsonException) { throw new InvalidDataException("Invalid seat ticket."); }
        if (ticket is null || !PipeName.IsMatch(ticket.Pipe) || ticket.ExpiresUtc <= now || ticket.ExpiresUtc > now + Lifetime)
            throw new InvalidDataException("Expired or invalid seat ticket.");
        return ticket;
    }
}
