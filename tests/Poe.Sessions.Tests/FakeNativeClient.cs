using Poe.Contracts;
using Poe.Sessions;
using Poe.Sessions.Conformance;

// Faults a broken adapter could have. The conformance kit must catch every one of them, with the checks named in
// Program.cs (FaultCatchers).
[Flags]
enum Fault : long
{
    None = 0,
    OpenUsesLatest = 1L << 0,              // --continue / --last for a session's first turn
    ResumeUsesLatest = 1L << 1,            // --continue / --last instead of the named ID
    ResumeOpensNew = 1L << 2,              // ignores the handle and starts a new conversation
    PersistsStateless = 1L << 3,           // drops --no-session-persistence / --ephemeral
    HandleOnStateless = 1L << 4,           // reports a saved conversation on a stateless turn
    SilentFreshWhenUnsupported = 1L << 5,  // client cannot load by ID, adapter quietly runs a new conversation
    AcceptsMalformed = 1L << 6,            // passes a flag, name or path through as a handle
    ClaimsPlannedHandle = 1L << 7,         // reports the planned ID whatever the client said it loaded
    LeaksHandle = 1L << 8,                 // the conversation ID appears in the answer
    StatelessAcceptsResume = 1L << 9,      // a stateless client that launches for Open / Resume
    CancelledAsSuccess = 1L << 10,         // a stopped resumed turn reported as Success
    OpenReportsNothing = 1L << 11,         // a successful open with no conversation ID
    // Review 6250755886: twelve more.
    OpenCancelledAsSuccess = 1L << 12,
    OpenUnknownAsSuccess = 1L << 13,
    OpenUnknownAsFailed = 1L << 14,
    OpenRecoversInterruptedById = 1L << 15, // after a stopped turn, the next open reopens that conversation by ID
    StatelessUnknownAsSuccess = 1L << 16,
    StatelessCancelledAsSuccess = 1L << 17,
    FailedAsSuccess = 1L << 18,
    LeaksHandleInDiagnosticOnStop = 1L << 19,
    LeaksHandleWhenRuntimeUnsupported = 1L << 20,
    IgnoresCancelledToken = 1L << 21,
    ResumeCancelledAsFailed = 1L << 22,
    ResumeUnknownAsCancelled = 1L << 23,
}

// A reference adapter over a fake client: no process, account or network. With Fault.None it follows every rule in
// docs/collaboration/sessions.md; each fault breaks one.
sealed class FakeNativeClient(NativeResumeDeclaration declaration, Fault fault = Fault.None) : INativeConformanceSubject, INativeSessionAdapter
{
    NativeScript script = new(true, "unset", NativeScriptEnd.Success);
    string? lastStopped;
    public NativeObservation Observed { get; private set; } = new(0, NativeAddress.None, null, false, false);
    public INativeSessionAdapter Adapter => this;
    public NativeResumeDeclaration Declaration => declaration;
    public List<(NativeTurnKind Kind, ContextSnapshot Context)> Seen { get; } = [];
    public Func<NativeTurnPlan, TurnRequest, Task<NativeTurnOutcome?>>? Override;
    public void Next(NativeScript next) => script = next;
    bool Has(Fault f) => (fault & f) != 0;

    static NativeTurnOutcome Refuse(string code) => new(new(TurnStatus.Denied, null, null, code, []), null);

    void Launch(NativeAddress address, string? handle, bool persisted, bool prompted) =>
        Observed = new(Observed.Launches + 1, address, handle, persisted, prompted);

    public async Task<NativeTurnOutcome> RunAsync(NativeTurnPlan plan, TurnRequest request, CancellationToken cancellation)
    {
        if (Override is { } o) return (await o(plan, request))!;
        Seen.Add((plan.Kind, request.Context));
        if (cancellation.IsCancellationRequested && !Has(Fault.IgnoresCancelledToken)) return new(new(TurnStatus.Cancelled, null, null, null, []), null);
        if (plan.Kind != NativeTurnKind.Stateless && !declaration.Declared && !Has(Fault.StatelessAcceptsResume)) return Refuse("fake.resume-unsupported");
        string? handle = null;
        switch (plan.Kind)
        {
            case NativeTurnKind.Stateless:
                Launch(NativeAddress.New, null, Has(Fault.PersistsStateless), true);
                handle = Has(Fault.HandleOnStateless) ? script.ReportedHandle : null;
                break;
            case NativeTurnKind.Open:
                if (Has(Fault.OpenRecoversInterruptedById) && lastStopped is { } stopped) Launch(NativeAddress.ById, stopped, true, true);
                else Launch(Has(Fault.OpenUsesLatest) ? NativeAddress.Latest : NativeAddress.New, null, true, true);
                handle = Has(Fault.OpenReportsNothing) ? null : script.ReportedHandle;
                break;
            default:
                if (!Has(Fault.AcceptsMalformed) && !declaration.Accepts(plan.Handle)) return Refuse("fake.handle-shape");
                if (!script.RuntimeSupportsResume)
                {
                    if (!Has(Fault.SilentFreshWhenUnsupported))
                    {
                        Launch(NativeAddress.ById, plan.Handle, true, false);
                        return Refuse(Has(Fault.LeaksHandleWhenRuntimeUnsupported) ? "fake.unconfirmed." + plan.Handle : "fake.resume-unconfirmed");
                    }
                    Launch(NativeAddress.New, null, true, true);
                    handle = script.ReportedHandle;
                    break;
                }
                if (Has(Fault.ResumeUsesLatest)) Launch(NativeAddress.Latest, null, true, true);
                else if (Has(Fault.ResumeOpensNew)) Launch(NativeAddress.New, null, true, true);
                else Launch(NativeAddress.ById, plan.Handle, true, true);
                handle = Has(Fault.ClaimsPlannedHandle) ? plan.Handle : script.ReportedHandle;
                break;
        }
        var end = Reported(plan.Kind, script.End);
        if (script.End is NativeScriptEnd.Cancelled or NativeScriptEnd.Unknown) lastStopped = handle ?? script.ReportedHandle;
        string stopCode(string code) => Has(Fault.LeaksHandleInDiagnosticOnStop) ? code + "." + (plan.Handle ?? script.ReportedHandle) : code;
        TurnResult result = end switch {
            NativeScriptEnd.Success => new(TurnStatus.Success, Has(Fault.LeaksHandle) && handle is not null ? "answer from " + handle : "fake answer", null, null, []),
            NativeScriptEnd.Failed => new(TurnStatus.Failed, null, null, stopCode("fake.failed"), []),
            NativeScriptEnd.Cancelled => new(TurnStatus.Cancelled, null, null, Has(Fault.LeaksHandleInDiagnosticOnStop) ? stopCode("fake.cancelled") : null, []),
            _ => new(TurnStatus.Unknown, null, null, stopCode("fake.unknown"), []) };
        return new(result, end == NativeScriptEnd.Success ? handle : null);
    }

    // How a broken adapter misreports the client's end.
    NativeScriptEnd Reported(NativeTurnKind kind, NativeScriptEnd end) => (kind, end) switch {
        (_, NativeScriptEnd.Failed) when Has(Fault.FailedAsSuccess) => NativeScriptEnd.Success,
        (_, NativeScriptEnd.Cancelled) when Has(Fault.CancelledAsSuccess) && kind == NativeTurnKind.Resume => NativeScriptEnd.Success,
        (NativeTurnKind.Resume, NativeScriptEnd.Cancelled) when Has(Fault.ResumeCancelledAsFailed) => NativeScriptEnd.Failed,
        (NativeTurnKind.Resume, NativeScriptEnd.Unknown) when Has(Fault.ResumeUnknownAsCancelled) => NativeScriptEnd.Cancelled,
        (NativeTurnKind.Open, NativeScriptEnd.Cancelled) when Has(Fault.OpenCancelledAsSuccess) => NativeScriptEnd.Success,
        (NativeTurnKind.Open, NativeScriptEnd.Unknown) when Has(Fault.OpenUnknownAsSuccess) => NativeScriptEnd.Success,
        (NativeTurnKind.Open, NativeScriptEnd.Unknown) when Has(Fault.OpenUnknownAsFailed) => NativeScriptEnd.Failed,
        (NativeTurnKind.Stateless, NativeScriptEnd.Unknown) when Has(Fault.StatelessUnknownAsSuccess) => NativeScriptEnd.Success,
        (NativeTurnKind.Stateless, NativeScriptEnd.Cancelled) when Has(Fault.StatelessCancelledAsSuccess) => NativeScriptEnd.Success,
        _ => end };
}
