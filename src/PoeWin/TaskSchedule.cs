using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace PoeWin;

public sealed record TaskTime(string Name, bool Enabled, DateTimeOffset? Next, DateTimeOffset? Last);

internal static class TaskSchedule
{
    // Root tasks that run on a schedule or at system startup. Never expose an
    // executable, arguments, account or metadata from another installation.
    static readonly string[] Names = ["Fixture","Recover","Health","Triage","Overnight","Live","WhatsApp"];

    [SupportedOSPlatform("windows")]
    internal static IReadOnlyList<TaskTime>? Read(string state)
    {
        var handles=new List<object>();
        dynamic Keep(object handle) {handles.Add(handle);return handle;}
        try
        {
            string tag=File.ReadAllText(Path.Combine(state,"task-owner"));
            if (!Regex.IsMatch(tag,@"\APoeWin:[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}\z")) return null;
            var type=Type.GetTypeFromProgID("Schedule.Service",throwOnError:true)!;
            dynamic service=Keep(Activator.CreateInstance(type)!);
            service.Connect();
            dynamic root=Keep((object)service.GetFolder(@"\"));
            var result=new List<TaskTime>();
            foreach (var label in Names)
            {
                dynamic task;
                try {task=Keep((object)root.GetTask("PoeWin-"+label));}
                catch (COMException ex) when (ex.HResult is unchecked((int)0x80070002) or unchecked((int)0x80070003)) {continue;}
                // Some COM interop versions translate file-not-found directly.
                catch (FileNotFoundException) {continue;}
                dynamic definition=Keep((object)task.Definition);
                dynamic registration=Keep((object)definition.RegistrationInfo);
                if ((string?)registration.Description!=tag) continue;
                bool enabled=task.Enabled;
                result.Add(new(label,enabled,enabled?Time((DateTime)task.NextRunTime):null,Time((DateTime)task.LastRunTime)));
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or COMException or UnauthorizedAccessException or TypeLoadException) {return null;}
        finally {foreach (var handle in handles.AsEnumerable().Reverse()) Marshal.ReleaseComObject(handle);}
    }

    // Task Scheduler returns local DATE values, including a 19th-century
    // sentinel for tasks that have never run or have no time-based trigger.
    internal static DateTimeOffset? Time(DateTime value) =>
        value.Year<2000 ? null : new DateTimeOffset(DateTime.SpecifyKind(value,DateTimeKind.Local)).ToUniversalTime();
}
