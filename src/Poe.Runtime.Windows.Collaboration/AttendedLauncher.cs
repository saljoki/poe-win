using System.Text;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

// Reached only through NativeAdapter.ForAttendedSeat inside GatedSeat: the request is valid, for this agent, Roundtable, text
// only, before its deadline, admitted durably in the seat's hold, and cancellation already carries the deadline. In order,
// stopping at the first refusal: the prompt (a credential or an oversized context refuses with no process); the seat's turn
// slot, waited for within the deadline; the static checks again; the host's approval; the static checks again; the login
// probe (one non-model process); the account binding; the approval again; the static checks again; then exactly one turn
// process. No retry, no fallback, no other executable.
sealed class AttendedLauncher(AttendedSeatState state) : ITurnLauncher
{
    static TurnResult Stop(TurnStatus status, string code) => NativeSeats.Stop(status, code);

    // A refused or late approval. If the seat is no longer eligible at all, that is the more useful reason to report.
    TurnResult Stale() => Stop(TurnStatus.Denied, state.Refusal(withDigest: false) ?? AttendedSeats.ApprovalStaleCode);

    AttendedLaunch Launch(AttendedLaunchKind kind, IReadOnlyList<string> arguments, byte[] input)
    {
        var options = state.Options;
        return new(kind, options.Family, options.Executable, state.Qualification.Digests(options.Family), state.OperatorSid, arguments, input);
    }

    public async Task<TurnResult> LaunchAsync(AgentRegistration registration, TurnRequest request, CancellationToken cancellation)
    {
        if (state.Refusal(withDigest: false) is { } refused) return Stop(TurnStatus.Denied, refused);
        string prompt;
        try { prompt = state.Prompt.Render(request); }
        catch (ContractException error) when (error.Code is ErrorCode.Denied or ErrorCode.TooLarge)
        { return Stop(TurnStatus.Denied, error.Code == ErrorCode.Denied ? AttendedSeats.PromptRejectedCode : AttendedSeats.PromptTooLargeCode); }
        await state.Serial.WaitAsync(cancellation);
        try { return await InSlotAsync(request, prompt, cancellation); }
        finally { state.Serial.Release(); }
    }

    async Task<TurnResult> InSlotAsync(TurnRequest request, string prompt, CancellationToken cancellation)
    {
        // The slot may have been waited for: decide again on the machine as it is now.
        if (state.Refusal(withDigest: false) is { } refused) return Stop(TurnStatus.Denied, refused);
        if (!await state.Approved(request, cancellation)) return Stale();
        // The approval ran host code: decide again before the first process, as before the turn.
        if (state.Refusal(withDigest: false) is { } withdrawn) return Stop(TurnStatus.Denied, withdrawn);
        cancellation.ThrowIfCancellationRequested();

        var family = state.Options.Family;
        var probe = await state.Runner.ProbeAsync(Launch(AttendedLaunchKind.Probe, AttendedLoginProbe.Arguments(family), []), cancellation);
        if (probe.Stop is { } stop) return stop;
        var login = AttendedLoginProbe.Read(family, probe.ExitCode, probe.Stdout, probe.Stderr, probe.Overflow, state.AccountSecret);
        if (login.State == AttendedLoginState.SignedOut) return Stop(TurnStatus.AuthRequired, NativeSeats.AuthCode);
        if (login.State != AttendedLoginState.Subscription || login.Plan is null ||
            !state.Options.Authorization!.Plans.Contains(login.Plan, StringComparer.Ordinal) ||
            (family == NativeFamily.Claude && (login.EndsUtc is null || login.AccountKey is null)))
            return Stop(TurnStatus.Denied, AttendedSeats.BillingUnverifiedCode);
        // A sign-in that ends during the turn could hand the session to another credential: refuse it as signed out.
        if (login.EndsUtc is { } ends && ends <= request.DeadlineUtc + AttendedQualification.SignInMargin)
            return Stop(TurnStatus.AuthRequired, NativeSeats.AuthCode);
        if (!state.BindAccount(login.AccountKey)) return Stop(TurnStatus.Denied, AttendedSeats.AccountChangedCode);

        if (!await state.Approved(request, cancellation)) return Stale();
        // The approval ran host code: the policy, token, authorisation or containment may have changed while it did.
        if (state.Refusal(withDigest: false) is { } changed) return Stop(TurnStatus.Denied, changed);
        cancellation.ThrowIfCancellationRequested();
        return await state.Runner.TurnAsync(Launch(AttendedLaunchKind.Turn, NativeInvocation.Arguments(family), Encoding.UTF8.GetBytes(prompt)),
            cancellation);
    }
}
