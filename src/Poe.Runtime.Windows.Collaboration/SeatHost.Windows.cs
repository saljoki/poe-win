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
    internal static async Task<TurnResult> RequestAsync(SeatActivation activation,TurnRequest turn,CancellationToken ct)
    {
        string ticket=Path.Combine(activation.Settings.TicketDirectory,SeatEnrollment.TicketName);
        try
        {
            return await SeatBroker.RequestAsync(activation.Seat,turn,activation.Settings.BrokerImage,
                (pipe,token)=>ActivateAsync(activation.Settings,ticket,pipe,token),ct);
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
    static byte[] ReadBounded(string path,int limit)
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

    internal static async Task<int> ServeAsync(string home,string family,RoomPrompt renderer)
    {
        if(family is not ("claude" or "codex"))throw new ArgumentException("Unknown seat family");
        string directory=Path.Combine(home,"rooms-seat-"+family);
        RequireProtectedRecord(Path.Combine(directory,SeatEnrollment.FileName));
        var record=SeatEnrollment.Parse(ReadBounded(Path.Combine(directory,SeatEnrollment.FileName),SeatEnrollment.MaxBytes));
        if(record.Family!=family)throw new InvalidDataException("Seat enrolment record names another family.");
        string image=Environment.ProcessPath??throw new InvalidDataException("Missing worker image");
        if(!string.Equals(image,record.Image,StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("This PoeWin.exe is not the enrolled seat broker.");
        var seat=record.Seat();
        SeatActivation.CheckSettings(seat,new("PoeRooms-Seat-"+(seat.Family==NativeFamily.Claude?"Claude":"Codex"),directory,record.Image,record.HostSid));
        var ticket=SeatTicket.Parse(ReadBounded(Path.Combine(directory,SeatEnrollment.TicketName),SeatTicket.MaxBytes),DateTimeOffset.UtcNow);
        await SeatBroker.ServeAsync(ticket.Pipe,record.HostSid,seat,renderer,
            (prompt,ct)=>SeatJob.RunAsync(seat,prompt,ct,fixture:false),CancellationToken.None,fixture:false);
        return 0;
    }
}
