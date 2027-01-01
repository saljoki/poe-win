using System.Text;
using Poe.Contracts;
using Poe.Providers.Google;
using Poe.Providers.Grok;

namespace Poe.Runtime.Windows.Collaboration;

// The isolated clients whose own package prepares each launch and reads the conversation: Grok (#114) and Antigravity (#164).
// Claude and Codex keep their fixed vector and transcript in SeatJob. No host can reach this route yet: see ContainedTurnLauncher.
// Only the drill implements it, for its own stand-in. A real client's version must use its package's compiled-in pin.
internal interface IContainedClient
{
    // The package's own checks of the executable against its reviewed pin, of the seat profile and of the empty turn folder.
    // Null with a fixed refusal code when any of them fails.
    IContainedPlan? Prepare(string executable, string home, string turnDirectory, string prompt, out string? refusal);
}

// One prepared launch. It holds the checked executable open until it is disposed, once the process exists. The conversation
// can still run after that.
internal interface IContainedPlan : IDisposable
{
    IReadOnlyList<string> Arguments { get; }
    void ApplyEnvironment(IDictionary<string, string?> environment);
    // Repeats the checks immediately before the process is created. Null, or a refusal code.
    string? Confirm();
    // How long the client may take to confirm a stop. Zero for a client that cannot be asked: it is ended at once.
    TimeSpan StopGrace { get; }
    // Runs the turn's one conversation. It may return before the process ends, for example on a refused tool call. cancel says that the turn
    // was stopped. What the client had said by then is still read, up to the end of its pipes. exit is null for a client that was ended.
    Task<TurnResult> ConverseAsync(Stream input, Stream output, Stream error, Task<int?> exit, CancellationToken cancel);
}

internal sealed class GrokPlan(GrokLaunchPlan plan, string prompt) : IContainedPlan
{
    public IReadOnlyList<string> Arguments => plan.Arguments;
    public void ApplyEnvironment(IDictionary<string, string?> environment) => plan.ApplyEnvironment(environment);
    public string? Confirm() => plan.Confirm();
    public void Dispose() => plan.Dispose();
    public TimeSpan StopGrace => ContainedTurn.CancelGrace;

    // The agent takes requests until its input closes, so the conversation decides the turn and not the exit code. What it
    // writes to stderr may name the account: it is read, so that a full pipe cannot stop the agent, and dropped.
    public async Task<TurnResult> ConverseAsync(Stream input, Stream output, Stream error, Task<int?> exit, CancellationToken cancel)
    {
        ContainedTurn.Drop(Task.Run(() => error.CopyToAsync(Stream.Null, CancellationToken.None), CancellationToken.None));
        return await GrokAcp.RunAsync(input, output, plan.WorkingDirectory, prompt, plan.Model, cancel, exit);
    }
}

internal sealed class AntigravityPlan(AntigravityLaunchPlan plan) : IContainedPlan
{
    public IReadOnlyList<string> Arguments => plan.Arguments;
    public void ApplyEnvironment(IDictionary<string, string?> environment) => plan.ApplyEnvironment(environment);
    public string? Confirm() => plan.Confirm();
    public void Dispose() => plan.Dispose();
    public TimeSpan StopGrace => TimeSpan.Zero;

    // One line, then end of input: the session takes exactly one turn. A client that stopped before it read the line has
    // already said why on its output, so a failed write decides nothing. After a stop nothing is sent.
    public Task<TurnResult> ConverseAsync(Stream input, Stream output, Stream error, Task<int?> exit, CancellationToken cancel)
    {
        ContainedTurn.Drop(Task.Run(async () =>
        {
            try { if (!cancel.IsCancellationRequested) await input.WriteAsync(Encoding.UTF8.GetBytes(plan.StdinLine + "\n"), CancellationToken.None); }
            finally { input.Dispose(); }
        }, CancellationToken.None));
        return AntigravityTranscript.CaptureAsync(output, error, exit, plan.WorkingDirectory, cancel);
    }
}

// Decides one turn once the client runs, on any platform: SeatJob supplies the pipes, the exit and the end of the process tree.
internal static class ContainedTurn
{
    // Grok is asked to stop and has five seconds to confirm it (GrokAcp). The broker waits ten for the whole stop, and reports
    // Unknown if ending the tree and removing its folder then take longer than that.
    internal static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(6);
    // After an answer the client may finish by itself: it keeps its own sign-in up to date. Anything else ends it at once.
    internal static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(3);
    static readonly TimeSpan ReadGrace = TimeSpan.FromSeconds(3);

    // A background read or write whose failure decides nothing.
    internal static void Drop(Task task) => _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    // exited looks at the client once: the code it exited with, or null while it runs. stop ends the whole process tree and says whether that
    // is proven. It always runs.
    internal static async Task<TurnResult> RunAsync(IContainedPlan plan, Stream input, Stream output, Stream error, Func<int?> exited,
        Func<Task<bool>> stop, CancellationToken cancel)
    {
        using var ending = new CancellationTokenSource();
        var exit = SeatEnding.ExitAsync(exited, ending.Token);
        var looking = SeatEnding.LookOnAsync(exit, exited, ending.Token);
        // The pipes are synchronous Windows handles, so the conversation needs a thread of its own.
        var talk = Task.Run(() => plan.ConverseAsync(input, output, error, exit, cancel), CancellationToken.None);
        bool ended = false;
        try
        {
            try
            {
                // A client that has exited can leave a child that holds its pipes open. Whatever it said is in them by now, so the
                // conversation gets a moment to read it. Ending the tree then closes the pipes.
                if (await Task.WhenAny(talk, exit).WaitAsync(cancel) == exit) await Task.WhenAny(talk, Task.Delay(ReadGrace, cancel));
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            { await Task.WhenAny(talk, Task.Delay(plan.StopGrace, CancellationToken.None)); }
            if (talk.IsCompletedSuccessfully && talk.Result.Status == TurnStatus.Success)
            {
                input.Dispose();
                await Task.WhenAny(exit, Task.Delay(ExitGrace, cancel));
            }
        }
        finally
        {
            // The last look at the client comes before its tree is ended, so that a code which only that gives it is never taken for its own.
            await ending.CancelAsync();
            await exit;
            await looking; // No look while the tree is being ended.
            ended = await stop();
        }
        TurnResult result;
        // With the tree gone both pipes are at their end, so a conversation that was still reading settles now.
        try { result = await talk.WaitAsync(ReadGrace, CancellationToken.None); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { result = WindowsTurnLauncher.Stop(TurnStatus.Cancelled, "runtime.cancelled"); }
        catch (Exception e) when (e is TimeoutException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            Drop(talk);
            // The prompt may have been sent and answered.
            result = WindowsTurnLauncher.Stop(TurnStatus.Unknown, "runtime.io_failed");
        }
        return ended ? result : WindowsTurnLauncher.Stop(TurnStatus.Unknown, "runtime.cleanup_unverified");
    }
}
