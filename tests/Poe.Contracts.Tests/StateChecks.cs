using System.Text.Json.Nodes;
using Poe.Contracts;

namespace Poe.Contracts.Tests;

internal static class StateChecks
{
    public static void Run(Action<bool,string> check,Action<ErrorCode,Action,string> refuses)
    {
        void Invalid(Action action,string name) => refuses(ErrorCode.InvalidInput,action,name);
        void InvalidState(Action action,string name) => refuses(ErrorCode.InvalidState,action,name);
        string fixture=Path.Combine(AppContext.BaseDirectory,"Fixtures");
        var room=Wire.Decode<Room>(File.ReadAllBytes(Path.Combine(fixture,"room.json")));
        var msg=Wire.Decode<Page<Message>>(File.ReadAllBytes(Path.Combine(fixture,"messages.json"))).Items[0];
        var write=new MessageWrite(msg.MessageId,msg.SenderKind,msg.SenderId,msg.RecipientIds,msg.Kind,msg.ReplyTo,
            msg.TurnId,msg.Content,msg.Artifacts,msg.Provenance,msg.Visibility);
        var plainRoom=JsonNode.Parse(Wire.Encode(room))!;
        plainRoom["data"]!.AsObject().Remove("createdUtc");
        Invalid(()=>Wire.Decode<Room>(System.Text.Encoding.UTF8.GetBytes(plainRoom.ToJsonString())),"room requires createdUtc");
        Invalid(()=>(room with {CreatedUtc=default}).Validate(),"room creation time must be set");
        Invalid(()=>(room with {Limits=null!}).Validate(),"in-process null room limits");
        Invalid(()=>new ArtifactRef(msg.MessageId,null!).Validate(),"in-process null artifact digest");
        Invalid(()=>(RoomLimits.Pilot with {MaxTurns=1}).Validate(),"one turn cannot cover both agents");
        Invalid(()=>(RoomLimits.Pilot with {ContextBytes=32767}).Validate(),"context below 32768 bytes");
        (RoomLimits.Pilot with {MaxTurns=2,ContextBytes=32768}).Validate();
        check(true,"minimum turn and context limits accepted");

        foreach (var code in new[]{ ErrorCode.InvalidState, ErrorCode.HostBusy })
        {
            var error=new ApiError(code,"Operator action unavailable");
            check(Wire.Decode<ApiError>(Wire.Encode(error))==error && RoomApi.HttpStatus(code)==409,code+" round-trips as HTTP 409");
        }
        foreach (var (sender,kind,id) in new[]{
            (SenderKind.Agent,MessageKind.System,msg.SenderId),
            (SenderKind.Operator,MessageKind.Synthesis,msg.SenderId),
            (SenderKind.System,MessageKind.System,msg.SenderId),
            (SenderKind.System,MessageKind.Proposal,Message.SystemSenderId) })
        {
            Invalid(()=>(msg with {SenderKind=sender,Kind=kind,SenderId=id}).Validate(),$"message refuses {sender}/{kind}/{id}");
            Invalid(()=>(write with {SenderKind=sender,Kind=kind,SenderId=id}).Validate(),$"write refuses {sender}/{kind}/{id}");
        }
        foreach (var sender in new[]{ SenderKind.Agent, SenderKind.Operator })
        {
            Invalid(()=>(msg with {SenderKind=sender,SenderId=Message.SystemSenderId}).Validate(),
                $"message refuses the reserved system ID for {sender}");
            Invalid(()=>(write with {SenderKind=sender,SenderId=Message.SystemSenderId}).Validate(),
                $"message write refuses the reserved system ID for {sender}");
        }
        foreach (var (sender,kind,id) in new[]{ (SenderKind.Operator,MessageKind.Review,msg.SenderId),
            (SenderKind.Agent,MessageKind.Synthesis,msg.SenderId), (SenderKind.System,MessageKind.System,Message.SystemSenderId) })
        {
            var stored=msg with {SenderKind=sender,Kind=kind,SenderId=id};
            var appended=write with {SenderKind=sender,Kind=kind,SenderId=id};
            check(Wire.Decode<Message>(Wire.Encode(stored)).SenderKind==sender &&
                Wire.Decode<MessageWrite>(Wire.Encode(appended)).SenderKind==sender,$"message and write round-trip {sender}/{kind}");
        }
        check(Message.SystemSenderId==Guid.Parse("7a1e4d2c-0b9f-4c6e-9d3a-5e8f1b2c3d4e"),"system sender has stable public identity");

        var definitions=new (string Reason,RoomState State)[]{
            (RoomReasons.Created,RoomState.Draft), (RoomReasons.OperatorStart,RoomState.Running),
            (RoomReasons.OperatorPause,RoomState.Paused),(RoomReasons.OperatorCancel,RoomState.Cancelled),
            (RoomReasons.UsageLimited,RoomState.Paused),(RoomReasons.AuthRequired,RoomState.Paused),
            (RoomReasons.TimedOut,RoomState.Paused),(RoomReasons.Denied,RoomState.Paused),
            (RoomReasons.HostStopped,RoomState.Paused),(RoomReasons.TurnUnknown,RoomState.Paused),(RoomReasons.TurnFailed,RoomState.Paused),(RoomReasons.PolicyDenied,RoomState.Paused),
            (RoomReasons.ContextBudget,RoomState.Paused),(RoomReasons.RecoveredUnknown,RoomState.Paused),
            (RoomReasons.SynthesisRecorded,RoomState.Completed),(RoomReasons.TurnPlanFinished,RoomState.Completed),
            (RoomReasons.RoomDeadline,RoomState.Completed),(RoomReasons.InternalError,RoomState.Failed)
        };
        string[] wireReasons=["created","operatorStart","operatorPause","operatorCancel","usageLimited","authRequired","timedOut",
            "denied","hostStopped","turnUnknown","turnFailed","policyDenied","contextBudget","recoveredUnknown","synthesisRecorded","turnPlanFinished","roomDeadline","internalError"];
        check(definitions.Select(x=>x.Reason).SequenceEqual(wireReasons),"reason constants exactly match the v1 wire vocabulary");
        foreach (var (reason,state) in definitions)
        {
            var kind=state==RoomState.Draft ? EventKind.RoomCreated : EventKind.StateChanged;
            var item=new RoomEvent(room.RoomId,room.Version,room.CreatedUtc,kind,null,state,null,reason);
            check(Wire.Decode<RoomEvent>(Wire.Encode(item))==item,$"published reason {reason} round-trips for {state}");
            Invalid(()=>(item with {State=RoomState.WaitingApproval}).Validate(),reason+" refuses the wrong resulting state");
        }
        foreach (var pauseReason in new[]{RoomReasons.HostStopped,RoomReasons.TurnUnknown})
        {
            foreach (var candidate in Enum.GetValues<RoomState>())
            {
                var stateWrite=new StateWrite(candidate,pauseReason);
                if (candidate==RoomState.Paused) { stateWrite.Validate(); check(true,pauseReason+" accepts Paused"); }
                else Invalid(stateWrite.Validate,pauseReason+" refuses "+candidate);
            }
        }
        var created=new RoomEvent(room.RoomId,1,room.CreatedUtc,EventKind.RoomCreated,null,RoomState.Draft,null,RoomReasons.Created);
        Invalid(()=>(created with {Kind=EventKind.StateChanged}).Validate(),"created only belongs to roomCreated");
        Invalid(()=>(created with {Reason=null}).Validate(),"roomCreated requires a reason");
        Invalid(()=>(created with {Reason="customStatus"}).Validate(),"unrecognized state event reason refused");
        Invalid(()=>new StateWrite(RoomState.Running,RoomReasons.OperatorPause).Validate(),"state write refuses mismatched reason");
        Invalid(()=>new StateWrite(RoomState.Draft,RoomReasons.Created).Validate(),"state write refuses created even with matching Draft destination");

        var turn=new TurnSummary(room.RoomId,msg.SenderId,1,null,null,null,[]);
        var posted=new RoomEvent(room.RoomId,msg.Sequence,msg.CreatedUtc,EventKind.MessagePosted,msg,null,null,null);
        var claimed=posted with {Kind=EventKind.TurnClaimed,Message=null,Turn=turn};
        var completed=claimed with {Kind=EventKind.TurnCompleted,Turn=turn with {Status=TurnStatus.Success}};
        foreach (var item in new[]{posted,claimed,completed})
        {
            check(Wire.Decode<RoomEvent>(Wire.Encode(item)).Reason==null,$"{item.Kind} accepts a null reason");
            Invalid(()=>(item with {Reason="valid.code"}).Validate(),$"{item.Kind} refuses a well-formed reason");
        }
        var decision=posted with {Kind=EventKind.ActionDecided,Message=null};
        check(Wire.Decode<RoomEvent>(Wire.Encode(decision)).Reason==null,"ActionDecided accepts a null reason");
        var coded=decision with {Reason="policy.decision_2026-ok"};
        check(Wire.Decode<RoomEvent>(Wire.Encode(coded)).Reason==coded.Reason,"ActionDecided accepts a valid non-state code");
        Invalid(()=>(decision with {Reason="invalid code"}).Validate(),"ActionDecided refuses a malformed reason code");
        foreach (var state in Enum.GetValues<RoomState>())
        {
            var terminal=state is RoomState.Completed or RoomState.Failed or RoomState.Cancelled;
            var holds=state is RoomState.Running or RoomState.WaitingApproval;
            check(RoomTransitions.HoldsSlot(state)==holds,state+" host slot");
            if (terminal) InvalidState(()=>RoomTransitions.RequirePost(state),state+" refuses operator post");
            else { RoomTransitions.RequirePost(state); check(true,state+" allows operator post"); }
            if (state!=RoomState.Running) InvalidState(()=>RoomTransitions.RequireClaim(state),state+" refuses a turn claim");
            else { RoomTransitions.RequireClaim(state); check(true,"Running accepts a turn claim"); }
            foreach (var act in Enum.GetValues<RoomAction>())
            {
                var next=(state,act) switch
                {
                    (RoomState.Draft or RoomState.Paused,RoomAction.Start)=>RoomState.Running,
                    (RoomState.Running or RoomState.WaitingApproval,RoomAction.Pause)=>RoomState.Paused,
                    (_,RoomAction.Cancel) when !terminal=>RoomState.Cancelled,
                    _=>(RoomState?)null
                };
                if (next.HasValue)
                {
                    var transition=RoomTransitions.ApplyOperator(state,act,true,false);
                    transition.Validate();
                    check(transition.State==next && transition.Reason==(act switch {RoomAction.Start=>"operatorStart",RoomAction.Pause=>"operatorPause",_=>"operatorCancel"}),$"{state} {act} reaches {next}");
                }
                else InvalidState(()=>RoomTransitions.ApplyOperator(state,act,true,false),$"{state} refuses {act}");
            }

            foreach (var (reason,resulting) in definitions)
            {
                bool allowed=(reason,state) switch
                {
                    (RoomReasons.Created or RoomReasons.OperatorStart or RoomReasons.OperatorPause or RoomReasons.OperatorCancel,_) => false,
                    (RoomReasons.InternalError,_) => !terminal,
                    (RoomReasons.RecoveredUnknown,RoomState.WaitingApproval) => true,
                    (_,RoomState.Running) => true,
                    _ => false
                };
                if (allowed)
                {
                    var result=RoomTransitions.ApplySystem(state,reason);
                    result.Validate(); check(result==new StateWrite(resulting,reason),$"system {state}/{reason} reaches {resulting}");
                }
                else InvalidState(()=>RoomTransitions.ApplySystem(state,reason),$"system refuses {state}/{reason}");
            }
        }
        InvalidState(()=>RoomTransitions.ApplyOperator(RoomState.Draft,RoomAction.Start,false,false),"first start requires a message");
        check(RoomTransitions.ApplyOperator(RoomState.Paused,RoomAction.Start,false,false).State==RoomState.Running,
            "operator can acknowledge and resume a pause");
        foreach (var state in new[]{ RoomState.Draft, RoomState.Paused })
            refuses(ErrorCode.HostBusy,()=>RoomTransitions.ApplyOperator(state,RoomAction.Start,true,true),state+" start against an occupied host slot");
        Invalid(()=>RoomTransitions.ApplySystem(RoomState.Running,null!),"null system reason yields InvalidInput");
        InvalidState(()=>RoomTransitions.ApplySystem(RoomState.Running,"unknownStatus"),"unknown system transition refuses");
    }
}
