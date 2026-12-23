using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Serialization;
using Poe.Contracts;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Poe.Collaboration.Store")]

namespace Poe.Collaboration.Engine.Peer;

// These records are host-internal service inputs. Host authentication supplies Caller and resolves
// the seat revisions and stable account identities before passing a request to the service.
public sealed record AlphaRoomCreate(Guid RoomId, string Title, ImmutableArray<Participant> Participants, string Brief,
    PeerBudget Budget, string Mode = AlphaRoomCreate.RoundtableMode, ImmutableArray<long> Revisions = default, int DeadlineMinutes = 0,
    ImmutableArray<Guid> AccountIds = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HostBinding = null)
{
    // A single room has exactly one participant and needs a host that asked for it. Every other room is a roundtable.
    public const string RoundtableMode = "roundtable", SingleMode = "single";
}

public enum AlphaRoomCommand { EditBrief, Start, Pause, Resume, Cancel, Steer }

public sealed record AlphaRoomSnapshot(Guid OwnerId, AlphaRoomCreate Room, PeerState State, ImmutableArray<PeerEvent> Events);

public sealed record PeerSchedule(Guid To, PeerWorkKind Kind, Guid From, Guid? ParentId, string Content);

public interface IAlphaRoomService
{
    Task<AlphaRoomSnapshot> CreateAsync(Caller owner, AlphaRoomCreate room, Guid idempotencyKey, CancellationToken ct);
    Task<ImmutableArray<AlphaRoomSnapshot>> ListAsync(Caller owner, CancellationToken ct);
    Task<AlphaRoomSnapshot> GetAsync(Caller owner, Guid roomId, CancellationToken ct);
    Task<AlphaRoomSnapshot> CommandAsync(Caller owner, Guid roomId, long expectedVersion, Guid idempotencyKey,
        AlphaRoomCommand command, string? note, CancellationToken ct);
    Task<bool> StepAsync(Caller owner, Guid roomId, CancellationToken ct);
    Task RecoverAsync(CancellationToken ct);
}

internal static class AlphaRoomText
{
    static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void Validate(string text, int maxBytes)
    {
        try
        {
            if (Utf8.GetByteCount(text) > maxBytes) throw new ContractException(ErrorCode.TooLarge);
        }
        catch (EncoderFallbackException) { throw new ContractException(ErrorCode.InvalidInput); }
    }
}
