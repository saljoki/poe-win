using System.Collections.Immutable;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

/// <summary>The owner's recorded decision to use one provider's CLI in attended desktop mode (#190).</summary>
/// <remarks>Content, not authority: the host loads it from owner-controlled configuration, never from the UI or a request.
/// <see cref="TermsRevision"/> must name the terms revision this build reviewed for the family; <see cref="OverageOff"/> is
/// the owner's attestation that paid overage (Claude usage credits, ChatGPT credits) is off, which Poe cannot verify;
/// <see cref="Plans"/> lists the subscription plan codes the client may report (Claude <c>subscriptionType</c>, e.g.
/// <c>pro</c>, <c>max</c>; Codex <c>chatgpt</c>). docs/collaboration/desktop-providers.md describes each field.</remarks>
public sealed record AttendedAuthorization(NativeFamily Family, string TermsRevision, DateTimeOffset DecidedUtc,
    DateTimeOffset RecheckUtc, bool OverageOff, ImmutableArray<string> Plans);

/// <summary>One attended seat: the enrolled identity and the absolute path of the operator's installed client executable.</summary>
public sealed record AttendedSeatOptions(NativeFamily Family, Guid AgentId, Guid ProviderId, string ModelId,
    string Executable, AttendedAuthorization? Authorization);

/// <summary>The host's consent check for this exact turn: snapshot digest, brief, recipients, turn limits and provider
/// identity. The seat calls it before anything starts and again immediately before the turn process. False refuses.</summary>
/// <remarks>It must answer from consent the operator has already recorded, not by asking them: each call runs on the thread
/// pool and is bounded by <c>AttendedQualification.ApprovalWait</c> (five seconds), after which the token it was given is
/// cancelled and the turn is refused as <c>attended.approval_stale</c>, whatever the callback later returns.</remarks>
public delegate ValueTask<bool> AttendedApproval(TurnRequest request, CancellationToken cancellation);

/// <summary>#190: Claude Code and Codex CLI run under the operator's own Windows account and own subscription sign-in, for an
/// attended, read-only Roundtable. Every isolated-seat rule of <see cref="NativeSeats"/> is kept; this adds no new route there.</summary>
public static class AttendedSeats
{
    public const string LiveDisabledCode = "attended.live_disabled", AuthorizationMissingCode = "attended.authorization_missing",
        AuthorizationStaleCode = "attended.authorization_stale", ClientUnqualifiedCode = "attended.client_unqualified",
        ClientUnsafeCode = "attended.client_unsafe", IdentityUnsafeCode = "attended.identity_unsafe",
        BillingUnverifiedCode = "attended.billing_unverified", AccountChangedCode = "attended.account_changed",
        ApprovalStaleCode = "attended.approval_stale", ContainmentCode = "runtime.containment_unverified",
        PolicyCode = ManagedPolicy.Diagnostic, PromptRejectedCode = "runtime.prompt_rejected", PromptTooLargeCode = "runtime.prompt_too_large";

    /// <summary>One seat per provider for the current Windows account. Construction starts no process.</summary>
    public static INativeSeat Create(AttendedSeatOptions options, ISeatUsageHold usageHold, AttendedApproval approval,
        Func<string, bool> credentialScreen, TimeProvider? clock = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Attended seats run on Windows.");
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ?? throw new InvalidOperationException("The operator account has no SID.");
        return Build(options, sid, usageHold, approval, credentialScreen, new WindowsAttendedPlatform(),
            new WindowsAttendedRunner(recorder: (usageHold as SeatUsageHoldFile)?.Recorder(SeatLaunches.Probe)),
            AttendedQualification.Production, clock, AttendedQualification.ApprovalWait);
    }

    // Offline checks and drills only: the same seat over a stand-in platform, runner and catalogue. The source guard in
    // AttendedSeatChecks refuses its use, and that of every attended internal, from any other src project.
    internal static INativeSeat ForCheck(AttendedSeatOptions options, string operatorSid, ISeatUsageHold usageHold, AttendedApproval approval,
        Func<string, bool> credentialScreen, IAttendedPlatform platform, IAttendedRunner runner, AttendedQualification qualification,
        TimeProvider? clock = null, TimeSpan? approvalWait = null) =>
        Build(options, operatorSid, usageHold, approval, credentialScreen, platform, runner, qualification, clock,
            approvalWait ?? AttendedQualification.ApprovalWait);

    static INativeSeat Build(AttendedSeatOptions options, string operatorSid, ISeatUsageHold usageHold, AttendedApproval approval,
        Func<string, bool> credentialScreen, IAttendedPlatform platform, IAttendedRunner runner, AttendedQualification qualification,
        TimeProvider? clock, TimeSpan approvalWait)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(usageHold);
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(credentialScreen);
        if (!Enum.IsDefined(options.Family)) throw new ArgumentOutOfRangeException(nameof(options));
        if (approvalWait <= TimeSpan.Zero || approvalWait > AttendedQualification.ApprovalWait) throw new ArgumentOutOfRangeException(nameof(approvalWait));
        var provider = options.Family == NativeFamily.Claude ? NativeSeatProvider.Claude : NativeSeatProvider.Codex;
        var key = SeatHoldKey.Create(provider, operatorSid);
        if (usageHold is SeatUsageHoldFile file && file.Key != key)
            throw new ArgumentException("The usage hold belongs to another seat account or provider.");
        var registration = new AgentRegistration(options.AgentId, options.ProviderId, options.ModelId, [Capability.StructuredResponse],
            "attended." + SeatRisks.Name(options.Family), true, Entitlement.Permitted);
        var state = new AttendedSeatState(options, key.AccountSid, platform, runner, qualification, approval,
            new RoomPrompt(credentialScreen), clock ?? TimeProvider.System, approvalWait);
        var adapter = NativeAdapter.ForAttendedSeat(options.Family, registration, new AttendedLauncher(state), clock);
        return new AttendedSeat(state, new GatedSeat(options.AgentId, provider, key, adapter, usageHold, clock));
    }
}

// What this build accepts. Production: the live switch is off, only the audited client builds are admitted, and only
// terms revisions reviewed on 17 Dec 2026 match. Changing any of it is a reviewed code change (desktop-providers.md).
internal sealed record AttendedQualification(bool Live, Func<NativeFamily, string?> Terms, Func<NativeFamily, ImmutableArray<string>> Digests,
    Func<NativeFamily, string?> Unsafe)
{
    // #190: real attended routes stay off until the owner authorises a live check.
    internal const bool LiveExecution = false;
    internal const int MaxRecheckDays = 90;
    internal static readonly TimeSpan SignInMargin = TimeSpan.FromMinutes(5);
    // Each host approval answers from recorded consent within this bound, so the probe's verdict is seconds old at the turn.
    internal static readonly TimeSpan ApprovalWait = TimeSpan.FromSeconds(5);

    internal static AttendedQualification Production { get; } = new(LiveExecution, ReviewedTerms, family => [NativeInvocation.Pinned(family).Sha256],
        SameUserUnsafe);

    // Claude: Consumer Terms effective 8 Oct 2025 and the Claude Code legal page, read on 17 Dec 2026. Codex: none; OpenAI's
    // terms and help pages could not be read from the build environment on 17 Dec 2026, so no Codex authorisation is current.
    internal static string? ReviewedTerms(NativeFamily family) => family switch {
        NativeFamily.Claude => "anthropic.consumer-2025-10-08.code-legal-2026-12-17",
        _ => null
    };

    // Codex registers apply_patch from the model catalogue alone (no switch at 0.173.0 or 0.178.0); its verification reads
    // the target file as the operator and reports mismatches to the model. The isolated seat bounds that read by its ACLs.
    // Offline captures of the shipped vector at both builds declare apply_patch (gpt-5.5) or code-mode exec (the bundled
    // default model); only a separate app-owned model catalogue declares no tool, and it is not this vector
    // (desktop-providers.md 6.2). The runtime tests bind this value to those captures (QualificationEvidence).
    internal static string? SameUserUnsafe(NativeFamily family) => family == NativeFamily.Codex ? "codex.apply_patch_reads_operator_files" : null;

    static readonly Regex PlanShape = new(@"\A[a-z][a-z0-9_]{0,31}\z", RegexOptions.CultureInvariant);

    // Null when the record authorises this family now; otherwise the refusal code.
    internal string? Refusal(AttendedAuthorization? authorization, NativeFamily family, DateTimeOffset now)
    {
        if (authorization is null) return AttendedSeats.AuthorizationMissingCode;
        if (!authorization.OverageOff) return AttendedSeats.BillingUnverifiedCode;
        bool current = authorization.Family == family && Terms(family) is { } terms && authorization.TermsRevision == terms &&
            authorization.DecidedUtc.Offset == TimeSpan.Zero && authorization.RecheckUtc.Offset == TimeSpan.Zero &&
            authorization.DecidedUtc != default && authorization.DecidedUtc <= now && now < authorization.RecheckUtc &&
            authorization.RecheckUtc <= authorization.DecidedUtc.AddDays(MaxRecheckDays) &&
            !authorization.Plans.IsDefaultOrEmpty && authorization.Plans.Length <= 8 &&
            authorization.Plans.All(plan => plan is not null && PlanShape.IsMatch(plan));
        return current ? null : AttendedSeats.AuthorizationStaleCode;
    }
}

// Shared by the seat (status, admission) and its launcher (dispatch). Holds the account binding for this host instance.
internal sealed class AttendedSeatState(AttendedSeatOptions options, string operatorSid, IAttendedPlatform platform, IAttendedRunner runner,
    AttendedQualification qualification, AttendedApproval approval, RoomPrompt prompt, TimeProvider clock, TimeSpan approvalWait)
{
    readonly object gate = new();
    string? account;

    // One approval, probe and turn at a time per seat: two clients in one operator profile would share its sign-in and settings
    // files, and a probe must vouch for the very next process. A queued turn waits within its own deadline.
    internal SemaphoreSlim Serial { get; } = new(1, 1);

    internal AttendedSeatOptions Options => options;
    internal string OperatorSid => operatorSid;
    internal IAttendedRunner Runner => runner;
    internal RoomPrompt Prompt => prompt;
    internal TimeProvider Clock => clock;
    internal AttendedQualification Qualification => qualification;
    // Keys the account digest so it links nothing across seats or host runs.
    internal byte[] AccountSecret { get; } = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    // Everything that can be decided without starting a process, cheapest first. withDigest hashes the executable (cached by
    // the platform for status); a launch re-hashes it under an open pin whatever this says.
    internal string? Refusal(bool withDigest)
    {
        if (!platform.Contained) return AttendedSeats.ContainmentCode;
        // A family that cannot run safely as the operator is refused whatever the owner recorded.
        if (qualification.Unsafe(options.Family) is not null) return AttendedSeats.ClientUnsafeCode;
        if (qualification.Refusal(options.Authorization, options.Family, clock.GetUtcNow()) is { } authorization) return authorization;
        if (!ExecutableShape(options)) return AttendedSeats.ClientUnqualifiedCode;
        if (withDigest && (platform.Digest(options.Executable) is not { } digest ||
                !qualification.Digests(options.Family).Contains(digest, StringComparer.OrdinalIgnoreCase)))
            return AttendedSeats.ClientUnqualifiedCode;
        AttendedToken token;
        try { token = platform.Token(); }
        catch (Exception) { return AttendedSeats.IdentityUnsafeCode; }
        if (!string.Equals(token.Sid, operatorSid, StringComparison.OrdinalIgnoreCase) || token.Elevated || token.FullAdministrator)
            return AttendedSeats.IdentityUnsafeCode;
        try { if (platform.Policy(options.Family, operatorSid) is not null) return AttendedSeats.PolicyCode; }
        catch (Exception) { return AttendedSeats.PolicyCode; }
        if (!qualification.Live) return AttendedSeats.LiveDisabledCode;
        return null;
    }

    // The enrolment rules of an isolated seat, applied to the operator's account and executable: a local or domain account SID,
    // a canonical local path to claude.exe or codex.exe, no device name or trailing dot.
    static bool ExecutableShape(AttendedSeatOptions options)
    {
        try
        {
            new WindowsSeat(options.Family, options.AgentId, options.ProviderId, options.ModelId, "S-1-5-21-1-1-1-1000", options.Executable,
                new string('0', 64), DateTimeOffset.UnixEpoch, new()).Validate(DateTimeOffset.UtcNow);
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    // The host's answer within ApprovalWait. The callback runs on the thread pool, so even its synchronous part cannot hold
    // dispatch past the bound. Past it, the token the host holds is cancelled, the call is abandoned with its late fault
    // observed, and any answer, including one already in hand when the bound expired, refuses the turn. The caller's
    // cancellation and deadline still end the turn as Cancelled or TimedOut, never as consent.
    internal async ValueTask<bool> Approved(TurnRequest request, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var expiry = clock.GetUtcNow() + approvalWait;
        using var bound = new CancellationTokenSource(approvalWait, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, bound.Token);
        var token = linked.Token;
        var pending = Task.Run(() => approval(request, token).AsTask(), CancellationToken.None);
        bool answer;
        try { answer = await pending.WaitAsync(token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { Observe(pending); throw; }
        catch (Exception) { Observe(pending); return false; }
        cancellation.ThrowIfCancellationRequested();
        // Late by the token or by the clock: the token can lose a race with an answer completing as it fires.
        return answer && !bound.IsCancellationRequested && clock.GetUtcNow() < expiry;
    }

    static void Observe(Task task) => _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    // Binds the seat to the first verified account; a later different account refuses until the host restarts.
    internal bool BindAccount(string? key)
    {
        if (key is null) return true;
        lock (gate)
        {
            account ??= key;
            return account == key;
        }
    }
}

// The seat the host holds: static refusals before admission (so a disabled or unqualified seat never touches the hold), then
// the GatedSeat usage-hold protocol around the attended adapter.
sealed class AttendedSeat(AttendedSeatState state, GatedSeat gated) : INativeSeat
{
    public Guid AgentId => gated.AgentId;
    public NativeSeatProvider Provider => gated.Provider;
    public SeatHoldKey HoldKey => gated.HoldKey;

    public async Task<AgentRegistration> DiscoverAsync(CancellationToken cancellation)
    {
        var registration = await gated.DiscoverAsync(cancellation);
        return registration with { Enabled = registration.Enabled && state.Refusal(withDigest: true) is null };
    }

    public async Task<ProviderHealth> HealthAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return state.Refusal(withDigest: true) is null ? await gated.HealthAsync(cancellation) : ProviderHealth.Denied;
    }

    public async Task<NativeSeatStatus> StatusAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (state.Refusal(withDigest: true) is { } code) return new(AgentId, Provider, NativeSeatAvailability.Denied, code);
        return await gated.StatusAsync(cancellation);
    }

    public async Task<TurnResult> InvokeAsync(TurnRequest request, CancellationToken cancellation)
    {
        if (request is null) throw new ContractException(ErrorCode.InvalidInput);
        request.Validate();
        if (request.AgentId != AgentId) return NativeSeats.Stop(TurnStatus.Denied, NativeSeats.WrongAgentCode);
        if (state.Refusal(withDigest: true) is { } code) return NativeSeats.Stop(TurnStatus.Denied, code);
        return await gated.InvokeAsync(request, cancellation);
    }
}
