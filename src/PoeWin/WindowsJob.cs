using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Principal;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace PoeWin;

// A job handle is never inherited. Windows attaches the worker during creation,
// so terminating the supervisor also covers the interval before worker startup.
internal sealed class WindowsJob : IDisposable
{
    readonly SafeFileHandle job;
    SafeFileHandle? process;
    WorkerDesktop? desktop;
    WorkerProfile? profile;
    WorkerDirectory? work;
    WindowsJob(SafeFileHandle job) => this.job = job;

    static void Check(bool ok, string operation)
    {
        if (!ok)
        {
            int code = Marshal.GetLastWin32Error();
            throw new Win32Exception(code, $"{operation} (Win32 {code})");
        }
    }

    [SupportedOSPlatform("windows")]
    internal static WindowsJob Launch(string password, string app, string state, string id, int seconds, SafePipeHandle? output = null)
    {
        if ((seconds == 0) != (output != null)) throw new ArgumentException("Repository tests require a diagnostic pipe");
        return StartWorker(password, app, state, id, seconds, output, restoreRegistry:false);
    }

    [SupportedOSPlatform("windows")]
    internal static void RestoreRegistry(string password, string state)
    {
        string app = Environment.ProcessPath ?? throw new InvalidOperationException("Missing installed worker image");
        using var suspended = StartWorker(password, app, state, "", 0, null, restoreRegistry:true);
    }

    [SupportedOSPlatform("windows")]
    static WindowsJob StartWorker(string password, string app, string state, string id, int seconds, SafePipeHandle? output, bool restoreRegistry)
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
            {
                using var identity = new WindowsIdentity(token.DangerousGetHandle());
                var worker = identity.User ?? throw new InvalidDataException("Missing worker SID");
                string expected = File.ReadAllText(Path.Combine(state,"worker.sid"));
                instance.profile = WorkerProfile.Load(token, expected);
                string packageSid;
                instance.work = restoreRegistry ? instance.profile.OpenRetirementWorkspace(state, out packageSid)
                    : instance.profile.OpenWorkspace(state, out packageSid);
                var package = new SecurityIdentifier(packageSid);
                var logon = WorkerDesktop.LogonSid(identity.AccessToken);
                instance.desktop = new WorkerDesktop(logon, package);
                string args = restoreRegistry ? "fixture-child" : output == null ? $"fixture {id} {seconds}" :
                    FormattableString.Invariant($"test-worker {id} {output.DangerousGetHandle().ToInt64()}");
                string installed = Path.GetDirectoryName(app) ?? throw new InvalidDataException("Missing worker binary directory");
                string environment = WorkerEnvironment.Build(instance.profile.UserProfileDirectory, instance.work.Path, installed);
                instance.Spawn(token, app, installed, args, output:output, worker:worker, package:package,
                    workerEnvironment:environment, workerState:state, restoreRegistry:restoreRegistry);
            }
            return instance;
        }
        catch { instance.Dispose(); throw; }
    }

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

    unsafe void Spawn(SafeFileHandle? token, string app, string workspace, string arguments, LiveTerminal? terminal = null, SafePipeHandle? output = null, SecurityIdentifier? worker = null, SecurityIdentifier? package = null, string? workerEnvironment = null, string? workerState = null, bool restoreRegistry = false)
    {
        IntPtr size = IntPtr.Zero;
        int count = 1 + (terminal == null ? 0 : 1) + (output == null ? 0 : 1) + (package == null ? 0 : 2);
        InitializeProcThreadAttributeList(IntPtr.Zero, count, 0, ref size);
        if (size == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        var attributes = Marshal.AllocHGlobal(size);
        var jobPointer = Marshal.AllocHGlobal(IntPtr.Size);
        IntPtr environment = workerEnvironment == null ? IntPtr.Zero : Marshal.StringToHGlobalUni(workerEnvironment);
        IntPtr sid = IntPtr.Zero, capSid = IntPtr.Zero;
        SecurityIdentifier? registryRead = null;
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
            WorkerPackageToken.SecurityCapabilities caps = default;
            WorkerPackageToken.Group capability = default;
            uint optOut = 1; // PROCESS_CREATION_ALL_APPLICATION_PACKAGES_OPT_OUT
            if (package != null)
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                byte[] binary = new byte[package.BinaryLength];
                package.GetBinaryForm(binary, 0);
                sid = Marshal.AllocHGlobal(binary.Length);
                Marshal.Copy(binary, 0, sid, binary.Length);
                caps.AppContainerSid = sid;
                registryRead = WorkerRegistryCapability.Resolve();
                byte[] capBytes = new byte[registryRead.BinaryLength];
                registryRead.GetBinaryForm(capBytes, 0);
                capSid = Marshal.AllocHGlobal(capBytes.Length);
                Marshal.Copy(capBytes, 0, capSid, capBytes.Length);
                capability = new WorkerPackageToken.Group { Sid=capSid, Attributes=4 };
                caps.CapabilityCount = 1;
                caps.Capabilities = (IntPtr)(&capability);
                Check(UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x20009, (IntPtr)(&caps),
                    (IntPtr)sizeof(WorkerPackageToken.SecurityCapabilities), IntPtr.Zero, IntPtr.Zero), "Apply worker package identity");
                Check(UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x2000F, (IntPtr)(&optOut),
                    (IntPtr)sizeof(uint), IntPtr.Zero, IntPtr.Zero), "Apply least-privileged AppContainer policy");
            }
            var start = new StartupEx { Info = new Startup { Size = Marshal.SizeOf<StartupEx>() }, Attributes = attributes };
            start.Info.Desktop = desktop?.PathPointer ?? IntPtr.Zero;
            var command = new StringBuilder($"\"{app}\" {arguments}");
            ProcessInfo info;
            if (token != null)
            {
                if (!OperatingSystem.IsWindows() || environment == IntPtr.Zero) throw new InvalidOperationException("Missing worker environment");
                // Windows resolves package metadata in the current user's context.
                // Impersonate only during creation, then inspect the suspended child as supervisor.
                using var identity = new WindowsIdentity(token.DangerousGetHandle());
                info = WindowsIdentity.RunImpersonated(identity.AccessToken, () => {
                    Check(CreateProcessAsUserW(token, app, command, IntPtr.Zero, IntPtr.Zero, output != null,
                        0x00080000 | 0x00000400 | 0x08000000 | 0x4, environment, workspace, ref start, out var child), "Start worker");
                    return child;
                });
            }
            else
                // EXTENDED_STARTUPINFO_PRESENT | CREATE_NEW_CONSOLE. The scheduled account
                // keeps its own profile and the TUI gets console handles even when signed out.
                Check(CreateProcessW(app, command, IntPtr.Zero, IntPtr.Zero, false,
                    terminal == null ? 0x00080000u | 0x00000010u : 0x00080000u, IntPtr.Zero, workspace, ref start, out info), "Start console");
            process = new SafeFileHandle(info.Process, true);
            using var thread = new SafeFileHandle(info.Thread, true);
            if (token != null)
            {
                if (!OperatingSystem.IsWindows() || worker == null || package == null || registryRead == null || profile == null || workerState == null)
                    throw new InvalidDataException("Missing worker isolation identity");
                using var verified=WorkerPackageToken.OpenVerified(process, job, worker, package, registryRead);
                if (restoreRegistry)
                {
                    profile.RestoreRegistryForRetirement(workerState, verified, package);
                    return; // The helper supplies a token only. Dispose terminates its suspended process.
                }
                profile.EnsureRegistrySealed(workerState, verified, package);
                WindowsIdentity.RunImpersonated(verified,WorkerPackageToken.VerifyPrivateRegistry);
                if (ResumeThread(thread) != 1) throw new InvalidOperationException("Could not resume the verified worker");
            }
            GC.KeepAlive(output);
            GC.KeepAlive(job);
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
            Marshal.FreeHGlobal(jobPointer);
            Marshal.FreeHGlobal(sid);
            Marshal.FreeHGlobal(capSid);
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

    public void Dispose()
    {
        try
        {
            if (OperatingSystem.IsWindows() && profile != null && !job.IsClosed)
            {
                // Keep the profile loaded while the kernel terminates every descendant.
                Check(TerminateJobObject(job, 1), "Stop worker job");
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                while (true)
                {
                    Check(QueryInformationJobObject(job, 1, out var accounting, Marshal.SizeOf<Accounting>(), IntPtr.Zero),
                        "Wait for worker descendants");
                    if (accounting.ActiveProcesses == 0) break;
                    if (elapsed.Elapsed >= TimeSpan.FromSeconds(10)) throw new TimeoutException("Worker descendants did not exit");
                    Thread.Sleep(20);
                }
            }
        }
        finally
        {
            job.Dispose();
            process?.Dispose();
            desktop?.Dispose();
            if (OperatingSystem.IsWindows()) { work?.Dispose(); profile?.Dispose(); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Accounting
    {
        public long User, Kernel, PeriodUser, PeriodKernel;
        public uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }
    [DllImport("kernel32", SetLastError=true)] static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32", SetLastError=true)] static extern bool TerminateJobObject(SafeFileHandle job, uint code);
    [DllImport("kernel32", SetLastError=true)]
    static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out Accounting data, int size, IntPtr returned);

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
