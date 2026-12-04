using System.Text.Json;

namespace PoeWin;

// Persisted integer codes. Add new codes at the end so older ledger rows keep their meaning.
internal enum RunPhase { Started, Planning, Authoring, CheckingEdits, Testing, Staging, Publishing, Reviewing,
    RecordingReview, Completed, Failed, Interrupted, Deferred, Paused, Auth, Limit, Fixture, Setup }

public sealed record RunEvent(DateTimeOffset At, int Code);

internal static class RunDiagnostics
{
    internal const int MaxEvents = 16;
    static string? Label(int code) => (RunPhase)code switch {
        RunPhase.Started => "Coordinator started the run",
        RunPhase.Planning => "Requested an implementation plan",
        RunPhase.Authoring => "Requested edits from the author",
        RunPhase.CheckingEdits => "Checking proposed edits against repository policy",
        RunPhase.Testing => "Started repository tests",
        RunPhase.Staging => "Tests passed; staging the candidate",
        RunPhase.Publishing => "Reconciling publication with GitHub",
        RunPhase.Reviewing => "Checking the proposed change and review evidence",
        RunPhase.RecordingReview => "Recording the review verdict",
        RunPhase.Completed => "Run completed",
        RunPhase.Failed => "Run failed",
        RunPhase.Interrupted => "Coordinator recovered an interrupted run",
        RunPhase.Deferred => "Work deferred",
        RunPhase.Paused => "Run paused",
        RunPhase.Auth => "Provider sign-in required",
        RunPhase.Limit => "Provider usage limit reached",
        RunPhase.Fixture => "Starting the restricted fixture",
        RunPhase.Setup => "Provider setup check failed",
        _ => null
    };

    internal static Run Append(Run run, RunPhase phase) => run with {
        Events = [.. run.Events.TakeLast(MaxEvents - 1), new(DateTimeOffset.UtcNow, (int)phase)]
    };

    // The web export accepts only a time and a known numeric code. No text or
    // path from a ledger row, child process or repository becomes a log message.
    internal static IEnumerable<object> Export(JsonElement row)
    {
        if (!row.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array ||
            events.GetArrayLength() > MaxEvents) yield break;
        foreach (var ev in events.EnumerateArray())
        {
            if (ev.ValueKind != JsonValueKind.Object || !ev.TryGetProperty("at", out var at) ||
                at.ValueKind != JsonValueKind.String || !at.TryGetDateTimeOffset(out var time) ||
                !ev.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.Number ||
                !code.TryGetInt32(out var number) || Label(number) is not string message) continue;
            yield return new { at = time.UtcDateTime, message };
        }
    }
}
