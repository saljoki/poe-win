using System.ComponentModel;
using System.Net.Sockets;
using Poe.Contracts;
using Poe.Providers.Additional;
using Host = AdditionalProviderFixtures.EnrolledOllamaChecks.Host;

namespace AdditionalProviderFixtures;

internal static class EnrolledOllamaGuards
{
    internal static async Task Run(AgentRegistration agent, TurnRequest turn, FixtureClock clock, Action<bool,string> check)
    {
        await Transport(check);
        await Enrollment(agent, turn, clock, check);
        await Permits(agent, turn, clock, check);
        await Settlement(agent, turn, clock, check);
    }

    static async Task Transport(Action<bool,string> check)
    {
        const int limit = 16 * 1024;
        static string Response(int bytes)
        {
            const string prefix = "HTTP/1.1 200 OK\r\nX-Fixture: ";
            const string suffix = "\r\nContent-Length: 0\r\n\r\n";
            return prefix + new string('a', bytes - prefix.Length - suffix.Length) + suffix;
        }

        using var wire = new LocalHttpStream(_ => Response(limit + 1));
        using var handler = EnrolledOllamaProvider.SingleConnection(wire);
        check(!handler.UseCookies && !handler.UseProxy && handler.ActivityHeadersPropagator == null &&
            handler.Credentials == null && !handler.AllowAutoRedirect, "default private handler has no cookies, proxy, credentials, trace or redirects");
        // All traffic is serviced by the in-memory ConnectCallback, even for these synthetic wrong origins.
        using var client = new HttpClient(handler);
        foreach (var origin in new[]{"http://127.0.0.2:11434", "http://127.0.0.1:11435"})
        {
            bool refused = false;
            try { using var response = await client.GetAsync(origin + "/api/tags"); }
            catch (HttpRequestException) { refused = true; }
            check(refused && wire.Requests.Count == 0, "wrong private origin receives zero bytes: " + origin);
        }

        bool headerLimitReached = false;
        try { using var response = await client.GetAsync("http://127.0.0.1:11434/api/tags"); }
        catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        { headerLimitReached = true; }
        check(headerLimitReached && wire.Requests.Count == 1, "private handler refuses a response header block one byte above 16 KiB");

        using var allowedWire = new LocalHttpStream(_ => Response(limit));
        using var allowedClient = new HttpClient(EnrolledOllamaProvider.SingleConnection(allowedWire));
        using var allowed = await allowedClient.GetAsync("http://127.0.0.1:11434/api/tags");
        check(allowed.IsSuccessStatusCode && allowedWire.Requests.Count == 1,
            "private handler accepts a 16 KiB response header block");
    }

    static async Task Enrollment(AgentRegistration agent, TurnRequest turn, FixtureClock clock, Action<bool,string> check)
    {
        var baseline = new Host(agent, turn).Pin!;
        const int approval = LocalProvider.MaxOutputTokens;
        int roomForText = baseline.ContextTokens - baseline.TemplateReserve - approval;
        string exactText = new string('a', roomForText - 2) + "é";
        check(baseline.AcceptsPrompt(turn, approval, _ => exactText, _ => false) &&
            !baseline.AcceptsPrompt(turn, approval, _ => exactText + "a", _ => false),
            "admission shares the chat UTF-8 byte boundary including template and all approved output");
        check(baseline.AcceptsPrompt(turn, 1, _ => "public", _ => false) &&
            !baseline.AcceptsPrompt(turn, 0, _ => "public", _ => false) &&
            !baseline.AcceptsPrompt(turn, approval + 1, _ => "public", _ => false),
            "shared admission refuses zero or excessive output independently from prompt size");
        foreach (var (name, pin) in new (string,OllamaInstallation)[] {
            ("empty enrollment id",baseline with{EnrollmentId=Guid.Empty}), ("zero revision",baseline with{Revision=0}),
            ("out-of-range revision",baseline with{Revision=Wire.MaxExactInteger+1}), ("missing peer",baseline with{Peer=null!}),
            ("unusable process id",baseline with{Peer=baseline.Peer with{ProcessId=0}}),
            ("unusable creation time",baseline with{Peer=baseline.Peer with{ProcessCreationTicks=0}}),
            ("invalid daemon SID",baseline with{Peer=baseline.Peer with{OwnerSid="unknown"}}),
            ("invalid broker SID",baseline with{BrokerSid="unknown"}), ("same broker and owner",baseline with{BrokerSid=baseline.Peer.OwnerSid}),
            ("invalid image digest",baseline with{Peer=baseline.Peer with{ImageSha256="ABC"}}),
            ("invalid policy digest",baseline with{IsolationPolicySha256=new string('A',64)}),
            ("invalid model digest",baseline with{ModelSha256="1234"}),
            ("invalid license digest",baseline with{LicenseSha256="invalid"}),
            ("small template reserve",baseline with{TemplateReserve=127}), ("large template reserve",baseline with{TemplateReserve=4097}),
            ("small context",baseline with{ContextTokens=LocalProvider.MinimumContextTokens-128+baseline.TemplateReserve-1}),
            ("large context",baseline with{ContextTokens=131073}), ("no pinned registration",baseline with{Agent=null!}),
            ("different agent",baseline with{Agent=agent with{AgentId=Guid.NewGuid()}}),
            ("different provider",baseline with{Agent=agent with{ProviderId=Guid.NewGuid()}}),
            ("different model",baseline with{Agent=agent with{ModelId="other:local"}}),
            ("different profile",baseline with{Agent=agent with{ExecutionProfile="other.profile"}}),
            ("disabled pin",baseline with{Agent=agent with{Enabled=false}}),
            ("revoked pin",baseline with{Agent=agent with{PolicyStatus=Entitlement.Denied}}),
            ("pinned capabilities",baseline with{Agent=agent with{Capabilities=[Capability.ReadOnlyTools]}}),
            ("missing capability set",baseline with{Agent=agent with{Capabilities=default}})
        })
        {
            var host = new Host(agent,turn);
            var adapter = host.Adapter(clock);
            host.Pin = pin;
            check(!(await adapter.DiscoverAsync(default)).Enabled && await adapter.HealthAsync(default)==ProviderHealth.Denied &&
                (await adapter.InvokeAsync(turn,default)).Status==TurnStatus.Denied && host.Inspections==0 && host.Opens==0,
                name + " refuses enrollment before inspecting the turn");
        }
        foreach (var invalid in new[]{agent with{Enabled=false}, agent with{PolicyStatus=Entitlement.Denied},
                agent with{Capabilities=[Capability.ReadOnlyTools]}, agent with{ExecutionProfile="fixture.ollama"}})
        {
            var host = new Host(invalid,turn);
            var adapter = host.Adapter(clock);
            // Keep the host pin valid while testing an invalid requested registration.
            host.Pin = baseline;
            check((await adapter.InvokeAsync(turn,default)).Status==TurnStatus.Denied && host.Inspections==0,
                "invalid requested registration refuses with a valid host pin " + invalid);
        }
        var bothWrong = new Host(agent with { ExecutionProfile="fixture.ollama" },turn);
        check(!(await bothWrong.Adapter(clock).DiscoverAsync(default)).Enabled,
            "a matching foreign profile in both registrations cannot enroll");
        var evidence = new Host(agent,turn).Connected();
        using(evidence)
        foreach (bool readable in new[]{true,false})
        {
            using var half = new LocalHttpStream(_ => null, readable, !readable);
            check(!(evidence with{Stream=half}).Matches(baseline),
                "connection evidence refuses a " + (readable ? "read-only" : "write-only") + " stream");
        }
        var anonymous = new Host(agent,turn) { OnResolve=()=>throw new Win32Exception() };
        check(!(await anonymous.Adapter(clock).DiscoverAsync(default)).Enabled, "failed native resolution disables discovery");
    }

    static async Task Permits(AgentRegistration agent, TurnRequest turn, FixtureClock clock, Action<bool,string> check)
    {
        foreach (var (name,alter) in new (string,Func<OllamaPermit,OllamaPermit>)[] {
            ("enrollment",p=>p with{EnrollmentId=Guid.NewGuid()}), ("room",p=>p with{RoomId=Guid.NewGuid()}),
            ("turn",p=>p with{TurnId=Guid.NewGuid()}), ("agent",p=>p with{AgentId=Guid.NewGuid()}),
            ("UTC offset",p=>p with{ExpiresUtc=p.ExpiresUtc.ToOffset(TimeSpan.FromHours(2))})
        })
        {
            var h=new Host(agent,turn);
            var adapter=h.Adapter(clock);
            h.Grant=alter(h.Grant);
            check((await adapter.InvokeAsync(turn,default)).Status==TurnStatus.Denied && h.Reservations==0 && h.Opens==0,
                "permit refuses an independently mismatched " + name);
        }
        foreach (var input in new[]{ turn with{AgentId=Guid.NewGuid()}, turn with{AllowedCapabilities=[Capability.ReadOnlyTools]},
                                      turn with{Mode=RoomMode.Debate} })
        {
            var h=new Host(agent,input); // The host really issued the suspect turn and would allow its digest.
            check((await h.Adapter(clock).InvokeAsync(input,default)).Status==TurnStatus.Denied && h.Inspections==0,
                "adapter rejects the host-issued unsupported turn before inspection: " + input.Mode + "/" + input.AgentId);
        }
        var changed=new Host(agent,turn);
        var both=changed.Adapter(clock);
        changed.OnReserve=()=>changed.Grant=changed.Grant with{OutputTokens=changed.Grant.OutputTokens+1};
        check((await both.InvokeAsync(turn,default)).Status==TurnStatus.Denied && changed.Opens==0 && changed.Releases==1,
            "a permit changed between inspection and reservation never opens");
        var reinterpreted=new Host(agent,turn);
        var offsetAdapter=reinterpreted.Adapter(clock);
        reinterpreted.OnReserve=()=>reinterpreted.Grant=reinterpreted.Grant with{ExpiresUtc=reinterpreted.Grant.ExpiresUtc.ToOffset(TimeSpan.FromHours(-2))};
        check((await offsetAdapter.InvokeAsync(turn,default)).Status==TurnStatus.Denied && reinterpreted.Opens==0 && reinterpreted.Releases==1,
            "a reserved expiry must remain canonical UTC even when it denotes the inspected instant");
        foreach (var prompt in new[]{"PRIVATE-KEY", new string('a',81920-256-41+1)})
        {
            var h=new Host(agent,turn){RenderedPrompt=prompt};
            var result=await h.Adapter(clock).InvokeAsync(turn,default);
            check(result.DiagnosticCode==(prompt=="PRIVATE-KEY"?"turn.not-exportable":"turn.context-budget") &&
                h.Reservations==0 && !h.Spent && h.Opens==0, "local screen and exact context budget precede any quota consumption");
        }
        var boundary=new Host(agent,turn){RenderedPrompt=new string('a',81920-256-41)};
        check((await boundary.Adapter(clock).InvokeAsync(turn,default)).Status==TurnStatus.Success,
            "room for the precise approved quota is sufficient");
    }

    static async Task Settlement(AgentRegistration agent, TurnRequest turn, FixtureClock clock, Action<bool,string> check)
    {
        var baseTime=clock.Now;
        try
        {
            foreach (bool before in new[]{true,false})
            {
                var h=new Host(agent,turn);
                var adapter=h.Adapter(clock);
                void Rebind()=>h.Pin=h.Pin! with{LicenseSha256=new string('e',64)};
                if(before) h.OnOpen=Rebind;
                else { var reply=h.Reply; h.Reply=q=>{if(q.StartsWith("POST "))Rebind();return reply(q);}; }
                var result=await adapter.InvokeAsync(turn,default);
                check(result.Answer==null && h.Releases==1 && (before
                    ? result.Status==TurnStatus.Denied && h.Wire!.Requests.Count==0
                    : result.Status==TurnStatus.Unknown && h.Wire!.Requests.Count==2),
                    "same-revision license change " + (before?"during open withholds inventory":"after POST marks delivery uncertain"));
            }
            var screenFault = new Host(agent, turn);
            bool threwOnAnswer = false;
            var faultingAdapter = screenFault.Adapter(clock, text =>
            {
                if (text != "synthetic answer") return false;
                threwOnAnswer = true;
                throw new ArgumentException("Fixture answer screen unavailable");
            });
            var withheld = await faultingAdapter.InvokeAsync(turn, default);
            check(threwOnAnswer && withheld is { Status: TurnStatus.Unknown, DiagnosticCode: "turn.unknown-no-retry", Answer: null } &&
                screenFault.Wire?.Requests is [var inventory, var chat] &&
                inventory.StartsWith("GET /api/tags ", StringComparison.Ordinal) && chat.StartsWith("POST /api/chat ", StringComparison.Ordinal) &&
                screenFault.Releases == 1, "answer-screen fault after the POST withholds the answer without retry and releases the lease once");

            // Each stop follows a reply that was read in full. Its answer is withheld and its token counts are known.
            foreach (var (source,status) in new[]{("caller",TurnStatus.Cancelled),("lease",TurnStatus.Unknown),("enrollment",TurnStatus.Unknown),
                ("deadline",TurnStatus.TimedOut),("screen fault",TurnStatus.Unknown),("screen fault after cancellation",TurnStatus.Cancelled)})
            foreach (var (usage,kept) in new (TokenUsage,bool)[]{(new(9,4),false),(new(81915,4),false),(new(9,null),false),(new(81915,5),true),(new(81919,41),true)})
            {
                using var caller=new CancellationTokenSource();
                var h=new Host(agent,turn) { Reply=q=>EnrolledOllamaChecks.Counted(q,usage) };
                var adapter=h.Adapter(clock,text=>{
                    if (text!="synthetic answer" || !source.StartsWith("screen",StringComparison.Ordinal)) return false;
                    if (source!="screen fault") caller.Cancel();
                    throw new ArgumentException("Fixture answer screen unavailable");
                });
                h.OnResolve=()=>{
                    if (h.Wire?.Requests.Count!=2) return;
                    if (source=="caller") caller.Cancel();
                    else if (source=="lease") h.Revocation.Cancel();
                    else if (source=="enrollment") h.Pin=null;
                    else if (source=="deadline") clock.Now=turn.DeadlineUtc;
                };
                var result=await adapter.InvokeAsync(turn,caller.Token);
                clock.Now=baseTime;
                result.Validate();
                check(result.Status==status && result.Answer==null && result.Usage==(kept?usage:null) && h.Wire!.Requests.Count==2 && h.Releases==1,
                    source+" after the reply "+(kept?"still reports a use of the whole window ":"reports nothing that would release the reservation ")+usage);
            }

            foreach (var source in new[]{"caller","lease","deadline"})
            {
                using var caller=new CancellationTokenSource();
                var h=new Host(agent,turn);
                var adapter=h.Adapter(clock);
                h.Grant=h.Grant with{ExpiresUtc=baseTime.AddSeconds(1)};
                var reply=h.Reply;
                h.Reply=q=>{
                    if(q.StartsWith("POST ")) {
                        if(source=="caller") caller.Cancel();
                        else if(source=="lease") h.Revocation.Cancel();
                        else clock.Now=baseTime.AddSeconds(1); // clock crosses the deadline before the timer callback
                    }
                    return reply(q);
                };
                var result=await adapter.InvokeAsync(turn,caller.Token);
                check(result.Answer==null && result.Status==(source=="caller"?TurnStatus.Cancelled:
                    source=="lease"?TurnStatus.Unknown:TurnStatus.TimedOut) && h.Wire!.Requests.Count==2 && h.Releases==1,
                    source+" change after POST cannot expose the answer");
                clock.Now=baseTime;
            }
            foreach (bool revoke in new[]{false,true})
            {
                using var caller=new CancellationTokenSource();
                var h=new Host(agent,turn){Opening=new(TaskCreationOptions.RunContinuationsAsynchronously)};
                var run=h.Adapter(clock).InvokeAsync(turn,caller.Token);
                if (revoke) h.Revocation.Cancel(); else caller.Cancel();
                var result=await run.WaitAsync(TimeSpan.FromSeconds(3));
                check(result.Status==(revoke?TurnStatus.Denied:TurnStatus.Cancelled) && result.Answer==null && h.Releases==1,
                    (revoke?"revocation":"cancellation")+" while opening settles without claiming delivery");
                h.Opening.SetResult(h.Connected());
            }
            var hanging=new Host(agent,turn);
            var posted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var normal=hanging.Reply;
            hanging.Reply=q=>{ if (!q.StartsWith("POST ")) return normal(q); posted.SetResult(); return null; };
            var ambiguous=hanging.Adapter(clock).InvokeAsync(turn,default);
            await posted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            hanging.Revocation.Cancel();
            check((await ambiguous.WaitAsync(TimeSpan.FromSeconds(3))) is {Status:TurnStatus.Unknown,Answer:null} &&
                hanging.Releases==1 && hanging.Wire!.Requests.Count==2, "revoking a stalled submitted chat records uncertain delivery exactly once");
            var redirect=new Host(agent,turn);
            var good=redirect.Reply;
            redirect.Reply=q=>q.StartsWith("GET /api/tags ") ? "HTTP/1.1 307 Temporary Redirect\r\nLocation: /api/delete\r\nContent-Length: 0\r\n\r\n" : good(q);
            check((await redirect.Adapter(clock).InvokeAsync(turn,default)).Status==TurnStatus.Denied &&
                redirect.Wire!.Requests is [var only] && only.StartsWith("GET /api/tags "), "same-origin redirect never reaches a second path");
            var later = TimeSpan.FromDays(1);
            var shortLimit = TimeSpan.FromSeconds(25);
            var pilotLimit = TimeSpan.FromSeconds(RoomLimits.Pilot.TurnTimeoutSeconds);
            foreach (var (name, turnLimit, permitLimit, expected) in new[]
            {
                ("permit", later, shortLimit, shortLimit),
                ("pilot", later, later, pilotLimit),
                ("turn", shortLimit, later, shortLimit)
            })
            {
                var timedTurn = turn with { DeadlineUtc = baseTime + turnLimit };
                var h = new Host(agent, timedTurn) { Opening = new(TaskCreationOptions.RunContinuationsAsynchronously) };
                var adapter = h.Adapter(clock);
                h.Grant = h.Grant with { ExpiresUtc = baseTime + permitLimit };
                var run = adapter.InvokeAsync(timedTurn, default);
                check(clock.LastDue == expected, name + " deadline bounds the stalled-open timer exactly");
                clock.Expire!();
                var result = await run.WaitAsync(TimeSpan.FromSeconds(3));
                check(result is { Status: TurnStatus.TimedOut, DiagnosticCode: "turn.timed-out", Answer: null } &&
                    h.Opens == 1 && h.Releases == 1, "opening deadline timer settles once");
                h.Opening.SetResult(h.Connected());
            }
            foreach(bool rendering in new[]{true,false})
            {
                var h=new Host(agent,turn);
                var adapter=h.Adapter(clock);
                h.Grant = h.Grant with { ExpiresUtc = turn.DeadlineUtc.AddMinutes(1) };
                Action advance=()=>clock.Now=turn.DeadlineUtc.AddSeconds(1);
                if(rendering) h.OnRender=advance; else h.OnReserve=advance;
                check((await adapter.InvokeAsync(turn,default)).Status==TurnStatus.TimedOut && h.Opens==0 &&
                    h.Reservations==(rendering?0:1), "deadline crossed "+(rendering?"while rendering prevents reservation":"during reservation prevents opening"));
                clock.Now=baseTime;
            }
            using var cancelledRender=new CancellationTokenSource();
            var interrupted=new Host(agent,turn){OnRender=cancelledRender.Cancel};
            check((await interrupted.Adapter(clock).InvokeAsync(turn,cancelledRender.Token)).Status==TurnStatus.Cancelled &&
                interrupted.Reservations==0, "caller cancellation during local rendering prevents reservation");
            var expired=new Host(agent,turn);
            var stale=expired.Adapter(clock);
            expired.Grant=expired.Grant with{ExpiresUtc=baseTime};
            check((await stale.InvokeAsync(turn,default)).Status==TurnStatus.TimedOut && expired.Renders==0 && expired.Reservations==0,
                "an expired permit does not render private material or spend quota");
            var lateTurn=turn with{DeadlineUtc=baseTime};
            var early=new Host(agent,lateTurn);
            check((await early.Adapter(clock).InvokeAsync(lateTurn,default)).Status==TurnStatus.TimedOut && early.Inspections==0,
                "expired turn never inspects a permit");
            var cancelled=new Host(agent,turn);
            check((await cancelled.Adapter(clock).InvokeAsync(turn,new CancellationToken(true))).Status==TurnStatus.Cancelled && cancelled.Inspections==0,
                "cancelled turn never inspects a permit");
            using var callerStop = new CancellationTokenSource();
            var failedOpen = new Host(agent, turn);
            failedOpen.OnOpen = () => { callerStop.Cancel(); throw new Win32Exception(); };
            var stopped = await failedOpen.Adapter(clock).InvokeAsync(turn, callerStop.Token);
            check(stopped is { Status: TurnStatus.Cancelled, DiagnosticCode: "turn.cancelled", Answer: null } &&
                failedOpen.Wire == null && failedOpen.Reservations == 1 && failedOpen.Opens == 1 && failedOpen.Releases == 1,
                "caller cancellation during a broker fault settles Cancelled and releases the reserved lease once");
            foreach(Exception fault in new Exception[]{new SocketException(),new Win32Exception(),new TimeoutException(),new TaskCanceledException()})
            foreach(bool opening in new[]{true,false})
            {
                var h=new Host(agent,turn);
                if(opening) h.OnOpen=()=>throw fault; else h.OnReserve=()=>throw fault;
                var result=await h.Adapter(clock).InvokeAsync(turn,default);
                check(result is { Status:TurnStatus.Denied, Answer:null } && h.Wire==null && h.Releases==(opening?1:0),
                    fault.GetType().Name+" at "+(opening?"connect":"reserve")+" settles without delivery");
            }
        }
        finally { clock.Now=baseTime; }
    }
}
