using Poe.Contracts;
using Poe.Sessions;
using Poe.Sessions.Conformance;

// Faults a broken adapter could have. The conformance kit must catch every one of them.
[Flags]
enum Fault
{
    None = 0,
    OpenUsesLatest = 1 << 0,            // --continue / --last for a session's first turn
    ResumeUsesLatest = 1 << 1,          // --continue / --last instead of the named ID
    ResumeOpensNew = 1 << 2,            // ignores the handle and starts a new conversation
    PersistsStateless = 1 << 3,         // drops --no-session-persistence / --ephemeral
    HandleOnStateless = 1 << 4,         // reports a saved conversation on a stateless turn
    SilentFreshWhenUnsupported = 1 << 5,// client cannot load by ID, adapter quietly runs a new conversation
    AcceptsMalformed = 1 << 6,          // passes a flag, name or path through as a handle
    ClaimsPlannedHandle = 1 << 7,       // reports the planned ID whatever the client said it loaded
    LeaksHandle = 1 << 8,               // the conversation ID appears in the answer
    StatelessAcceptsResume = 1 << 9,    // a stateless client that launches for Open / Resume
    CancelledAsSuccess = 1 << 10,       // a stopped resumed turn reported as Success
    OpenReportsNothing = 1 << 11,       // a successful open with no conversation ID
}

// A reference adapter over a fake client: no process, account or network. With Fault.None it follows every rule in
// docs/collaboration/sessions.md; each fault breaks one.
sealed class FakeNativeClient(NativeResumeDeclaration declaration, Fault fault = Fault.None) : INativeConformanceSubject, INativeSessionAdapter
{
    NativeScript script = new(true, "unset", NativeScriptEnd.Success);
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
        if (plan.Kind != NativeTurnKind.Stateless && !declaration.Declared && !Has(Fault.StatelessAcceptsResume)) return Refuse("fake.resume-unsupported");
        string? handle = null;
        switch (plan.Kind)
        {
            case NativeTurnKind.Stateless:
                Launch(NativeAddress.New, null, Has(Fault.PersistsStateless), true);
                handle = Has(Fault.HandleOnStateless) ? script.ReportedHandle : null;
                break;
            case NativeTurnKind.Open:
                Launch(Has(Fault.OpenUsesLatest) ? NativeAddress.Latest : NativeAddress.New, null, true, true);
                handle = Has(Fault.OpenReportsNothing) ? null : script.ReportedHandle;
                break;
            default:
                if (!Has(Fault.AcceptsMalformed) && !declaration.Accepts(plan.Handle)) return Refuse("fake.handle-shape");
                if (!script.RuntimeSupportsResume)
                {
                    if (!Has(Fault.SilentFreshWhenUnsupported)) { Launch(NativeAddress.ById, plan.Handle, true, false); return Refuse("fake.resume-unconfirmed"); }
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
        var end = script.End == NativeScriptEnd.Cancelled && Has(Fault.CancelledAsSuccess) ? NativeScriptEnd.Success : script.End;
        TurnResult result = end switch {
            NativeScriptEnd.Success => new(TurnStatus.Success, Has(Fault.LeaksHandle) && handle is not null ? "answer from " + handle : "fake answer", null, null, []),
            NativeScriptEnd.Failed => new(TurnStatus.Failed, null, null, "fake.failed", []),
            NativeScriptEnd.Cancelled => new(TurnStatus.Cancelled, null, null, null, []),
            _ => new(TurnStatus.Unknown, null, null, "fake.unknown", []) };
        return new(result, end == NativeScriptEnd.Success ? handle : null);
    }
}
