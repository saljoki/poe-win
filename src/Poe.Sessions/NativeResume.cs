using Poe.Contracts;
using Poe.Contracts.V2;

namespace Poe.Sessions;

// How an official client continues one named conversation headlessly. None means the client is stateless (Ollama), or
// that its adapter does not offer resume: every turn is fresh. A mechanism names one documented, ID-addressed route; a
// "most recent conversation" route (--continue, --last) is never a mechanism.
public enum NativeResumeMechanism
{
    None = 0,
    ClaudeResumeById = 1,            // claude -p --resume <session-id>, without --fork-session
    CodexExecResumeById = 2,         // codex exec resume <SESSION_ID>, never --last
    AntigravityConversationById = 3, // agy --conversation <conversation_id>, never --continue
    AcpSessionLoad = 4               // ACP session/load, only when initialize advertised agentCapabilities.loadSession
}

// The form of a handle the client issues. Uuid is the canonical lower-case "D" form only, so no name, path, flag or
// other spelling can pass as one. Opaque allows ASCII letters, digits and - _ . : and must start with a letter or digit.
public enum NativeHandleShape { Uuid = 1, Opaque = 2 }

/// <summary>
/// What a provider adapter declares its official client can do. Fixed by the adapter's reviewed build, never read from
/// the provider at run time. A declaration alone never enables resume: the owner must also enable it
/// (<see cref="NativeResumeEnablement"/>).
/// </summary>
public sealed record NativeResumeDeclaration(Guid ProviderId, string ExecutionProfile, NativeResumeMechanism Mechanism, NativeHandleShape HandleShape)
{
    public const int MaxHandleChars = 256;

    public static NativeResumeDeclaration Stateless(Guid providerId, string executionProfile) =>
        new(providerId, executionProfile, NativeResumeMechanism.None, NativeHandleShape.Opaque);

    public bool Declared => Mechanism != NativeResumeMechanism.None;

    internal void Validate()
    {
        if (ProviderId == Guid.Empty || ExecutionProfile is not { Length: > 0 and <= 64 } || ExecutionProfile.Any(char.IsControl) ||
            !Enum.IsDefined(Mechanism) || !Enum.IsDefined(HandleShape)) throw new ContractException(ErrorCode.InvalidInput);
    }

    /// <summary>Whether a handle has exactly the shape this client issues. Anything else is never passed to the client.</summary>
    public bool Accepts(string? handle)
    {
        if (handle is not { Length: > 0 and <= MaxHandleChars }) return false;
        return HandleShape switch {
            NativeHandleShape.Uuid => Guid.TryParseExact(handle, "D", out var id) && id != Guid.Empty && handle == id.ToString("D"),
            NativeHandleShape.Opaque => char.IsAsciiLetterOrDigit(handle[0]) && handle.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':'),
            _ => false };
    }
}

/// <summary>
/// The owner's decision to allow persisted native sessions for one provider, execution profile and mechanism, with the
/// reference to that decision. The host loads these from trusted configuration; there are none by default.
/// </summary>
public sealed record NativeResumeEnablement(Guid ProviderId, string ExecutionProfile, NativeResumeMechanism Mechanism, string DecisionRef, DateTimeOffset DecidedUtc)
{
    internal void Validate()
    {
        if (ProviderId == Guid.Empty || ExecutionProfile is not { Length: > 0 and <= 64 } || ExecutionProfile.Any(char.IsControl) ||
            !Enum.IsDefined(Mechanism) || Mechanism == NativeResumeMechanism.None || DecidedUtc == default || DecidedUtc.Offset != TimeSpan.Zero ||
            DecisionRef is not { Length: > 8 and <= 512 } || !Uri.TryCreate(DecisionRef, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ContractException(ErrorCode.InvalidInput);
    }
}

public static class NativeResumeGate
{
    /// <summary>
    /// Persisted native sessions are allowed only when the adapter declares a mechanism and the owner enabled exactly that
    /// provider, profile and mechanism, decided no later than now. Otherwise every turn is a fresh, unpersisted turn.
    /// </summary>
    public static bool Enabled(NativeResumeDeclaration declaration, IEnumerable<NativeResumeEnablement> enablements, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(declaration); ArgumentNullException.ThrowIfNull(enablements);
        declaration.Validate();
        // A stateless declaration (None) never matches: an enablement of None is malformed and refused below.
        foreach (var e in enablements)
        {
            if (e is null) throw new ContractException(ErrorCode.InvalidInput);
            e.Validate();
            if (e.ProviderId == declaration.ProviderId && string.Equals(e.ExecutionProfile, declaration.ExecutionProfile, StringComparison.Ordinal) &&
                e.Mechanism == declaration.Mechanism && e.DecidedUtc <= now) return true;
        }
        return false;
    }
}

public enum NativeTurnKind
{
    Stateless = 1, // the v1 path: a new conversation the client does not save (--no-session-persistence, --ephemeral, session/new); no handle reported
    Open = 2,      // the first turn of a registry session: a new conversation the client saves; its ID is reported on success
    Resume = 3     // continue exactly the conversation named by Handle, by ID; never another one and never "the latest"
}

/// <summary>
/// What one turn asks the adapter to do. Only this assembly makes plans: a Resume handle comes from the registry, never
/// from a caller. The handle never prints.
/// </summary>
public sealed record NativeTurnPlan
{
    internal NativeTurnPlan(NativeTurnKind kind, string? handle) { Kind = kind; Handle = handle; }
    public NativeTurnKind Kind { get; }
    public string? Handle { get; }
    public override string ToString() => $"NativeTurnPlan {{ Kind = {Kind} }}";
}

/// <summary>The adapter's turn result and the conversation ID its client confirmed (Open, Resume), or null.</summary>
public sealed record NativeTurnOutcome(TurnResult Result, string? Handle)
{
    public override string ToString() => $"NativeTurnOutcome {{ Status = {Result?.Status}, Code = {Result?.DiagnosticCode} }}";
}

/// <summary>
/// The minimal interface a provider adapter implements to take part in scoped sessions. The rules each kind of plan
/// carries are in docs/collaboration/sessions.md; <see cref="Conformance.NativeResumeConformance"/> checks them.
/// </summary>
public interface INativeSessionAdapter
{
    NativeResumeDeclaration Declaration { get; }
    Task<NativeTurnOutcome> RunAsync(NativeTurnPlan plan, TurnRequest request, CancellationToken cancellation);
}

/// <summary>
/// The C28 question asked before a Resume plan reaches an adapter. Handle is the contract's session handle for this
/// session: its revision is always 1, because a session records at most one native conversation and never resumes once
/// that is forgotten. C27 answers it with CapabilityPolicyEngine.AuthorizeSession.
/// </summary>
public sealed record ResumeAuthorization(SessionBinding Binding, Guid TurnId, SessionHandle Handle);
