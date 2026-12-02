using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PoeWin;

internal static class AntigravityCli
{
    const int MaxEvent = 16 * 1024 * 1024;
    internal const string Model = "gemini-4-neon-high";
    static readonly string Settings = JsonSerializer.Serialize(new {
        toolPermission = "strict", allowNonWorkspaceAccess = false, useG1Credits = false, historySize = 0,
        permissions = new { deny = new[] { "command(*)", "unsandboxed(*)", "read_file(*)", "write_file(*)",
            "read_url(*)", "execute_url(*)", "mcp(*)" } }
    });

    internal static async Task<string> Run(ProcessStartInfo start, string prompt, CancellationToken cancel)
    {
        // Keep the native login profile, OS paths and locale. In particular, never inherit
        // cloud API credentials, model endpoints, plugin paths or CLI configuration overrides.
        string[] keep = ["APPDATA","LOCALAPPDATA","USERPROFILE","HOME","USERNAME","USERDOMAIN","HOMEDRIVE",
            "HOMEPATH","SystemRoot","SystemDrive","WINDIR","ComSpec","TEMP","TMP","TMPDIR","PATH","PATHEXT",
            "LANG","LC_ALL","PROGRAMDATA","ProgramFiles","ProgramFiles(x86)","CommonProgramFiles"];
        foreach (string name in start.Environment.Keys.ToArray())
            if (!keep.Contains(name, StringComparer.OrdinalIgnoreCase)) start.Environment.Remove(name);
        foreach (string arg in new[] {"--input-format","stream-json","--output-format","stream-json",
            "--disable-slash-commands","--model",Model,"--settings",Settings})
            start.ArgumentList.Add(arg);
        start.StandardOutputEncoding = new UTF8Encoding(false, true);
        using var process = Process.Start(start) ?? throw new IOException("Antigravity did not start");
        void Stop() { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
        using var registration = cancel.Register(Stop);
        try
        {
            var stderr = SubscriptionCli.ReadTail(process.StandardError, cancel);
            var response = ReadResponse(process.StandardOutput, cancel);
            var input = SendPrompt();
            // A bad stream must stop the child even while a long prompt is still being written.
            await Task.WhenAny(input, response);
            if (response.IsFaulted) await response;
            try { await input; } catch (IOException) { /* Early auth/CLI errors can close stdin. Check the result below. */ }
            var result = await response;
            await process.WaitForExitAsync(cancel);
            string diagnostics = await stderr;
            cancel.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || result.Text == null)
            {
                string status = ProviderStop.Classify(result.Error + "\n" + diagnostics);
                if (status is "auth" or "limit") throw new ProviderStop("antigravity", status);
                throw new InvalidDataException("Antigravity did not complete the requested turn");
            }
            return result.Text;
        }
        finally { Stop(); }

        async Task SendPrompt()
        {
            string message = JsonSerializer.Serialize(new { @event = "user", message = new { content = prompt } });
            await process.StandardInput.WriteLineAsync(message.AsMemory(), cancel);
            process.StandardInput.Close();
        }
    }

    static async Task<(string? Text, string? Error)> ReadResponse(StreamReader stream, CancellationToken cancel)
    {
        var line = new StringBuilder();
        char[] buffer = new char[8192];
        bool initialized = false, finished = false;
        string? answer = null, error = null;
        long total = 0;
        int count;
        while ((count = await stream.ReadAsync(buffer, cancel)) > 0)
        {
            total += count;
            if (total > 4L * MaxEvent) throw new InvalidDataException("Antigravity stream too large");
            for (int start = 0; start < count;)
            {
                int end = Array.IndexOf(buffer, '\n', start, count - start);
                int len = (end < 0 ? count : end) - start;
                if (line.Length + len > MaxEvent) throw new InvalidDataException("Antigravity event too large");
                line.Append(buffer, start, len);
                if (end < 0) break;
                ParseEvent();
                start = end + 1;
            }
        }
        if (line.Length > 0) ParseEvent();
        return (answer, error);

        void ParseEvent()
        {
            if (finished) throw new InvalidDataException("Unexpected data after the Antigravity result");
            using var record = JsonDocument.Parse(line.ToString());
            line.Clear();
            var root = record.RootElement;
            switch (root.GetProperty("event").GetString())
            {
                case "init" when !initialized:
                    if (root.GetProperty("init").GetProperty("permission_mode").GetString() != "strict")
                        throw new InvalidDataException("Antigravity did not apply strict permissions");
                    initialized = true;
                    break;
                case "step_update" when initialized:
                    var step = root.GetProperty("step_update");
                    if (step.GetProperty("step_type").GetString() is not ("user_input" or "agent_response" or "checkpoint")
                        || step.TryGetProperty("tool_info", out _) || step.TryGetProperty("subagent_info", out _))
                        throw new InvalidDataException("Unexpected action during text-only Antigravity turn");
                    break;
                case "result":
                    var result = root.GetProperty("result");
                    finished = true;
                    if (result.GetProperty("status").GetString() == "SUCCESS")
                    {
                        if (!initialized) throw new InvalidDataException("Missing Antigravity session initialization");
                        answer = result.GetProperty("response").GetString();
                        if (string.IsNullOrWhiteSpace(answer) || Encoding.UTF8.GetByteCount(answer) > 8*1024*1024)
                            throw new InvalidDataException("Invalid Antigravity response size");
                    }
                    else if (result.TryGetProperty("error", out var reason)) error = reason.GetString();
                    break;
                default: throw new InvalidDataException("Unexpected Antigravity stream event");
            }
        }
    }
}
