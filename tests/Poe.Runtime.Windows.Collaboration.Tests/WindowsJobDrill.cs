using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Poe.Rooms.BoundaryFixture;

// A fixed lifetime probe for an OS job. It launches only the inbox PowerShell executable to wait.
// It is not a provider launcher and takes no command, executable path, provider data or script from callers.
[SupportedOSPlatform("windows")]
internal static class WindowsJobDrill
{
    const uint ActiveProcess = 0x8, ProcessMemory = 0x100, JobMemory = 0x200, KillOnClose = 0x2000;
    const uint Flags = ActiveProcess | ProcessMemory | JobMemory | KillOnClose;
    const uint ProcessCount = 4;
    const ulong PerProcess = 384UL << 20, PerJob = 768UL << 20;

    internal static async Task Run()
    {
        foreach (var abrupt in new[] { false, true })
        {
            var command=new ProcessStartInfo(Environment.ProcessPath!) {UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true};
            if (Path.GetFileNameWithoutExtension(command.FileName).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
                command.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory,typeof(Program).Assembly.GetName().Name+".dll"));
            command.ArgumentList.Add("--fixture-job-owner");
            using var owner=Process.Start(command)??throw new IOException("Fixed job owner did not start");
            try
            {
                string? line=await owner.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(40));
                var parts=line?.Split(' ')??[];
                if(parts.Length!=4 || parts[0]!="ready" || !int.TryParse(parts[1],CultureInfo.InvariantCulture,out var first) ||
                    !int.TryParse(parts[2],CultureInfo.InvariantCulture,out var second) || first==second || first<=0 || second<=0 ||
                    !int.TryParse(parts[3],CultureInfo.InvariantCulture,out var observed) || observed is <2 or >4)
                    throw new IOException("Fixed owner could not attest job resources and descendants: "+line);
                Console.WriteLine($"PASS fixed workload used {observed} of {ProcessCount} job process slots when the child was observed");
                using var parent=Process.GetProcessById(first);
                using var child=Process.GetProcessById(second);
                _=parent.SafeHandle; _=child.SafeHandle; // Pin both kernel objects across shutdown and PID reuse.
                Program.Require(!parent.HasExited && !child.HasExited,"fixed job parent and nested child both alive");
                if(abrupt) owner.Kill(entireProcessTree:false);
                else { await owner.StandardInput.WriteLineAsync("cancel"); await owner.StandardInput.FlushAsync(); }
                await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
                if(!abrupt)Program.Require(owner.ExitCode==0,"fixed owner closed its final job handle on cancellation");
                await Task.WhenAll(parent.WaitForExitAsync(),child.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(8));
                Program.Require(parent.HasExited && child.HasExited,abrupt?"owner death terminated both pinned process handles":"cancellation terminated both pinned process handles");
            }
            finally { if(!owner.HasExited)owner.Kill(entireProcessTree:true); }
        }
    }

    internal static int Owner()
    {
        if(!Console.IsInputRedirected || !Console.IsOutputRedirected || !Environment.Is64BitProcess)return 2;
        FixtureAccount.RequireStandaloneMachine();
        using var job=CreateJobObjectW(IntPtr.Zero,null);
        Check(!job.IsInvalid,"create fixed resource job");
        var limits=new Limits { Basic=new Basic { Flags=Flags,Active=ProcessCount },
            ProcessMemory=(nuint)PerProcess,JobMemory=(nuint)PerJob };
        Check(SetInformationJobObject(job,9,ref limits,Marshal.SizeOf<Limits>()),"configure fixed job");
        Check(QueryLimits(job,9,out var actual,Marshal.SizeOf<Limits>(),IntPtr.Zero),"inspect fixed job");
        // Keep the expected values independent of the settings assignment.
        if(actual.Basic.Flags!=(0x8u|0x100u|0x200u|0x2000u) || actual.Basic.Active!=4 ||
            actual.ProcessMemory!=(nuint)(384u<<20) || actual.JobMemory!=(nuint)(768u<<20))
            throw new InvalidDataException("OS did not confirm process, memory and kill-on-close limits");
        using var primary=StartFixedJobMember(job,out var leader);
        var timer=Stopwatch.StartNew();
        while(timer.Elapsed<TimeSpan.FromSeconds(25))
        {
            var list=new byte[8+16*IntPtr.Size];
            Check(QueryMembers(job,3,list,list.Length,IntPtr.Zero),"enumerate fixed job");
            int count=BitConverter.ToInt32(list,4);
            for(int i=0;i<count;i++)
            {
                int pid=checked((int)BitConverter.ToInt64(list,8+i*IntPtr.Size));
                if(pid==leader)continue;
                // Ignore any console helper. Only the nested, fixed PowerShell image is the positive control.
                try
                {
                    using var candidate=Process.GetProcessById(pid);
                    if(!candidate.ProcessName.Equals("powershell",StringComparison.OrdinalIgnoreCase))continue;
                    Check(IsProcessInJob(candidate.SafeHandle,job,out var inside) && inside,"verify nested job member");
                }
                catch(ArgumentException) {continue;}
                Console.WriteLine($"ready {leader} {pid} {count}");Console.Out.Flush();
                return Console.ReadLine()=="cancel"?0:2;
            }
            Thread.Sleep(30);
        }
        throw new TimeoutException("Fixed job child failed to start");
    }

    private static SafeProcessHandle StartFixedJobMember(SafeFileHandle job,out int leader)
    {
        const string sleep="[Threading.Thread]::Sleep(90000)";
        var child=Convert.ToBase64String(Encoding.Unicode.GetBytes(sleep));
        var script="$p=[Diagnostics.Process]::Start([IO.Path]::Combine($PSHOME,'powershell.exe'),'-NoLogo -NoProfile -NonInteractive -EncodedCommand "+
            child+"');"+sleep;
        string system=Environment.SystemDirectory;
        string app=Path.Combine(system,"WindowsPowerShell","v1.0","powershell.exe");
        var command=new StringBuilder("\""+app+"\" -NoLogo -NoProfile -NonInteractive -EncodedCommand "+
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        nint bytes=0;
        InitializeProcThreadAttributeList(0,1,0,ref bytes);
        if(bytes<=0)throw new InvalidOperationException("Invalid attribute list length");
        var attributes=Marshal.AllocHGlobal(bytes);
        var value=Marshal.AllocHGlobal(IntPtr.Size);
        bool initialized=false;
        try
        {
            Check(InitializeProcThreadAttributeList(attributes,1,0,ref bytes),"initialize fixed attributes");
            initialized=true;
            Marshal.WriteIntPtr(value,job.DangerousGetHandle());
            Check(UpdateProcThreadAttribute(attributes,0,0x2000D,value,IntPtr.Size,0,0),"apply create-time job");
            var start=new StartupEx { Info=new Startup{Size=Marshal.SizeOf<StartupEx>()},Attributes=attributes };
            Check(CreateProcessW(app,command,0,0,false,0x08080004,0,system,ref start,out var pi),"start fixed suspended job member");
            using var thread=new SafeFileHandle(pi.Thread,true);
            var process=new SafeProcessHandle(pi.Process,true);
            try
            {
                Check(IsProcessInJob(process,job,out var inside)&&inside,"attest suspended job member");
                Check(ResumeThread(thread)!=uint.MaxValue,"resume fixed job member");
                leader=pi.Pid;return process;
            }
            catch {process.Dispose();throw;}
        }
        finally
        {
            if(initialized)DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(value);Marshal.FreeHGlobal(attributes);
            GC.KeepAlive(job);
        }
    }

    static void Check(bool value,string stage) {if(!value)throw new Win32Exception(Marshal.GetLastPInvokeError(),stage);}
    [StructLayout(LayoutKind.Sequential)] struct Basic {public long ProcessTime,JobTime;public uint Flags;public nuint MinWs,MaxWs;public uint Active;public nuint Affinity;public uint Priority,Scheduling;}
    [StructLayout(LayoutKind.Sequential)] struct Limits {public Basic Basic;public ulong ReadOps,WriteOps,OtherOps,ReadBytes,WriteBytes,OtherBytes;public nuint ProcessMemory,JobMemory,PeakProcess,PeakJob;}
    [StructLayout(LayoutKind.Sequential)] struct Startup {public int Size;public nint Reserved,Desktop,Title;public uint X,Y,W,H,XChars,YChars,Fill,Flags;public ushort Show,ReservedSize;public nint ReservedBytes,Input,Output,Error;}
    [StructLayout(LayoutKind.Sequential)] struct StartupEx {public Startup Info;public nint Attributes;}
    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo {public nint Process,Thread;public int Pid,Tid;}
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)] static extern SafeFileHandle CreateJobObjectW(nint security,string? name);
    [DllImport("kernel32",SetLastError=true)] static extern bool SetInformationJobObject(SafeFileHandle job,int kind,ref Limits value,int size);
    [DllImport("kernel32",EntryPoint="QueryInformationJobObject",SetLastError=true)] static extern bool QueryLimits(SafeFileHandle job,int kind,out Limits value,int size,nint returned);
    [DllImport("kernel32",EntryPoint="QueryInformationJobObject",SetLastError=true)] static extern bool QueryMembers(SafeFileHandle job,int kind,[Out] byte[] value,int size,nint returned);
    [DllImport("kernel32",SetLastError=true)] static extern bool IsProcessInJob(SafeProcessHandle process,SafeFileHandle job,out bool result);
    [DllImport("kernel32",SetLastError=true)] static extern bool InitializeProcThreadAttributeList(nint list,int count,int flags,ref nint size);
    [DllImport("kernel32",SetLastError=true)] static extern bool UpdateProcThreadAttribute(nint list,uint flags,nint key,nint value,nint size,nint old,nint previous);
    [DllImport("kernel32")] static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)] static extern bool CreateProcessW(string app,StringBuilder cmd,nint security,nint threadSecurity,bool inherit,uint flags,nint env,string dir,ref StartupEx start,out ProcessInfo info);
    [DllImport("kernel32",SetLastError=true)] static extern uint ResumeThread(SafeFileHandle thread);
}
