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
}
