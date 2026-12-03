using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Poe.Runtime.Linux;

internal static class Sandbox
{
    internal const string InstalledWorker = "/usr/lib/poe-rooms-linux/worker";

    internal const string Hostname = "poe-room";
    internal const byte Ready = 1;
    internal static string Cgroup(Guid unit) => "/sys/fs/cgroup/system.slice/poe-rooms-turn-" + unit.ToString("N") + ".service";

    internal static bool LimitsEnforced(string directory)
    {
        bool AtMost(string name, long maximum, long minimum)
        {
            var value = File.ReadAllText(Path.Combine(directory, name)).TrimEnd('\n');
            return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long limit) &&
                limit >= minimum && limit <= maximum;
        }
        return AtMost("pids.max", 32, 1) && AtMost("memory.max", 256L << 20, 1) && AtMost("memory.swap.max", 0, 0);
    }

    internal static bool Supported() =>
        OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
        IsUbuntuHost();

    static bool IsUbuntuHost()
    {
        var os = File.ReadAllLines("/etc/os-release");
        if (!os.Contains("ID=ubuntu") || !os.Contains("VERSION_ID=\"24.04\"") ||
            File.ReadAllText("/proc/sys/kernel/osrelease").Contains("microsoft", StringComparison.OrdinalIgnoreCase) ||
            Directory.Exists("/run/WSL") || File.Exists("/proc/sys/fs/binfmt_misc/WSLInterop")) return false;
        return Directory.Exists("/run/systemd/system") && File.Exists("/sys/fs/cgroup/cgroup.controllers") &&
            File.Exists(InstalledWorker) && File.Exists("/usr/bin/bwrap") && File.Exists("/usr/bin/systemd-run");
    }

    internal static ProcessStartInfo StartInfo(string executable)
    {
        var info = new ProcessStartInfo(executable) {
            UseShellExecute = false, WorkingDirectory = "/", RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.Environment.Clear();
        info.Environment["PATH"] = "/usr/bin:/bin";
        info.Environment["LC_ALL"] = "C";
        return info;
    }

    internal static ProcessStartInfo Turn(Guid nonce, TimeSpan remaining, bool hold)
    {
        string tag = nonce.ToString("N");
        var info = StartInfo("/usr/bin/systemd-run");
        void Add(params string[] args) { foreach (string arg in args) info.ArgumentList.Add(arg); }
        Add("--system", "--no-ask-password", "--quiet", "--pipe", "--wait", "--collect", "--service-type=exec", "--slice=system.slice",
            "--unit=poe-rooms-turn-" + tag, "--property=User=poert-" + tag[..24],
            "--property=DynamicUser=yes", "--property=UMask=0077",
            "--property=NoNewPrivileges=yes", "--property=ProtectSystem=strict",
            "--property=ProtectHome=yes", "--property=PrivateTmp=yes", "--property=PrivateDevices=yes",
            "--property=PrivateNetwork=yes", "--property=ProtectControlGroups=yes",
            "--property=RestrictSUIDSGID=yes", "--property=CapabilityBoundingSet=",
            "--property=KillMode=control-group", "--property=SendSIGKILL=yes",
            "--property=TimeoutStopSec=2s", "--property=TasksMax=32", "--property=MemoryMax=256M",
            "--property=MemorySwapMax=0", "--property=LimitCORE=0",
            "--property=RuntimeMaxSec=" + Math.Clamp((int)Math.Ceiling(remaining.TotalSeconds), 1, 720) + "s",
            "--property=AppArmorProfile=poe-rooms-linux-fixture",
            "--", "/usr/bin/bwrap", "--unshare-user", "--unshare-ipc", "--unshare-pid",
            "--unshare-net", "--unshare-uts", "--hostname", Hostname, "--unshare-cgroup", "--disable-userns", "--assert-userns-disabled",
            "--new-session", "--die-with-parent", "--cap-drop", "ALL", "--clearenv",
            "--setenv", "HOME", "/tmp", "--setenv", "TMPDIR", "/tmp", "--setenv", "DOTNET_EnableDiagnostics", "0",
            "--setenv", "DOTNET_PROCESSOR_COUNT", "2", "--setenv", "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", "1",
            "--dir", "/lib", "--dir", "/lib/x86_64-linux-gnu", "--dir", "/lib64");
        // Mount specific Ubuntu ABI libraries; no host directory, user profile, repository or credential tree is shared.
        const string libs = "/lib/x86_64-linux-gnu/";
        foreach (string name in new[] { "libc.so.6", "libpthread.so.0", "libdl.so.2", "libm.so.6",
            "libgcc_s.so.1", "libstdc++.so.6", "librt.so.1", "libz.so.1" })
            Add("--ro-bind", libs + name, libs + name);
        Add("--ro-bind", "/lib64/ld-linux-x86-64.so.2", "/lib64/ld-linux-x86-64.so.2",
            "--ro-bind", InstalledWorker, "/worker", "--proc", "/proc", "--remount-ro", "/proc", "--dev", "/dev",
            "--size", "16777216", "--tmpfs", "/tmp", "--remount-ro", "/", "--chdir", "/tmp",
            "--", "/worker", hold ? "--hold-fixture" : "--fixture");
        return info;
    }
}
