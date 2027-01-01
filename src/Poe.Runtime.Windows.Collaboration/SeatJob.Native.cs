using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Poe.Runtime.Windows.Collaboration;

[SupportedOSPlatform("windows")]
internal static partial class SeatJob
{
    const uint JobFlags = 0x8 | 0x100 | 0x200 | 0x2000; // active limit, process/job memory, kill on close
    [StructLayout(LayoutKind.Sequential)] struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint Active;
        public nuint Affinity;
        public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)] struct JobLimits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcess, PeakJob;
    }
    [StructLayout(LayoutKind.Sequential)] struct Accounting
    {
        public long User, Kernel, PeriodUser, PeriodKernel;
        public uint PageFaults, Total, Active, Terminated;
    }
    [StructLayout(LayoutKind.Sequential)] struct Startup
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public uint X,Y,W,H,XChars,YChars,Fill,Flags;
        public ushort Show,ReservedSize;
        public nint ReservedBytes,Input,Output,Error;
    }
    [StructLayout(LayoutKind.Sequential)] struct StartupEx { public Startup Info; public nint Attributes; }
    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo { public nint Process, Thread; public uint Pid, Tid; }
    [DllImport("kernel32",ExactSpelling=true,SetLastError=true)]
    static extern SafeFileHandle CreateJobObjectW(nint security,nint name);
    [DllImport("kernel32",SetLastError=true)]
    static extern bool SetInformationJobObject(SafeFileHandle job,int kind,ref JobLimits limits,int size);
    [DllImport("kernel32",EntryPoint="QueryInformationJobObject",SetLastError=true)]
    static extern bool QueryLimits(SafeFileHandle job,int kind,out JobLimits data,int size,nint returned);
    [DllImport("kernel32",EntryPoint="QueryInformationJobObject",SetLastError=true)]
    static extern bool QueryAccounting(SafeFileHandle job,int kind,out Accounting data,int size,nint returned);
    [DllImport("kernel32",EntryPoint="QueryInformationJobObject",SetLastError=true)]
    static extern bool QueryProcesses(SafeFileHandle job,int kind,byte[] data,int size,nint returned);
    [DllImport("kernel32",SetLastError=true)] static extern bool IsProcessInJob(SafeProcessHandle process,SafeFileHandle job,out bool inside);
    [DllImport("kernel32",SetLastError=true)] static extern bool TerminateJobObject(SafeFileHandle job,uint code);
    [DllImport("kernel32",SetLastError=true)] static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32",SetLastError=true)] static extern SafeProcessHandle OpenProcess(uint access,bool inherit,uint pid);
    [DllImport("kernel32",SetLastError=true)] static extern bool TerminateProcess(SafeProcessHandle process,uint code);
    [DllImport("kernel32",SetLastError=true)] static extern uint WaitForSingleObject(SafeProcessHandle process,uint milliseconds);
    [DllImport("kernel32",SetLastError=true)] static extern bool GetExitCodeProcess(SafeProcessHandle process,out uint code);
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool QueryFullProcessImageNameW(SafeProcessHandle process,uint flags,StringBuilder path,ref int chars);
    [DllImport("advapi32",SetLastError=true)] static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);
    [DllImport("advapi32",SetLastError=true)] static extern bool GetTokenInformation(SafeAccessTokenHandle token,int info,out int value,int bytes,out int returned);
    [DllImport("kernel32",SetLastError=true)]
    static extern bool InitializeProcThreadAttributeList(nint list,int count,int flags,ref nint size);
    [DllImport("kernel32",SetLastError=true)]
    static extern bool UpdateProcThreadAttribute(nint list,uint flags,nint key,nint data,nint size,nint old,nint previous);
    [DllImport("kernel32")] static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool CreateProcessW(string app,StringBuilder cmd,nint processSecurity,nint threadSecurity,bool inherit,
        uint flags,nint environment,string directory,ref StartupEx startup,out ProcessInfo info);

    static void Require(bool ok,string stage)
    {
        if(!ok)throw new Win32Exception(Marshal.GetLastPInvokeError(),stage);
    }

    static (SafeProcessHandle Process,SafeFileHandle Thread,uint Pid) StartSuspended(WindowsSeat seat,IReadOnlyList<string> client,
        SafeFileHandle job,string scratch,string environment,AnonymousPipeServerStream input,AnonymousPipeServerStream output,AnonymousPipeServerStream error)
    {
        var arguments = new List<string>{seat.Executable};
        if(seat.Script!=null)arguments.Add(seat.Script);
        arguments.AddRange(client);
        return StartSuspended(seat.Executable,arguments,job,scratch,environment,input,output,error);
    }

    // The image is the pinned executable; arguments[0] is its own path. #190 passes its fixed probe or turn vector.
    static (SafeProcessHandle Process,SafeFileHandle Thread,uint Pid) StartSuspended(string image,IReadOnlyList<string> arguments,SafeFileHandle job,
        string scratch,string environment,AnonymousPipeServerStream input,AnonymousPipeServerStream output,AnonymousPipeServerStream error)
    {
        var command = new StringBuilder(string.Join(' ',arguments.Select(Quote)));
        var handles = new[] {input.ClientSafePipeHandle.DangerousGetHandle(),output.ClientSafePipeHandle.DangerousGetHandle(),error.ClientSafePipeHandle.DangerousGetHandle()};
        nint size=0;
        InitializeProcThreadAttributeList(0,2,0,ref size);
        Require(size>0,"query startup attributes");
        var list=Marshal.AllocHGlobal(size);
        nint jobPointer=0,handleList=0,block=0;
        bool initialized=false;
        try
        {
            jobPointer=Marshal.AllocHGlobal(IntPtr.Size);
            handleList=Marshal.AllocHGlobal(3*IntPtr.Size);
            block=Marshal.StringToHGlobalUni(environment);
            Require(InitializeProcThreadAttributeList(list,2,0,ref size),"initialize startup attributes");
            initialized=true;
            Marshal.WriteIntPtr(jobPointer,job.DangerousGetHandle());
            Marshal.Copy(handles,0,handleList,handles.Length);
            Require(UpdateProcThreadAttribute(list,0,0x2000D,jobPointer,IntPtr.Size,0,0),"set create-time job list");
            Require(UpdateProcThreadAttribute(list,0,0x20002,handleList,3*IntPtr.Size,0,0),"set inherited standard handles");
            var start=new StartupEx {Attributes=list,Info=new Startup {Size=Marshal.SizeOf<StartupEx>(),
                Flags=0x100,Input=handles[0],Output=handles[1],Error=handles[2]}};
            // CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT | CREATE_SUSPENDED
            Require(CreateProcessW(image,command,0,0,true,0x08080404,block,scratch,ref start,out var pi),"create suspended seat process");
            return (new SafeProcessHandle(pi.Process,true),new SafeFileHandle(pi.Thread,true),pi.Pid);
        }
        finally
        {
            if(initialized)DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(block);Marshal.FreeHGlobal(handleList);Marshal.FreeHGlobal(jobPointer);Marshal.FreeHGlobal(list);
            GC.KeepAlive(job);GC.KeepAlive(input);GC.KeepAlive(output);GC.KeepAlive(error);
        }
    }

    // Windows argv rules double a backslash run before a quote and before the closing quote.
    internal static string Quote(string value)
    {
        var output=new StringBuilder().Append('"');
        int slashes=0;
        foreach(char c in value)
        {
            if(c=='\\'){slashes++;continue;}
            if(c=='"')output.Append('\\',slashes*2+1);
            else output.Append('\\',slashes);
            output.Append(c);slashes=0;
        }
        return output.Append('\\',slashes*2).Append('"').ToString();
    }
}
