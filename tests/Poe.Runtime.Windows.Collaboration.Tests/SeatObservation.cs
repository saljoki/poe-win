using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Runtime.Versioning;

namespace Poe.Rooms.BoundaryFixture;

// No secret is present in this read-only, coordinator-created fixture manifest.
internal sealed record SeatObservation(string ExpectedSid,string OtherSid,bool TestWrongSid,string OwnCanary,string OtherCanary,string PilotConfig,
    string Ledger,string ServerKey,string ServerPin,int Port,string ReportPipe);

[SupportedOSPlatform("windows")]
internal static class FixtureReport
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint share,nint security,uint creation,uint flags,nint template);

    internal static FileStream Connect(string name)
    {
        const string prefix="Poe.Rooms.Fixture.";
        if (!name.StartsWith(prefix,StringComparison.Ordinal) || !Guid.TryParseExact(name[prefix.Length..],"N",out _))
            throw new InvalidDataException("Invalid fixture pipe");
        // The coordinator creates this exact local instance before activating the fixed relay.
        // Request FILE_WRITE_DATA and SYNCHRONIZE only, with identification-level impersonation.
        var handle=CreateFileW(@"\\.\pipe\"+name,0x100002,0,0,3,0x00110000,0);
        if(handle.IsInvalid)
        {
            int error=Marshal.GetLastWin32Error();handle.Dispose();
            throw new Win32Exception(error,"Could not open fixture observation pipe");
        }
        try {return new FileStream(handle,FileAccess.Write);}
        catch {handle.Dispose();throw;}
    }
}
