using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using PoeWin;

[SupportedOSPlatform("windows")]
internal static class DiagnosticPipeChecks
{
    internal static void Run(Action<bool,string> check)
    {
        using var output = new TestOutput();
        var self = GetCurrentProcess();
        if (!DuplicateHandle(self, output.Writer, self, out var inherited, 0, true, 2))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        using (inherited)
        {
            // Model the single handle delivered to a freshly created child.
            if (!GetHandleInformation(inherited, out uint before) || (before & 1) == 0)
                throw new InvalidOperationException("Fixture requires an inheritable handle");
            string number = inherited.DangerousGetHandle().ToInt64().ToString(CultureInfo.InvariantCulture);
            inherited.SetHandleAsInvalid(); // ownership now travels through the same argv path as production
            output.Started();
            using (var pipe = TestOutput.AdoptWriter(number))
            {
                check(GetHandleInformation(pipe.SafePipeHandle, out uint after) && (after & 1) == 0,
                    "setup and repository processes cannot inherit the supervisor diagnostic writer");
                pipe.Write("setup failed in offline fixture"u8);
            }
            check(output.Finish() == "setup failed in offline fixture" && output.Connected,
                "the coordinator receives the worker's bounded diagnostic over the inherited pipe");
        }
    }

    [DllImport("kernel32")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32", SetLastError=true)]
    static extern bool DuplicateHandle(IntPtr process, SafePipeHandle source, IntPtr target, out SafePipeHandle copy,
        uint access, bool inherit, uint options);
    [DllImport("kernel32", SetLastError=true)]
    static extern bool GetHandleInformation(SafePipeHandle handle, out uint flags);
}
