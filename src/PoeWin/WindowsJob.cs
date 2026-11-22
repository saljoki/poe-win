using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PoeWin;

// A job handle is never inherited. Windows attaches the worker during creation,
// so terminating the supervisor also covers the interval before worker startup.
internal sealed class WindowsJob : IDisposable
{
    readonly SafeFileHandle job;
    SafeFileHandle? process;
    WindowsJob(SafeFileHandle job) => this.job = job;

    static void Check(bool ok, string operation)
    {
        if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error(), operation);
    }

    internal static WindowsJob Launch(string password, string app, string workspace, string id, int seconds)
    {
        var handle = CreateJobObjectW(IntPtr.Zero, null);
        Check(!handle.IsInvalid, "CreateJobObject");
        var instance = new WindowsJob(handle);
        try
        {
            var limits = new Limits { Basic = new BasicLimits { Flags = 0x2000 } }; // KILL_ON_JOB_CLOSE
            Check(SetInformationJobObject(handle, 9, ref limits, Marshal.SizeOf<Limits>()), "Configure job");
            Check(LogonUserW("PoeWinWorker", ".", password, 2, 0, out var token), "Log on worker");
            using (token)
                instance.Spawn(token, app, workspace, id, seconds);
            return instance;
        }
        catch { instance.Dispose(); throw; }
    }

    void Spawn(SafeFileHandle token, string app, string workspace, string id, int seconds)
    {
        IntPtr size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        if (size == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        var attributes = Marshal.AllocHGlobal(size);
        var jobPointer = Marshal.AllocHGlobal(IntPtr.Size);
        // Do not give the worker the supervisor's environment or credentials.
        string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string env = $"PATH={system}\0SystemRoot={windows}\0TEMP={workspace}\0TMP={workspace}\0WINDIR={windows}\0\0";
        var environment = Marshal.StringToHGlobalUni(env);
        bool initialized = false;
        try
        {
            Check(InitializeProcThreadAttributeList(attributes, 1, 0, ref size), "Initialize process attributes");
            initialized = true;
            Marshal.WriteIntPtr(jobPointer, job.DangerousGetHandle());
            Check(UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x2000D, jobPointer,
                (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero), "Assign process to job");
            var start = new StartupEx { Info = new Startup { Size = Marshal.SizeOf<StartupEx>() }, Attributes = attributes };
            var command = new StringBuilder($"\"{app}\" fixture {id} {seconds}");
            Check(CreateProcessAsUserW(token, app, command, IntPtr.Zero, IntPtr.Zero, false,
                0x00080000 | 0x00000400 | 0x08000000, environment, workspace, ref start, out var info),
                "Start fixture as worker");
            process = new SafeFileHandle(info.Process, true);
            using var thread = new SafeFileHandle(info.Thread, true);
            GC.KeepAlive(job);
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
            Marshal.FreeHGlobal(jobPointer);
            Marshal.FreeHGlobal(environment);
        }
    }

    internal bool Exited(int milliseconds)
    {
        uint result = WaitForSingleObject(process!, (uint)milliseconds);
        if (result == 258) return false;
        Check(result == 0, "Wait for fixture");
        return true;
    }

    internal uint ExitCode()
    {
        Check(GetExitCodeProcess(process!, out uint code), "Read fixture exit code");
        return code;
    }

    public void Dispose() { job.Dispose(); process?.Dispose(); }

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinWorkingSet, MaxWorkingSet;
        public uint ProcessLimit;
        public UIntPtr Affinity;
        public uint Priority, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Limits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Startup
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X,Y,XSize,YSize,XCount,YCount,Fill,Flags;
        public ushort Show, ReservedSize;
        public IntPtr ReservedBytes, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct StartupEx { public Startup Info; public IntPtr Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInfo { public IntPtr Process,Thread; public uint Pid,Tid; }

    [DllImport("kernel32", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern SafeFileHandle CreateJobObjectW(IntPtr security, string? name);
    [DllImport("kernel32", SetLastError=true)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref Limits limits, int size);
    [DllImport("advapi32", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern bool LogonUserW(string user, string domain, string password, int type, int provider, out SafeFileHandle token);
    [DllImport("kernel32", SetLastError=true)]
    static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32", SetLastError=true)]
    static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr key, IntPtr value, IntPtr size, IntPtr old, IntPtr previous);
    [DllImport("kernel32")]
    static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("advapi32", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern bool CreateProcessAsUserW(SafeFileHandle token, string app, StringBuilder command,
        IntPtr processSecurity, IntPtr threadSecurity, bool inherit, uint flags, IntPtr environment,
        string directory, ref StartupEx startup, out ProcessInfo info);
    [DllImport("kernel32", SetLastError=true)]
    static extern uint WaitForSingleObject(SafeFileHandle process, uint milliseconds);
    [DllImport("kernel32", SetLastError=true)]
    static extern bool GetExitCodeProcess(SafeFileHandle process, out uint code);
}
