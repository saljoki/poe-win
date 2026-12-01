using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PoeWin;

// A signed-out scheduled task has no interactive desktop. ConPTY gives the
// subscription CLI genuine terminal handles, while we inspect only setup prompts.
internal sealed class LiveTerminal : IDisposable
{
    readonly SafeFileHandle input;
    readonly StreamReader output;
    internal IntPtr Handle { get; }
    internal Task<bool> Prompt { get; }
    readonly Task drain;

    internal LiveTerminal()
    {
        if (!CreatePipe(out var consoleInput, out input, IntPtr.Zero, 0))
            throw new IOException("Could not allocate terminal input");
        using (consoleInput)
        {
            if (!CreatePipe(out var read, out var consoleOutput, IntPtr.Zero, 0))
            { input.Dispose(); throw new IOException("Could not allocate terminal output"); }
            using (consoleOutput)
            {
                int hr = CreatePseudoConsole(new Size { Columns=120, Rows=35 }, consoleInput, consoleOutput, 0, out var handle);
                if (hr < 0)
                { input.Dispose(); read.Dispose(); throw new IOException("Could not create live terminal", hr); }
                Handle = handle;
            }
            output = new StreamReader(new FileStream(read, FileAccess.Read), Encoding.UTF8);
        }
        var detected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Prompt = detected.Task;
        // ClosePseudoConsole can emit trailing output. Keep draining until EOF,
        // even after recognising the prompt and killing its job.
        drain = Task.Run(async () =>
        {
            try
            {
                if (await LiveLane.SetupPrompt(output))
                {
                    detected.TrySetResult(true);
                    var discard = new char[1024];
                    while (await output.ReadAsync(discard) != 0) { }
                }
            }
            catch (IOException) { }
            finally { detected.TrySetResult(false); }
        });
    }
    public void Dispose()
    {
        input.Dispose();
        ClosePseudoConsole(Handle);
        try { drain.GetAwaiter().GetResult(); } finally { output.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)] struct Size { public short Columns, Rows; }
    [DllImport("kernel32", SetLastError=true)] static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr attributes, uint size);
    [DllImport("kernel32")] static extern int CreatePseudoConsole(Size size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr console);
    [DllImport("kernel32")] static extern void ClosePseudoConsole(IntPtr console);
}
