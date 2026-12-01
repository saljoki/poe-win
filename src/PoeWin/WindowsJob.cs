using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Principal;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace PoeWin;

// A job handle is never inherited. Windows attaches the worker during creation,
// so terminating the supervisor also covers the interval before worker startup.
internal sealed class WindowsJob : IDisposable
{
    readonly SafeFileHandle job;
    SafeFileHandle? process;
    WorkerDesktop? desktop;
    WindowsJob(SafeFileHandle job) => this.job = job;

    static void Check(bool ok, string operation)
    {
        if (!ok)
        {
            int code = Marshal.GetLastWin32Error();
            throw new Win32Exception(code, $"{operation} (Win32 {code})");
        }
    }

    internal static WindowsJob Launch(string password, string app, string workspace, string id, int seconds, SafePipeHandle? output = null)
    {
        if ((seconds == 0) != (output != null)) throw new ArgumentException("Repository tests require a diagnostic pipe");
        var handle = CreateJobObjectW(IntPtr.Zero, null);
        Check(!handle.IsInvalid, "CreateJobObject");
        var instance = new WindowsJob(handle);
        try
        {
            var limits = new Limits { Basic = new BasicLimits { Flags = 0x2000 } }; // KILL_ON_JOB_CLOSE
            Check(SetInformationJobObject(handle, 9, ref limits, Marshal.SizeOf<Limits>()), "Configure job");
            Check(LogonUserW("PoeWinWorker", ".", password, 2, 0, out var token), "Log on worker");
            using (token)
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                using var identity = new WindowsIdentity(token.DangerousGetHandle());
                var sid = identity.User?.Value ?? throw new InvalidDataException("Missing worker SID");
                if (Path.GetFileName(workspace) != "work-" + sid) throw new InvalidDataException("Worker SID changed");
                var restriction = new SecurityIdentifier("S-1-9-" + sid["S-1-5-".Length..]);
                var logon = WorkerDesktop.LogonSid(identity.AccessToken);
                using var restricted = WriteRestricted(token, restriction, logon);
                instance.desktop = new WorkerDesktop(logon, restriction);
                string args = output == null ? $"fixture {id} {seconds}" :
                    FormattableString.Invariant($"test-worker {id} {output.DangerousGetHandle().ToInt64()}");
                instance.Spawn(restricted, app, workspace, args, output:output);
            }
            return instance;
        }
        catch { instance.Dispose(); throw; }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static unsafe SafeFileHandle WriteRestricted(SafeFileHandle token, SecurityIdentifier restriction, SecurityIdentifier logon)
    {
        // The fresh logon SID is needed for Windows' per-session kernel objects.
        // Only the install-specific restriction is granted on the workspace.
        byte[] bytes = new byte[restriction.BinaryLength + logon.BinaryLength];
        restriction.GetBinaryForm(bytes, 0);
        logon.GetBinaryForm(bytes, restriction.BinaryLength);
        fixed (byte* ptr = bytes)
        {
            var groups = new[] {
                new SidAndAttributes { Sid = (IntPtr)ptr },
                new SidAndAttributes { Sid = (IntPtr)(ptr + restriction.BinaryLength) }
            };
            Check(CreateRestrictedToken(token, 0x01 | 0x08, 0, IntPtr.Zero, 0, IntPtr.Zero,
                (uint)groups.Length, groups, out var restricted), "Create write-restricted worker token");
            try
            {
                // Let the new process reopen kernel objects it creates with default security.
                // These ACEs apply to newly created objects only.
                var acl = new RawSecurityDescriptor($"D:(A;;GA;;;SY)(A;;GA;;;{logon.Value})(A;;GA;;;{restriction.Value})").DiscretionaryAcl!;
                var aclBytes = new byte[acl.BinaryLength];
                acl.GetBinaryForm(aclBytes, 0);
                fixed (byte* buffer = aclBytes)
                {
                    IntPtr defaultAcl = (IntPtr)buffer;
                    Check(SetTokenInformation(restricted, 6, ref defaultAcl, IntPtr.Size), "Set worker default ACL");
                }
                return restricted;
            }
            catch { restricted.Dispose(); throw; }
        }
    }

    [DllImport("advapi32", SetLastError=true)]
    static extern bool SetTokenInformation(SafeFileHandle token, int kind, ref IntPtr data, int size);

    [StructLayout(LayoutKind.Sequential)]
    struct SidAndAttributes { public IntPtr Sid; public uint Attributes; }
    [DllImport("advapi32", SetLastError=true)]
    static extern bool CreateRestrictedToken(SafeFileHandle token, uint flags, uint disabled, IntPtr disabledSids,
        uint deleted, IntPtr privileges, uint count, [In] SidAndAttributes[] restrictions, out SafeFileHandle result);

    internal static WindowsJob StartConsole(string app, string directory, string arguments, LiveTerminal? terminal = null)
    {
        var handle = CreateJobObjectW(IntPtr.Zero, null);
        Check(!handle.IsInvalid, "Create console job");
        var instance = new WindowsJob(handle);
        try
        {
            var limits = new Limits { Basic = new BasicLimits { Flags = 0x2000 } };
            Check(SetInformationJobObject(handle, 9, ref limits, Marshal.SizeOf<Limits>()), "Configure console job");
            instance.Spawn(null, app, directory, arguments, terminal);
            return instance;
        }
        catch { instance.Dispose(); throw; }
    }

    unsafe void Spawn(SafeFileHandle? token, string app, string workspace, string arguments, LiveTerminal? terminal = null, SafePipeHandle? output = null)
    {
        IntPtr size = IntPtr.Zero;
        int count = 1 + (terminal == null ? 0 : 1) + (output == null ? 0 : 1);
        InitializeProcThreadAttributeList(IntPtr.Zero, count, 0, ref size);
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
            Check(InitializeProcThreadAttributeList(attributes, count, 0, ref size), "Initialize process attributes");
            initialized = true;
            Marshal.WriteIntPtr(jobPointer, job.DangerousGetHandle());
            Check(UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x2000D, jobPointer,
                (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero), "Assign process to job");
            if (terminal != null)
                Check(UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x20016, terminal.Handle,
                    (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero), "Attach live terminal");
            IntPtr writer = output?.DangerousGetHandle() ?? IntPtr.Zero;
            if (output != null)
                Check(UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x20002, (IntPtr)(&writer),
                    (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero), "Allow only the diagnostic pipe handle");
            var start = new StartupEx { Info = new Startup { Size = Marshal.SizeOf<StartupEx>() }, Attributes = attributes };
            start.Info.Desktop = desktop?.PathPointer ?? IntPtr.Zero;
            var command = new StringBuilder($"\"{app}\" {arguments}");
            ProcessInfo info;
            if (token != null)
                Check(CreateProcessAsUserW(token, app, command, IntPtr.Zero, IntPtr.Zero, output != null,
                    0x00080000 | 0x00000400 | 0x08000000, environment, workspace, ref start, out info), "Start worker");
            else
                // EXTENDED_STARTUPINFO_PRESENT | CREATE_NEW_CONSOLE. The scheduled account
                // keeps its own profile and the TUI gets console handles even when signed out.
                Check(CreateProcessW(app, command, IntPtr.Zero, IntPtr.Zero, false,
                    terminal == null ? 0x00080000u | 0x00000010u : 0x00080000u, IntPtr.Zero, workspace, ref start, out info), "Start console");
            process = new SafeFileHandle(info.Process, true);
            using var thread = new SafeFileHandle(info.Thread, true);
            GC.KeepAlive(output);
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

    [DllImport("kernel32", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern bool CreateProcessW(string app, StringBuilder command, IntPtr sa, IntPtr ta, bool inherit,
        uint flags, IntPtr env, string directory, ref StartupEx startup, out ProcessInfo info);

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

    public void Dispose() { job.Dispose(); process?.Dispose(); desktop?.Dispose(); }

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
