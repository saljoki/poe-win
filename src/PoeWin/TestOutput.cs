using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PoeWin;

public sealed class RepositoryTestFailure(string diagnostic, uint? workerExit = null, bool outputConnected = false) : Exception("Repository test failed")
{
    public string Diagnostic { get; }=diagnostic;
    internal string? WorkerResult => workerExit.HasValue
        ? $"worker exit 0x{workerExit.Value:X8}, output pipe {(outputConnected ? "connected" : "unconnected")}" : null;
}

[SupportedOSPlatform("windows")]
internal sealed class TestOutput : IDisposable
{
    // Only this write handle is explicitly inherited by the trusted worker. No
    // named endpoint or SYSTEM handle is available to a second process.
    readonly AnonymousPipeServerStream server = new(PipeDirection.In, HandleInheritability.Inheritable);
    Task<string>? read;
    internal SafePipeHandle Writer => server.ClientSafePipeHandle;
    internal volatile bool Connected;

    internal void Started()
    {
        server.DisposeLocalCopyOfClientHandle();
        read = Task.Run(async () =>
        {
            if (server.ReadByte() != 1) return "Worker exited before opening its diagnostic stream";
            Connected = true;
            using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen:true);
            return await SubscriptionCli.ReadTail(reader, CancellationToken.None);
        });
    }

    internal static AnonymousPipeClientStream AdoptWriter(string number)
    {
        if (!long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var raw) || raw <= 0)
            throw new InvalidDataException("Invalid diagnostic pipe handle");
        var handle = new SafePipeHandle((IntPtr)raw, ownsHandle:true);
        try
        {
            if (GetFileType(handle) != 3 || !SetHandleInformation(handle, 1, 0))
                throw new IOException("Invalid inherited diagnostic pipe");
            // The trusted worker may redirect child stdout and stderr. Its own
            // diagnostic pipe must never travel to a setup or repository process.
            var pipe = new AnonymousPipeClientStream(PipeDirection.Out,handle);
            try { pipe.WriteByte(1); return pipe; }
            catch { pipe.Dispose(); throw; }
        }
        catch { handle.Dispose(); throw; }
    }

    internal string Finish()
    {
        if (read == null) return "Worker did not start";
        try { return read.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is IOException or TimeoutException) { return "Worker exited without diagnostics"; }
    }
    public void Dispose()
    {
        try { server.DisposeLocalCopyOfClientHandle(); }
        finally { server.Dispose(); }
    }

    [DllImport("kernel32", SetLastError=true)] static extern uint GetFileType(SafePipeHandle handle);
    [DllImport("kernel32", SetLastError=true)] static extern bool SetHandleInformation(SafePipeHandle handle, uint mask, uint flags);
}
