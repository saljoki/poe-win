# Poe Desktop preview: Windows 11 acceptance

**Status, 17 Dec 2026.** This guide was written from the scripts in this repository. The builder has not run any step of it on Windows 11. The automated evidence in the [evidence matrix](#evidence-matrix) comes from hosted Windows Server 2025 runners and Linux. No real provider, sign-in, subscription or billing was used. A fresh production host has no enrolled reviewers, and attended live execution is off in this build (`AttendedQualification.LiveExecution` is `false`, see [desktop-providers.md](desktop-providers.md)).

It turns the interactive Windows 11 check in [desktop-package.md](desktop-package.md#build-and-verify-a-candidate) into steps for an ordinary Windows user. It reuses that guide's commands and does not repeat them.

## Signed delivery check

For the [0.1 desktop candidate](desktop-preview-0.1.md), use the [detached signed installer](desktop-package.md#install-a-signed-download) and Start Menu entry on a standard Windows 11 account. No checkout or SDK is required for this path. Record the source revision, hashes, Windows build, Smart App Control state and launch result. Check both local client selectors without authorizing a provider. Confirm a saved selection survives restart and remains disabled. Close the window, use the same installer with `-Remove`, and reinstall. Check that history and holds were retained. Any policy refusal stops the test.

The original engineering walkthrough below includes checkout-based diagnostics and unsigned refusal controls. Keep its results separate from the signed user path.

## How to read this guide

- Every step is an **OWNER GATE**. The builder cannot do it, because it needs a real Windows 11 desktop and an ordinary account. Do the step, write down what it asks for, and stop if the result differs.
- Keep three kinds of evidence apart: hosted CI results, your interactive Windows 11 results, and any check with a real subscription. Never copy a CI result into your record as if you saw it.
- Use made-up content only. Do not use a real project, client data or anything private.
- Never unblock a file, remove a download mark or change the execution policy. Never use `Unblock-File` or `-ExecutionPolicy Bypass`. If something is refused, write down the message and stop.
- Do not sign in to Claude, Codex or any other provider for this guide. Nothing here needs an account, a key or a payment.

## What you need

- A Windows 11 x64 machine you can use for testing. A disposable virtual machine is best.
- An ordinary (standard) Windows account. Do not use **Run as administrator** for any step.
- PowerShell 7.4 or later and Git for Windows.
- From the maintainer, through a trusted channel: the candidate ZIP, its expected SHA-256 and its full source revision.
- A trusted Poe checkout at that revision, as the maintainer directs, for the verifier and the diagnostic summary. A clone made with Git has no download mark. Scripts extracted from a downloaded ZIP can carry the mark, and PowerShell will then refuse them. Ask the maintainer rather than unblocking them.

Open an ordinary **PowerShell 7** window (`pwsh`) in the checkout and use it for every command below. The launch command keeps this window busy until you close Poe. Use the same window from step 3 to step 9, because step 9 compares with values saved in step 3. If you have to open a new window, set `$archive` and `$destination` again as in [Verify and install](desktop-package.md#verify-and-install).

## Two runs

Today the preview is unsigned. A ZIP saved from a browser, mail or Teams carries the download mark, and PowerShell refuses its scripts. That refusal is the expected result until signed delivery is approved.

- **Run A, as downloaded.** Use the ZIP exactly as you received it. Do steps 1, 2 and 4 and record the refusal. Then remove that copy (step 11) before run B.
- **Run B, never marked.** Use a candidate that never carried the mark, for example one built on this machine by the maintainer with [Build and verify a candidate](desktop-package.md#build-and-verify-a-candidate). Do all the steps. Never make an unmarked copy by removing the mark. Record that run B is not how an ordinary user would receive the preview.

## Walkthrough

### 1. Obtain the candidate (OWNER GATE)

Get the ZIP, the expected SHA-256 and the full source revision from the maintainer.

Record:

- the revision and the expected SHA-256, and the channel you got them from (its name only);
- whether this is run A or run B;
- the Smart App Control state from **Windows Security**, under **App & browser control**: On, Evaluation or Off.

### 2. Verify and install (OWNER GATE)

Run the commands in [Verify and install](desktop-package.md#verify-and-install) without changes.

Record whether the verifier succeeded. If it refused the candidate, record its message and stop. Then collect the [offline diagnostic summary](#offline-diagnostic-summary). It should show `Files matching package.json: 11 of 11`. In run A the archive and every installed file should show the same download mark, usually `ZoneId=3`. In run B they should show `none`.

### 3. Prepare a disposable Git change (OWNER GATE)

This creates a small made-up repository in a new folder in your user folder. It has one staged change in two places, one line that is not staged, and one untracked file. Only the staged change should reach the review brief.

Paste the whole block at once. It runs as one unit and stops at the first error. It always makes a new folder named `PoeAcceptanceRepo-` and eight random letters and digits, and it stops before using Git if that name is already taken, so it never changes a folder or repository that already exists. It also stops before creating anything if this window has a Git setting such as `GIT_DIR` that would point Git at another repository; it only reads those settings and leaves them as they are.

```powershell
$repo = $head = $before = $created = $null
$fingerprint = { param($Path) Get-ChildItem -LiteralPath $Path -Recurse -Force -File -ErrorAction Stop | Get-FileHash -ErrorAction Stop | ForEach-Object { "$($_.Hash) $($_.Path)" } }
$created = & {
    $ErrorActionPreference = 'Stop'
    # Git takes these from the window and would then use another repository, index or configuration. They are only read.
    $inherited = @('GIT_DIR', 'GIT_WORK_TREE', 'GIT_COMMON_DIR', 'GIT_INDEX_FILE', 'GIT_OBJECT_DIRECTORY', 'GIT_ALTERNATE_OBJECT_DIRECTORIES',
        'GIT_CONFIG', 'GIT_CONFIG_PARAMETERS', 'GIT_CONFIG_COUNT', 'GIT_IMPLICIT_WORK_TREE', 'GIT_GRAFT_FILE', 'GIT_NO_REPLACE_OBJECTS',
        'GIT_REPLACE_REF_BASE', 'GIT_PREFIX', 'GIT_SHALLOW_FILE', 'GIT_NAMESPACE') | Where-Object { Test-Path -LiteralPath "Env:$_" }
    if ($inherited) { throw "This window sets $($inherited -join ', '), which points Git at another repository. Step 3 stopped before creating anything. Paste the block in a PowerShell window without these settings, such as a new one from the Start menu." }
    # The last eight characters of a new GUID are random in every PowerShell version.
    $path = Join-Path $env:USERPROFILE ('PoeAcceptanceRepo-' + (New-Guid).ToString('N').Substring(24))
    # New-Item stops here if the folder already exists.
    $null = New-Item -Path $path -ItemType Directory
    function Invoke-StepGit {
        $output = git -C $path -c commit.gpgsign=false @args
        if ($LASTEXITCODE) { throw "git $($args[0]) stopped with exit code $LASTEXITCODE. Step 3 stopped here." }
        $output
    }
    $null = Invoke-StepGit init -q
    $null = Invoke-StepGit config core.autocrlf false
    $null = Invoke-StepGit config user.name 'Acceptance check'
    $null = Invoke-StepGit config user.email 'acceptance@example.invalid'
    $file = Join-Path $path 'limit.cs'
    $lines = @('return x < 16;') + (2..11 | ForEach-Object { "// note $_" }) + @('return y < 8;')
    [IO.File]::WriteAllText($file, ($lines -join "`n") + "`n")
    $null = Invoke-StepGit add -- limit.cs
    $null = Invoke-StepGit commit -qm 'Baseline'
    $lines[0] = 'return x <= 16;'
    $lines[11] = 'return y <= 8;'
    [IO.File]::WriteAllText($file, ($lines -join "`n") + "`n")
    $null = Invoke-StepGit add -- limit.cs
    [IO.File]::AppendAllText($file, "// not staged`n")
    [IO.File]::WriteAllText((Join-Path $path 'notes.txt'), 'Untracked and never shared.')
    $revision = Invoke-StepGit rev-parse HEAD
    if ($revision -isnot [string] -or $revision -cnotmatch '\A[0-9a-f]{40}([0-9a-f]{24})?\z') { throw 'git rev-parse did not return one revision. Step 3 stopped here.' }
    $files = @(& $fingerprint $path)
    # Nothing is kept unless every step above worked.
    [pscustomobject]@{ Repo = $path; Head = $revision; Before = $files }
}
if ($created) {
    $repo, $head, $before = $created.Repo, $created.Head, $created.Before
    "Created $repo"
}
```

It prints the new folder's path. Use that folder in step 5. If it shows an error instead, record the message and stop. After an error, `$repo`, `$head` and `$before` are empty, even if an earlier attempt in this window worked, so step 9 removes nothing. It may leave a new folder, which you can delete.

`$before` is a fingerprint of every file in the repository, including Git's own files. Do not run any Git command in this folder until step 9, because some Git commands rewrite the index.

### 4. Launch (OWNER GATE)

Run the command in [Launch](desktop-package.md#launch).

- **Run A:** expect PowerShell to refuse with `Start-PoeDesktop.ps1 cannot be loaded` and `is not digitally signed`. Record the message and stop this run. Follow [Downloaded candidates](desktop-package.md#downloaded-candidates-acceptance-open).
- **Run B:** the Poe window opens. Record that it opened. If Smart App Control or another Windows control shows a block message, record the exact message and what was blocked.

### 5. Load the change, check the hunks and the outgoing brief (OWNER GATE)

In the Poe window:

1. Select **Choose folder…** and pick the `PoeAcceptanceRepo-` folder that step 3 printed, in your user folder.
2. Set **Scope** to **Staged changes** and choose **Load changes**.
3. On **Changes**, check that **Changed files** shows `1` and only `M limit.cs`. Above the diff the counts should read `+2` and `−2`. The diff should show two hunks, starting `@@ -1,4 +1,4 @@` and `@@ -9,4 +9,4 @@`. It should show `+return x <= 16;` and `+return y <= 8;` in green, and the old lines in red.
4. On **Review brief**, check that the text starts with the review instructions, then `Scope: Staged at` and the value of `$head`, then the same patch. It must not contain `// not staged` or `notes.txt`.
5. Type `Check both boundaries` in **Review focus**. The brief should gain the line `Focus: Check both boundaries`.
6. On **Details**, check that **Revision** equals `$head`. Record the **Patch SHA-256**.
7. Optional: set **Scope** to **Working tree** and load again. The counts should read `+3` and `−2`, and the diff should include `// not staged`. `notes.txt` must still be absent. Set the scope back to **Staged changes** and load again.

Record each result as pass or fail, and any message the window showed.

### 6. Roundtable state (OWNER GATE)

1. Open **Roundtable**. Expect `Live participants are disabled in this build. You can still inspect Git changes and the review brief.` There should be no participant to tick, and **Review sharing** should be unavailable.
2. Open **History**. On a fresh account expect `No saved reviews.`

Nothing is sent to any provider. If the window shows `Review host unavailable. Local Git review is still available.`, record it, and record whether Smart App Control was on. A block of the unsigned host is a finding to report, not something to work around.

### 7. Close and relaunch (OWNER GATE)

1. Close the Poe window. Your PowerShell window becomes usable again.
2. Check that the host has exited with the first command under [Recovery and removal](desktop-package.md#recovery-and-removal). It prints nothing once the host has exited. It can take a few seconds.
3. Relaunch with the same [Launch](desktop-package.md#launch) command.
4. Load the staged change again as in step 5. Check that the brief and the Patch SHA-256 are the same as before.

### 8. History after the relaunch (OWNER GATE)

Open **Roundtable**, then **History**. Expect the same messages as in step 6, with no saved reviews. Close the window and check that the host has exited, as in step 7.

Saved reviews with replies, disagreements and a synthesis cannot appear here, because the production host has no reviewers. Those are covered only by the offline CI drills listed in the evidence matrix.

### 9. Check that the repository was not changed (OWNER GATE)

With the Poe window closed, run:

```powershell
Compare-Object $before (& $fingerprint $repo)
```

It should print nothing. Anything printed is a file that changed during the review. Record it and stop.

After this you can use Git in the folder again, or remove it. This removes only the folder that step 3 created in this window, and prints `Not removed` for anything else:

```powershell
if ($repo -and (Split-Path -Parent $repo) -eq $env:USERPROFILE -and (Split-Path -Leaf $repo) -cmatch '\APoeAcceptanceRepo-[0-9a-f]{8}\z') {
    Remove-Item -LiteralPath $repo -Recurse -Force
} else {
    'Not removed: $repo is not a folder that step 3 created in this window.'
}
```

### 10. Collect the offline diagnostic summary (OWNER GATE)

See [Offline diagnostic summary](#offline-diagnostic-summary). Read it, then attach it to your record.

### 11. Uninstall (OWNER GATE)

Follow [Recovery and removal](desktop-package.md#recovery-and-removal): check that no host is running, then remove the installed folder. To erase private history too, remove `%LOCALAPPDATA%\PoeDesktop\Rooms` with the command there.

Record whether each removal succeeded and any message. Collect the diagnostic summary again. It should show `Not found` for the installed preview, and `absent` for the history folder if you erased it.

### 12. Reinstall (OWNER GATE)

Run [Verify and install](desktop-package.md#verify-and-install) again with the same candidate. The destination must be new or removed. Then repeat steps 4, 5 and 6. If you removed the disposable repository, run step 3 again first. It makes a new folder.

Record whether the reinstall and the relaunch worked, and whether the brief matched the first install.

## Offline diagnostic summary

`tools/Desktop/Get-PoeDesktopDiagnostics.ps1` prints a short summary for your record or for support. Run it from the same trusted checkout as the verifier, in the window where `$destination` and `$archive` are set:

```powershell
./tools/Desktop/Get-PoeDesktopDiagnostics.ps1 -PackageDirectory $destination -Archive $archive
```

Both parameters are optional. The summary shows:

- the Windows edition, version and build, the PowerShell version, whether PowerShell is elevated, and the Git version;
- the execution policy for each scope;
- the ZIP's SHA-256 and its download mark;
- the manifest's schema, runtime and revision, whether each installed file matches its SHA-256 in `package.json`, each file's download mark, and the number of other items in the folder;
- how many `Poe.Desktop.Host` processes are running from the installed folder;
- whether `%LOCALAPPDATA%\PoeDesktop\Rooms`, `desktop-host.lock` and `rooms.lock` exist. The lock files stay after the host exits.

It changes nothing, uses no network and reads no review history, environment variable, credential or user name. Before it opens anything, it refuses a network or device path and anything in `%LOCALAPPDATA%\PoeDesktop`. It then inspects each path from the top folder down, and stops at the first link, junction, hard link or folder it cannot inspect, so nothing below that point is looked up. The history check uses the same walk and only looks for the folder and the two lock files. For anything refused it prints `Not checked` or `not checked (a link, or could not be inspected)`, with no path, digest or match. A ZIP in a OneDrive folder may be refused in the same way. Copy it to a local folder first. A `package.json` with a repeated field shows as `unreadable` and matches nothing. A download mark is shown by its zone number only, never the download address. Paths in your profile are shown from `%USERPROFILE%` or `%LOCALAPPDATA%`. Other paths are not shown. The script is not part of the package, so run it from the checkout. Read the output before you share it.

## Evidence to record

Keep the record in the approved private location. Post only sanitised evidence on issues. Do not include names, e-mail addresses, screenshots with personal data or file contents other than the made-up repository.

```text
Date (UTC):
Run: A (as downloaded) or B (never marked)
Diagnostic summary: attached (read before sharing)
Candidate revision and ZIP SHA-256 from the trusted channel:
Smart App Control: On / Evaluation / Off, and any block message
Steps 1 to 12: Pass / Fail / Not run / Not applicable, with the message seen
Patch SHA-256 from Details, before and after the relaunch:
Repository fingerprint comparison (step 9): empty / not empty
```

## Evidence matrix

Three kinds of evidence, kept apart:

- **Server 2025 CI**: hosted `windows-2025` runners (Windows Server 2025), plus Linux where stated. Nothing in CI shows the window on a desktop.
- **Interactive Windows 11**: this guide, run by the owner under an ordinary account.
- **Real subscriptions**: a live check with a signed-in provider. None has been run. It needs the owner's decision and a separate branch build, as in [desktop-providers.md](desktop-providers.md) section 9.

### CI runs referred to below

- **Package drill**: workflow `Desktop package`, job `windows-package`, step "Build the separate offline fixture and test the installed package". `tests/Desktop/PackageWindows.ps1` creates a disposable standard account and runs `PackageUser.ps1` under `RemoteSigned`. That calls `PackageChecks.ps1`, `PackagePolicy.ps1` and `PackagedJourney.ps1` against the installed candidate.
- **Window drill**: the Package drill also runs `tests/Desktop/PackagedWindow.ps1` in a separate `pwsh -STA` process, as the same standard account under `RemoteSigned`. It builds the installed window several times with `-CheckLayout`, restores the installed Git reader, and uses the window's own buttons, fields and response handling on a two-hunk change like the one in step 3. Window 1 is the installed window, transport and production host, with nothing replaced. Windows 2 to 5 replace the installed send function, `Start-PoeRoundtableExchange`, which starts the host, serialises each request and sets up the write and the read. The installed send path is not exercised there. A click is refused unless the button is enabled, visible and on the selected tab, and the drill checks that **Start review** cannot be clicked before approval. When you cite it, check that the run shows its `PASS` lines.
- **Signing step**: the same job, step "Sign a separate candidate with a throwaway certificate for refusal tests", runs `tests/Desktop/PackageSigning.ps1`.
- **Desktop source job**: workflow `Windows native pilot`, job `desktop`, pull requests only. It runs `ReviewSource.ps1`, `ReviewBrief.ps1`, `ReviewJourney.ps1`, `ReviewDiff.ps1`, `SessionUi.ps1` and `Start-PoeDesktop.ps1 -CheckLayout` from the source tree, as the runner's administrator.
- **Rooms matrix**: workflow `Rooms integration`, job `pilot`, on `ubuntu-latest` and `windows-2025`. It runs every `tests/Poe.*.Tests` project, including `Poe.Desktop.Host.Tests`, which runs `PackagedJourney.ps1` against `src/Poe.Desktop`. It also runs `GitRoom.ps1`.

### Test doubles (mock transports and stand-ins)

- **Fixture host and stand-ins**: `tests/Poe.Desktop.Host.Tests`, built separately and started with `--fixture-session`. It has two test reviewers, Claude and Codex. Each turn starts a separate `--stand-in` process of the same test executable, which gives a fixed answer. Its private history is in the test's temporary folder. The installed inventory check keeps it out of the package, and the production host refuses its switches.
- **Scripted requests**: `PackagedJourney.ps1` writes the host's request lines itself. It uses the window's transport code only to tell a busy host from a broken one.
- **Fixture host through the window**: in windows 2 to 5 of the window drill, the installed send function `Start-PoeRoundtableExchange` is replaced by a copy that starts the fixture host. That copy serialises the requests and sets up the write and the read, so the installed send path is not exercised. The installed window's controls, `Send-PoeRoundtableRequest`, `Receive-PoeRoundtableExchange`, response handling and closing talk to the fixture host and its stand-ins.
- **WPF test transport**: `SessionUi.ps1` replaces the window's transport functions with a queue of scripted answers. No host process runs.
- **Layout patch**: `Start-PoeDesktop.ps1 -CheckLayout` replaces the Git reader with a fixed two-file patch. Git does not run.
- **In-process test seats**: `GitRoom.ps1` runs `Poe.Collaboration.Integration.Tests --desktop-git` with test reviewers inside the test process. No host process and no window.
- **Production host**: the installed `Poe.Desktop.Host.exe --session`, with no reviewers. The Package drill uses it directly, and window 1 of the window drill uses it through the installed window and transport, with nothing replaced.

### Matrix

| Item | Server 2025 CI | Interactive Windows 11 | Real subscriptions |
| --- | --- | --- | --- |
| Verified install | **Real candidate** for the install and "installed inventory holds no test binaries"; placeholder archives for the `PackageChecks.ps1` refusals. Package drill, as a standard account. | OWNER GATE, step 2. Record the verifier result and `Files matching package.json: 11 of 11`. | Not run; needs owner authorisation. |
| Launch | **Layout patch, no transport.** Package drill: `PackagePolicy.ps1 -Expect Runs` loads the installed window with `-CheckLayout` under `RemoteSigned`. The window is never shown. | OWNER GATE, step 4, run B. Record that the window opened. | Not run; needs owner authorisation. |
| Hunks | **Layout patch** in the installed window: file list, counts, colours, carriage-return marker, long lines (Package drill). Real Git without a window: `ReviewJourney.ps1` "actual staged diff to file navigation"; fixed patches: `ReviewDiff.ps1` "multi-hunk diff with line numbers and change markers" (Desktop source job). **Real Git, no double:** the Window drill loads the staged two-hunk change into the installed window and checks both hunk headers, line 12 of the second hunk, the colours and `+2 −2`, without the unstaged line. | OWNER GATE, step 5. Record the file list, `+2 −2`, both hunk headers, and that the unstaged line and untracked file are absent. | Not run; needs owner authorisation. |
| Outgoing brief | **Fixture host and scripted requests.** Package drill: `PackagedJourney.ps1` "exact Unicode brief and bounded sharing" and "timestamp focus preserved verbatim" compare the installed brief with the host's recapture through the installed `Capture.ps1`. `PackagePolicy.ps1` "installed Capture.ps1 runs as the host child". Window drill: the installed window's brief, focus and Details match the installed reader, and its consent view shows the exact brief, both recipients and the limits (**fixture host through the window**). | OWNER GATE, step 5. Record the brief checks and the Patch SHA-256. | Not run; needs owner authorisation. |
| Roundtable with no eligible providers | **Production host, no window.** Package drill: the installed host refuses five fixture argument sets with exit 2 before creating app data, then answers `status` with no reviewers and no history. Window drill, **production host, no double**: the installed window and its unchanged transport get no participants and no saved reviews, keep local review, and stop the host on close. | OWNER GATE, step 6. Record the participant and history messages. | Not run; needs owner authorisation. |
| Replies | **Fixture host, stand-ins and scripted requests.** Package drill: `PackagedJourney.ps1` "two independent assessments, operator note, peer replies, synthesis and disagreement", and "one reviewer assesses, then gives a final review in two launches". Rooms matrix: the same journey from the source tree, and **in-process test seats** in `GitRoom.ps1`. Window drill: two independent assessments, a follow-up, two peer replies and a synthesis appear in the installed window's message list (**fixture host through the window**). | Not possible: production has no reviewers. Record that a review cannot start (step 6). | Not run; needs owner authorisation. |
| Dissent | **Fixture host, stand-ins and scripted requests.** The same `PackagedJourney.ps1` check requires one remaining disagreement on the first assessment. Window: `SessionUi.ps1` shows "Remaining disagreements" under a reopened synthesis (**WPF test transport**), and the Window drill shows it under the first assessment (**fixture host through the window**). | Not possible: production has no reviewers. | Not run; needs owner authorisation. |
| Synthesis | **Fixture host, stand-ins and scripted requests.** The same check, and "outcome reopens after restart without providers" (fixture host with no reviewers). Rooms matrix: `GitRoom.ps1` reopens the synthesis with **in-process test seats**. Window: `SessionUi.ps1` opens a saved synthesis from History (**WPF test transport**). Window drill: the synthesis appears after the last turn, and a restarted fixture host with no reviewers reopens it from History with no new stand-in launch (**fixture host through the window**). | Not possible: production has no reviewers. | Not run; needs owner authorisation. |
| Restart and reopen | **Fixture host and scripted requests.** Package drill: "relaunch during a closed window's turn is busy and reads nothing", "retry after the host exits reopens the paused review without replay", "graceful close pauses between turns and reopens at once". The installed transport's receive function tells a busy host from a broken one. Window: `SessionUi.ps1` covers busy retry, close during a turn and the retry bound (**WPF test transport**). Window drill: each window closes only after its host has exited, the production host is gone afterwards, and a new window reopens the saved review. | OWNER GATE, steps 7 and 8. Record that the host exited and the relaunch showed the same state. | Not run; needs owner authorisation. |
| Held reviewer | **Fixture host, stand-ins and scripted requests.** Package drill: "forced termination leaves the review held and cancel-only", "held reviewer is listed with a plain explanation, the next safe step and its release", "restart after forced termination replays nothing and keeps the hold", "unknown result cannot resume or dispatch and says so plainly", "releaseUnknown: the release frees the reviewer and starts nothing". For a usage limit: "a usage limit stops the review and offers the release for that hold in the same run", "the reviewer completes a new review after the released limit". The script kills the host mid-turn. Window: `SessionUi.ps1` checks that a held participant is not selectable, that the reasons are plain, and each release button and what it sends (**WPF test transport**). Window drill: the fixture host is killed during a turn. The window reports it, and a new window shows the held reviewer with its reason and its release, offers only cancel on the interrupted review, keeps the hold after the cancel, completes a review with the other reviewer alone, and then releases the hold (**fixture host through the window**). | Not possible: production has no reviewers. | Not run; needs owner authorisation. |
| Signed-out reviewer | **Fixture host, stand-ins and scripted requests.** Package drill: "failed sign-in stops the review and asks for a new sign-in and a restart", "reopening offers the sign-in confirmation for that hold once the leftover program has ended", "confirmSignIn: the release frees the reviewer and starts nothing", "the reviewer completes a new review after the confirmed sign-in". Window: `SessionUi.ps1` checks the button and what it sends (**WPF test transport**). | Not possible: production has no reviewers. | Not run; needs owner authorisation. |
| No repository writes | **Fixture host and scripted requests.** Package drill: "review kept index and worktree unchanged" (index and tracked file SHA-256). Rooms matrix: `GitRoom.ps1` "desktop review leaves index and tracked file unchanged" with **in-process test seats**. Window drill: a fingerprint of every file and folder in the repository, including `.git`, is unchanged after all the windows have closed. | OWNER GATE, step 9. Record the fingerprint comparison. | Not run; needs owner authorisation. |
| Uninstall | **Real candidate, no double.** Package drill: "per-user package removal and verified reinstall" removes the installed folder as the standard account after the production host has exited. Refused installs leave nothing behind. **Not covered:** removal while a host runs, and erasing `%LOCALAPPDATA%\PoeDesktop\Rooms`. | OWNER GATE, step 11. Record each removal and the summary afterwards. | Not run; needs owner authorisation. |
| Reinstall | **Real candidate, no double.** The same check verifies the candidate again into the removed path and checks the inventory. It does not launch the reinstalled copy. `PackageChecks.ps1`, with a placeholder archive: an install over an existing folder is refused and leaves it unchanged. | OWNER GATE, step 12. Record the reinstall, the relaunch and the brief. | Not run; needs owner authorisation. |
| Download mark and `RemoteSigned` refusal | **Real candidate; the test writes the mark.** Package drill: a copy of the ZIP gets `ZoneId=3`, and the verifier carries it to every installed file. `PackagePolicy.ps1 -Expect NotSigned`: the launch and all nine scripts are refused, and the marked `Capture.ps1` is refused as the **fixture host**'s child while the unmarked control works. The journey from the marked install stops at the first script. **Not covered:** a mark from a real browser, mail or Teams download. | OWNER GATE, steps 1, 2 and 4, run A. Record the mark, the execution policy list and the refusal message. | Not run; needs owner authorisation. |
| Smart App Control | **Not covered.** Hosted Windows Server 2025 runners have no Smart App Control. | OWNER GATE, steps 1, 4 and 6. Record On, Evaluation or Off, any block message, and whether Roundtable could start the host. | Not run; needs owner authorisation. |
| Signed delivery | **Throwaway certificate.** Signing step and Package drill: the signed host and scripts run unmarked; the verifier refuses the untrusted signer, an unsigned candidate, a script changed after signing, a script from another signer and a wrong pin; the marked signed download is refused for the untrusted root. A trusted publisher is covered only by the recorded-signature table in `PackageChecks.ps1`. | OWNER GATE after the owner's publisher decision in [Signed delivery](desktop-package.md#signed-delivery-prepared-not-approved). Not possible today. | Not run; needs owner authorisation. |

## Remaining gaps

- No CI run shows the window on a desktop. Focus, keyboard use, scaling and how the window looks are checked only by the owner, in steps 4 to 8.
- The installed window shows a held reviewer only with the fixture host. The production host has no reviewers to hold.
- No CI run [releases a held reviewer](desktop-roundtable.md#closing-reopening-and-held-reviewers) on Windows 11, or after a sign-out, a restart of Windows or a shutdown with Fast Startup.
- No CI run uses a mark written by a real download, Smart App Control or a trusted publisher.
- An ordinary user needs a trusted source checkout to run the verifier and the summary. That is a developer step, and signed delivery alone would not remove it.
