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

5. From elevated PowerShell, stop and restart `PoeWin-Live` after approval. A `needs_setup` status means the CLI still requires that account's trust or enablement. A repeatedly exiting CLI backs off after 2, 4, 8, 16 and 32 seconds, then stops after five restarts within ten minutes. Inspect the clone and login as the live user before restarting the task. Stop the task before reconfiguring or uninstalling. User-owned clones, login and preferences remain in the profile.

### Private repositories and publication

Poe never supplies a GitHub credential to the live account. Public repositories clone anonymously. For a private repository, transfer a full Git bundle from a trusted checkout. As the live user, clone the bundle into the expected directory and set the canonical origin before running enrollment. For example:

```powershell
git clone D:\transfer\alpha.bundle "$env:USERPROFILE\poe-live\alpha"
git -C "$env:USERPROFILE\poe-live\alpha" remote set-url origin https://github.com/OWNER/REPOSITORY.git
```

Enrollment checks the full clone, repository root and origin. It refuses a GitHub credential returned by GCM and any lookup failure it cannot identify as an empty, non-interactive store. The live account cannot read the coordinator's publishing credentials or state. The actor running Git in that profile controls any credentials subsequently configured by the operator. Poe installs no plugins, hooks, MCP servers or chat integrations in this profile. The WhatsApp chat account is separate.

### What health reads

The supervisor holds a kill-on-close Windows Job Object for each CLI and its descendants. It uses a private Windows pseudoconsole so the CLI gets real terminal handles in its scheduled logon session. It examines terminal output only for setup prompts, then discards it. It publishes fixed status values, restart counts and exit codes in `%ProgramData%\PoeWin\live-status.json`. The live SID can modify this one file. The coordinator checks its schema, size, configured target names and five-minute freshness. Stale, absent or invalid status reads as stopped. The Health task sends alerts when a running repo stops or enters backoff or setup, and when it recovers.

Run `tests/WindowsLive.ps1 -Payload <published-win-x64> -StubPayload <published-test-stubs>` on a disposable Windows machine with offline, on-demand pilot tasks. The fixture exercises Task Scheduler, the ordinary SID, terminal handles, restart reporting and descendant cleanup without contacting any provider.
