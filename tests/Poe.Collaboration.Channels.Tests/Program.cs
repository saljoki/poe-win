using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Poe.Collaboration.Channels;
using Poe.Contracts;

int checks=0;
void Check(bool condition,string name){if(!condition)throw new Exception("FAIL "+name);Console.WriteLine("PASS "+name);checks++;}
foreach(var channel in Enum.GetValues<ChatChannel>())
{
    string dir=Directory.CreateTempSubdirectory("poe-c12-").FullName;
    try {await Run(channel,dir);}
    finally {Directory.Delete(dir,true);}
}
// C22: mounted workers, host composition and read connectors over fake transports.
await WorkerChecks.RunAll(Check);
// C22 operational: the authenticated Telegram and WhatsApp transports over an in-memory HTTP provider.
await TransportChecks.RunAll(Check);
Console.WriteLine($"{checks} channel checks passed");

async Task Run(ChatChannel kind,string dir)
{
    string lane=kind.ToString(), creator=kind==ChatChannel.Telegram?"123456789":"15550102030";
    var dest=new Destination(kind,"synthetic-account",creator);var actor=new Caller(Guid.NewGuid());
    var service=new ServiceDouble();var clock=new ManualClock();
    TaskCompletionSource? stalled=null;
    var sent=new List<string>();var approved=new HashSet<Guid>();bool online=true,enable=true;
    var grants=new HashSet<RoomPermission>{RoomPermission.Select,RoomPermission.Reply};
    var room1=ServiceDouble.First;var room2=ServiceDouble.Second;
    bool Permit(Destination to,Caller op,Guid room,RoomPermission action,long? seq) =>
        to==dest && op==actor && (room==room1 || room==room2) && grants.Contains(action);
    Task Send(Destination to,string text,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();if(to!=dest)throw new Exception("foreign destination");
        if(!online)throw new IOException("private transport detail");if(stalled!=null)return stalled.Task;
        sent.Add(text);return Task.CompletedTask;
    }
    bool Export(Destination to,Caller op,Message msg)=>to==dest && op==actor && approved.Contains(msg.MessageId);
    RoomChannel Open(bool consent=true)=>new(dest,actor,service,dir,Permit,Send,()=>enable,clock,consent?Export:null);
    string seed=File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Fixtures",lane.ToLowerInvariant()+".json"));
    int next=100;
    byte[] Frame(string command,int? delivery=null,Action<JsonObject>? change=null)
    {
        var obj=JsonNode.Parse(seed)!.AsObject();int id=delivery??next++;
        if(kind==ChatChannel.Telegram)
        {
            var m=obj["message"]!;obj["update_id"]=id+100; m["message_id"]=id;m["date"]=clock.Now;m["text"]=command;
        }
        else {obj["id"]="wamid.FIXTURE"+id;obj["timestamp"]=clock.Now.ToString(System.Globalization.CultureInfo.InvariantCulture);obj["text"]!["body"]=command;}
        change?.Invoke(obj);return JsonSerializer.SerializeToUtf8Bytes(obj);
    }
    string Cmd(Guid id,string action)=>$"/room {id:D} {action}";
    async Task Expect(RoomChannel bridge,byte[] frame,ChannelResult expected,string title,bool verified=true)
    {var actual=await bridge.ReceiveAsync(frame,verified);Check(actual==expected,$"{lane}: {title} (expected {expected}, got {actual})");}

    using(var off=new RoomChannel(dest,actor,service,dir,Permit,Send,clock:clock))
    {
        await Expect(off,Frame(Cmd(room1,"select")),ChannelResult.Denied,"feature defaults off");
        Check(!Directory.EnumerateFiles(dir).Any() && service.Reads==0,lane+": disabled channel touches neither receipt storage nor service");
    }
    var selectedBytes=Encoding.UTF8.GetBytes(seed);var deliveredReply=Frame(Cmd(room1,"reply synthetic reply"),41);
    using(var bridge=Open())
    {
        await Expect(bridge,selectedBytes,ChannelResult.Denied,"authenticated delivery is mandatory",false);
        var stranger=Frame(Cmd(room1,"select"),change:o=>{
            if(kind==ChatChannel.Telegram){o["message"]!["from"]!["id"]=321;o["message"]!["chat"]!["id"]=321;}
            else o["from"]="321";
        });
        await Expect(bridge,stranger,ChannelResult.Denied,"unknown creator refused");
        await Expect(bridge,Frame(Cmd(room1,"select"),change:o=>{
            if(kind==ChatChannel.Telegram)o["message"]!["chat"]!["type"]="group";else o["group_id"]="group";
        }),ChannelResult.Ignored,"group delivery refused");
        await Expect(bridge,Frame(Cmd(room1,"select"),change:o=>{
            if(kind==ChatChannel.Telegram)o["message"]!["forward_origin"]=new JsonObject();else o["context"]=new JsonObject{["forwarded"]=true};
        }),ChannelResult.Ignored,"forwarded delivery refused");
        Check(service.Reads==0 && sent.Count==0,lane+": unauthenticated and indirect messages never disclose or read");
        await Expect(bridge,Frame("ordinary chat for the existing lane"),ChannelResult.Ignored,"non-Rooms text is untouched");
        await Expect(bridge,Encoding.UTF8.GetBytes("{"),ChannelResult.Ignored,"malformed event refused");
        await Expect(bridge,new byte[32769],ChannelResult.Ignored,"oversized transport frame refused");
        await Expect(bridge,Frame(Cmd(room1,"reply preselect")),ChannelResult.Denied,"explicit selection required");
        await Expect(bridge,selectedBytes,ChannelResult.Selected,"fixture selects an approved direct room");
        await Expect(bridge,selectedBytes,ChannelResult.Duplicate,"redelivered selection suppressed");
        await Expect(bridge,Frame(Cmd(room2,"reply wrong")),ChannelResult.Denied,"explicit target must equal selected room");
        await Expect(bridge,Frame(Cmd(room1,"start")),ChannelResult.Denied,"remote lifecycle command refused");
        await Expect(bridge,Frame(Cmd(room1,"reply "+new string('中',1400))),ChannelResult.Denied,"oversized UTF-8 command refused");
        await Expect(bridge,deliveredReply,ChannelResult.Posted,"reply goes through the canonical service");
        var entry=service.Posts.Single();
        Check(entry.Actor==actor && entry.Room==room1 && entry.Post.ExpectedVersion==4 && entry.Post.Content=="synthetic reply" &&
            entry.Post.RecipientIds.Length==0 && entry.Post.Kind==MessageKind.Question,lane+": trusted room actor, version and broadcast scope");
        await Expect(bridge,deliveredReply,ChannelResult.Duplicate,"inbound duplicate produces only one post");
        await Expect(bridge,Frame(Cmd(room2,"select"),41),ChannelResult.Duplicate,"modified replay cannot change room selection");
        await Expect(bridge,Frame(Cmd(room1,"status")),ChannelResult.Denied,"status export needs independent permission");
        grants.Add(RoomPermission.Status);
        await Expect(bridge,Frame(Cmd(room1,"status")),ChannelResult.Delivered,"explicit status disclosure");
        Check(sent.Count==1 && sent[0].Contains("Running",StringComparison.Ordinal) && !sent[0].Contains("private fixture title",StringComparison.Ordinal),
            lane+": status omits room title, transcript and participants");
        service.History[(room1,4)]=service.Row(room1,4,"<literal untrusted fixture text>");
        await Expect(bridge,Frame(Cmd(room1,"show 4")),ChannelResult.Denied,"no transcript export by default");
        grants.Add(RoomPermission.ShowMessage);
        await Expect(bridge,Frame(Cmd(room1,"show 4")),ChannelResult.Denied,"routing permission is insufficient to disclose a record");
        approved.Add(service.History[(room1,4)].MessageId);
        var show=Frame(Cmd(room1,"show 4"));
        await Expect(bridge,show,ChannelResult.Delivered,"explicitly approved single record can be sent");
        Check(sent[^1]=="<literal untrusted fixture text>",lane+": exact approved content carried as plain text");
        await Expect(bridge,show,ChannelResult.Duplicate,"remote reply is not delivered twice");
        foreach(var scope in new[]{Visibility.Recipients,Visibility.Operator})
        {
            var row=service.Row(room1,5,"private",scope);approved.Add(row.MessageId);service.History[(room1,5)]=row;
            await Expect(bridge,Frame(Cmd(room1,"show 5")),ChannelResult.Denied,"private row excluded even with an export approval: "+scope);
        }
        foreach(var row in new[]{service.Row(room2,6,"wrong room"),service.Row(room1,7,"wrong sequence"),service.Row(room1,6,new string('中',1400))})
        {
            service.History[(room1,6)]=row;approved.Add(row.MessageId);
            await Expect(bridge,Frame(Cmd(room1,"show 6")),ChannelResult.Denied,"service output must satisfy room/sequence/wire bounds");
        }
        service.AfterPage=()=>grants.Remove(RoomPermission.ShowMessage);
        await Expect(bridge,Frame(Cmd(room1,"show 4")),ChannelResult.Denied,"export rechecks revoked permission after the read");
        service.AfterPage=null;
        service.Rooms[room1]=service.Rooms[room1] with {Classification=Classification.Private};
        await Expect(bridge,Frame(Cmd(room1,"status")),ChannelResult.Denied,"room classification rechecked at delivery");
        await Expect(bridge,Frame(Cmd(room1,"reply private")),ChannelResult.Denied,"sensitive room refuses remote participation");
        service.Rooms[room1]=service.Rooms[room1] with {Classification=Classification.NonSensitive};
        stalled=new(TaskCreationOptions.RunContinuationsAsynchronously);
        using(var stop=new CancellationTokenSource())
        {
            var pausedSend=Frame(Cmd(room1,"status"));
            var pending=bridge.ReceiveAsync(pausedSend,true,stop.Token);
            Check(!pending.IsCompleted && (await service.GetRoomAsync(actor,room1,default)).State==RoomState.Running,
                lane+": blocked channel send leaves the local room service available");
            await Expect(bridge,Frame(Cmd(room1,"status")),ChannelResult.Unavailable,"busy channel has no unbounded delivery queue");
            try {bridge.Dispose();throw new Exception("active receipt lease was released");}
            catch(InvalidOperationException){Check(true,lane+": active delivery retains its receipt lease until drained");}
            stop.Cancel();
            try {await pending.WaitAsync(TimeSpan.FromSeconds(2));throw new Exception("channel ignored cancellation");}
            catch(OperationCanceledException){Check(true,lane+": caller detaches from stalled transport");}
            await Expect(bridge,Frame(Cmd(room1,"reply during cancelled send")),ChannelResult.Unavailable,"cancelled transport retains the single delivery slot");
            try {bridge.Dispose();throw new Exception("cancelled but outstanding sender released its lease");}
            catch(InvalidOperationException){Check(true,lane+": cancelled transport retains the account lease");}
            stalled.SetException(new IOException("late synthetic send failure"));stalled=null;
            await Expect(bridge,pausedSend,ChannelResult.Duplicate,"cancelled delivery stays claimed");
        }
        service.PendingPost=new(TaskCreationOptions.RunContinuationsAsynchronously);
        using(var stop=new CancellationTokenSource())
        {
            var frame=Frame(Cmd(room1,"reply delayed service"));
            var waiting=bridge.ReceiveAsync(frame,true,stop.Token);
            Check(!waiting.IsCompleted,lane+": synthetic canonical post is pending");
            stop.Cancel();
            try {await waiting.WaitAsync(TimeSpan.FromSeconds(2));throw new Exception("post ignored cancellation");}
            catch(OperationCanceledException){Check(true,lane+": caller detaches from stalled canonical service");}
            await Expect(bridge,Frame(Cmd(room1,"status")),ChannelResult.Unavailable,"cancelled service retains the single delivery slot");
            try {bridge.Dispose();throw new Exception("cancelled but outstanding post released its lease");}
            catch(InvalidOperationException){Check(true,lane+": cancelled service retains the account lease");}
            service.PendingPost.SetResult(service.Rooms[room1]);service.PendingPost=null;
            await Expect(bridge,frame,ChannelResult.Duplicate,"late post completion preserves its receipt");
        }
        online=false;
        await Expect(bridge,Frame(Cmd(room1,"status")),ChannelResult.Unavailable,"transport outage stays local to delivery");
        await Expect(bridge,Frame(Cmd(room1,"reply room still works")),ChannelResult.Posted,"room still accepts a canonical post during channel outage");
        online=true;
        service.FailAfterAppend=true;
        var lost=Frame(Cmd(room1,"reply response lost"));
        await Expect(bridge,lost,ChannelResult.Unavailable,"uncertain service result reported locally");
        service.FailAfterAppend=false;
        await Expect(bridge,lost,ChannelResult.Duplicate,"ambiguous delivery never appends twice");
        service.Conflict=true;
        await Expect(bridge,Frame(Cmd(room1,"reply stale")),ChannelResult.Stale,"concurrent change requires fresh operator action");
        service.Conflict=false;
        var old=Frame(Cmd(room1,"reply expired"));clock.Now+=301;
        await Expect(bridge,old,ChannelResult.Stale,"expired backlog refused");
        var future=Frame(Cmd(room1,"status"),change:o=>{
            if(kind==ChatChannel.Telegram)o["message"]!["date"]=clock.Now+31;else o["timestamp"]=(clock.Now+31).ToString();
        });
        await Expect(bridge,future,ChannelResult.Stale,"future event refused");
        await Expect(bridge,Frame(Cmd(room2,"select")),ChannelResult.Selected,"switch selects a different room");
        await Expect(bridge,Frame(Cmd(room1,"reply old destination")),ChannelResult.Denied,"old explicit target remains denied after switch");
        await Expect(bridge,Frame(Cmd(room2,"reply second discussion")),ChannelResult.Posted,"new selection receives the reply");
        Check(service.Posts[^1].Room==room2 && service.Posts.Count==4,lane+": exact routed mutations");
        deliveredReply=Frame(Cmd(room2,"reply durable"),68);
        await Expect(bridge,deliveredReply,ChannelResult.Posted,"delivery persisted before action");
        using var simultaneous=Open();
        await Expect(simultaneous,Frame(Cmd(room2,"select")),ChannelResult.Unavailable,"second worker cannot acquire account lease");
        enable=false; await Expect(bridge,Frame(Cmd(room2,"status")),ChannelResult.Denied,"revoked enrollment blocks session");
        enable=true; await Expect(bridge,Frame(Cmd(room2,"status")),ChannelResult.Denied,"reenrollment requires explicit reselection");
    }
    using(var restarted=Open(false))
    {
        await Expect(restarted,deliveredReply,ChannelResult.Duplicate,"restart retains unexpired receipts");
        await Expect(restarted,Frame(Cmd(room2,"status")),ChannelResult.Denied,"restart has no selected room");
        await Expect(restarted,Frame(Cmd(room1,"select")),ChannelResult.Selected,"explicit selection after restart");
        grants.Add(RoomPermission.ShowMessage);
        await Expect(restarted,Frame(Cmd(room1,"show 4")),ChannelResult.Denied,"omitting local content approval disables export");
        service.FailGet=true;
        await Expect(restarted,Frame(Cmd(room1,"status")),ChannelResult.Unavailable,"service failure stays local");
        service.FailGet=false;
    }
    var journal=Directory.GetFiles(dir,"*.json").Single();
    string saved=File.ReadAllText(journal);
    Check(!saved.Contains("synthetic reply") && !saved.Contains("private") && !saved.Contains(creator) && !saved.Contains(room1.ToString()),
        lane+": journal retains hashes and time only");
    var full=JsonNode.Parse(saved)!;
    var data=full["Receipts"]!.AsObject();
    var marker=Enumerable.Range(0,1024).Select(i=>i.ToString("x64")).GetEnumerator();
    while(data.Count<1024 && marker.MoveNext())data[marker.Current]=clock.Now+300;
    File.WriteAllText(journal,full.ToJsonString());
    using(var bounded=Open())
    {
        await Expect(bounded,Frame(Cmd(room1,"select")),ChannelResult.Unavailable,"full active receipt window refuses excess traffic");
        clock.Now+=301;
        await Expect(bounded,Frame(Cmd(room1,"select")),ChannelResult.Selected,"expired receipts free capacity");
        clock.Now--;
        await Expect(bounded,Frame(Cmd(room1,"status")),ChannelResult.Unavailable,"clock rollback cannot reopen the replay window");
        clock.Now++;
    }
    File.Delete(journal);
    using(var missing=Open())await Expect(missing,Frame(Cmd(room1,"select")),ChannelResult.Unavailable,"missing journal on existing account refuses");
    File.WriteAllText(journal,"{}");
    using var corrupt=Open();int before=service.Reads;
    await Expect(corrupt,Frame(Cmd(room1,"select")),ChannelResult.Unavailable,"damaged receipt state refuses the lane");
    Check(service.Reads==before,lane+": damaged receipt store cannot reach room service");
    await PhoneChecks();

    async Task PhoneChecks()
    {
        string scratch=Directory.CreateDirectory(Path.Combine(dir,"phone")).FullName;
        string spool=Directory.CreateDirectory(Path.Combine(scratch,"receipts")).FullName;
        var phone=new ServiceDouble();
        var sent=new List<string>();var audit=new List<IngressAudit>();bool active=true,replyAllowed=true,failSend=false,failAudit=false,revokeOnAudit=false;
        var aliases=new Dictionary<string,Guid>{{"work",room1},{"other",room2}};
        bool Allow(Destination d,Caller c,Guid r,RoomPermission op,long? seq)=>
            d==dest && c==actor && (r==room1 || r==room2) && (op!=RoomPermission.Reply || replyAllowed);
        Task Ack(Destination d,string text,CancellationToken ct)
        {
            if(d!=dest)throw new Exception("wrong acknowledgement destination");
            ct.ThrowIfCancellationRequested();if(failSend)throw new IOException("synthetic acknowledgement outage");
            sent.Add(text);return Task.CompletedTask;
        }
        Task Record(IngressAudit entry,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if(failAudit)throw new IOException("synthetic audit outage");
            audit.Add(entry);if(revokeOnAudit)replyAllowed=false;return Task.CompletedTask;
        }
        var confirmed=new List<(IngressAudit Source,long Version)>();
        bool failConfirm=false;
        TaskCompletionSource? confirming=null;
        Task Confirm(IngressAudit entry,long version,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            confirmed.Add((entry,version));
            if(failConfirm)throw new IOException("synthetic confirmation outage");
            return confirming?.Task??Task.CompletedTask;
        }
        RoomChannel Phone(string path)=>new(dest,actor,phone,path,Allow,Ack,()=>active,clock,
            (_,_,m)=>m.Content=="approved message",aliases,true,Record,Confirm);
        long initialSelectionTime=clock.Now;
        byte[] At(string command,long when,int? eventId=null)=>Frame(command,eventId,o=>{
            if(kind==ChatChannel.Telegram)o["message"]!["date"]=when;
            else o["timestamp"]=when.ToString(System.Globalization.CultureInfo.InvariantCulture);
        });
        var phoneReply=At("/room reply phone input",initialSelectionTime+1,9901);
        const string denied="Command refused. Check the selection and local permissions.";
        const string stale="Command expired or the room changed. Send a fresh command.";
        const string duplicate="Already received. Check the original outcome before retrying.";
        Guid captured;
        using(var routed=Phone(spool))
        {
            async Task Result(byte[] frame,ChannelResult result,string ack,string title)
            {
                int count=sent.Count;
                await Expect(routed,frame,result,title);
                Check(sent.Count==count+1 && sent[^1]==ack,lane+": "+title+" exact creator acknowledgment");
            }
            var valid=Frame("/room select work");
            byte[] Padded(int size)
            {
                var bytes=new byte[size];valid.CopyTo(bytes,0);
                bytes.AsSpan(valid.Length).Fill((byte)' ');return bytes;
            }
            await Expect(routed,Padded(32769),ChannelResult.Ignored,"valid JSON one byte beyond 32 KiB never routes");
            if(kind==ChatChannel.Telegram)
            {
                foreach(var (name,change) in new (string,Action<JsonObject>)[] {
                    ("via_bot",o=>o["message"]!["via_bot"]=new JsonObject{["id"]=888,["is_bot"]=true,["first_name"]="fixture"}),
                    ("sender_chat",o=>o["message"]!["sender_chat"]=new JsonObject{["id"]=-99,["type"]="channel"}),
                    ("bot sender",o=>o["message"]!["from"]!["is_bot"]=true),
                    ("different private chat",o=>o["message"]!["chat"]!["id"]=999)})
                    await Expect(routed,Frame("/room select work",change:change),ChannelResult.Ignored,"private routing rejects "+name);
            }
            await Expect(routed,Frame("/room select work"),ChannelResult.Denied,"unverified event has no acknowledgment",false);
            await Expect(routed,Frame("/room select work",change:o=>{
                if(kind==ChatChannel.Telegram){o["message"]!["from"]!["id"]=321;o["message"]!["chat"]!["id"]=321;}
                else o["from"]="321";
            }),ChannelResult.Denied,"wrong creator has no acknowledgment");
            await Expect(routed,Frame("something else"),ChannelResult.Ignored,"ordinary conversation has no acknowledgment");
            active=false;await Expect(routed,Frame("/room status"),ChannelResult.Denied,"disabled enrollment has no acknowledgment");
            active=true;Check(sent.Count==0 && phone.Reads==0,lane+": no acknowledgments or service reads before creator, enrollment and frame checks");
            aliases["work"]=room2;
            await Result(Padded(32768),ChannelResult.Selected,"Room selected.","exactly 32 KiB selects enrolled alias");
            aliases["work"]=room1;
            clock.Now++;await Result(phoneReply,ChannelResult.Posted,"Reply posted.","selected reply uses local alias snapshot");
            var posted=phone.Posts.Single();
            captured=posted.Post.IdempotencyKey;
            Check(posted.Room==room1 && posted.Post.Content=="phone input" && audit.SequenceEqual([new(kind,actor.ActorId,room1,captured)]),
                lane+": local ingress evidence joins authenticated source, actor and room to canonical post key");
            Check(confirmed.SequenceEqual([(audit.Single(),5L)]),lane+": commit confirmation carries the durable ingress identity and returned room version");
            await Result(phoneReply,ChannelResult.Duplicate,duplicate,"duplicate reports receipt without a second outcome");
            Check(phone.Posts.Count==1 && audit.Count==1 && confirmed.Count==1,lane+": duplicate does not repeat either audit callback or mutation");
            await Result(Frame("/room status"),ChannelResult.Delivered,$"Room {room1:D}: Running (version 5).","selected status sends only disclosed status");
            phone.History[(room1,4)]=phone.Row(room1,4,"approved message");
            await Result(Frame("/room show 4"),ChannelResult.Delivered,"approved message","selected show sends only approved message");
            var expired=Frame("/room reply old");clock.Now+=301;
            await Result(expired,ChannelResult.Stale,"Command expired or the room changed. Send a fresh command.","expired reply has fixed advice");
            clock.Now-=301;
            await Result(Frame("/room select not-enrolled"),ChannelResult.Denied,denied,"unknown alias refused");
            await Result(Frame("/room reply after failed switch"),ChannelResult.Denied,denied,"failed alias selection clears previous route");
            clock.Now++;
            await Result(Frame("/room select other"),ChannelResult.Selected,"Room selected.","second alias is selectable");
            long switched=clock.Now;clock.Now++;
            await Result(At("/room reply delayed from work",switched-1),ChannelResult.Stale,stale,"late shorthand cannot cross a room switch");
            await Result(At("/room reply ambiguous",switched),ChannelResult.Stale,stale,"same-second shorthand cannot cross a room switch");
            await Result(At("/room select work",switched-1),ChannelResult.Stale,stale,"late selection cannot steal newer route");
            await Result(Frame(Cmd(room1,"reply explicit")),ChannelResult.Denied,denied,"conflicting explicit target cannot fall back to current alias");
            replyAllowed=false;await Result(Frame("/room reply revoked"),ChannelResult.Denied,denied,"short reply checks current grants");
            replyAllowed=true;failAudit=true;await Expect(routed,Frame("/room reply audit unavailable"),ChannelResult.Unavailable,"failed audit prevents remote steering");
            Check(phone.Posts.Count==1,lane+": audit is durable before service post");
            failAudit=false;revokeOnAudit=true;
            await Result(Frame("/room reply revoked while saving attribution"),ChannelResult.Denied,denied,"authorization rechecked after recording the ingress");
            Check(phone.Posts.Count==1,lane+": revoked audit intent has no committed post");
            revokeOnAudit=false;replyAllowed=true;failSend=true;
            await Expect(routed,Frame("/room reply confirmation lost"),ChannelResult.Posted,"ack outage preserves a committed post");
            Check(phone.Posts[^1].Room==room2 && phone.Posts[^1].Post.IdempotencyKey!=captured,lane+": distinct event keys and selected room on switch");
            failSend=false;
            await Result(At("/room select work",switched),ChannelResult.Selected,"Room selected.","explicit selection accepts a same-second switch");
            await Result(Frame("/room reply uncertain route"),ChannelResult.Stale,stale,"two same-second selections require a later selection for shorthand");
            await Result(Frame("/room select other"),ChannelResult.Selected,"Room selected.","later selection restores ordered short commands");
            clock.Now++;phone.FailAfterAppend=true;
            await Expect(routed,Frame("/room reply uncertain"),ChannelResult.Unavailable,"unknown service outcome stays indeterminate");
            Check(audit[^1].PostKey==phone.Posts[^1].Post.IdempotencyKey,lane+": write-ahead source survives lost canonical response");
            Check(confirmed.All(x=>x.Source.PostKey!=audit[^1].PostKey),lane+": uncertain service result has no commit confirmation");
            phone.FailAfterAppend=false;
            int postsBefore=phone.Posts.Count;
            var failedConfirmation=Frame("/room reply confirmation sink failure");
            failConfirm=true;
            await Result(failedConfirmation,ChannelResult.Posted,"Reply posted.","confirmation exception preserves committed state");
            failConfirm=false;
            await Result(failedConfirmation,ChannelResult.Duplicate,duplicate,"failed confirmation cannot repeat the post");
            Check(phone.Posts.Count==postsBefore+1 && audit[^1]==confirmed[^1].Source,lane+": failed confirmation leaves durable intent and exactly one canonical post");

            phone.PendingPost=new();phone.PendingPost.SetResult(phone.Rooms[room2] with {Version=87});
            await Result(Frame("/room reply accepted version"),ChannelResult.Posted,"Reply posted.","service supplies the authoritative receipt version");
            Check(confirmed[^1]==(audit[^1],87L),lane+": exact returned version is independent of the request version");
            phone.PendingPost=null;

            var stalledFrame=Frame("/room reply slow confirmation");
            using var cancel=new CancellationTokenSource();
            confirming=new(TaskCreationOptions.RunContinuationsAsynchronously);
            int sentBefore=sent.Count,postsAtStart=phone.Posts.Count;
            var awaitingReceipt=routed.ReceiveAsync(stalledFrame,true,cancel.Token);
            Check(!awaitingReceipt.IsCompleted && phone.Posts.Count==postsAtStart+1,lane+": confirmation only starts after service commit");
            // Exercise both the five-second bridge deadline and an independently cancelled caller.
            if(kind==ChatChannel.WhatsApp)cancel.Cancel();
            var settled=await awaitingReceipt.WaitAsync(TimeSpan.FromSeconds(10));
            Check(settled==ChannelResult.Posted && sent.Count==sentBefore,lane+": expired or cancelled confirmation preserves Posted without another send");
            await Expect(routed,Frame("/room status"),ChannelResult.Unavailable,"outstanding confirmation retains the worker slot");
            try{routed.Dispose();throw new Exception("outstanding confirmation released its receipt lease");}
            catch(InvalidOperationException){Check(true,lane+": outstanding confirmation retains the account lease");}
            using(var competitor=Phone(spool))
                await Expect(competitor,Frame("/room select work"),ChannelResult.Unavailable,"second worker cannot acquire the lease during late confirmation");
            var latest=confirmed[^1];int confirmationCount=confirmed.Count;
            confirming.SetException(new IOException("late synthetic confirmation failure"));confirming=null;
            await Result(stalledFrame,ChannelResult.Duplicate,duplicate,"late confirmation failure leaves claimed delivery intact");
            Check(latest.Source==audit[^1] && phone.Posts.Count==postsAtStart+1 && confirmed.Count==confirmationCount,
                lane+": late completion never repeats confirmation or post");
        }
        using(var restarted=Phone(spool))
        {
            var missed=Frame("/room reply before reselection");
            await Expect(restarted,missed,ChannelResult.Denied,"restart refuses implicit posting before selection");
            Check(sent[^1]==denied,lane+": restart reports the selection requirement");
            await Expect(restarted,Frame("/room select work"),ChannelResult.Selected,"restart can select mnemonic");
            await Expect(restarted,missed,ChannelResult.Duplicate,"restart refusal consumed its event");
            clock.Now++;await Expect(restarted,Frame("/room reply fresh"),ChannelResult.Posted,"fresh event after selection succeeds");
        }
        using(var separate=Phone(Directory.CreateDirectory(Path.Combine(scratch,"other-journal")).FullName))
        {
            await Expect(separate,At("/room select work",initialSelectionTime),ChannelResult.Selected,"independent empty test journal");
            await Expect(separate,phoneReply,ChannelResult.Posted,"same transport event reaches canonical service after journal reset");
            Check(phone.Posts[^1].Post.IdempotencyKey==captured,lane+": same transport event derives identical canonical idempotency key across independent journals");
        }
        var linked=Path.Combine(scratch,"linked-parent");
        var file=Directory.GetFiles(spool,"*.json").Single();
        var snapshot=File.ReadAllBytes(file);
        try {Directory.CreateSymbolicLink(linked,scratch);}
        catch(Exception e) when(OperatingSystem.IsWindows() && (e is UnauthorizedAccessException || e is IOException && (e.HResult&0xffff)==1314))
        {Console.WriteLine("SKIP "+lane+": creating symlinks requires Windows Developer Mode or SeCreateSymbolicLinkPrivilege");return;}
        using(var viaLink=Phone(Path.Combine(linked,"receipts")))
            await Expect(viaLink,Frame("/room select work"),ChannelResult.Unavailable,"linked receipt directory ancestor refuses");
        Directory.Delete(linked);
        string original=file+".original";File.Move(file,original);File.CreateSymbolicLink(file,original);
        using(var viaLink=Phone(spool))
            await Expect(viaLink,Frame("/room select work"),ChannelResult.Unavailable,"linked journal file refuses");
        Check(File.ReadAllBytes(original).SequenceEqual(snapshot) && (File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0,
            lane+": rejected links preserve target's original receipt bytes");
        File.Delete(file);File.Move(original,file);
    }

}
