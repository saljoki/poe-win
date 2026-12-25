using Poe.Contracts;

namespace Poe.Memory;

public enum SourceChannel { Visible, HiddenReasoning, Credential }
public enum NoteKind { Note, Evidence, Decision, Artifact }

public sealed class MemoryFullException() : Exception("Project memory is full. Delete notes to make room.");

// These objects are local C08 data, not additional v1 transcript messages.
public sealed record Candidate(Guid Note,NoteKind Kind,Guid Source,long SourceVersion,long ExpectedVersion,
    string Excerpt,Guid Provider,bool ProjectWide,DateOnly ValidUntil,DateOnly RetainUntil,ArtifactRef? Artifact=null) : IContract
{
    static readonly System.Text.UTF8Encoding StrictUtf8=new(false,true);
    public void Validate()
    {
        if (Note==Guid.Empty || Source==Guid.Empty || Provider==Guid.Empty || !Enum.IsDefined(Kind) ||
            SourceVersion is <1 or >Wire.MaxExactInteger || ExpectedVersion is <0 or >=Wire.MaxExactInteger ||
            string.IsNullOrWhiteSpace(Excerpt) ||
            ValidUntil==default || RetainUntil<ValidUntil || (Kind==NoteKind.Artifact)!=(Artifact!=null))
            throw new ContractException(ErrorCode.InvalidInput);
        try
        {
            if (StrictUtf8.GetByteCount(Excerpt)>8192) throw new ContractException(ErrorCode.TooLarge);
        }
        catch (System.Text.EncoderFallbackException) { throw new ContractException(ErrorCode.InvalidInput); }
        Artifact?.Validate();
    }
}
public sealed record Snippet(Guid Note,long Version,NoteKind Kind,string Text,Guid Source,Guid SourceRoom,
    long SourceVersion,Guid SourceAuthor,Guid PromotedBy,ArtifactRef? Artifact,string Trust="untrusted",string? SourceProvenance=null);
public sealed record Packet(IReadOnlyList<Snippet> Items,bool Truncated) : IContract
{
    public void Validate()
    {
        if (Items is null || Items.Count>32 || Items.Any(i=>i is null || i.Trust!="untrusted"))
            throw new ContractException(ErrorCode.InvalidInput);
    }
}
