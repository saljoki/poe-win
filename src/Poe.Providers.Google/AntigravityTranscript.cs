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

    // The launcher ends the CLI when the turn is stopped, and that ends both pipes. So a stop only says that it came: what the CLI had said is
    // read to its end, whether or not anyone had read it by then. exit is the CLI's own exit code, or null if it still ran when it was ended.
    // How long both may take to end is the launcher's to bound.
    public static async Task<TurnResult> CaptureAsync(Stream stdout, Stream stderr, Task<int?> exit, string cwd, CancellationToken stop)
    {
        var tail = new Tail();
        var diagnostics = tail.ReadAsync(stderr);
        AntigravityReading? read = null;
        AntigravityStreamException? broken = null;
        try { read = await AntigravityStream.ReadAsync(stdout, cwd, AntigravityInvocation.InitModels, MaxOutputBytes, CancellationToken.None); }
        catch (AntigravityStreamException e) { broken = e; }
        // An end that is seen before the stop is the CLI's own.
        bool ended = !stop.IsCancellationRequested;
        if (broken == null) await Task.WhenAll(diagnostics, exit);
        // The launcher ends the process once this returns early; broken output does not wait for exit.
        // A sign-in or quota stop the CLI wrote to stderr before it started a session decides a setup stop,
        // so a signed-out or over-quota CLI is reported as such. Only stops from before the session are reconsidered,
        // so text the model influences cannot turn a failed turn into a provider stop.
        else await Task.WhenAny(Task.WhenAll(diagnostics, exit), Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None));
        int? code = exit.IsCompletedSuccessfully ? exit.Result : null;
        var result = Decide(read, broken, tail.Text, code);
        if (!stop.IsCancellationRequested) return result;
        // Two endings outlive a stop, because the adapter must hold the seat after them: a quota stop, and a session that ended without a
        // result. A CLI that still ran had reached neither if its output was open without a result, or if it had answered.
        bool reached = code != null || read is null or { Finished: true, Text: null } || ended && read.Text == null;
        return reached && result.Status is TurnStatus.UsageLimited or TurnStatus.Unknown ? result : throw new OperationCanceledException(stop);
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

    // The last 4 KiB of a stream, as text that is up to date after every read while the stream is still open. A StreamReader would not do: it
    // can keep what it has decoded until its next read ends.
    internal sealed class Tail
    {
        volatile string text = "";
        internal string Text => text;

        internal async Task ReadAsync(Stream stream)
        {
            var decoder = Encoding.UTF8.GetDecoder();
            byte[] bytes = new byte[4096];
            var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            int n;
            while ((n = await stream.ReadAsync(bytes)) > 0)
            {
                string all = text + new string(chars, 0, decoder.GetChars(bytes, 0, n, chars, 0));
                text = all.Length > 4096 ? all[^4096..] : all;
            }
        }
    }
}
