using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Poe.Collaboration.Engine.Peer;

// #176 owner decisions. 13 December 2026: a usage limit or a failed sign-in holds an account until the owner releases that
// specific hold. 1 January 2027: so does an Unknown turn, and its release needs the host's own confirmation that the client is no
// longer running. These are host-internal service values, not wire contracts.

public enum AlphaHoldReason { UsageLimited = 2, AuthRequired = 3, Unknown = 4 }

// One outstanding account hold: the settlement (room, sequence) that created it. RoomId is empty and Sequence is zero
// for a legacy index row that no retained settlement explains; such a hold is always Unknown.
public sealed record AlphaAccountHold(Guid AccountId, Guid AgentId, Guid RoomId, long Sequence, AlphaHoldReason Reason,
    DateTimeOffset HeldUtc);

// What the owner attests, on the operator-certificate route or in the desktop window. Only this is idempotency-checked.
public sealed record AlphaHoldReleaseRequest(string AccountKey, Guid RoomId, long Sequence, AlphaHoldReason Reason,
    DateTimeOffset? LimitResetObservedUtc = null, bool SignInConfirmed = false);

// What the host itself observed before asking the store to record the release: when the A02 seat hold was cleared
// (UsageLimited), when the seat last reported Ready (AuthRequired), or when the host confirmed that no client of the seat was
// still running (Unknown). Exactly one is set, the one for the hold's reason.
public sealed record AlphaHoldEvidence(DateTimeOffset? SeatHoldClearedUtc = null, DateTimeOffset? ReadyObservedUtc = null,
    DateTimeOffset? ClientEndedUtc = null);

// The append-only audit record. History is never edited: the hold's settlement stays in its room and this record
// names it by (RoomId, Sequence).
public sealed record AlphaHoldRelease(long Sequence, Guid OwnerId, Guid IdempotencyKey, Guid AccountId, Guid AgentId,
    AlphaHoldReleaseRequest Request, AlphaHoldEvidence Evidence, DateTimeOffset HeldUtc, DateTimeOffset ReleasedUtc);

public static class AlphaAccounts
{
    // SeatHoldKey.Id from A02 (#175): lower-case provider, then the upper-case local account SID. The runtime's
    // NativeSeatProvider is the list of providers. This package cannot see it, so --alpha-holds checks that none is missing here.
    static readonly Regex HoldKey = new(@"\A(?:claude|codex|antigravity|grok)-S-1-5-21-(?:[1-9][0-9]{0,9}-){3}[1-9][0-9]{0,9}\z",
        RegexOptions.CultureInvariant);

    public static bool IsHoldKey(string? id) => id is { Length: <= 128 } && HoldKey.IsMatch(id);

    // The store's account ID for a native seat. A name-based (v8) UUID of the seat's provider and Windows account, so
    // re-enrolling under new GUIDs keeps the hold, two seats on one account share it, and a release names exactly one.
    public static Guid FromHoldKey(string id)
    {
        if (!IsHoldKey(id)) throw new Poe.Contracts.ContractException(Poe.Contracts.ErrorCode.InvalidInput);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("poe.alpha.account.v1\n" + id)).AsSpan(0, 16).ToArray();
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    // The desktop roundtable's own namespace (#192), in its own store. Saved holds use this exact derivation, so it never changes.
    public static Guid FromDesktopHoldKey(string id)
    {
        if (!IsHoldKey(id)) throw new Poe.Contracts.ContractException(Poe.Contracts.ErrorCode.InvalidInput);
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("desktop-seat:" + id)).AsSpan(0, 16));
    }
}
