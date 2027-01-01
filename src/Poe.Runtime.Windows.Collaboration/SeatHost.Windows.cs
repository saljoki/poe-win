using System.Diagnostics;
using System.Runtime.Versioning;
using Poe.Contracts;
using Poe.Providers;

namespace Poe.Runtime.Windows.Collaboration;

// Decision 15, host side. The host is an ordinary account. It writes a ticket that names its new
// pipe into the seat's directory and starts the seat's on-demand task, which only it, SYSTEM and
// Administrators may start. The worker connects and is authenticated by SeatBroker.RequestAsync.
[SupportedOSPlatform("windows")]
internal static class SeatHost
{
    internal static async Task<TurnResult> RequestAsync(SeatActivation activation,TurnRequest turn,SeatTools? tools,
        SeatLaunchRecorder? recorder,CancellationToken ct)
    {
        string ticket=Path.Combine(activation.Settings.TicketDirectory,SeatEnrollment.TicketName);
        try
        {
            return await SeatBroker.RequestAsync(activation.Seat,turn,tools,activation.Settings.BrokerImage,
                (pipe,token)=>ActivateAsync(activation.Settings,ticket,pipe,token),recorder,ct);
        }
        finally
        {
            try { File.Delete(ticket); }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException) { }
        }
    }

    static async Task ActivateAsync(SeatActivationSettings settings,string ticket,string pipe,CancellationToken ct)
    {
        string temp=Path.Combine(settings.TicketDirectory,"ticket-"+Guid.NewGuid().ToString("N")+".tmp");
        try
        {
            using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                file.Write(new SeatTicket(pipe,DateTimeOffset.UtcNow.AddMinutes(12)).Encode());
            File.Move(temp,ticket,overwrite:true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException) { }
        }
        var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"schtasks.exe")) {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true };
        foreach(string argument in new[]{"/Run","/TN",@"\"+settings.TaskName})start.ArgumentList.Add(argument);
        using var task=Process.Start(start)??throw new IOException("Could not start schtasks.exe");
        var output=task.StandardOutput.ReadToEndAsync(ct);
        var error=task.StandardError.ReadToEndAsync(ct);
        await task.WaitForExitAsync(ct);
        await Task.WhenAll(output,error);
        if(task.ExitCode!=0)
            throw new InvalidOperationException($"Seat task {settings.TaskName} refused to start (exit {task.ExitCode}).");
    }
}

// Decision 15, worker side: PoeWin.exe rooms-seat <family>, started by the seat task as the seat.
[SupportedOSPlatform("windows")]
internal static class SeatWorker
{
    internal static byte[] ReadBounded(string path,int limit)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(file.Length>limit)throw new InvalidDataException(Path.GetFileName(path)+" exceeds its size limit.");
        var bytes=new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    // The enrolment record must be owned by Administrators, SYSTEM or TrustedInstaller and writable by
    // nobody else, so neither the host nor the seat can have written it.
    internal static void RequireProtectedRecord(string path)
    {
        if(!ProgramDataAccess.Safe(WindowsManagedPolicyProbe.ReadEntry(path,directory:false)))
            throw new UnauthorizedAccessException("The seat enrolment record is not protected. Re-run Enable-RoomSeats.ps1.");
    }

    // Decision 25 (amended): rooms-drill\<family>.json under the installation folder, read once, before
    // every other check of the worker. The folder and the file each pass the enrolment record's rule; the
    // same bounded reader. The seat folder is not consulted. Anything but an open window is null.
    internal static SeatTurnRecord? BeginDrill(string home,string family,DateTimeOffset now)
    {
        string folder=Path.Combine(home,DrillWindow.FolderName);
        string path=Path.Combine(folder,DrillWindow.FileName(family));
        return DrillWindow.Begin(family,()=>WindowsManagedPolicyProbe.ReadEntry(folder,directory:true),
            ()=>WindowsManagedPolicyProbe.ReadEntry(path,directory:false),()=>ReadBounded(path,DrillWindow.MaxBytes),now);
    }

    internal static async Task<int> ServeAsync(string home,string family,RoomPrompt renderer)
    {
        if(family is not ("claude" or "codex"))throw new ArgumentException("Unknown seat family");
        string directory=Path.Combine(home,"rooms-seat-"+family);
        // Outside a window there is no record: nothing below observes or keeps anything.
        var drill=BeginDrill(home,family,DateTimeOffset.UtcNow);
        bool saved=false;
        void Save()
        {
            if(saved)return;
            saved=true;
            DrillCapture.Save(drill,renderer.ContainsCredential,bytes=>SeatJob.WriteCapture(home,family,bytes,DateTimeOffset.UtcNow),DateTimeOffset.UtcNow);
        }
        string phase="record";
        try
        {
            RequireProtectedRecord(Path.Combine(directory,SeatEnrollment.FileName));
            var record=SeatEnrollment.Parse(ReadBounded(Path.Combine(directory,SeatEnrollment.FileName),SeatEnrollment.MaxBytes));
            if(record.Family!=family)throw new InvalidDataException("Seat enrolment record names another family.");
            phase="image";
            string image=Environment.ProcessPath??throw new InvalidDataException("Missing worker image");
            if(!string.Equals(image,record.Image,StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("This PoeWin.exe is not the enrolled seat broker.");
            phase="settings";
            var seat=record.Seat();
            if(drill!=null)drill.Seat=seat;
            SeatActivation.CheckSettings(seat,new("PoeRooms-Seat-"+(seat.Family==NativeFamily.Claude?"Claude":"Codex"),directory,record.Image,record.HostSid));
            phase="ticket";
            var ticket=SeatTicket.Parse(ReadBounded(Path.Combine(directory,SeatEnrollment.TicketName),SeatTicket.MaxBytes),DateTimeOffset.UtcNow);
            phase="broker";
            await SeatBroker.ServeAsync(ticket.Pipe,record.HostSid,seat,renderer,async (prompt,tools,joined,ct)=>{
                var result=await SeatJob.RunAsync(seat,prompt,ct,fixture:false,record:drill,tools:tools,joined:joined);
                // Written before the result is sent, so a capture cannot keep the seat busy for the next turn.
                Save();
                return result;
            },CancellationToken.None,fixture:false);
            return 0;
        }
        catch(Exception e) when(drill!=null)
        {
            drill.Stop("worker."+phase,SeatTurnRecord.Describe(e));
            throw;
        }
        finally
        {
            if(drill!=null && !saved && drill.Result==null)drill.Stop("worker."+phase,"the turn ended before the seat job ran");
            Save();
        }
    }
}
