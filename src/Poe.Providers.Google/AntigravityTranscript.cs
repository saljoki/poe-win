using System.Text;
using Poe.Contracts;

namespace Poe.Providers.Google;

// Turns one CLI run into a v1 TurnResult. The launcher owns the process: it supplies stdout, stderr and the exit
// task, and the working directory it started the CLI in. Both pipes are drained concurrently; stderr is kept only as a
// 4 KiB tail that is searched for a known sign-in or quota stop and never returned or stored.
public static class AntigravityTranscript
{
    // Larger than any answer the contract accepts, with room for streamed deltas; far below the overnight bound.
    public const long MaxOutputBytes = 1024 * 1024;
    public const string ToolCall = "provider.tool_call";

    public static async Task<TurnResult> CaptureAsync(Stream stdout, Stream stderr, Task<int> exit, string cwd, CancellationToken cancel)
    {
        var diagnostics = ReadTailAsync(stderr, cancel);
        var reading = AntigravityStream.ReadAsync(stdout, cwd, AntigravityInvocation.InitModels, MaxOutputBytes, cancel);
        AntigravityReading? read = null;
        AntigravityStreamException? stopped = null;
        try { read = await reading; }
        catch (AntigravityStreamException e) { stopped = e; }
        // The launcher ends the process once this returns early; a stopped reading does not wait for exit.
        string tail;
        int? code = null;
        if (stopped == null)
        {
            // Cancellation is observed while waiting for exit and the stderr drain too. If the launcher cannot then
            // establish that the process ended, it reports Unknown itself (runtime.cleanup_unverified), as for the
            // other native seats.
            try
            {
                await Task.WhenAll(diagnostics, exit).WaitAsync(cancel);
                tail = await diagnostics;
                code = await exit;
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { tail = ""; }
        }
        else
        {
            // A sign-in or quota stop the CLI wrote to stderr before it started a session decides a setup stop,
            // so a signed-out or over-quota CLI is reported as such. Only stops from before the session are reconsidered,
            // so text the model influences cannot turn a failed turn into a provider stop.
            var settled = Task.WhenAll(diagnostics, exit);
            await Task.WhenAny(settled, Task.Delay(TimeSpan.FromSeconds(2), cancel));
            tail = diagnostics.IsCompletedSuccessfully ? diagnostics.Result : "";
        }
        var result = Decide(read, stopped, tail, code);
        // A quota stop the CLI has reported outlives cancellation, so that the adapter can hold the account.
        if (result.Status != TurnStatus.UsageLimited) cancel.ThrowIfCancellationRequested();
        return result;
    }

    internal static TurnResult Decide(AntigravityReading? read, AntigravityStreamException? stopped, string diagnostics, int? exitCode)
    {
        if (stopped != null)
        {
            return stopped.Stop switch {
                AntigravityStop.Auth => Stop(TurnStatus.AuthRequired, "antigravity.auth"),
                AntigravityStop.Limit => Stop(TurnStatus.UsageLimited, "antigravity.limit"),
                AntigravityStop.Setup => AntigravityStream.ClassifyFailure(diagnostics) switch {
                    "auth" => Stop(TurnStatus.AuthRequired, "antigravity.auth"),
                    "limit" => Stop(TurnStatus.UsageLimited, "antigravity.limit"),
                    _ => Stop(TurnStatus.Failed, "antigravity.setup." + stopped.Code) },
                _ => Stop(TurnStatus.Failed, stopped.Code == "tool_call" ? ToolCall : "antigravity.turn." + stopped.Code)
            };
        }
        var r = read ?? throw new ArgumentNullException(nameof(read));
        if (exitCode != 0 || r.Text == null)
        {
            // A session started and no result arrived: whether the provider completed the turn, and what it used, is
            // not known. Unknown, never Failed or a provider stop, so the room pauses instead of treating the turn as
            // cleanly refused or safe to repeat. Quota or sign-in text on stderr does not change that.
            if (r.Initialized && !r.Finished) return Stop(TurnStatus.Unknown, "antigravity.no-result");
            string status = r.Classify(diagnostics);
            if (status == "auth") return Stop(TurnStatus.AuthRequired, "antigravity.auth", r.Usage);
            if (status == "limit") return Stop(TurnStatus.UsageLimited, "antigravity.limit", r.Usage);
            // The CLI ended before it started a session: refused flags or model, or a changed protocol.
            if (!r.Initialized) return Stop(TurnStatus.Failed, r.Finished ? "antigravity.setup.protocol" : "antigravity.setup.no-result");
            return Stop(TurnStatus.Failed, "antigravity.turn.failed", r.Usage);
        }
        if (Encoding.UTF8.GetByteCount(r.Text) > Wire.MaxTextBytes) return Stop(TurnStatus.Failed, "antigravity.turn.answer-too-large", r.Usage);
        var result = new TurnResult(TurnStatus.Success, r.Text, r.Usage, null, []);
        try { result.Validate(); }
        catch (ContractException) { return Stop(TurnStatus.Failed, "antigravity.turn.invalid-answer", r.Usage); }
        return result;
    }

    static TurnResult Stop(TurnStatus status, string code, TokenUsage? usage = null) => new(status, null, usage, code, []);

    static async Task<string> ReadTailAsync(Stream stream, CancellationToken cancel)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false, false));
        var tail = new StringBuilder();
        var buffer = new char[2048];
        int n;
        while ((n = await reader.ReadAsync(buffer, cancel)) > 0)
        {
            tail.Append(buffer, 0, n);
            if (tail.Length > 4096) tail.Remove(0, tail.Length - 4096);
        }
        return tail.ToString();
    }
}
