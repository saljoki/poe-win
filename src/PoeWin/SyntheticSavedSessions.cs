using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using Poe.Contracts;
using Poe.Contracts.V2;
using Poe.Policy;
using Poe.Sessions;
using SessionBinding = Poe.Sessions.SessionBinding;

namespace PoeWin;

// The built-in Planner speaks twice. With SavedSessions its second turn continues the conversation of its first, through
// the registry, enablement and policy a real client would use. No real client is involved, and no other seat is saved.
internal sealed class SyntheticSavedSessions : IDisposable
{
    internal const string Account = "fixture.synthetic", Continued = " The Planner continued its saved conversation.";
    const string NotErased = "The saved session is over, but its conversation ID cannot be erased from the file. " + RoomSessions.StartAgain;
    static readonly ImmutableArray<string> Capabilities = [PolicyCapabilities.SessionResume];
    // Two turns are all this room has. No fallback: a conversation that cannot continue stops the exercise.
    static readonly SessionPolicy Limits = new(TimeSpan.FromHours(1), 2, FreshFallbackAllowed: false);
    readonly Caller owner;
    readonly RoomSpec room;
    readonly AgentPolicyPin pin;
    readonly string digest;
    readonly SessionBinding binding;
    readonly CapabilityPolicyEngine policy;
    readonly InMemoryGrantAuthority grants = new();
    readonly RoomSessions sessions;
    bool said;

    internal SyntheticSavedSessions(string directory, Caller owner, RoomSpec room, AgentRegistration registration,
        long enrollmentRevision, DateTimeOffset deadline, TimeProvider clock)
    {
        this.owner = owner;
        this.room = room;
        var project = room.ProjectId ?? throw new ContractException(ErrorCode.Denied);
        if (room.Classification != Classification.NonSensitive || registration.ExecutionProfile != "fixture.synthetic" ||
            room.Seats[0].AgentId != registration.AgentId || room.Seats[0].ExpectedEnrollmentRevision != enrollmentRevision)
            throw new ContractException(ErrorCode.Denied);
        // This in-process fixture simulates an isolated seat with a disk quota, which policy requires because a client that
        // saves conversations writes to disk. Never copy this pin to a real adapter.
        pin = new(registration.AgentId, registration.ProviderId, null, registration.ModelId, registration.ExecutionProfile,
            Capabilities, enrollmentRevision, registration.Enabled, registration.PolicyStatus, TermsAttestation.Permitted,
            BillingMode.Fixture, false, IsolationTier.PerPairEgressFiltered, true, []);
        digest = pin.ComputeIdentityDigest();
        binding = new(registration.ProviderId, Account, registration.AgentId, room.RoomId, registration.ExecutionProfile);
        policy = new(new(PolicyProfile.V2BoundedExtension, room.PolicyVersion, owner.ActorId,
            [new(owner, PrincipalRole.Operator, [project], CanApproveActions: true)], []), grants, clock);
        grants.Issue(new(room.RoomId, null, pin.AgentId), Capabilities, [], room.PolicyVersion, deadline);
        // Not an owner's decision about a real client: it names this room's own random provider ID, which nothing else has.
        var enabled = new NativeResumeEnablement(registration.ProviderId, registration.ExecutionProfile, SyntheticSessionAdapter.Mechanism,
            "https://github.com/saljoki/poe-win/issues/126", NativeResumeEnablement.EarliestDecision);
        sessions = RoomSessions.Open(directory, [enabled], Authorize, clock);
        try { sessions.OpenSeat(binding, Limits); }
        catch { sessions.Dispose(); throw; }
    }

    internal bool Authorize(ResumeAuthorization asked) => asked.Binding == binding && policy.AuthorizeSession(new(owner, room.ProjectId,
        room.RoomId, asked.TurnId, room.Classification, room.PolicyVersion, pin, digest, pin.EnrollmentRevision, Capabilities,
        new(asked.Handle.SessionId, asked.Handle.RoomId, asked.Handle.AgentId, asked.Handle.Revision, asked.Handle.ExpiresUtc),
        ExpectedSessionRevision: 1)).IsPermitted;

    internal IProviderAdapter Seat(IProviderAdapter inner) => new SavedSeat(inner, this);

    // The room completed. Its conversation is closed, and the exercise fails if the file still holds the conversation's ID.
    internal void End()
    {
        said = true;
        try { if (sessions.EndRoom(room.RoomId)) return; }
        catch (SqliteException error) { throw new IOException(NotErased, error); }
        throw new IOException(NotErased);
    }

    // The room is over, however it ended: its conversation is closed and forgotten. A room that did not complete is already
    // failing with its own error. An ID that cannot be erased is written beside that error and must not replace it. After End
    // failed this only tries again, because End has said so. The next start with SavedSessions on erases the ID.
    public void Dispose()
    {
        try
        {
            bool erased = false;
            try { erased = sessions.EndRoom(room.RoomId); }
            catch (SqliteException) { }
            if (!erased && !said) Console.Error.WriteLine(NotErased);
        }
        finally { sessions.Dispose(); }
    }

    sealed class SavedSeat(IProviderAdapter inner, SyntheticSavedSessions owner) : IProviderAdapter
    {
        readonly SyntheticSessionAdapter adapter = new(owner.pin.ProviderId, new SyntheticConversations(inner));
        public Task<AgentRegistration> DiscoverAsync(CancellationToken ct) => inner.DiscoverAsync(ct);
        public Task<ProviderHealth> HealthAsync(CancellationToken ct) => inner.HealthAsync(ct);
        public Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken ct) => owner.sessions.RunAsync(adapter, owner.binding, request, ct);
    }
}

// The client behind the adapter: something that can keep a conversation and continue it by ID.
internal interface ISyntheticConversations
{
    bool Knows(string conversation);
    // resume names the conversation to continue, or is null for a new one. Conversation is the ID the client itself reports.
    Task<(TurnResult Result, string? Conversation)> SendAsync(string? resume, bool save, TurnRequest request, CancellationToken cancellation);
}

// Follows the adapter rules in docs/collaboration/sessions.md and passes the conformance kit, as a real adapter must.
internal sealed class SyntheticSessionAdapter(Guid provider, ISyntheticConversations client) : INativeSessionAdapter
{
    internal const NativeResumeMechanism Mechanism = NativeResumeMechanism.ClaudeResumeById;
    public NativeResumeDeclaration Declaration { get; } = new(provider, "fixture.synthetic", Mechanism, NativeHandleShape.Uuid);

    public async Task<NativeTurnOutcome> RunAsync(NativeTurnPlan plan, TurnRequest request, CancellationToken cancellation)
    {
        static NativeTurnOutcome Stop(TurnStatus status, string code) => new(new(status, null, null, code, []), null);
        if (cancellation.IsCancellationRequested) return Stop(TurnStatus.Cancelled, "fixture.stopped");
        if (plan.Kind == NativeTurnKind.Resume)
        {
            if (!Declaration.Accepts(plan.Handle)) return Stop(TurnStatus.Denied, "fixture.conversation_invalid");
            if (!client.Knows(plan.Handle!)) return Stop(TurnStatus.Denied, "fixture.conversation_unknown");
        }
        bool save = plan.Kind != NativeTurnKind.Stateless;
        var (result, conversation) = await client.SendAsync(plan.Handle, save, request, cancellation);
        return new(result, save && result.Status == TurnStatus.Success ? conversation : null);
    }
}

internal sealed class SyntheticConversations(IProviderAdapter inner) : ISyntheticConversations
{
    readonly HashSet<string> saved = [];
    public bool Knows(string conversation) => saved.Contains(conversation);

    public async Task<(TurnResult Result, string? Conversation)> SendAsync(string? resume, bool save, TurnRequest request, CancellationToken cancellation)
    {
        var result = await inner.InvokeAsync(request, cancellation);
        if (!save || result.Status != TurnStatus.Success) return (result, null);
        if (resume is not null) return (result with { Answer = result.Answer + SyntheticSavedSessions.Continued }, resume);
        string conversation = Guid.NewGuid().ToString("D");
        saved.Add(conversation);
        return (result, conversation);
    }
}
