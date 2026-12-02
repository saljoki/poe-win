# Interactive Remote Control sessions

The optional live lane runs one Claude Remote Control session per selected target. All selected clones belong to one local account, `PoeWinLive`. You can open each `poe-<target>` session in the Claude app or at claude.ai/code. The dashboard Health strip shows its state. Session transcripts stay with Claude.

## Configure the account

1. Create the ordinary, non-administrator local account `PoeWinLive`. Use a separate account from the overnight worker, author, reviewer, operator and chat identities.
2. Sign in as `PoeWinLive`, install Claude Code and sign into its own subscription. Install Git for Windows with Git Credential Manager. Sign out of GitHub in this account's GCM and close other Claude processes during enrollment.
3. From elevated **Windows PowerShell 5.1 x64**, run the following command with one to eight configured overnight target names. If overnight enrollment was interrupted, complete it with `Enable-Overnight.ps1` before enrolling Live.

```powershell
.\install\Enable-LiveLane.ps1 -Live (Get-Credential "$env:COMPUTERNAME\PoeWinLive") -Repos alpha,beta
```

The default binaries are `%ProgramFiles%\Git\cmd\git.exe` and the live user's `%USERPROFILE%\.local\bin\claude.exe`. Use `-GitExe` and `-ClaudeExe` for other absolute executable paths. A temporary password-logon task checks GCM and sets up the clones and profile under the live SID. The startup task remains in the foreground, including while the developer is signed out.

4. Sign in as `PoeWinLive`, open a terminal in each `%USERPROFILE%\poe-live\<target>` and run the following command, substituting the actual target name. Answer the one-time Remote Control enable prompt. Close the interactive command after approval.

```powershell
claude remote-control --spawn worktree --capacity 3 --name poe-alpha
```

5. After approval, stop and start `PoeWin-Live` from elevated PowerShell. A session in `needs_setup` waits for this operator action. Other exits enter `backoff`: restart delays begin at 2, 4, 8, 16 and 32 seconds. At five restarts in ten minutes, the next attempt waits until the oldest restart leaves the window. Task Scheduler can retry a failed supervisor three times at one-minute intervals. Re-enrollment and uninstall stop the owned Live task and wait for it to leave Running before modifying the enrollment. User-owned clones, login and preferences stay in the profile.

If re-enrollment fails during credential or clone checks, the previous configuration remains active on disk, but its task may stay stopped until manually started or the next reboot. Correct the reported failure and rerun enrollment. To resume the previous selection, first verify that its original clone origins, credentials policy and dedicated identity are still valid, then run `Start-ScheduledTask -TaskPath '\' -TaskName PoeWin-Live` from elevated PowerShell.

### Private repositories and publication

Poe never supplies a GitHub credential to the live account. Public repositories clone anonymously. For a private repository, transfer a full Git bundle from a trusted checkout. As the live user, clone the bundle into the expected directory and set the canonical origin before running enrollment. For example:

```powershell
git clone D:\transfer\alpha.bundle "$env:USERPROFILE\poe-live\alpha"
git -C "$env:USERPROFILE\poe-live\alpha" remote set-url origin https://github.com/OWNER/REPOSITORY.git
```

Enrollment checks the full clone, repository root and origin. It refuses a GitHub credential returned by GCM and any lookup failure it cannot identify as an empty, non-interactive store. The live account cannot read the coordinator's publishing credentials or state. The check covers Git Credential Manager only, at enrollment. Git’s file-based credential store, SSH keys and URL rewrites, a separate push URL, GitHub CLI login, credential helpers other than GCM, and environment tokens are outside its scope. Keep the dedicated profile free of these credentials. A bundle-seeded private clone has no authenticated fetch after enrollment. Supply a refreshed bundle from a trusted checkout when it needs new objects. Poe installs no plugins, hooks, MCP servers or chat integrations in this profile. The WhatsApp chat account is separate.

### What health reads

The supervisor holds a kill-on-close Windows Job Object for each CLI and its descendants. It uses a private Windows pseudoconsole so the CLI gets real terminal handles in its scheduled logon session. It checks terminal output for consent or workspace-trust prompts during the first minute. It continues draining the terminal for the life of the process. It publishes fixed status values, restart counts and exit codes in `%ProgramData%\PoeWin\live-status.json`. The live SID can modify this one file. The coordinator checks its schema, size, configured target names and five-minute freshness, allowing up to five seconds of future clock skew. Stale, absent or invalid status reads as stopped. The Health task sends alerts when a running repo stops or enters backoff or setup, and when it recovers. A first observation of `needs_setup` or a transition from backoff into setup also alerts. Uninstall removes the owned heartbeat file and retains the protected directory for reinstall.

Run `tests/WindowsLive.ps1 -Payload <published-win-x64> -StubPayload <published-test-stubs>` on a disposable Windows machine with offline, on-demand pilot tasks. The fixture exercises Task Scheduler, the ordinary SID, terminal handles, restart reporting and descendant cleanup without contacting any provider.


## Real-client Windows 11 pilot

Record the Windows build, installed Claude CLI version, and pass or fail for each check. Use a disposable repo and the dedicated Live account. Keep transcripts and credentials out of the evidence.

- Enroll a clean clone. Verify that the installed Claude client recognizes the project trust entry in `.claude.json`. With Remote Control approval outstanding, check whether the actual prompt is detected through the scheduled pseudoconsole within one minute and the dashboard reports `needs_setup`. Complete consent interactively, restart the task and open the expected session from the operator’s Claude app.
- Keep the session open past one minute. Confirm ordinary session output containing the words “enable remote control?” leaves the session running. Check a slow startup too. If the client displays its first consent prompt after one minute, the dashboard can still show `running` while the session awaits approval. Record the observed timing and verify the session is usable in the app after interactive approval.
- With Internet access temporarily unavailable, start the Live task and record whether this CLI exits or waits. Restore the connection after ten minutes and confirm the session becomes usable from the app without a manual task restart. If the CLI exits repeatedly, verify the heartbeat stays in `backoff` through the retry window and then recovers.
- Re-enroll with a different target while Live is running. Confirm the old CLI tree exits and the new target alone appears in the heartbeat and the app. Sign out, then reboot the disposable Windows 11 machine and confirm the selected session returns. Uninstall while it is running and confirm the task and session processes exit.
