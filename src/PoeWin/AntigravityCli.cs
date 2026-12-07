using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Poe.Providers.Google;

namespace PoeWin;

internal static class AntigravityCli
{
    // One protocol implementation for overnight and Rooms (#115): the model, settings, vector, environment allow-list
    // and stream reader all come from Poe.Providers.Google. The settings use the documented default agent mode (an unset
    // mode runs as "auto" in headless use), in which nothing proceeds without an approval a headless run cannot give.
    internal const string Model = AntigravityInvocation.Model;
    static readonly string Settings = AntigravityInvocation.Settings;

    // The CLI, its profile or its protocol did not match what this adapter requires before the session
    // started. Nothing was authored or reviewed, so the provider is deferred and the spec keeps its
    // attempts. Once the session has started the prompt is in play, and every failure counts against
    // the spec, so that project text cannot hold a provider back without limit.
    static ProviderStop Setup(string code, string? entry = null) =>
        new("antigravity", "setup", entry == null ? code : code + ":" + entry);

    static bool Refusal(Exception e) =>
        e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException;

    internal static void CheckProfile(string home)
    {
        try { AntigravityProfile.Check(home); }
        catch (Exception e) when (Refusal(e)) { throw Setup("profile", AntigravityProfile.RefusedEntry(e)); }
    }

    internal static async Task<string> Run(ProcessStartInfo start, string prompt, CancellationToken cancel)
    {
        try { AntigravityProfile.CheckWorkspace(start.WorkingDirectory, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)); }
        catch (Exception e) when (Refusal(e)) { throw Setup("workspace", AntigravityProfile.RefusedEntry(e)); }
        // Keep the native login profile, OS paths and locale. In particular, never inherit
        // cloud API credentials, model endpoints, plugin paths or CLI configuration overrides.
        AntigravityInvocation.FilterEnvironment(start.Environment);
        if (OperatingSystem.IsWindows())
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            start.Environment["USERPROFILE"] = start.Environment["HOME"] = home;
            start.Environment["APPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            start.Environment["LOCALAPPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }
        foreach (string arg in AntigravityInvocation.Arguments())
            start.ArgumentList.Add(arg);
        start.StandardOutputEncoding = new UTF8Encoding(false, true);
        Process? started;
        try { started = Process.Start(start); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException) { throw Setup("start"); }
        using var process = started ?? throw Setup("start");
        // Kill reports a process that is already gone, or one it cannot end, in several ways.
        // None of them may replace the turn's own outcome.
        void Stop()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException) { }
        }
        using var registration = cancel.Register(Stop);
        try
        {
            var stderr = SubscriptionCli.ReadTail(process.StandardError, cancel);
            // Read raw bytes so each line is decoded on its own: invalid UTF-8 is then attributed to the phase it arrived in.
            var response = ReadResponse(process.StandardOutput.BaseStream, start.WorkingDirectory, cancel);
            var input = SendPrompt();
            AntigravityReading result;
            try
            {
                // A bad stream must stop the child even while a long prompt is still being written.
                await Task.WhenAny(input, response);
                if (response.IsFaulted) await response;
                try { await input; } catch (IOException) { /* Early auth/CLI errors can close stdin. Check the result below. */ }
                result = await response;
            }
            catch (ProviderStop mismatch) when (mismatch.Status == "setup" && !cancel.IsCancellationRequested)
            {
                // A CLI that is signed out or over its quota can also fail before it starts a session.
                // What it wrote to stderr decides. Only a stop from before the session is reconsidered,
                // so text the model influences cannot turn a failed turn into a provider stop.
                var gone = process.WaitForExitAsync(CancellationToken.None);
                if (await Task.WhenAny(gone, Task.Delay(200)) != gone) Stop();
                if (await Task.WhenAny(stderr, Task.Delay(TimeSpan.FromSeconds(2))) == stderr && stderr.IsCompletedSuccessfully &&
                    ClassifyFailure(stderr.Result) is "auth" or "limit")
                    throw new ProviderStop("antigravity", ClassifyFailure(stderr.Result));
                throw;
            }
            await process.WaitForExitAsync(cancel);
            string diagnostics = await stderr;
            cancel.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || result.Text == null)
            {
                // The session started and no result arrived: whether the turn ran, and what it used, is unknown. It
                // fails and uses its attempt, whatever stderr says, so it is never deferred as if nothing had run.
                if (result.Initialized && !result.Finished) throw new InvalidDataException("Antigravity started a session and reported no result");
                string status = result.Classify(diagnostics);
                if (status is "auth" or "limit") throw new ProviderStop("antigravity", status);
                // The CLI ended before it started a session: refused flags or model, or a changed protocol. A terminal error it
                // reported before init (other than sign-in or quota, above) is the same refusal, however the output ended.
                if (!result.Initialized) throw Setup(result.Finished ? "protocol" : "no-result");
                throw new InvalidDataException("Antigravity did not complete the requested turn");
            }
            return result.Text;
        }
        catch (Exception) when (cancel.IsCancellationRequested) { throw new OperationCanceledException(cancel); }
        finally
        {
            // A rejected stream may already be writing its final record and exiting.
            // Give it a short chance to close normally before terminating a stuck CLI.
            var exit = process.WaitForExitAsync(CancellationToken.None);
            if (!exit.IsCompleted && await Task.WhenAny(exit, Task.Delay(200)) != exit) Stop();
            // Windows holds the current directory until termination completes.
            // Reap the process before the caller removes the per-turn directory,
            // without waiting forever on a process that could not be ended.
            await Task.WhenAny(exit, Task.Delay(TimeSpan.FromSeconds(10)));
        }

        async Task SendPrompt()
        {
            string message = AntigravityInvocation.StdinLine(prompt);
            await process.StandardInput.WriteLineAsync(message.AsMemory(), cancel);
            process.StandardInput.Close();
        }
    }

    static string ClassifyFailure(string diagnostics) => AntigravityStream.ClassifyFailure(diagnostics);

    // The shared reader's stops, in this host's terms: before the session, a setup stop that defers the provider and
    // keeps the spec's attempts; a sign-in or quota stop; after the session started, a failed turn.
    static async Task<AntigravityReading> ReadResponse(Stream stream, string cwd, CancellationToken cancel)
    {
        try { return await AntigravityStream.ReadAsync(stream, cwd, AntigravityInvocation.InitModels, 4L * AntigravityStream.MaxEvent, cancel); }
        catch (AntigravityStreamException e)
        {
            throw e.Stop switch {
                AntigravityStop.Setup => Setup(e.Code),
                AntigravityStop.Auth => new ProviderStop("antigravity", "auth"),
                AntigravityStop.Limit => new ProviderStop("antigravity", "limit"),
                _ => new InvalidDataException("Unexpected Antigravity stream (" + e.Code + ")")
            };
        }
    }
}
