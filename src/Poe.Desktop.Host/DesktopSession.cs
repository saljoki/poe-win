using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using Poe.Providers;
using Poe.Runtime.Windows.Collaboration;

namespace PoeWin;

// Foreground child of one desktop window. The attended seat checks sign-in only on an approved turn.
internal sealed partial class DesktopSession(DesktopRoundtable host, Caller owner, DesktopProviderNotice[] notices, string? providersDirectory = null)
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

    // The window retries this exit for a bounded time. A busy host has read no request, so resending is safe.
    internal const int BusyExitCode = 5;
    const string LeaseName = "desktop-host.lock";

    // One host per private history. The lease outlives the store, so a second host can never open a store that a
    // closing window's host is still settling. It is taken before reading any request.
    static FileStream? AcquireLease(string directory)
    {
        var file = new FileInfo(Path.Combine(directory, LeaseName));
        if (file.Exists || file.LinkTarget != null)
        {
            if ((file.Attributes & FileAttributes.Directory) != 0) throw new UnauthorizedAccessException();
            RoomsPilot.CheckPrivate(file);
        }
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try { return new FileStream(file.FullName, options); }
        // Sharing or lock violation on Windows, EWOULDBLOCK from the advisory lock elsewhere.
        catch (IOException e) when (OperatingSystem.IsWindows() ? (e.HResult & 0xFFFF) is 32 or 33 : e.HResult is 11 or 35)
        { return null; }
    }

    internal static Task<int> RunAsync(string directory, Caller owner, DesktopSeatEnrollment[] enrollments) =>
        RunAsync(directory, owner, _ => (enrollments, [], null));

    internal static Task<int> RunAsync(string directory, Caller owner, DesktopProviderEnrollment enrollment) =>
        RunAsync(directory, owner, enrollment.Load);

    static async Task<int> RunAsync(string directory, Caller owner,
        Func<AttendedApproval, (DesktopSeatEnrollment[] Seats, DesktopProviderNotice[] Notices, string? Directory)> load)
    {
        using var lease = AcquireLease(directory);
        if (lease is null) return BusyExitCode;
        DesktopRoundtable? approvalHost = null;
        var (enrollments, notices, providersDirectory) = load(
            (request, ct) => approvalHost?.ApproveTurnAsync(owner, request, ct) ?? ValueTask.FromResult(false));
        using var host = await DesktopRoundtable.OpenAsync(directory, owner, enrollments, CaptureAsync, default);
        approvalHost = host;
        var session = new DesktopSession(host, owner, notices, providersDirectory);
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
                        DesktopRoundtable.SlowCaptureException => "Git took at least five seconds. Choose a smaller or faster local selection before starting a review.",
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
        long? Version = null, string? Text = null, string? Provider = null, string? Executable = null);

    async Task<object> ExecuteAsync(Request command)
    {
        var approved = pending;
        pending = null; // A preview can only be consumed once, by the immediately following approval.
        AlphaRoomSnapshot? result = null;
        object? preview = null;
        switch (command.Op)
        {
            case "status": break;
            case "enroll":
                SaveSelection(command.Provider, command.Executable);
                break;
            case "confirmSignIn" or "releaseUsage" or "releaseUnknown":
                // The owner's statement for one listed hold: the room and event that recorded it.
                if (command is not { Agents: [var reviewer], Id: { } heldRoom, Version: { } heldEvent })
                    throw new ContractException(ErrorCode.InvalidInput);
                await host.ReleaseHoldAsync(owner, reviewer, heldRoom, heldEvent, command.Op switch
                {
                    "confirmSignIn" => AlphaHoldReason.AuthRequired, "releaseUsage" => AlphaHoldReason.UsageLimited, _ => AlphaHoldReason.Unknown
                }, default);
                break;
            case "preview":
                var roster = await host.AgentsAsync(owner, default);
                if (command.Agents is not { Length: 1 or 2 } || command.Agents.Distinct().Count() != command.Agents.Length ||
                    command.Agents.Any(id => !roster.Any(s => s.AgentId == id && s.Availability == NativeSeatAvailability.Ready)) ||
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
                    recipients = ordered.Select(s => $"{s.Provider} · {ModelLabel(s)}"),
                    sharing = ordered.Length == 1
                        ? "One reviewer receives the snapshot, then checks its own findings against it. There is no independent second opinion."
                        : "Each reviewer receives the snapshot independently. Replies and synthesis share room messages only.",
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
            ok = true, preview, room = result is null ? null : View(result), providerNotices = notices,
            agents = agents.Select(s => new { id = s.AgentId, provider = s.Provider.ToString(), model = ModelLabel(s),
                ready = s.Availability == NativeSeatAvailability.Ready, reason = s.Availability.ToString(),
                held = s.Held, note = Note(s),
                release = s.ReleasableHold is { } hold ? new { op = ReleaseOp(hold.Reason), id = hold.RoomId, version = hold.Sequence } : null }),
            history = rooms.OrderByDescending(r => r.Events[^1].AtUtc).Select(r => new
                { id = r.Room.RoomId, r.Room.Title, state = r.State.State.ToString() })
        };
    }

    // The request with which the window releases a listed hold.
    static string ReleaseOp(AlphaHoldReason reason) => reason switch
    {
        AlphaHoldReason.AuthRequired => "confirmSignIn", AlphaHoldReason.UsageLimited => "releaseUsage", _ => "releaseUnknown"
    };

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
            var kind = item.Kind switch
            {
                PeerWorkKind.Question => "Peer reply",
                PeerWorkKind.Synthesis when room.Room.Mode == AlphaRoomCreate.SingleMode => "Final review",
                _ => item.Kind.ToString()
            };
            messages.Add(new { author, kind, text = e.Answer, disagreements = e.Disagreements.IsDefault ? [] : e.Disagreements });
        }
        var actions = Actions(room.State);
        return new { id = room.Room.RoomId, room.Room.Title, state = room.State.State.ToString(), room.State.Version,
            reason = Explain(room, actions), actions, messages };
    }

    // Plain language for the window. Internal reason codes never reach the operator.
    static string Explain(AlphaRoomSnapshot room, string[] actions)
    {
        var state = room.State;
        // A turn that ends without an answer pauses the review with it, so the last one is the turn to explain.
        var settled = room.Events.LastOrDefault(e => e.Kind == PeerEventKind.Settled && e.Status != TurnStatus.Success);
        string Reviewer()
        {
            var item = state.Items.FirstOrDefault(i => i.Item.ItemId == settled?.ItemId)?.Item;
            return room.Room.Participants.FirstOrDefault(p => p.AgentId == item?.To)?.Role ?? "A reviewer";
        }
        string DispatchRefusal() =>
            settled?.Reason switch
            {
                AttendedSeats.ApprovalStaleCode => "Poe could not reverify the approved selection and reviewers before the turn.",
                AttendedSeats.BillingUnverifiedCode => "Poe could not verify the required subscription sign-in and usage credit settings.",
                AttendedSeats.AccountChangedCode => "The provider account changed during this Poe session.",
                _ => "A reviewer could not take the turn. Nothing will be sent again."
            };
        string Failure() =>
            settled?.Reason switch
            {
                // A client's usage limit can look like any other error to Poe, and an answer over the limit has the same code.
                NativeTranscript.Failure => " Its client gave an error, or no answer that Poe can keep. That can mean a usage limit, or an answer that is too long.",
                NativeTranscript.ToolCall => " It tried to use a tool, which a review does not allow.",
                NativeTranscript.ClientUnverified => " Poe could not verify its client, its sign-in or its output.",
                PeerReasons.CheckFailed => " One of Poe's own checks failed.",
                PeerReasons.Sensitive => " Its answer held what looks like a credential, so Poe did not keep it.",
                _ => ""
            };
        // A review that is opened later says what happened then. Whether the reviewer is still held is in its note.
        const string Held = "so this review stopped and that reviewer was held. Nothing in this review will be sent again.";
        string next = actions switch
        {
            ["resume", "steer", "cancel"] => " Resume to continue, add a follow-up, or cancel.",
            ["cancel"] => " Only cancel is available.",
            _ => ""
        };
        return state.State switch
        {
            PeerRoomState.Paused when room.Events[^1].Reason == PeerReasons.Interrupted =>
                "Turn interrupted. Check the reviewers and restore the approved Git selection to resume, or cancel.",
            PeerRoomState.Paused => state.StateReason switch
            {
                PeerReasons.TurnUnknown => $"{Reviewer()}'s turn ended without a confirmed result, {Held}",
                PeerReasons.HostStopped => "Paused when Poe closed. Finished turns are saved.",
                PeerReasons.Operator => "You paused this review.",
                PeerReasons.AuthRequired => $"{Reviewer()} needs a new sign-in, so this review stopped. Sign in outside Poe, then close and reopen Poe.",
                PeerReasons.UsageLimited => $"{Reviewer()} reached a usage limit, {Held}",
                PeerReasons.DispatchDenied => DispatchRefusal(),
                PeerReasons.TurnFailed => $"{Reviewer()}'s turn failed, so this review stopped.{Failure()} Finished turns are saved.",
                PeerReasons.TimedOut => $"{Reviewer()} did not finish in time, so this review stopped. Finished turns are saved.",
                _ => "This review is paused."
            } + next,
            PeerRoomState.Completed => state.StateReason switch
            {
                PeerReasons.Deadline => "Stopped at the review time limit.",
                PeerReasons.Budget => "Stopped at the turn limit.",
                _ => "All scheduled turns have finished."
            },
            PeerRoomState.Cancelled => "Nothing more will be sent.",
            _ => ""
        };
    }

    static string ModelLabel(DesktopSeatView seat) =>
        seat.ModelId == DesktopProviderEnrollment.ClientDefaultModel ? "Client default model" : seat.ModelId;

    // The window shows this beside each participant. It explains a hold and the next safe step, never a way around it.
    static string Note(DesktopSeatView seat)
    {
        const string next = "Cancel any paused review that uses this reviewer. Local Git review stays available.";
        const string held = " " + next + " The hold stays in place in this version of Poe.";
        const string unknown = "Held: Poe could not confirm how this reviewer's last turn ended, and will not send it again. ";
        const string limit = "Held: a turn stopped at a usage limit. ";
        switch (seat.ReleasableHold?.Reason)
        {
            case AlphaHoldReason.Unknown:
                return unknown + "Poe has checked that this reviewer's program is no longer running. You can release it below. " + next;
            case AlphaHoldReason.UsageLimited:
                return limit + "When your plan's page shows that the limit has reset, release it below. " + next;
        }
        // The seat's own record comes before a sign-in, unless that can be confirmed now: confirming it ends a launch left there too.
        switch (seat.ReleasableHold is null ? seat.Diagnostic : null)
        {
            case NativeSeats.HoldUnreadableCode: return "Held: Poe could not verify the local usage record." + held;
            case AlphaHoldRecovery.ClientUnconfirmed or AlphaHoldRecovery.SeatUnknown or NativeSeats.UnendedCode:
                return unknown + "Poe has not confirmed yet that this reviewer's program has stopped. Close and reopen Poe to check again. " +
                    "If that does not help, restart Windows: choose Restart, because Shut down may not end every program. " +
                    "If this note is still here after a second restart of Windows, this version of Poe cannot release the hold. " + next;
            case NativeSeats.HoldCode: return limit.TrimEnd() + held;
            case AlphaHoldRecovery.ClockBehind when seat.Availability == NativeSeatAvailability.UsageHeld:
                return limit + "You can release it once this is resolved: " + Denial(seat.Diagnostic) + " " + next;
        }
        if (!seat.Held && seat.Availability == NativeSeatAvailability.Denied) return Denial(seat.Diagnostic);
        return (seat.Availability, seat.Held) switch
        {
            (NativeSeatAvailability.Ready, _) when seat.ChecksSignIn => "Poe checks your subscription sign-in immediately before a turn.",
            (NativeSeatAvailability.Ready, _) => "",
            (NativeSeatAvailability.AuthRequired, true) => "Held: a turn stopped because sign-in was needed. " + seat switch
            {
                { ReleasableHold: not null } => "Sign in outside Poe, then confirm it below.",
                { Diagnostic: NativeSeats.AuthCode } => "Sign in outside Poe, then reopen Poe.",
                _ => "You can confirm a new sign-in once this is resolved: " + Denial(seat.Diagnostic)
            } + " " + next,
            (NativeSeatAvailability.UsageHeld, true) => limit.TrimEnd() + held,
            (_, true) => unknown.TrimEnd() + held,
            (NativeSeatAvailability.AuthRequired, false) when seat.ChecksSignIn => "Sign in outside Poe, then reopen Poe to check availability.",
            (NativeSeatAvailability.AuthRequired, false) => "Sign-in needed. Sign in outside Poe, then check availability again.",
            (NativeSeatAvailability.UsageHeld, false) => "Usage limit reached. Check availability again later.",
            _ => "Not available right now. Check availability again later."
        };
    }

    static string Denial(string? code) => code switch
    {
        AttendedSeats.LiveDisabledCode => "This version of Poe disables live reviews for this client.",
        AttendedSeats.ClientUnsafeCode => "This client has not qualified for read-only reviews under your Windows account.",
        AttendedSeats.AuthorizationMissingCode => "The owner's provider authorization is required before a review.",
        AttendedSeats.AuthorizationStaleCode => "The owner's provider authorization has expired or needs verification.",
        AttendedSeats.BillingUnverifiedCode => "The provider's subscription and usage credit requirements could not be verified.",
        AttendedSeats.ClientUnqualifiedCode => "Choose an audited version of the installed client. See the desktop provider instructions.",
        AttendedSeats.IdentityUnsafeCode => "Run Poe under the enrolled Windows account without elevation.",
        AttendedSeats.PolicyCode => "Managed client settings prevent Poe from verifying a read-only review.",
        AttendedSeats.ContainmentCode => "This client requires a 64-bit Windows host.",
        AlphaHoldRecovery.ClockBehind => "This PC's clock shows an earlier time than when the reviewer was held. If the clock is wrong, correct it. If it is right, wait until that time has passed.",
        DesktopRoundtable.EnrollmentChanged => "The local enrollment changed. Reopen Poe and preview your review again.",
        _ => "This reviewer is unavailable for reviews on this device."
    };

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
