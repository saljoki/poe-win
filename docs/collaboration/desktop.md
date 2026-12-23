# Poe Desktop • local review

This foreground workflow is for a standard Windows 11 desktop. It reads a Git change directly. There is no diff export step, localhost server, service, account creation, scheduled task, certificate installation or provider call. Use this only on a machine where your organization permits local development tools.

From an ordinary PowerShell 7.4+ window, in a trusted Poe checkout with Git for Windows installed:

```powershell
pwsh -NoProfile -STA -File .\src\Poe.Desktop\Start-PoeDesktop.ps1
```

1. Choose the root of a trusted, local Git checkout with a normal `.git` directory. Avoid network paths, worktrees, linked directories and repositories from untrusted parties. Poe runs Git with your current permissions. This is not a sandbox.
2. Pick **Working tree** for tracked staged and unstaged edits against HEAD, **Staged changes** for just the index, or **Last commit** for the commit against its first parent (or the initial tree). Untracked files are excluded. Last commit requires complete history without Git grafts.
3. Choose **Load changes**. The repository and scope selectors stay locked while Git runs in the background. Select a file in the sidebar to see its diff with old and new line numbers. The **Review brief** tab shows the exact text that was prepared for review. Add an optional focus to update that brief without reading Git again. Use **Refresh** after editing, staging or changing branches. Refresh keeps the focus. Switching repositories clears it. The diff marks carriage returns in file content with `␍`.
4. Open **Details** for the full source revision, patch SHA-256, local checks and CLI availability. Local checks cite added lines containing possible merge markers, focused tests, debugger statements and trailing whitespace. Inspect these suggestions yourself. The counts and locations are heuristics. There is no simulated reviewer or approval.
5. Close the window when done. Local diff inspection alone does not create a room or retain patches. Git and the operating system may have their own records.

Poe limits Git reads to 256 KiB and refuses a complete review context over the 16 KiB room message limit. That limit includes the JSON-escaped instructions, revision, scope, focus and patch. Poe also refuses the selection when it finds unsupported binary changes, invalid Unicode, invisible formatting or separator characters, or certain credential-like values or file paths. Examples include URLs with embedded credentials, authorization headers, token prefixes, private keys, container credentials and Terraform state files. It checks deleted lines and the review focus for credential-like values. The screen can miss credentials and cannot authorize disclosure. Use a smaller staged selection for large or mixed changes, and inspect the full preview before sharing it.

## Native provider boundary

A launcher on PATH only means an executable or wrapper was located. Detection does not run it, inspect login state or prove compatibility, provider permission or billing. A desktop application and its CLI are distinct. The existing service's native accounts, holds and installed Alpha Rooms profile are unchanged.

**Roundtable** and **History** use the packaged host next to the launcher. If the host is missing, local diff inspection remains available. A source checkout alone does not include the executable. Use **Locate Claude** or **Locate Codex** to save an installed executable, then reopen Poe. The [preview](desktop-preview-0.1.md) keeps execution disabled. Enrollment alone never authorizes sharing.

The host stores room data under `%LOCALAPPDATA%\PoeDesktop\Rooms` with private account permissions. A started review retains the selected context, repository location, participants and replies. Treat this folder as sensitive. History opens saved results without launching a reviewer. Only one running or paused review can hold the host. Finish or cancel it before starting another. Pause and cancel take effect after any pending turn settles. If the selection changes, restore the approved selection before resuming or cancel the review. An uncertain turn cannot be retried.

The desktop Roundtable requires an independently reviewed attended provider path. Before activation it must bind the selected snapshot and focus to operator approval, enforce read-only tool permissions and billing constraints, and handle cancellation, interrupted turns and account holds. A changed snapshot must invalidate prior approval. Reuse the existing coordination and history contracts for independent responses, peer replies, synthesis and unresolved disagreements. No CLI receives project content in this revision.

## Offline checks

Run the scripts under `tests/Desktop` using PowerShell 7.4 or later. They use disposable Git repositories and launcher stand-ins. On Windows, `pwsh -NoProfile -STA -File .\src\Poe.Desktop\Start-PoeDesktop.ps1 -CheckLayout` checks the window at its minimum size, including file navigation, diff colors, long lines, the exact brief and clearing refused or stale previews, without opening an interactive desktop.
