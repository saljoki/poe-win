using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PoeWin;

internal static class AntigravityCli
{
    const int MaxEvent = 16 * 1024 * 1024;
    internal const string Model = "gemini-4-neon-high";
    static readonly string Settings = JsonSerializer.Serialize(new {
        // An unset mode runs as "auto" in headless use. The empty value is the documented default mode,
        // in which nothing proceeds without an approval that a headless run cannot give.
        agentMode = "", toolPermission = "strict", allowNonWorkspaceAccess = false, useG1Credits = false, historySize = 0,
        permissions = new { deny = new[] { "command(*)", "unsandboxed(*)", "read_file(*)", "write_file(*)",
            "read_url(*)", "execute_url(*)", "mcp(*)" } }
    });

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
        string[] keep = ["APPDATA","LOCALAPPDATA","USERPROFILE","HOME","USERNAME","USERDOMAIN","HOMEDRIVE",
            "HOMEPATH","SystemRoot","SystemDrive","WINDIR","ComSpec","TEMP","TMP","TMPDIR","PATH","PATHEXT",
            "LANG","LC_ALL","PROGRAMDATA","ProgramFiles","ProgramFiles(x86)","CommonProgramFiles"];
        foreach (string name in start.Environment.Keys.ToArray())
            if (!keep.Contains(name, StringComparer.OrdinalIgnoreCase)) start.Environment.Remove(name);
        if (OperatingSystem.IsWindows())
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            start.Environment["USERPROFILE"] = start.Environment["HOME"] = home;
            start.Environment["APPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            start.Environment["LOCALAPPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }
        foreach (string arg in new[] {"--input-format","stream-json","--output-format","stream-json",
            "--disable-slash-commands","--model",Model,"--settings",Settings})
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
            (string? Text, string? Error, bool Finished, bool Initialized) result;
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
                string status = ClassifyFailure(result.Error + "\n" + diagnostics);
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
            string message = JsonSerializer.Serialize(new { @event = "user", message = new { content = prompt } });
            await process.StandardInput.WriteLineAsync(message.AsMemory(), cancel);
            process.StandardInput.Close();
        }
    }

    static string ClassifyFailure(string diagnostics)
    {
        if (diagnostics.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase)) return "limit";
        if (diagnostics.Contains("UNAUTHENTICATED", StringComparison.OrdinalIgnoreCase)
            || diagnostics.Contains("not authenticated", StringComparison.OrdinalIgnoreCase)
            || diagnostics.Contains("authentication required", StringComparison.OrdinalIgnoreCase)
            || diagnostics.Contains("please sign in", StringComparison.OrdinalIgnoreCase)) return "auth";
        return ProviderStop.Classify(diagnostics);
    }

    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    static async Task<(string? Text, string? Error, bool Finished, bool Initialized)> ReadResponse(Stream stream, string cwd, CancellationToken cancel)
    {
        var line = new MemoryStream();
        byte[] buffer = new byte[8192];
        bool initialized = false, finished = false, first = true;
        string? answer = null, error = null;
        long total = 0;
        int count;
        while ((count = await stream.ReadAsync(buffer, cancel)) > 0)
        {
            total += count;
            if (total > 4L * MaxEvent) throw Oversize("Antigravity stream too large");
            for (int start = 0; start < count;)
            {
                // Any byte after a result that came before init: the error that result reported decides at once, before
                // any size or decoding check can replace it.
                if (finished && !initialized) throw AfterPreSessionResult();
                int end = Array.IndexOf(buffer, (byte)'\n', start, count - start);
                int len = (end < 0 ? count : end) - start;
                if (line.Length + len > MaxEvent) throw Oversize("Antigravity event too large");
                line.Write(buffer, start, len);
                if (end < 0) break;
                ParseEvent();
                start = end + 1;
            }
        }
        if (line.Length > 0) ParseEvent();
        return (answer, error, finished, initialized);

        // Output too large to be a session before init is a CLI that does not speak the protocol; after init it fails the turn.
        Exception Oversize(string what) => initialized ? new InvalidDataException(what) : finished ? AfterPreSessionResult() : Setup("protocol");

        // Output after a result that came before init: the CLI never started a session. The error it reported decides,
        // so a signed-out or over-quota CLI is still reported as such; anything else is a protocol mismatch.
        Exception AfterPreSessionResult() =>
            error != null && ClassifyFailure(error) is "auth" or "limit" ? new ProviderStop("antigravity", ClassifyFailure(error)) : Setup("protocol");

        void ParseEvent()
        {
            if (finished) throw initialized ? new InvalidDataException("Unexpected data after the Antigravity result") : AfterPreSessionResult();
            var bytes = line.GetBuffer().AsSpan(0, (int)line.Length);
            // A UTF-8 byte order mark at the start of the stream is skipped, as the decoding reader did.
            if (first && bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) bytes = bytes[3..];
            first = false;
            string text;
            JsonDocument record;
            // A line that is not UTF-8 or not JSON is a protocol mismatch like any other: before init the CLI does not speak
            // the protocol and the provider is deferred; after init the turn fails and uses its attempt.
            try { text = StrictUtf8.GetString(bytes); }
            catch (DecoderFallbackException) { throw Mismatch(); }
            try { record = JsonDocument.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties=false }); }
            catch (JsonException) { throw Mismatch(); }
            using var parsed = record;
            line.SetLength(0);
            var root = record.RootElement;
            // A record without the documented members is a protocol mismatch, as is an unknown event.
            try { Dispatch(root); }
            catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException) { throw Mismatch(); }
        }

        Exception Mismatch() => initialized ? new InvalidDataException("Unexpected Antigravity stream event") : Setup("protocol");

        void Dispatch(JsonElement root)
        {
            switch (root.GetProperty("event").GetString())
            {
                case "init" when !initialized:
                    var init = root.GetProperty("init");
                    if (!init.TryGetProperty("model", out var model) || model.GetString() is not (Model or "Gemini 4 Neon (High)"))
                        throw Setup("init-model");
                    var actual = init.GetProperty("cwd").GetString();
                    if (!string.Equals(actual, cwd, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        throw Setup("init-cwd");
                    if (init.GetProperty("permission_mode").GetString() != "strict")
                        throw Setup("init-permissions");
                    initialized = true;
                    break;
                case "step_update" when initialized:
                    var step = root.GetProperty("step_update");
                    if (step.GetProperty("step_type").GetString() is not ("user_input" or "agent_response" or "checkpoint")
                        || step.TryGetProperty("tool_name", out _) || step.TryGetProperty("tool_info", out _) || step.TryGetProperty("subagent_info", out _))
                        throw new InvalidDataException("Unexpected action during text-only Antigravity turn");
                    break;
                case "result":
                    var result = root.GetProperty("result");
                    finished = true;
                    if (result.GetProperty("status").GetString() == "SUCCESS")
                    {
                        if (!initialized) throw Setup("protocol");
                        answer = result.GetProperty("response").GetString();
                        if (string.IsNullOrWhiteSpace(answer) || Encoding.UTF8.GetByteCount(answer) > 8*1024*1024)
                            throw new InvalidDataException("Invalid Antigravity response size");
                    }
                    else if (result.TryGetProperty("error", out var reason))
                    {
                        // The error may be text or a structured value. Either is only searched for a known stop.
                        error = reason.ValueKind == JsonValueKind.String ? reason.GetString() : reason.GetRawText();
                        if (error is { Length: > 4096 }) error = error[..4096];
                    }
                    break;
                default: throw Mismatch();
            }
        }
    }
}
