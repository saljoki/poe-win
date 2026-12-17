using System.Text;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

// Reached only through NativeAdapter.ForAttendedSeat inside GatedSeat: the request is valid, for this agent, Roundtable, text
// only, before its deadline, admitted durably in the seat's hold, and cancellation already carries the deadline. In order,
// stopping at the first refusal: the static checks again; the prompt (a credential or an oversized context refuses with no
// process); the host's approval; the login probe (one non-model process); the account binding; the approval again; then
// exactly one turn process. No retry, no fallback, no other executable.
sealed class AttendedLauncher(AttendedSeatState state) : ITurnLauncher
{
    static TurnResult Stop(TurnStatus status, string code) => NativeSeats.Stop(status, code);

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
        if (!await state.Approved(request, cancellation)) return Stop(TurnStatus.Denied, AttendedSeats.ApprovalStaleCode);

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

        if (!await state.Approved(request, cancellation)) return Stop(TurnStatus.Denied, AttendedSeats.ApprovalStaleCode);
        cancellation.ThrowIfCancellationRequested();
        return await state.Runner.TurnAsync(Launch(AttendedLaunchKind.Turn, NativeInvocation.Arguments(family), Encoding.UTF8.GetBytes(prompt)),
            cancellation);
    }
}
