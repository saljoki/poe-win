using System.Diagnostics;
using System.Text.Json;
using Poe.Collaboration.Engine.Peer;
using Poe.Contracts;
using PoeWin;

internal static partial class DesktopRoundtableChecks
{
    // Only the offline test assembly can use these seats. The desktop reader is from
    // the build under test, never from the repository selected for review.
    internal static async Task GitJourneyAsync(string checkout)
    {
        using var fixture = new Fixture();
        var source = new DesktopSnapshotSource(Path.GetFullPath(checkout), DesktopSnapshotKind.StagedChanges);
        var script = Path.GetFullPath("tests/Desktop/GitRoom.ps1");
        async Task<DesktopSnapshot> Capture(DesktopSnapshotSource selection, CancellationToken ct)
        {
            if (selection != source) throw new InvalidOperationException("Unexpected review target");
            var start = new ProcessStartInfo("pwsh")
            {
                UseShellExecute = false, RedirectStandardOutput = true,
                ArgumentList = { "-NoProfile", "-NonInteractive", "-File", script, "-ReadStaged", checkout }
            };
            using var process = Process.Start(start)!;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var json = await process.StandardOutput.ReadToEndAsync(limit.Token);
                await process.WaitForExitAsync(limit.Token);
                if (process.ExitCode != 0) throw new IOException("Failed to capture staged change");
                using var doc = JsonDocument.Parse(json);
                return new(selection, doc.RootElement.GetProperty("Sha256").GetString()!,
                    doc.RootElement.GetProperty("Context").GetString()!);
            }
            finally { if (!process.HasExited) process.Kill(true); }
        }

        fixture.Snapshot = await Capture(source, default);
        string context = fixture.Snapshot.Context;
        Check(context.Contains("+return x <= 16;") && !context.Contains("UNSTAGED") && !context.Contains("UNTRACKED"),
            "staged evidence includes only the seeded edit");
        Guid roomId;
        using (var host = await DesktopRoundtable.OpenAsync(fixture.DirectoryPath, Owner,
            [fixture.Claude.Enrollment, fixture.Codex.Enrollment], Capture, default))
        {
            var review = await fixture.PreviewAsync(host);
            roomId = review.RoomId;
            var draft = await Create(host, review);
            await Command(host, draft, AlphaRoomCommand.Start);
            for (int i = 0; i < 6 && await host.StepAsync(Owner, roomId, default); i++) { }
            Check(fixture.Turns.Count == 5 && fixture.Turns.All(t => t.Context.Messages.Count(m => m.Content == context) == 1),
                "both reviewers, replies and synthesis use the exact Git preview");
        }
        using var reopened = await fixture.OpenAsync(enrollments: []);
        var history = await reopened.GetAsync(Owner, roomId, default);
        Check(history.State.State == PeerRoomState.Completed && history.State.Items.Any(i => i.Answer == "Synthesis: " + Finding),
            "the staged review can reopen without launching a CLI");
    }
}
