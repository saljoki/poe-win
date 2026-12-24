using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace Poe.Rooms.BoundaryFixture;

// No secret is present in this read-only, coordinator-created fixture manifest.
internal sealed record SeatObservation(string ExpectedSid,string OtherSid,bool TestWrongSid,string OwnCanary,string OtherCanary,string PilotConfig,
    string Ledger,string ServerKey,string ServerPin,int Port,string ReportPipe,Guid? ToolMessage=null);

[SupportedOSPlatform("windows")]
internal static class FixtureReport
{
    internal static NamedPipeClientStream Connect(string name)
    {
        const string prefix="Poe.Rooms.Fixture.";
        if (!name.StartsWith(prefix,StringComparison.Ordinal) || !Guid.TryParseExact(name[prefix.Length..],"N",out _))
            throw new InvalidDataException("Invalid fixture pipe");
        var pipe=new NamedPipeClientStream(".",name,PipeAccessRights.WriteData|PipeAccessRights.Synchronize,PipeOptions.None,TokenImpersonationLevel.Identification,HandleInheritability.None);
        try { pipe.Connect(8000); return pipe; }
        catch { pipe.Dispose(); throw; }
    }
}
