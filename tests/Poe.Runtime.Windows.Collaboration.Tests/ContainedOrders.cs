using System.Text;
using System.Text.Json.Nodes;
using Poe.Contracts;
using Poe.Providers;
using Poe.Providers.Google;
using Poe.Runtime.Windows.Collaboration;

namespace Poe.Rooms.BoundaryFixture;

// What a contained client can say about how its turn ends, against every moment at which a stop can meet it. Each row drives the
// package's own launch plan and conversation, ContainedTurn and the seat's adapter, and then asks whether the next room starts the client.
// The pipes are in memory, so the test decides what the host has read when the stop arrives, and Steps lets the stop wait until the host
// itself only waits. ContainedChecks.Turns has real pipes.
internal static class ContainedOrders
{
    enum Order
    {
        Read,       // the client still runs, and the host has read all it said
        Unread,     // the client still runs, and the host has read none of its last words
        Gone,       // the client has exited and its pipes are closed, and the host has noticed neither
        Child,      // the client has exited and a child holds its pipes, and the host has read all it said
        ChildUnread // the same, and the host has read none of its last words
    }
    static readonly Dictionary<Order,string> Orders=new(){[Order.Read]="read, client running",[Order.Unread]="unread, client running",[Order.Gone]="unread, client gone",
        [Order.Child]="read, client gone, a child holds its pipes",[Order.ChildUnread]="unread, client gone, a child holds its pipes"};
    static readonly string[] Stops=["no stop","cancel","deadline"];

    // One direction of a client's standard streams. While it is held, what is written stays unread.
    sealed class Wire : Stream
    {
        readonly Lock gate=new();
        readonly Queue<byte> bytes=new();
        TaskCompletionSource changed=New(),drained=New();
        bool held,closed;
        static TaskCompletionSource New()=>new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Change(Action change){lock(gate){change();changed.TrySetResult();changed=New();}}
        internal void Hold()=>Change(()=>held=true);
        internal void Release()=>Change(()=>held=false);
        // The far end closes. What it wrote can still be read; what is written to it from now on is refused.
        internal void End()=>Change(()=>closed=true);
        // The reader has had everything written so far and has come back for more.
        internal Task Drained {get{lock(gate)return drained.Task;}}
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancel=default)
        {
            while(true)
            {
                cancel.ThrowIfCancellationRequested();
                Task wait;
                lock(gate)
                {
                    int count=0;
                    if(!held)
                    {
                        while(count<buffer.Length && bytes.TryDequeue(out byte next))buffer.Span[count++]=next;
                        if(count>0 || closed)return count;
                        drained.TrySetResult();
                    }
                    wait=changed.Task;
                }
                await wait.WaitAsync(cancel);
            }
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken cancel=default)
        {
            lock(gate)
            {
                if(closed)return ValueTask.FromException(new IOException("The far end of the pipe is closed"));
                foreach(byte next in buffer.Span)bytes.Enqueue(next);
                drained=New();changed.TrySetResult();changed=New();
            }
            return ValueTask.CompletedTask;
        }
        protected override void Dispose(bool disposing){End();base.Dispose(disposing);}
        public override Task FlushAsync(CancellationToken cancel)=>Task.CompletedTask;
        public override void Flush(){}
        public override bool CanRead=>true;
        public override bool CanWrite=>true;
        public override bool CanSeek=>false;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
    }

    // One launched client. Its last words arrive in the given order.
    sealed class Client(Order order,int code)
    {
        internal readonly Wire Input=new(),Output=new(),Error=new();
        readonly TaskCompletionSource said=new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource<Task> talking=new(TaskCreationOptions.RunContinuationsAsynchronously);
        volatile bool exited,noticeable=order!=Order.Gone;
        internal volatile int Stopped;
        internal Task Said=>said.Task;
        internal readonly Steps Host=new();
        // The host's conversation, once it has begun.
        internal volatile Task? Talk;

        // broken: the host reads no more once it has seen this output.
        internal async Task LastWords(string output,string error="",bool broken=false)
        {
            bool unread=order is Order.Unread or Order.Gone or Order.ChildUnread;
            if(unread){Output.Hold();Error.Hold();}
            await Output.WriteAsync(Encoding.UTF8.GetBytes(output));
            await Error.WriteAsync(Encoding.UTF8.GetBytes(error));
            if(!Running(order))exited=true;
            if(order==Order.Gone)Close();
            // Until the host's own look at the client has found that it is gone.
            if(order is Order.Child or Order.ChildUnread)await await talking.Task;
            if(!unread)await Task.WhenAll(broken?Task.CompletedTask:Output.Drained,Error.Drained);
            said.TrySetResult();
        }

        void Close(){Input.End();Output.End();Error.End();}
        // From now on a look at a client that has gone finds that out.
        internal void Notice()=>noticeable=true;
        // The host gets round to reading. A client that nobody stopped finishes by itself.
        internal void Go(bool stopped)
        {
            Output.Release();Error.Release();
            if(stopped)return;
            exited=true;
            if(order is not (Order.Child or Order.ChildUnread))Close();
        }
        internal Task<TurnResult> Turn(IContainedPlan plan,CancellationToken cancel)=>ContainedTurn.RunAsync(new Watched(plan,this),Input,Output,Error,
            // Ending the tree gives the client an exit code that is not its own.
            ()=>Stopped>0?1:exited && noticeable?code:null,()=>{Stopped++;Close();return Task.FromResult(true);},cancel);

        // The real plan. Its conversation runs as Steps, and passes on the exit that it is given.
        sealed class Watched(IContainedPlan plan,Client client) : IContainedPlan
        {
            public IReadOnlyList<string> Arguments=>plan.Arguments;
            public void ApplyEnvironment(IDictionary<string,string?> environment)=>plan.ApplyEnvironment(environment);
            public string? Confirm()=>plan.Confirm();
            public TimeSpan StopGrace=>plan.StopGrace;
            public Task<TurnResult> ConverseAsync(Stream input,Stream output,Stream error,Task<int?> exit,CancellationToken cancel)
            {
                client.talking.SetResult(exit);
                var talk=client.Host.Run(()=>plan.ConverseAsync(input,output,error,exit,cancel));
                client.Talk=talk;
                return talk;
            }
            public void Dispose()=>plan.Dispose();
        }
    }

    const string Limit="You have reached your weekly usage limit",Quota="Error: RESOURCE_EXHAUSTED\n";
    // How a turn that ends this way is reported, by when the stop meets it. Null means that the row does not exist. Over: a host that has read
    // it is done with the turn, whatever the client does next.
    sealed record Ending(string Name,NativeSeatProvider Provider,int Code,Func<Client,string,Task> Say,Func<Order,bool,(TurnStatus,string?)?> Expected,bool Over=false);

    static bool Running(Order order)=>order is Order.Read or Order.Unread;
    static bool HasRead(Order order)=>order is Order.Read or Order.Child;
    static Func<Order,bool,(TurnStatus,string?)?> Always(TurnStatus status,string code)=>(_,_)=>(status,code);

    static IEnumerable<Ending> Antigravity()
    {
        static string Line(JsonObject record)=>record.ToJsonString()+"\n";
        static string Init(string cwd)=>Line(new(){["event"]="init",["init"]=new JsonObject{["cwd"]=cwd,["tools"]=new JsonArray(),["permission_mode"]="strict",["model"]=AntigravityInvocation.Model}});
        static string Result(JsonObject result)=>Line(new(){["event"]="result",["result"]=result});
        Ending One(string name,int code,Func<string,(string,string)> says,Func<Order,bool,(TurnStatus,string?)?> expected,bool broken=false)=>new(name,NativeSeatProvider.Antigravity,code,
            (client,cwd)=>{var (output,error)=says(cwd);return client.LastWords(output,error,broken);},expected);
        static string Step(string type)=>Line(new(){["event"]="step_update",["step_update"]=new JsonObject{["step_type"]=type}});
        var limited=Always(TurnStatus.UsageLimited,"antigravity.limit");
        static Func<Order,bool,(TurnStatus,string?)?> Failed(string code)=>(_,stopped)=>stopped?(TurnStatus.Cancelled,"runtime.cancelled"):(TurnStatus.Failed,code);
        yield return One("a limit in the result",1,cwd=>(Init(cwd)+Result(new(){["status"]="ERROR",["error"]="RESOURCE_EXHAUSTED"}),""),limited);
        yield return One("a limit in the result, then an empty line",1,cwd=>(Init(cwd)+Result(new(){["status"]="ERROR",["error"]="RESOURCE_EXHAUSTED"})+"\n",""),limited,broken:true);
        yield return One("a limit in the result, then more output",1,cwd=>(Init(cwd)+Result(new(){["status"]="ERROR",["error"]="RESOURCE_EXHAUSTED"})+Step("agent_response"),""),limited,broken:true);
        yield return One("a limit in a result without a session",1,_=>(Result(new(){["status"]="ERROR",["error"]="RESOURCE_EXHAUSTED"}),""),limited);
        yield return One("a failed result and the limit on stderr",1,cwd=>(Init(cwd)+Result(new(){["status"]="ERROR"}),Quota),limited);
        yield return One("malformed output and the limit on stderr",1,_=>("not json\n",Quota),limited,broken:true);
        // Once a session has started, the model can influence what the client writes. So stderr decides nothing about output that breaks the
        // protocol or reports a tool call, and nothing after that output is read.
        yield return One("a session, malformed output and the limit on stderr",1,cwd=>(Init(cwd)+"not json\n",Quota),Failed("antigravity.turn.protocol"),broken:true);
        yield return One("a tool call and the limit on stderr",1,cwd=>(Init(cwd)+Step("tool"),Quota),Failed(AntigravityTranscript.ToolCall),broken:true);
        yield return One("a tool call, then a limit in the result",1,cwd=>(Init(cwd)+Step("tool")+Result(new(){["status"]="ERROR",["error"]="RESOURCE_EXHAUSTED"}),""),Failed(AntigravityTranscript.ToolCall),broken:true);
        // A client that still runs may yet start its session: what it wrote to stderr has decided nothing.
        yield return One("no output and the limit on stderr",1,_=>("",Quota),(order,stopped)=>
            stopped && Running(order)?(TurnStatus.Cancelled,"runtime.cancelled"):(TurnStatus.UsageLimited,"antigravity.limit"));
        // A last line that is cut off says nothing, so each of these ends as the row before it.
        yield return One("part of its first line and the limit on stderr",1,_=>("{\"event\":\"in",Quota),(order,stopped)=>
            stopped && Running(order)?(TurnStatus.Cancelled,"runtime.cancelled"):(TurnStatus.UsageLimited,"antigravity.limit"));
        // Only the stop ends a session that is still open.
        yield return One("a session without a result",1,cwd=>(Init(cwd),Quota),(order,stopped)=>
            stopped && Running(order)?(TurnStatus.Cancelled,"runtime.cancelled"):(TurnStatus.Unknown,"antigravity.no-result"));
        yield return One("a session and part of a line",1,cwd=>(Init(cwd)+"{\"event\":\"re",Quota),(order,stopped)=>
            stopped && Running(order)?(TurnStatus.Cancelled,"runtime.cancelled"):(TurnStatus.Unknown,"antigravity.no-result"));
        yield return One("an answer",0,cwd=>(Init(cwd)+Result(new(){["status"]="SUCCESS",["response"]="done"}),""),(_,stopped)=>
            stopped?(TurnStatus.Cancelled,"runtime.cancelled"):(TurnStatus.Success,null));
        yield return One("an answer without its newline",0,cwd=>((Init(cwd)+Result(new(){["status"]="SUCCESS",["response"]="done"}))[..^1],""),(_,stopped)=>
            stopped?(TurnStatus.Cancelled,"runtime.cancelled"):(TurnStatus.Success,null));
        yield return One("nothing",1,_=>("",""),(_,stopped)=>stopped?(TurnStatus.Cancelled,"runtime.cancelled"):(TurnStatus.Failed,"antigravity.setup.no-result"));
    }

    static IEnumerable<Ending> Grok()
    {
        static string Line(JsonNode? id,JsonObject reply){reply["jsonrpc"]="2.0";reply["id"]=id!.DeepClone();return reply.ToJsonString()+"\n";}
        static string Error(JsonNode? id,string message)=>Line(id,new(){["error"]=new JsonObject{["code"]=-32000,["message"]=message}});
        static string Fail(JsonNode? id)=>Error(id,Limit);
        static string End(JsonNode? id,string reason)=>Line(id,new(){["result"]=new JsonObject{["stopReason"]=reason}});
        static string Update(JsonObject update)=>new JsonObject{["jsonrpc"]="2.0",["method"]="session/update",["params"]=new JsonObject{["sessionId"]="s",["update"]=update}}.ToJsonString()+"\n";
        static string Tool()=>Update(new(){["sessionUpdate"]="tool_call",["toolCallId"]="1"});
        // The agent behaves until the given request. Its answer to that, made from the prompt's id, is its last word. With confirms it still answers a request to stop.
        static Ending One(string name,string at,Func<JsonNode?,string> last,Func<Order,bool,(TurnStatus,string?)?> expected,bool tool=false,bool confirms=false,bool malformed=false)=>new(name,NativeSeatProvider.Grok,0,async (client,_)=>{
            using var reader=new StreamReader(client.Input,new UTF8Encoding(false,true),false,4096,leaveOpen:true);
            JsonNode? prompt=null;
            while(await reader.ReadLineAsync() is {} line)
            {
                var message=JsonNode.Parse(line)!;
                string? method=(string?)message["method"];
                if(method=="session/prompt")prompt=message["id"];
                if(method==at && !client.Said.IsCompleted){await client.LastWords(last(message["id"]??prompt),broken:malformed);continue;}
                JsonObject Model(string value)=>new(){["sessionId"]="s",["configOptions"]=new JsonArray(new JsonObject{["id"]="model",["currentValue"]=value})};
                string? reply=method switch{
                    "initialize"=>Line(message["id"],new(){["result"]=new JsonObject{["protocolVersion"]=1}}),
                    "session/new"=>Line(message["id"],new(){["result"]=Model("another-model")}),
                    "session/set_config_option"=>Line(message["id"],new(){["result"]=Model((string)message["params"]!["value"]!["value"]!)}),
                    "session/prompt" when tool=>Tool(),
                    "session/cancel" when confirms=>End(prompt,"cancelled"),_=>null};
                if(reply!=null)await client.Output.WriteAsync(Encoding.UTF8.GetBytes(reply));
            }
        },expected,Over:malformed);
        var limited=Always(TurnStatus.UsageLimited,"grok.usage-limit");
        foreach(string call in new[]{"initialize","session/new","session/set_config_option","session/prompt"})yield return One("a limit that answers "+call,call,Fail,limited);
        // A forbidden request or a tool call during the setup does not hide the limit, although an agent that has gone cannot be refused any more.
        string request=new JsonObject{["jsonrpc"]="2.0",["id"]=900,["method"]="fs/read_text_file",["params"]=new JsonObject{["path"]="/etc/passwd"}}.ToJsonString()+"\n";
        foreach(string call in new[]{"initialize","session/new","session/set_config_option"})yield return One("a file request, then a limit that answers "+call,call,id=>request+Fail(id),limited);
        yield return One("a tool call, then a limit that answers session/set_config_option","session/set_config_option",id=>Tool()+Fail(id),limited);
        // After a tool call in the turn the answer frees the seat, unless it was still on its way when the host stopped the turn.
        Func<Order,bool,(TurnStatus,string?)?> called=(order,stopped)=>(stopped && !HasRead(order)?TurnStatus.Unknown:TurnStatus.Failed,Poe.Providers.Grok.GrokAcp.ToolCall);
        yield return One("a tool call, then the error 'internal'","session/prompt",id=>Tool()+Error(id,"internal"),called);
        foreach(string reason in new[]{"end_turn","max_tokens","refusal"})yield return One("a tool call, then "+reason,"session/prompt",id=>Tool()+End(id,reason),called);
        yield return One("a tool call, then a limit","session/prompt",id=>Tool()+Fail(id),Always(TurnStatus.Unknown,Poe.Providers.Grok.GrokAcp.ToolCall));
        // The tool call has the host ask the agent to stop, so a running one can confirm that. One that has gone was never asked. In the orders
        // left out, the agent goes while the host asks it.
        yield return One("a tool call, then cancelled","session/prompt",id=>Tool()+End(id,"cancelled"),(order,stopped)=>order==Order.Child || order==Order.Unread && !stopped?null:
            (Running(order)?TurnStatus.Failed:TurnStatus.Unknown,Poe.Providers.Grok.GrokAcp.ToolCall));
        // An answer that cannot be decoded ends the turn like any other malformed line. During the setup a stop that came first cancels it.
        static string Raw(JsonNode? id,string member)=>"{\"jsonrpc\":\"2.0\",\"id\":"+id!.ToJsonString()+","+member+"}\n";
        foreach(var (what,said) in new (string,Func<JsonNode?,string>)[]{("malformed output",_=>"not json\n"),
            ("an error that repeats a key",id=>Raw(id,"\"error\":{\"code\":1,\"code\":1,\"message\":\""+Limit+"\"}")),
            ("an error that is not valid UTF-16",id=>Raw(id,"\"error\":{\"message\":\"\\ud800\"}")),
            ("a result that repeats a key",id=>Raw(id,"\"result\":{\"protocolVersion\":1,\"protocolVersion\":1,\"stopReason\":\"end_turn\"}"))})
        {
            yield return One(what+" in answer to initialize","initialize",said,(order,stopped)=>stopped && !HasRead(order)?(TurnStatus.Cancelled,null):(TurnStatus.Failed,"grok.malformed"),malformed:true);
            yield return One(what+" in answer to session/prompt","session/prompt",said,Always(TurnStatus.Unknown,"grok.malformed"),malformed:true);
        }
        yield return One("a stop reason that is not valid UTF-16","session/prompt",id=>Raw(id,"\"result\":{\"stopReason\":\"\\ud800\"}"),Always(TurnStatus.Unknown,"grok.malformed"),malformed:true);
        yield return One("a limit that answers the client's own stop after a tool call","session/cancel",Fail,Always(TurnStatus.Unknown,Poe.Providers.Grok.GrokAcp.ToolCall),tool:true);
        yield return One("a prompt without a result","session/prompt",_=>"",(order,stopped)=>(TurnStatus.Unknown,stopped && Running(order)?"grok.cancel-unconfirmed":"grok.no-result"));
        // An agent that still runs has been asked to stop by the time its answer is read, and the protocol does not say which came first.
        yield return One("a cancelled that nobody asked for","session/prompt",id=>End(id,"cancelled"),(order,stopped)=>
            stopped && order==Order.Unread?(TurnStatus.Cancelled,null):(TurnStatus.Unknown,"grok.cancelled-unrequested"));
        // Read before the stop, the answer has ended the turn. The adapter then tells its caller of the stop.
        yield return One("an answer","session/prompt",id=>Update(new(){["sessionUpdate"]="agent_message_chunk",["content"]=new JsonObject{["type"]="text",["text"]="done"}})+End(id,"end_turn"),
            (order,stopped)=>stopped && !HasRead(order)?(TurnStatus.Cancelled,null):(TurnStatus.Success,null));
        yield return One("the error 'internal'","session/prompt",id=>Error(id,"internal"),(order,stopped)=>
            stopped && !HasRead(order)?(TurnStatus.Unknown,"grok.cancel-unconfirmed"):(TurnStatus.Failed,"grok.turn-error"));
        foreach(var (reason,code) in new[]{("max_tokens","grok.turn-limit"),("refusal","grok.refusal")})yield return One(reason,"session/prompt",id=>End(id,reason),(order,stopped)=>
            stopped && !HasRead(order)?(TurnStatus.Cancelled,null):(TurnStatus.Failed,code));
        // Nothing was sent to the model yet.
        yield return One("nothing","initialize",_=>"",(order,stopped)=>stopped?(TurnStatus.Cancelled,null):(TurnStatus.Failed,"grok.no-result"));
        yield return One("nothing until it confirms the stop","session/prompt",_=>"",(order,stopped)=>stopped && Running(order)?(TurnStatus.Cancelled,null):null,confirms:true);
    }

    internal static async Task Run(Action<bool,string> check,string root)
    {
        async Task<Action> Row(Ending ending,Order order,string stop)
        {
            bool stopped=stop!=Stops[0];
            if(ending.Expected(order,stopped) is not {} expected)return ()=>{};
            string label=$"{ending.Provider}: {ending.Name}; {Orders[order]}; {stop}";
            var seat=ContainedChecks.Seat(ending.Provider);
            var (home,folder,file,pinned)=ContainedChecks.Place(root,ending.Provider);
            var client=new Client(order,ending.Code);
            var clock=new RevisionChecks.ManualClock();
            using var caller=new CancellationTokenSource();
            TurnResult? launched=null;
            int launches=0;
            var launcher=ContainedTurnLauncher.ForBoundaryDrill(seat,async (turn,ct)=>{
                if(++launches>1)return ContainedChecks.Answered();
                using var plan=pinned.Prepare(file,home,folder,new RoomPrompt(_=>false).Render(turn),out var refusal)??throw new InvalidDataException(refusal);
                ContainedTurn.Drop(ending.Say(client,folder));
                return launched=await client.Turn(plan,ct);
            });
            var adapter=ContainedDrill.Adapter(seat,launcher,clock);
            var first=adapter.InvokeAsync(ContainedChecks.Request(seat),caller.Token);
            await ContainedChecks.Soon(Task.WhenAny(first,client.Said),label+": the client's last words");
            client.Notice();
            if(stopped)
            {
                // The stop meets a host that waits for its client, or one that is done with the turn, and never one that is still on its way
                // there. It has acted on the stop before it reads any more. An Antigravity conversation has nothing to act on.
                await ContainedChecks.Soon(Task.WhenAny(ending.Over && HasRead(order)?client.Talk!:client.Host.Idle()),label+": the host before the stop");
                int taken=client.Host.Taken;
                if(stop=="cancel")caller.Cancel();else clock.Expire!();
                if(ending.Provider==NativeSeatProvider.Grok)await ContainedChecks.Soon(Task.WhenAny(client.Talk!,client.Host.Idle(taken+1)),label+": the host after the stop");
            }
            client.Go(stopped);
            var told=await ContainedChecks.Soon(first,label+": the end of the turn");
            // Its deadline lies past the time to which a deadline has moved the clock.
            var next=await ContainedChecks.Soon(adapter.InvokeAsync(ContainedChecks.Request(seat,seconds:600),default),label+": the next room");
            bool holds=expected.Item1 is TurnStatus.UsageLimited or TurnStatus.Unknown;
            return ()=>check(launched is {} l && (l.Status,l.DiagnosticCode)==expected && client.Stopped==1 && launches==(holds?1:2) &&
                next.Status==(holds?TurnStatus.UsageLimited:TurnStatus.Success),
                $"{label}: {launched?.Status} ({launched?.DiagnosticCode??"ok"}), {told.Status} for the caller, and the next room {(launches>1?"starts the client":"is held")}");
        }
        foreach(var report in await Task.WhenAll(from ending in Antigravity().Concat(Grok()) from order in Orders.Keys from stop in Stops select Row(ending,order,stop)))report();
        // A stop that is there before Antigravity has its prompt: the prompt is not sent, and its input ends all the same.
        foreach(bool stopped in new[]{false,true})
        {
            var (home,folder,file,pinned)=ContainedChecks.Place(root,NativeSeatProvider.Antigravity);
            using var plan=pinned.Prepare(file,home,folder,"the room prompt",out var refusal)??throw new InvalidDataException(refusal);
            Wire input=new(),output=new(),error=new();output.End();error.End();
            ContainedTurn.Drop(plan.ConverseAsync(input,output,error,Task.FromResult<int?>(1),new CancellationToken(stopped)));
            using var sent=new StreamReader(input);
            string text=await ContainedChecks.Soon(sent.ReadToEndAsync(),"Antigravity: the end of its input");
            check(text.Contains("the room prompt")!=stopped,$"Antigravity: a turn {(stopped?"that is stopped before its prompt is sent sends nothing":"sends its prompt")}");
        }
    }
}
