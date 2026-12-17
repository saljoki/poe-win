using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using Poe.Runtime.Windows.Collaboration;

namespace PoeWin;

// Foreground child of one desktop window. No listener, credential probes, or background dispatch.
internal sealed class DesktopSession(DesktopRoundtable host, Caller owner)
{
    static readonly UTF8Encoding Utf8 = new(false, true);
    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, MaxDepth = 12
    };
    const int MaxLine = 160 * 1024;
    const string Assignment = "Review the exact Git snapshot below. Explain the impact of each finding and how to reproduce it.";
    DesktopReview? pending;

    internal static string PrivateChild(string parent, string name)
    {
        if (!Directory.Exists(parent) || !Path.IsPathFullyQualified(parent) || Path.GetFileName(name) != name ||
            name is "" or "." or "..") throw new UnauthorizedAccessException();
        for (var d = new DirectoryInfo(parent); d != null; d = d.Parent)
            if ((d.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException();
        var dir = new DirectoryInfo(Path.Combine(parent, name));
        if (!dir.Exists)
        {
            if (dir.LinkTarget != null) throw new UnauthorizedAccessException();
            if (OperatingSystem.IsWindows())
            {
                using var identity = WindowsIdentity.GetCurrent();
                var acl = new DirectorySecurity();
                acl.SetAccessRuleProtection(true, false);
                acl.AddAccessRule(new FileSystemAccessRule(identity.User ?? throw new UnauthorizedAccessException(),
                    FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                dir.Create(acl);
            }
            else Directory.CreateDirectory(dir.FullName, (UnixFileMode)448);
        }
        RoomsPilot.CheckPrivate(new DirectoryInfo(dir.FullName));
        return dir.FullName;
    }

    // Bound the frame before parsing. An incomplete last write never authorizes an operation.
    static string? ReadLine(TextReader input)
    {
        var line = new StringBuilder();
        int ch;
        while ((ch = input.Read()) >= 0)
        {
            if (ch == '\n') return line.ToString();
            if (line.Length >= MaxLine) throw new InvalidDataException();
            line.Append((char)ch);
        }
        return null;
    }

    internal static async Task<int> RunAsync(string directory, Caller owner, DesktopSeatEnrollment[] enrollments)
    {
        using var host = await DesktopRoundtable.OpenAsync(directory, owner, enrollments, CaptureAsync, default);
        var session = new DesktopSession(host, owner);
        using var input = new StreamReader(Console.OpenStandardInput(), Utf8, false);
        using var output = new StreamWriter(Console.OpenStandardOutput(), Utf8) { AutoFlush = true };
        try
        {
            while (ReadLine(input) is { } line)
            {
                object answer;
                try
                {
                    var command = JsonSerializer.Deserialize<Request>(line, Json) ?? throw new JsonException();
                    answer = await session.ExecuteAsync(command);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    session.pending = null;
                    var message = e switch
                    {
                        ContractException { Code: ErrorCode.HostBusy } => "Open History and finish or cancel the active review first.",
                        ContractException { Code: ErrorCode.StaleVersion } => "The selection or room changed. Refresh and review again.",
                        ContractException { Code: ErrorCode.Unavailable } => "The snapshot or a reviewer is unavailable. Refresh and check the selection.",
                        ContractException { Code: ErrorCode.TooLarge } => "The review exceeds the room limits. Choose a smaller change.",
                        _ => "The request was refused. Refresh the room or review the selection again."
                    };
                    answer = new { ok = false, error = message };
                }
                output.WriteLine(JsonSerializer.Serialize(answer, Json));
            }
        }
        finally { await host.PauseForHostStopAsync(default); }
        return 0;
    }

    sealed record Request(string Op, string? Repository = null, string? Scope = null, string? Focus = null,
        string? Context = null, Guid[]? Agents = null, string? Digest = null, Guid? Id = null,
        long? Version = null, string? Text = null);

    async Task<object> ExecuteAsync(Request command)
    {
        var approved = pending;
        pending = null; // A preview can only be consumed once, by the immediately following approval.
        AlphaRoomSnapshot? result = null;
        object? preview = null;
        switch (command.Op)
        {
            case "status": break;
            case "preview":
                var roster = await host.AgentsAsync(owner, default);
                if (command.Agents is not [var a, var b] || a == b || roster.Length != 2 ||
                    roster.Any(s => s.Availability != NativeSeatAvailability.Ready || !command.Agents.Contains(s.AgentId)) ||
                    command.Focus is null || command.Repository is null || command.Context is null)
                    throw new ContractException(ErrorCode.Denied);
                var kind = command.Scope switch
                {
                    "WorkingTree" => DesktopSnapshotKind.TrackedWorkingTree, "Staged" => DesktopSnapshotKind.StagedChanges,
                    "LastCommit" => DesktopSnapshotKind.LastCommit, _ => throw new ContractException(ErrorCode.InvalidInput)
                };
                var source = new DesktopSnapshotSource(command.Repository, kind, command.Focus);
                var ordered = command.Agents.Select(id => roster.Single(s => s.AgentId == id)).ToArray();
                var review = await host.PreviewAsync(owner, Guid.NewGuid(),
                    $"{Path.GetFileName(Path.TrimEndingDirectorySeparator(source.RepositoryPath))} · {command.Scope} · {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC",
                    Assignment, source, [.. ordered.Select(s => (new Participant(s.AgentId, s.Provider.ToString()), s.Revision))],
                    10, default);
                if (review.Snapshot.Context != command.Context) throw new ContractException(ErrorCode.StaleVersion);
                pending = review;
                preview = new
                {
                    digest = review.ConsentDigest, review.Title, review.Brief, review.Snapshot.Context,
                    recipients = ordered.Select(s => $"{s.Provider} · {s.ModelId}"),
                    sharing = "Each reviewer receives the snapshot independently. Replies and synthesis share room messages only.",
                    turns = review.TurnCount, turnSeconds = review.TurnTimeoutSeconds, review.DeadlineMinutes, review.MaxAttempts
                };
                break;
            case "start":
                if (approved is null || command.Digest != approved.ConsentDigest)
                    throw new ContractException(ErrorCode.Denied);
                // This process exclusively owns the store. Do not spend a history slot on a blocked start.
                if ((await host.ListAsync(owner, default)).Any(r =>
                    r.State.State is PeerRoomState.Running or PeerRoomState.Paused || r.State.OpenClaim.HasValue))
                    throw new ContractException(ErrorCode.HostBusy);
                var draft = await host.CreateAsync(owner, approved, command.Digest, default);
                result = await host.CommandAsync(owner, draft.Room.RoomId, draft.State.Version, Guid.NewGuid(), AlphaRoomCommand.Start, null, default);
                break;
            case "get" or "step" or "pause" or "resume" or "cancel" or "steer":
                if (command.Id is not { } id) throw new ContractException(ErrorCode.InvalidInput);
                result = await host.GetAsync(owner, id, default);
                if (command.Op == "get") break;
                if (result.State.Version != command.Version) throw new ContractException(ErrorCode.StaleVersion);
                if (!Actions(result.State).Contains(command.Op)) throw new ContractException(ErrorCode.InvalidState);
                if (command.Op == "step")
                {
                    await host.StepAsync(owner, id, default);
                    result = await host.GetAsync(owner, id, default);
                }
                else
                {
                    if (command.Op == "steer" && (string.IsNullOrWhiteSpace(command.Text) ||
                        (await RunCaptureAsync(new { followUp = true, focus = command.Text }, default)).TrimEnd() != "accepted"))
                        throw new ContractException(ErrorCode.Denied);
                    var action = Enum.Parse<AlphaRoomCommand>(command.Op, true);
                    result = await host.CommandAsync(owner, id, result.State.Version, Guid.NewGuid(), action, command.Text, default);
                }
                break;
            default: throw new ContractException(ErrorCode.InvalidInput);
        }
        var agents = await host.AgentsAsync(owner, default);
        var rooms = await host.ListAsync(owner, default);
        return new
        {
            ok = true, preview, room = result is null ? null : View(result),
            agents = agents.Select(s => new { id = s.AgentId, provider = s.Provider.ToString(), model = s.ModelId,
                ready = s.Availability == NativeSeatAvailability.Ready, reason = s.Availability.ToString() }),
            history = rooms.OrderByDescending(r => r.Events[^1].AtUtc).Select(r => new
                { id = r.Room.RoomId, r.Room.Title, state = r.State.State.ToString() })
        };
    }

    static string[] Actions(PeerState state) => state.State switch
    {
        PeerRoomState.Running => ["step", "pause", "cancel"],
        PeerRoomState.Paused when !state.Items.Any(i => i.State == PeerItemState.Settled && i.Status != TurnStatus.Success)
            => ["resume", "steer", "cancel"],
        PeerRoomState.Paused or PeerRoomState.Draft => ["cancel"],
        _ => []
    };

    static object View(AlphaRoomSnapshot room)
    {
        var messages = new List<object>();
        foreach (var e in room.Events)
        {
            if (e.Kind == PeerEventKind.Steered)
                messages.Add(new { author = "You", kind = "Follow-up", text = e.Text, disagreements = Array.Empty<string>() });
            if (e.Kind != PeerEventKind.Settled || e.Status != TurnStatus.Success || e.Answer is null) continue;
            var item = room.State.Items.Single(i => i.Item.ItemId == e.ItemId).Item;
            var author = room.Room.Participants.Single(p => p.AgentId == item.To).Role;
            var kind = item.Kind == PeerWorkKind.Question ? "Peer reply" : item.Kind.ToString();
            messages.Add(new { author, kind, text = e.Answer, disagreements = e.Disagreements.IsDefault ? [] : e.Disagreements });
        }
        return new { id = room.Room.RoomId, room.Room.Title, state = room.State.State.ToString(), room.State.Version,
            reason = room.State.State == PeerRoomState.Paused && room.Events[^1].Reason == PeerReasons.Interrupted
                ? "Turn interrupted. Restore the approved Git selection to resume, or cancel."
                : room.State.StateReason ?? "", actions = Actions(room.State), messages };
    }

    // A recapture always uses the scripts next to the running host. No scripts or executable names
    // are taken from the reviewed checkout. The focus and repository are data, never command arguments.
    static async Task<DesktopSnapshot> CaptureAsync(DesktopSnapshotSource source, CancellationToken ct)
    {
        string scope = source.Kind switch
        {
            DesktopSnapshotKind.StagedChanges => "Staged", DesktopSnapshotKind.TrackedWorkingTree => "WorkingTree",
            DesktopSnapshotKind.LastCommit => "LastCommit", _ => throw new InvalidDataException()
        };
        var output = await RunCaptureAsync(new { repository = source.RepositoryPath, scope, focus = source.Focus, followUp = false }, ct);
        using var result = JsonDocument.Parse(output);
        return new(source, result.RootElement.GetProperty("fingerprint").GetString()!,
            result.RootElement.GetProperty("context").GetString()!);
    }

    static async Task<string> RunCaptureAsync(object request, CancellationToken ct)
    {
        string? shell = Environment.GetEnvironmentVariable("POE_DESKTOP_PWSH");
        if (shell is null || !Path.IsPathFullyQualified(shell) ||
            !string.Equals(Path.GetFileName(shell), OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        var info = new ProcessStartInfo(shell)
        {
            WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8,
            ArgumentList = { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", Path.Combine(AppContext.BaseDirectory, "Capture.ps1") }
        };
        using var process = Process.Start(info) ?? throw new IOException();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
            var read = process.StandardOutput.ReadToEndAsync(limit.Token);
            var json = JsonSerializer.Serialize(request, Json);
            await process.StandardInput.WriteLineAsync(json.AsMemory(), limit.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(limit.Token);
            await drain;
            var output = await read;
            if (process.ExitCode != 0 || output.Length > MaxLine) throw new IOException();
            return output;
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
