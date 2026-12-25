using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Poe.Contracts;
using Poe.Providers;
using Poe.Tools.Host;

namespace Poe.Runtime.Windows.Collaboration;

// Opens the room tools for one turn, awaits run once and closes them again before it returns, on every path.
internal delegate Task SeatToolTurn(TurnRequest turn,Func<SeatTools,Task> run,CancellationToken cancellation);

// The exact arguments and environment of a client that is given the room tools.
internal sealed record SeatLaunch(ImmutableArray<string> Arguments,ImmutableDictionary<string,string> Environment);

// The room tools of one turn (tools.md, "C27 mounting interface"). The host sends them to the authenticated worker after the
// request, and only when the request allows read-only tools. The worker adds them to the launch itself, because only the
// worker knows the environment its client will get.
internal sealed record SeatTools(string Url,string Token,ImmutableArray<string> Tools) : IContract
{
    // The owner has not approved the pilot in tools.md. Until then only a stand-in for a seat, in the boundary drill or the
    // host's offline checks, is given tools.
    internal const bool LiveApproved=false;
    internal static bool Allowed(bool fixture)=>fixture || LiveApproved;

    // ToolHost's token: 32 random bytes in base64url.
    static readonly Regex TokenShape=new(@"\A[A-Za-z0-9_-]{43}\z",RegexOptions.CultureInvariant);

    public void Validate()
    {
        if(Token is null || !TokenShape.IsMatch(Token) || Tools.IsDefaultOrEmpty)throw new ContractException(ErrorCode.InvalidInput);
        // The same checks of the URL and the tools as the launch itself makes.
        try { _=ToolMount.Codex(Url,new(Token),Tools); }
        catch(ArgumentException) { throw new ContractException(ErrorCode.InvalidInput); }
    }

    // Never printed, like the broker's own token.
    public override string ToString()=>"SeatTools { Url = "+Url+", Token = <redacted>, Tools = "+(Tools.IsDefault?"":string.Join(' ',Tools))+" }";

    internal MountedTools Mounted=>new(Tools);

    // The seat's own launch plus the room tools, and nothing else. A refusal throws, and the client must not start.
    internal SeatLaunch Launch(NativeFamily family,IReadOnlyDictionary<string,string> environment)
    {
        var token=new TurnToken(Token);
        var client=family switch {NativeFamily.Claude=>ToolClient.Claude,NativeFamily.Codex=>ToolClient.Codex,_=>throw new ArgumentOutOfRangeException(nameof(family))};
        var seat=NativeInvocation.Arguments(family);
        var mount=client==ToolClient.Claude?ToolMount.Claude(Url,token,Tools):ToolMount.Codex(Url,token,Tools);
        var launch=new SeatLaunch(ToolMount.Compose(client,seat,mount),
            environment.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase).AddRange(mount.Environment));
        static Dictionary<string,string?> Named(IReadOnlyDictionary<string,string> values)=>values.ToDictionary(e=>e.Key,e=>(string?)e.Value,StringComparer.OrdinalIgnoreCase);
        return ToolMount.Check(client,seat,Named(environment),launch.Arguments,Named(launch.Environment),Url,token,Tools) is { } refusal
            ? throw new InvalidDataException("Room tools refused: "+refusal) : launch;
    }
}
