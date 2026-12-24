using System.Collections.Immutable;
using Poe.Contracts;

namespace EngineScenarios;

// Amendment 3: a turn settles after the host stop, an operator pause or cancel, or a deadline.
// Only an adapter's Unknown survives that; every other late result keeps the earlier rewriting.
internal static class LateSettlementChecks
{
    const string Cleanup = "runtime.cleanup_unverified";
    static readonly TokenUsage Usage=new(7,3);

    internal enum Situation { HostStop, OperatorPause, OperatorCancel, TurnDeadline, RoomDeadline }

    static async Task<Guid> Started(Fixture d)
    {
        var room=await d.Service.CreateRoomAsync(d.Operator,new(Guid.NewGuid(),null,"Late settlement",RoomMode.Roundtable,
            [new(d.A,"author"),new(d.B,"critic")],RoomLimits.Pilot,Classification.NonSensitive),default);
        room=await d.Service.PostMessageAsync(d.Operator,room.RoomId,new(room.Version,Guid.NewGuid(),[],MessageKind.Question,null,"Brief"),default);
        room=await d.Service.CommandAsync(d.Operator,room.RoomId,RoomAction.Start,new(room.Version,Guid.NewGuid()),default);
        return room.RoomId;
    }
    static async Task<Room> Act(Fixture d,Guid r,RoomAction action)
    {
        var room=await d.Service.GetRoomAsync(d.Operator,r,default);
        return await d.Service.CommandAsync(d.Operator,r,action,new(room.Version,Guid.NewGuid()),default);
    }
    static async Task<ImmutableArray<RoomEvent>> History(Fixture d,Guid r)
    {
        var all=ImmutableArray.CreateBuilder<RoomEvent>(); long cursor=0;
        while (true)
        {
            var page=await d.Service.EventsAsync(d.Operator,r,cursor,50,default);
            if (page.NextCursor==cursor) return all.ToImmutable();
            all.AddRange(page.Items); cursor=page.NextCursor;
        }
    }
    static bool SameSlot(TurnRequest a,TurnRequest b)=>a.AgentId==b.AgentId && a.Purpose==b.Purpose && a.Round==b.Round && a.TurnId!=b.TurnId;

    // One dispatch whose adapter reply arrives after the situation has taken effect.
    static async Task<(Fixture Driver,Guid Room)> Late(Situation? situation,Func<CancellationToken,TurnResult> reply,
        Func<string,bool>? screen=null)
    {
        var d=new Fixture(hostScreen:screen); var r=await Started(d);
        using var host=new CancellationTokenSource();
        // Room time is one hour and turn time twelve minutes: leave ten minutes of room time.
        if (situation==Situation.RoomDeadline) d.Advance(TimeSpan.FromMinutes(50));
        d.Reply=async (_,ct)=>
        {
            switch (situation)
            {
                case Situation.HostStop: host.Cancel(); break;
                case Situation.OperatorPause: await Act(d,r,RoomAction.Pause); break;
                case Situation.OperatorCancel: await Act(d,r,RoomAction.Cancel); break;
                case Situation.TurnDeadline: d.Advance(TimeSpan.FromMinutes(12)); break;
                case Situation.RoomDeadline: d.Advance(TimeSpan.FromMinutes(10)); break;
            }
            return reply(ct);
        };
        await d.Step(r,host.Token);
        return (d,r);
    }

    sealed record Expect(TurnStatus Stored,string? StoredCode,RoomState State,string Reason);

    static async Task Verify(Action<bool,string> check,Situation situation,Func<CancellationToken,TurnResult> reply,
        TokenUsage? usage,Expect expect,string name)
    {
        var (d,r)=await Late(situation,reply);
        var h=await History(d,r);
        var turn=h.Single(e=>e.Kind==EventKind.TurnCompleted).Turn!;
        var lastState=h.Last(e=>e.Kind==EventKind.StateChanged);
        var room=await d.Service.GetRoomAsync(d.Operator,r,default);
        check(d.Calls.Count==1 && turn.TurnId==d.Calls[0].TurnId &&
            turn.Status==expect.Stored && turn.DiagnosticCode==expect.StoredCode && turn.Usage==usage &&
            !h.Any(e=>e.Message?.TurnId==d.Calls[0].TurnId) &&
            room.State==expect.State && lastState.State==expect.State && lastState.Reason==expect.Reason &&
            !await d.Step(r) && d.Calls.Count==1,name);
    }

    // Behaviour on main before Amendment 3. These must keep passing unchanged.
    static Expect Rewritten(Situation situation) => situation switch {
        Situation.HostStop=>new(TurnStatus.Cancelled,"engine.hostStopped",RoomState.Paused,RoomReasons.HostStopped),
        Situation.OperatorPause=>new(TurnStatus.Cancelled,null,RoomState.Paused,RoomReasons.OperatorPause),
        Situation.OperatorCancel=>new(TurnStatus.Cancelled,null,RoomState.Cancelled,RoomReasons.OperatorCancel),
        Situation.TurnDeadline=>new(TurnStatus.TimedOut,null,RoomState.Paused,RoomReasons.TimedOut),
        _=>new(TurnStatus.TimedOut,null,RoomState.Completed,RoomReasons.RoomDeadline) };

    internal static async Task RunPinned(Action<bool,string> check)
    {
        foreach (var situation in Enum.GetValues<Situation>())
        {
            await Verify(check,situation,_=>new TurnResult(TurnStatus.Success,"late answer",Usage,null,[]),Usage,Rewritten(situation),
                $"late Success after {situation} is recorded exactly as before Amendment 3");
            foreach (var status in new[]{TurnStatus.Failed,TurnStatus.Denied,TurnStatus.AuthRequired,TurnStatus.UsageLimited})
                await Verify(check,situation,_=>new TurnResult(status,null,Usage,"provider.stop",[]),Usage,Rewritten(situation),
                    $"late {status} after {situation} is recorded exactly as before Amendment 3");
            await Verify(check,situation,ct=>throw new OperationCanceledException(ct),null,Rewritten(situation),
                $"thrown cancellation after {situation} is recorded exactly as before Amendment 3");
        }
    }

    // #124: the store refused the turn's outcome, and the host stops. The outcome is written whatever the room's state.
    internal static async Task RunRefused(Action<bool,string> check)
    {
        async Task<(Fixture Driver,Guid Room)> Refused(Situation situation,TurnResult reply)
        {
            var d=new Fixture(); var r=await Started(d);
            using var host=new CancellationTokenSource();
            d.Reply=async (_,_)=>
            {
                if (situation==Situation.HostStop) host.Cancel();
                else await Act(d,r,situation==Situation.OperatorPause?RoomAction.Pause:RoomAction.Cancel);
                return reply;
            };
            d.FailCompletions=2;
            bool refused=false;
            try { await d.Step(r,host.Token); } catch (IOException) { refused=true; }
            check(refused && !(await History(d,r)).Any(e=>e.Kind==EventKind.TurnCompleted),$"the store refused the outcome, {situation}, {reply.Status}");
            return (d,r);
        }
        foreach (var situation in new[]{Situation.HostStop,Situation.OperatorPause,Situation.OperatorCancel})
            foreach (var reply in new TurnResult[]{new(TurnStatus.Unknown,null,Usage,Cleanup,[]),new(TurnStatus.Success,"late answer",Usage,null,[])})
            {
                var (d,r)=await Refused(situation,reply);
                await d.SettlePending(); await d.SettlePending();
                bool unknown=reply.Status==TurnStatus.Unknown;
                var expect=Rewritten(situation);
                if (unknown) expect=expect with {Stored=TurnStatus.Unknown,StoredCode=Cleanup,Reason=situation==Situation.HostStop?RoomReasons.TurnUnknown:expect.Reason};
                var h=await History(d,r);
                var room=await d.Service.GetRoomAsync(d.Operator,r,default);
                check(h.Single(e=>e.Kind==EventKind.TurnCompleted).Turn is {} turn && turn.Status==expect.Stored && turn.DiagnosticCode==expect.StoredCode && turn.Usage==Usage &&
                    room.State==expect.State && h.Last(e=>e.Kind==EventKind.StateChanged).Reason==expect.Reason && !h.Any(e=>e.Message?.TurnId==turn.TurnId),
                    $"a refused {reply.Status} after {situation} is written once at the host stop, with its usage, and the room is {expect.State}/{expect.Reason}");
            }

        // Refused again: reported, kept and written by the next attempt.
        {
            var (d,r)=await Refused(Situation.OperatorPause,new(TurnStatus.Unknown,null,Usage,Cleanup,[]));
            d.FailCompletions=2;
            bool again=false;
            try { await d.SettlePending(); } catch (IOException) { again=true; }
            await d.SettlePending();
            check(again && (await History(d,r)).Count(e=>e.Turn is {Status:TurnStatus.Unknown,DiagnosticCode:Cleanup})==1,"an outcome that is refused again is reported, kept and then written once");
        }

        // A recovery settled the claim first. Its record stands.
        {
            var (d,r)=await Refused(Situation.HostStop,new(TurnStatus.Success,"late answer",Usage,null,[]));
            await d.Store.RecoverIncompleteAsync(default);
            var before=await History(d,r);
            ErrorCode? code=null;
            try { await d.SettlePending(); } catch (ContractException e) { code=e.Code; }
            check(code==ErrorCode.Conflict && (await History(d,r)).Length==before.Length && before.Count(e=>e.Turn is {Status:TurnStatus.Unknown,Usage:null})==1,
                "a refused outcome never overwrites a recovery's record");
        }

        // The outcome lands and the store refuses the pause that follows from it. That pause is owed until it lands too.
        async Task<bool> Throws(Func<Task> action) { try { await action(); return false; } catch (IOException) { return true; } }
        async Task<(Fixture Driver,Guid Room)> Unpaused(string where)
        {
            var d=new Fixture(); var r=await Started(d);
            using var host=new CancellationTokenSource();
            d.Reply=(_,_)=>{ host.Cancel(); return Task.FromResult(new TurnResult(TurnStatus.Unknown,null,Usage,Cleanup,[])); };
            bool inTurn=where=="in the turn";
            if (inTurn) d.LoseNextTransition=true; else d.FailCompletions=2;
            bool refused=await Throws(()=>d.Step(r,host.Token));
            if (!inTurn)
            {
                d.LoseNextTransition=true;
                refused&=await Throws(where=="at the next step"?()=>d.Step(r):d.SettlePending);
            }
            check(refused && (await History(d,r)).Count(e=>e.Kind==EventKind.TurnCompleted)==1 && (await d.Service.GetRoomAsync(d.Operator,r,default)).State==RoomState.Running,
                $"the store took the outcome and refused its pause {where}");
            return (d,r);
        }
        foreach (var where in new[]{"in the turn","at the next step","at the host stop"})
        {
            var (d,r)=await Unpaused(where);
            d.LoseNextTransition=true;
            bool again=await Throws(d.SettlePending);
            await d.SettlePending();
            var h=await History(d,r);
            await d.SettlePending();
            check(again && h[^1] is {Kind:EventKind.StateChanged,State:RoomState.Paused,Reason:RoomReasons.TurnUnknown} && (await History(d,r)).Length==h.Length,
                $"a pause refused {where} is reported, retried and written once");
        }
        // What the operator did in the meantime stands.
        foreach (var actions in new RoomAction[][]{[RoomAction.Pause],[RoomAction.Cancel],[RoomAction.Pause,RoomAction.Start]})
        {
            var (d,r)=await Unpaused("in the turn");
            foreach (var action in actions) await Act(d,r,action);
            int before=(await History(d,r)).Length;
            await d.SettlePending();
            check((await History(d,r)).Length==before,$"a pause that was refused is not written over an operator {string.Join(" and ",actions)}");
        }
        // The room's time ran out in the meantime, and the next step completed it.
        {
            var (d,r)=await Unpaused("in the turn");
            await Act(d,r,RoomAction.Pause); await Act(d,r,RoomAction.Start);
            d.Advance(TimeSpan.FromHours(2)); await d.Step(r);
            int before=(await History(d,r)).Length;
            await d.SettlePending();
            check((await d.Service.GetRoomAsync(d.Operator,r,default)).State==RoomState.Completed && (await History(d,r)).Length==before,"a pause that was refused is not written over a completed room");
        }
        // A turn that ended well owes no pause.
        {
            var d=new Fixture(); var r=await Started(d);
            d.Reply=(_,_)=>Task.FromResult(new TurnResult(TurnStatus.Success,"answer",Usage,null,[]));
            await d.Step(r);
            await d.SettlePending();
            check((await d.Service.GetRoomAsync(d.Operator,r,default)).State==RoomState.Running,"a turn whose outcome and room are both written leaves nothing to settle");
        }
    }

    internal static async Task RunUnknown(Action<bool,string> check)
    {
        var unknown=new TurnResult(TurnStatus.Unknown,null,Usage,Cleanup,[]);
        foreach (var situation in Enum.GetValues<Situation>())
        {
            // Point 5: the operator's pause or cancel keeps its state and reason; only the turn carries Unknown.
            bool operatorStop=situation is Situation.OperatorPause or Situation.OperatorCancel;
            var expect=operatorStop
                ? Rewritten(situation) with {Stored=TurnStatus.Unknown,StoredCode=Cleanup}
                : new Expect(TurnStatus.Unknown,Cleanup,RoomState.Paused,RoomReasons.TurnUnknown);
            await Verify(check,situation,_=>unknown,Usage,expect,operatorStop
                ? $"late Unknown after {situation} is stored as Unknown with its diagnostic and usage and keeps the operator's state and reason"
                : $"late Unknown after {situation} is stored as Unknown with its diagnostic and usage and pauses with turnUnknown");
        }

        // Point 3: pause, then Start before the old turn settles, then the old turn settles Unknown.
        {
            var d=new Fixture(); var r=await Started(d);
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release=new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            d.Reply=(_,_)=>{ entered.SetResult(); return release.Task; };
            var inFlight=d.Step(r);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Act(d,r,RoomAction.Pause); await Act(d,r,RoomAction.Start);
            bool waited=!await d.Step(r);
            release.SetResult(unknown); await inFlight;
            var h=await History(d,r);
            check(waited && h[^1] is {Kind:EventKind.StateChanged,State:RoomState.Paused,Reason:RoomReasons.TurnUnknown} &&
                h[^2].Turn is {Status:TurnStatus.Unknown,DiagnosticCode:Cleanup} stored && stored.Usage==Usage &&
                stored.TurnId==d.Calls[0].TurnId && !h.Any(e=>e.Message?.TurnId==d.Calls[0].TurnId) &&
                !await d.Step(r) && d.Calls.Count==1,
                "an Unknown that settles after pause and Start pauses the restarted room with turnUnknown and dispatches nothing");
            await Act(d,r,RoomAction.Start); d.Reply=(_,_)=>Task.FromResult(new TurnResult(TurnStatus.Success,"answer",null,null,[]));
            await d.Step(r);
            check(d.Calls.Count==2 && SameSlot(d.Calls[0],d.Calls[1]),"Start after that turnUnknown dispatches the slot again with a new turn id");
        }

        // Points 3 and 4: pause, Start, the old turn settles Unknown, then a crash before the pause write.
        // The claim precedes the latest start; the settlement follows it in the stored events.
        {
            var d=new Fixture(); var r=await Started(d);
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release=new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            d.Reply=(_,_)=>{ entered.SetResult(); return release.Task; };
            var inFlight=d.Step(r);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Act(d,r,RoomAction.Pause); await Act(d,r,RoomAction.Start);
            d.LoseNextTransition=true;
            release.SetResult(unknown);
            bool lost=false;
            try { await inFlight; } catch (IOException) { lost=true; }
            var settled=await History(d,r);
            d.Reopen();
            bool idle=!await d.Step(r);
            var h=await History(d,r);
            check(lost && settled[^1].Turn is {Status:TurnStatus.Unknown,DiagnosticCode:Cleanup} && settled[^2].State==RoomState.Running &&
                idle && h.Length==settled.Length+1 && h[^1] is {State:RoomState.Paused,Reason:RoomReasons.TurnUnknown} && d.Calls.Count==1,
                "after pause, Start, an old Unknown settlement and a crash, the next step writes turnUnknown and dispatches nothing");
        }

        // Point 4: a crash between the Unknown settlement and its pause write.
        foreach (bool hostStops in new[]{false,true})
        {
            var d=new Fixture(); var r=await Started(d);
            using var host=new CancellationTokenSource();
            d.LoseNextTransition=true;
            d.Reply=(_,_)=>{ if (hostStops) host.Cancel(); return Task.FromResult(unknown); };
            bool lost=false;
            try { await d.Step(r,host.Token); } catch (IOException) { lost=true; }
            var settled=await History(d,r);
            d.Reopen();
            bool idle=!await d.Step(r);
            var h=await History(d,r);
            check(lost && settled[^1].Turn is {Status:TurnStatus.Unknown,DiagnosticCode:Cleanup} t && t.Usage==Usage &&
                idle && h.Length==settled.Length+1 && h[^1] is {State:RoomState.Paused,Reason:RoomReasons.TurnUnknown} &&
                d.Calls.Count==1,
                "after a crash before the pause write the next step writes turnUnknown and dispatches nothing, host stopping="+hostStops);
            await Act(d,r,RoomAction.Start); d.Reply=(_,_)=>Task.FromResult(new TurnResult(TurnStatus.Success,"answer",null,null,[]));
            await d.Step(r);
            check(d.Calls.Count==2 && SameSlot(d.Calls[0],d.Calls[1]),
                "Start after the re-derived turnUnknown dispatches the slot again with a new turn id, host stopping="+hostStops);
        }

        // Point 1: a refused Unknown stays Unknown, with provider.diagnostic and only usage that validates.
        foreach (var (name,reply,usage,screen) in new (string,TurnResult,TokenUsage?,Func<string,bool>?)[]{
            ("carrying an answer",new(TurnStatus.Unknown,"leaked answer",Usage,Cleanup,[]),Usage,null),
            ("carrying a reply route",new(TurnStatus.Unknown,null,Usage,Cleanup,[],new(MessageKind.Review,[],null)),Usage,null),
            ("with invalid usage and an answer",new(TurnStatus.Unknown,"leaked answer",new(-1,null),Cleanup,[]),null,null),
            ("whose diagnostic the screen refuses",new(TurnStatus.Unknown,null,Usage,"runtime.tokenleak",[]),Usage,v=>v.Contains("tokenleak")),
            ("whose disagreement the screen refuses",new(TurnStatus.Unknown,null,Usage,Cleanup,["tokenleak"]),Usage,v=>v.Contains("tokenleak")),
            ("whose screen throws",new(TurnStatus.Unknown,null,Usage,"runtime.boom",[]),Usage,v=>v=="runtime.boom"?throw new InvalidOperationException():false),
            ("marked reply.sensitive",new(TurnStatus.Unknown,null,Usage,"reply.sensitive",[]),Usage,null)})
        {
            var (d,r)=await Late(null,_=>reply,screen);
            var h=await History(d,r);
            check(h.Single(e=>e.Kind==EventKind.TurnCompleted).Turn is {Status:TurnStatus.Unknown,DiagnosticCode:"provider.diagnostic"} t &&
                t.Usage==usage && t.Disagreements.IsEmpty && !h.Any(e=>e.Message?.TurnId==d.Calls[0].TurnId) &&
                h[^1] is {State:RoomState.Paused,Reason:RoomReasons.TurnUnknown} && !await d.Step(r) && d.Calls.Count==1,
                "a refused Unknown "+name+" is stored as Unknown / provider.diagnostic and pauses with turnUnknown");
        }

        // Point 1: an accepted Unknown keeps only its diagnostic and usage, and never a host-reserved code.
        foreach (bool hostStops in new[]{false,true})
            foreach (var (name,reply,code) in new (string,TurnResult,string)[]{
                ("carrying disagreements",new(TurnStatus.Unknown,null,Usage,Cleanup,["A position from an unverified seat."]),Cleanup),
                ("carrying the recoveredUnknown code",new(TurnStatus.Unknown,null,Usage,RoomReasons.RecoveredUnknown,[]),"provider.diagnostic")})
            {
                var (d,r)=await Late(hostStops?Situation.HostStop:null,_=>reply);
                var h=await History(d,r);
                check(h.Single(e=>e.Kind==EventKind.TurnCompleted).Turn is {Status:TurnStatus.Unknown} t && t.DiagnosticCode==code &&
                    t.Usage==Usage && t.Disagreements.IsEmpty && h[^1] is {State:RoomState.Paused,Reason:RoomReasons.TurnUnknown},
                    $"an accepted Unknown {name} is stored with diagnostic {code}, its usage and no disagreements, host stopping={hostStops}");
            }

        // Point 1 with points 3 and 5: a refused Unknown under an operator stop or after the turn deadline.
        foreach (var situation in new[]{Situation.OperatorPause,Situation.OperatorCancel,Situation.TurnDeadline})
        {
            var expect=situation==Situation.TurnDeadline
                ? new Expect(TurnStatus.Unknown,"provider.diagnostic",RoomState.Paused,RoomReasons.TurnUnknown)
                : Rewritten(situation) with {Stored=TurnStatus.Unknown,StoredCode="provider.diagnostic"};
            await Verify(check,situation,_=>new TurnResult(TurnStatus.Unknown,"leaked answer",Usage,Cleanup,[]),Usage,expect,
                $"a refused Unknown after {situation} is stored as Unknown / provider.diagnostic with the room state and reason of points 3 and 5");
        }

        // Point 6: the old turn settles Unknown while the room is still Paused; Start then dispatches again.
        {
            var d=new Fixture(); var r=await Started(d);
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release=new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            d.Reply=(_,_)=>{ entered.SetResult(); return release.Task; };
            var inFlight=d.Step(r);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Act(d,r,RoomAction.Pause);
            release.SetResult(unknown); await inFlight;
            bool idle=!await d.Step(r);
            await Act(d,r,RoomAction.Start); d.Reply=(_,_)=>Task.FromResult(new TurnResult(TurnStatus.Success,"answer",null,null,[]));
            await d.Step(r);
            var h=await History(d,r);
            check(idle && h.Count(e=>e.Turn is {Status:TurnStatus.Unknown,DiagnosticCode:Cleanup})==1 &&
                d.Calls.Count==2 && SameSlot(d.Calls[0],d.Calls[1]) &&
                h.Count(e=>e.Kind==EventKind.StateChanged && e.State==RoomState.Paused)==1 && h.All(e=>e.Reason!=RoomReasons.TurnUnknown),
                "an Unknown settled while Paused, then Start, dispatches the slot again with a new turn id and no second pause");
        }

        // Point 1: the engine. prefix scrub still applies first.
        foreach (bool hostStops in new[]{false,true})
        {
            var (d,r)=await Late(hostStops?Situation.HostStop:null,
                _=>new TurnResult(TurnStatus.Unknown,null,Usage,"engine.hostStopped",[]));
            var h=await History(d,r);
            check(h.Single(e=>e.Kind==EventKind.TurnCompleted).Turn is {Status:TurnStatus.Unknown,DiagnosticCode:"provider.diagnostic"} &&
                h[^1] is {State:RoomState.Paused,Reason:RoomReasons.TurnUnknown} && h.All(e=>e.Reason!=RoomReasons.HostStopped),
                "an Unknown with an engine. diagnostic is stored as provider.diagnostic and pauses with turnUnknown, host stopping="+hostStops);
        }
    }
}
