using System.Collections.Immutable;
using System.Text;
using Poe.Contracts;

namespace Poe.Tools.Mcp;

// Created by the authenticated host for one turn. None of these fields comes from MCP.
public sealed record TurnBinding(Caller Caller,Guid RoomId,Guid ProjectId,Guid AgentId,Guid ProviderId,Guid TurnId,string PolicyVersion);
public sealed record ReadGrant(TurnBinding Binding,Classification Classification,ImmutableHashSet<Capability> Capabilities,ImmutableHashSet<string> Tools);
public sealed record ReadAudit(Guid ActorId,Guid RoomId,string ToolId,string Code);

// Thrown by a durable reader (C16) when a receipt shows this exact read was claimed before a restart and never
// completed: whether it ran is unknown, and it is never run again.
public sealed class ReadOutcomeUnknownException() : Exception("The outcome of this read is unknown.");
// Thrown by a durable reader when its stored receipt for this idempotency key has a different canonical digest.
public sealed class ReadReceiptConflictException() : Exception("A different read holds this receipt.");
// Thrown by a durable reader when the turn's durable distinct-read budget is spent (it survives restarts).
public sealed class ReadBudgetException() : Exception("The turn's read budget is spent.");

public sealed class ReadGateway : IToolBroker
{
    internal static readonly ImmutableDictionary<string,string> Parameters = new Dictionary<string,string> {
        ["fixture_read"]="path", ["fixture_search"]="query", ["room_message"]="id", ["room_evidence"]="id"
    }.ToImmutableDictionary(StringComparer.Ordinal);
    static readonly Guid KeyNamespace=new("4c72a3f5-1f06-4cae-b638-9235eb74197d");
    public const int MaxCallsPerTurn=32;
    public const int MaxDeliveriesPerTurn=128;
    int deliveries;
    readonly Func<ReadGrant?> current;
    readonly Func<TurnBinding,ToolRequest,CancellationToken,Task<string?>> read;
    readonly Action<ReadAudit> audit;
    readonly TimeProvider clock;
    // Optional durable delivery counter (C16): called once per delivery attempt, under the gateway lock; false means the
    // turn's 128 deliveries are spent, counted across restarts and reopened sessions.
    readonly Func<bool>? deliver;
    readonly object gate=new();
    sealed record Receipt(string Digest,TaskCompletionSource<ToolResult> Result);
    readonly Dictionary<Guid,Receipt> receipts=[];
    public TurnBinding Binding { get; }

    public ReadGateway(TurnBinding binding,Func<ReadGrant?> current,
        Func<TurnBinding,ToolRequest,CancellationToken,Task<string?>> read,Action<ReadAudit> audit,TimeProvider? clock=null,Func<bool>? deliver=null)
    {
        this.deliver=deliver;
        ArgumentNullException.ThrowIfNull(binding);
        if (binding.Caller==null || new[]{binding.Caller.ActorId,binding.RoomId,binding.ProjectId,binding.AgentId,binding.ProviderId,binding.TurnId}.Contains(Guid.Empty)
            || string.IsNullOrWhiteSpace(binding.PolicyVersion)) throw new ContractException(ErrorCode.InvalidInput);
        Binding=binding; this.current=current; this.read=read; this.audit=audit; this.clock=clock??TimeProvider.System;
    }

    ReadGrant? Grant()
    {
        var grant=current();
        return grant!=null && grant.Binding==Binding && grant.Classification==Classification.NonSensitive &&
            grant.Capabilities.Contains(Capability.ReadOnlyTools)?grant:null;
    }

    public string[] List() => Grant() is {} g ? [..Parameters.Keys.Where(g.Tools.Contains).Order(StringComparer.Ordinal)] : [];
    bool Allowed(string tool) => Grant()?.Tools.Contains(tool)==true;
    internal void Audit(string tool,string code) => audit(new(Binding.Caller.ActorId,Binding.RoomId,Parameters.ContainsKey(tool)?tool:"unregistered",code));
    static ToolResult Result(ToolStatus status,string code,string? output=null)=>new(status,output,code);

    public ToolRequest Bind(string tool,string name,string value)
    {
        var provisional=new ToolRequest(tool,Binding.RoomId,Binding.AgentId,Binding.TurnId,
            ImmutableDictionary<string,string>.Empty.Add(name,value),ToolEffect.Read,KeyNamespace);
        var bytes=Convert.FromHexString(provisional.ComputeDigest()).AsSpan(0,16);
        bytes[6]=(byte)((bytes[6]&15)|0x80); bytes[8]=(byte)((bytes[8]&63)|0x80);
        return provisional with {IdempotencyKey=new Guid(bytes,bigEndian:true)};
    }

    static bool Safe(string tool,string value)
    {
        if (Encoding.UTF8.GetByteCount(value)>256 || value.Any(char.IsControl)) return false;
        if (tool=="fixture_search") return true;
        static bool Segment(string word)
        {
            if (word.Length is 0 or >64 || word[0]=='.' || word.EndsWith('.') ||
                !word.All(c=>char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')) return false;
            string stem=word.Split('.')[0].ToUpperInvariant();
            return stem is not ("CON" or "PRN" or "AUX" or "NUL") &&
                !(stem.Length==4 && (stem.StartsWith("COM",StringComparison.Ordinal) || stem.StartsWith("LPT",StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3]));
        }
        return tool=="fixture_read"?value.Split('/').All(Segment):Segment(value);
    }

    public async Task<ToolResult> ExecuteAsync(Caller caller,ToolRequest request,CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (request==null) throw new ContractException(ErrorCode.InvalidInput);
        request.Validate(); // Includes nonempty idempotency key and strict Unicode.
        ToolResult Stop(ToolStatus status,string code) { Audit(request.ToolId,code);return Result(status,code); }
        if (caller!=Binding.Caller || request.RoomId!=Binding.RoomId || request.AgentId!=Binding.AgentId || request.TurnId!=Binding.TurnId ||
            request.RequestedEffect!=ToolEffect.Read || !Parameters.TryGetValue(request.ToolId,out var key) || !Allowed(request.ToolId))
            return Stop(ToolStatus.Denied,"read.denied");
        if (request.Arguments.Count!=1 || request.Arguments.First().Key!=key || !Safe(request.ToolId,request.Arguments.First().Value))
            return Stop(ToolStatus.Failed,"read.invalid");

        string digest=request.ComputeDigest();
        Receipt entry;
        bool owner;
        lock (gate)
        {
            if (deliveries>=MaxDeliveriesPerTurn || (deliver!=null && !deliver())) return Stop(ToolStatus.Denied,"read.budget");
            deliveries++;
            if (receipts.TryGetValue(request.IdempotencyKey,out var prior))
            {
                if (prior.Digest!=digest) return Stop(ToolStatus.Denied,"read.conflict");
                entry=prior; owner=false;
            }
            else
            {
                if (receipts.Count>=MaxCallsPerTurn) return Stop(ToolStatus.Denied,"read.budget");
                entry=new(digest,new(TaskCreationOptions.RunContinuationsAsynchronously));
                receipts.Add(request.IdempotencyKey,entry); owner=true;
            }
        }
        if (owner) _=Complete(request,entry);
        var saved=await entry.Result.Task.WaitAsync(cancellation);
        // The receipt records the read, independent of this waiter's current permission.
        if (!Allowed(request.ToolId)) return Stop(ToolStatus.Denied,"read.denied");
        return saved;
    }

    async Task Complete(ToolRequest request,Receipt entry)
    {
        ToolResult result;
        try
        {
            Audit(request.ToolId,"read.claimed");
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5),clock);
            var content=await read(Binding,request,timeout.Token).WaitAsync(timeout.Token);
            result=content==null?Result(ToolStatus.Failed,"read.unavailable"):Bound(content);
            result.Validate();
        }
        catch (ReadOutcomeUnknownException) { result=Result(ToolStatus.Unknown,"read.unknown"); }
        catch (ReadReceiptConflictException) { result=Result(ToolStatus.Denied,"read.conflict"); }
        catch (ReadBudgetException) { result=Result(ToolStatus.Denied,"read.budget"); }
        catch (OperationCanceledException) { result=Result(ToolStatus.Failed,"read.timeout"); }
        catch (Exception e) when (e is not OutOfMemoryException) { result=Result(ToolStatus.Failed,"read.failed"); }
        try { Audit(request.ToolId,result.DiagnosticCode); }
        catch (Exception e) when (e is not OutOfMemoryException) { result=Result(ToolStatus.Failed,"read.failed"); }
        // A durable budget refusal reserved nothing: drop its local entry, so refused new keys can never crowd out the
        // replay of a read that already completed (C16).
        if (result.DiagnosticCode=="read.budget")
            lock (gate) { if (receipts.TryGetValue(request.IdempotencyKey,out var held) && ReferenceEquals(held,entry)) receipts.Remove(request.IdempotencyKey); }
        entry.Result.TrySetResult(result);
    }

    static ToolResult Bound(string text)
    {
        const string suffix="\n[output truncated]";
        if (Encoding.UTF8.GetByteCount(text)<=4096) return Result(ToolStatus.Success,"read.ok",string.IsNullOrWhiteSpace(text)?null:text);
        var result=new StringBuilder();
        int bytes=Encoding.UTF8.GetByteCount(suffix);
        foreach (var rune in text.EnumerateRunes())
        {
            if (bytes+rune.Utf8SequenceLength>4096) break;
            result.Append(rune.ToString());bytes+=rune.Utf8SequenceLength;
        }
        return Result(ToolStatus.Success,"read.truncated",result+suffix);
    }
}
