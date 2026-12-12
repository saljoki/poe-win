using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace Poe.Collaboration.Channels;

/// <summary>
/// The durable polling position of one Rooms transport (Telegram getUpdates offset, WhatsApp next_offset). The file sits
/// in the host's protected state directory, is created owner-only on Unix and is held open exclusively while the
/// transport runs, so a second poller on the same account cannot start. It is bound to its channel and account: a
/// cursor copied from another enrollment is refused. Two checksummed 64-byte slots are written alternately and flushed,
/// so a torn write keeps the previous position. A damaged cursor is refused, never guessed. It holds no credential,
/// creator address or message data.
/// </summary>
public sealed class TransportCursor : IDisposable
{
    const int Slot = 64, Size = 2 * Slot;
    static readonly byte[] Magic = "PoeCur01"u8.ToArray();
    readonly FileStream file;
    readonly byte[] binding;
    long sequence;
    readonly object gate = new();

    TransportCursor(FileStream file, byte[] binding, long sequence, long? offset)
    {
        this.file = file; this.binding = binding; this.sequence = sequence; Offset = offset;
    }

    // Null until the first committed position.
    public long? Offset { get; private set; }

    internal static byte[] Binding(ChatChannel channel, string account) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { "poe.rooms.cursor", channel.ToString(), account }));

    public static TransportCursor Open(string path, ChatChannel channel, string account)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new ArgumentException("A protected absolute cursor path is required");
        if (!new ChannelSecretName(channel, account).Valid()) throw new ArgumentException("Invalid cursor enrollment");
        var info = new FileInfo(path);
        for (var part = info.Directory; part != null; part = part.Parent)
            if (part.Exists && (part.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked cursor directory");
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked cursor file");
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None, Options = FileOptions.WriteThrough };
        if (!OperatingSystem.IsWindows() && !File.Exists(path)) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var file = new FileStream(path, options);
        try
        {
            byte[] bound = Binding(channel, account);
            if (file.Length == 0)
            {
                file.Write(new byte[Size]);
                file.Flush(true);
                return new(file, bound, 0, null);
            }
            if (file.Length != Size) throw new InvalidDataException("Not a transport cursor");
            byte[] all = new byte[Size];
            file.Position = 0;
            file.ReadExactly(all);
            (long Sequence, long Offset)? best = null;
            bool empty = true;
            for (int i = 0; i < 2; i++)
            {
                var slot = all.AsSpan(i * Slot, Slot);
                if (!slot.ContainsAnyExcept((byte)0)) continue;
                empty = false;
                if (Read(slot) is not { } parsed) continue;
                if (!CryptographicOperations.FixedTimeEquals(parsed.Binding, bound)) throw new InvalidDataException("The cursor belongs to another enrollment");
                if (best is null || parsed.Sequence > best.Value.Sequence) best = (parsed.Sequence, parsed.Offset);
            }
            if (best is { } found) return new(file, bound, found.Sequence, found.Offset);
            if (empty) return new(file, bound, 0, null);
            throw new InvalidDataException("Damaged transport cursor");
        }
        catch { file.Dispose(); throw; }
    }

    static (long Sequence, long Offset, byte[] Binding)? Read(ReadOnlySpan<byte> slot)
    {
        if (!slot[..8].SequenceEqual(Magic)) return null;
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(slot[..56])[..8], slot[56..64])) return null;
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(slot[8..16]), offset = BinaryPrimitives.ReadInt64LittleEndian(slot[16..24]);
        if (sequence < 1 || offset < 0) return null;
        return (sequence, offset, slot[24..56].ToArray());
    }

    // Records a new position. A position never moves backwards; an equal one writes nothing.
    internal void Advance(long offset)
    {
        lock (gate)
        {
            if (offset < 0 || offset < (Offset ?? 0)) throw new InvalidOperationException("A transport cursor never moves backwards");
            Write(offset);
        }
    }

    // Moves the position anywhere, including backwards: only after the provider has restarted its own sequence (Telegram
    // update IDs restart at a random value after a week without updates). Replay safety then rests on the worker's
    // durable per-message claims and the freshness window, not on the position.
    internal void Reseat(long offset)
    {
        lock (gate)
        {
            if (offset < 0) throw new InvalidOperationException("A transport cursor is never negative");
            Write(offset);
        }
    }

    void Write(long offset)
    {
        {
            if (offset == Offset) return;
            long next = sequence + 1;
            byte[] slot = new byte[Slot];
            Magic.CopyTo(slot, 0);
            BinaryPrimitives.WriteInt64LittleEndian(slot.AsSpan(8), next);
            BinaryPrimitives.WriteInt64LittleEndian(slot.AsSpan(16), offset);
            binding.CopyTo(slot, 24);
            SHA256.HashData(slot.AsSpan(0, 56))[..8].CopyTo(slot, 56);
            file.Position = (next % 2) * Slot;
            file.Write(slot);
            file.Flush(true);
            sequence = next;
            Offset = offset;
        }
    }

    public void Dispose() { lock (gate) file.Dispose(); }

    // Removes a cursor during revocation. The caller has stopped the transport.
    public static bool Delete(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path)) return false;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked cursor file");
        File.Delete(path);
        return true;
    }
}
