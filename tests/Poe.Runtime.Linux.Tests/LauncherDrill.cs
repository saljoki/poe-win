using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Poe.Contracts;
using Poe.Runtime.Linux;
using static Checks;

// Native checks of the installed root launcher (install.sh). Runs as root on a disposable Ubuntu host.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal static class LauncherDrill
{
    [DllImport("libc", SetLastError = true)] static extern int seteuid(uint uid);
    [DllImport("libc", SetLastError = true)] static extern int setegid(uint gid);

    static string Run(string file, params string[] args)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        string output = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode + ":" + output.Trim();
    }

    static (uint Uid, uint Gid) Account(string name)
    {
        var fields = Run("/usr/bin/getent", "passwd", name).Split(':');
        return (uint.Parse(fields[3]), uint.Parse(fields[4]));
    }

    // Connect with the given effective identity; the kernel records it for SO_PEERCRED at connect time.
    static Socket ConnectAs(uint uid, uint gid)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        if (setegid(gid) != 0 || seteuid(uid) != 0) throw new InvalidOperationException("Cannot assume drill identity");
        try { socket.Connect(new UnixDomainSocketEndPoint(LauncherProtocol.SocketPath)); }
        catch { socket.Dispose(); throw; }
        finally
        {
            if (seteuid(0) != 0 || setegid(0) != 0) Environment.FailFast("Cannot restore drill identity");
        }
        return socket;
    }

    static async Task<byte[]> Exchange(Socket socket, TurnRequest request)
    {
        using (socket)
        {
            var frame = new MemoryStream();
            await TurnFrame.WriteAsync(frame, request, default);
            try { await socket.SendAsync(frame.ToArray()); }
            catch (SocketException) { return []; }
            var reply = new MemoryStream();
            var chunk = new byte[4096];
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try
            {
                int read;
                while ((read = await socket.ReceiveAsync(chunk, SocketFlags.None, bound.Token)) > 0) reply.Write(chunk, 0, read);
            }
            catch (SocketException) { }
            return reply.ToArray();
        }
    }

    internal static async Task Verify()
    {
        Check(Run("/usr/bin/systemctl", "is-active", "poe-rooms-launcher.socket") == "0:active", "installed launcher socket is active");
        Check(Run("/usr/bin/stat", "-c", "%u:%G:%a:%F", LauncherProtocol.SocketPath) == "0:0:poe-rooms:660:socket",
            "launcher socket is root-owned, host-group only, mode 0660");
        var host = Account(LauncherProtocol.HostUser);
        Check(host.Uid != 0 && Run("/usr/bin/getent", "passwd", "poe-rooms").EndsWith(":/usr/sbin/nologin", StringComparison.Ordinal),
            "host account is an unprivileged no-login system account");

        var request = Request(Guid.NewGuid()) with { AgentId = LauncherProtocol.Registration.AgentId };
        Check((await Exchange(ConnectAs(0, 0), request)).Length == 0, "root peer gets no turn from the launcher");
        try
        {
            using var nobody = ConnectAs(65534, 65534);
            Check((await Exchange(nobody, request)).Length == 0, "an account outside the host group gets no turn");
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AccessDenied)
        { Check(true, "an account outside the host group cannot open the launcher socket"); }
        var reply = await Exchange(ConnectAs(host.Uid, host.Gid), request);
        var result = Wire.Decode<TurnResult>(reply.AsSpan(4));
        Check(result.Status == TurnStatus.Success && result.Answer == "Synthetic Linux assessment.",
            "host account receives a real sandboxed fixture turn through the root launcher");
        var other = request with { AgentId = Guid.NewGuid() };
        var denied = Wire.Decode<TurnResult>((await Exchange(ConnectAs(host.Uid, host.Gid), other)).AsSpan(4));
        Check(denied.Status == TurnStatus.Denied, "launcher refuses a turn for any agent but its fixed registration");

        string pid = Run("/usr/bin/systemctl", "show", "-p", "MainPID", "--value", "poe-rooms-launcher.service")[2..];
        var status = File.ReadAllLines("/proc/" + pid + "/status");
        string Field(string name) => status.Single(l => l.StartsWith(name + ":", StringComparison.Ordinal))[(name.Length + 1)..].Trim();
        Check(Field("NoNewPrivs") == "1" && Field("CapBnd") == "0000000000200000" && Field("CapEff") == "0000000000200000" && Field("Seccomp") == "2",
            "launcher keeps only CAP_SYS_ADMIN, with no_new_privs and a system-call filter");
        Check(Run("/usr/bin/setpriv", "--reuid=" + host.Uid, "--regid=" + host.Gid, "--clear-groups", "--no-new-privs",
            "/usr/bin/systemd-run", "--system", "--no-ask-password", "--quiet", "--wait", "/bin/true").StartsWith("0:", StringComparison.Ordinal) == false,
            "host account cannot start a system unit itself");
        Egress(host.Uid);
        await HeldTurn.Verify(host.Uid, host.Gid);
    }

    // The host unit's IP filter, observed on this machine: the same non-loopback send with and without it.
    static void Egress(uint uid)
    {
        string Send(string target, bool filtered)
        {
            var args = new List<string> { "--system", "--no-ask-password", "--quiet", "--wait", "--pipe", "--collect", "-p", "User=" + uid };
            if (filtered) args.AddRange(["-p", "IPAddressDeny=any", "-p", "IPAddressAllow=localhost"]);
            args.AddRange(["/bin/bash", "-c", "printf x > /dev/udp/" + target + "/9"]);
            return Run("/usr/bin/systemd-run", [.. args]);
        }
        bool control = Send("192.0.2.1", false).StartsWith("0:", StringComparison.Ordinal);
        Check(!Send("192.0.2.1", true).StartsWith("0:", StringComparison.Ordinal), "host IP filter refuses a non-loopback send");
        Check(Send("127.0.0.1", true).StartsWith("0:", StringComparison.Ordinal), "host IP filter still allows loopback");
        Console.WriteLine(control ? "PASS the same send succeeds without the filter, so the refusal is the filter's"
            : "NOTE this machine has no route for the control send; the filter refusal is not independently attributed here");
        bool control6 = Send("2001:db8::1", false).StartsWith("0:", StringComparison.Ordinal);
        Check(!Send("2001:db8::1", true).StartsWith("0:", StringComparison.Ordinal), "host IP filter refuses a non-loopback IPv6 send");
        Check(Send("::1", true).StartsWith("0:", StringComparison.Ordinal), "host IP filter still allows IPv6 loopback");
        Console.WriteLine(control6 ? "PASS the same IPv6 send succeeds without the filter, so the IPv6 refusal is the filter's"
            : "NOTE this machine has no IPv6 route for the control send; the IPv6 filter refusal is not independently attributed here");
    }
}
