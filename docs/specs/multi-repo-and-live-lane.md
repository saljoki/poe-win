# Spec: multiple target repos and an interactive live lane

Status: ready for a builder. Owner: Ata. Architect: Claude. PR reviewer: Gemini 4 Neon. Builder: Codex.
Contract: `docs/spec.md` still wins. If this spec and the code disagree, this spec wins for the parts it covers. If something is ambiguous, pick the simplest reading and list it in the PR description.

This is item 8 of the Linux-parity plan. Build it as **two PRs**: Part A first, then Part B on top of it. Each must keep every existing portable test green and add its own.

Linux references (repo `saljoki/poe`, branch `spec/v1`):
- `docs/spec.md` §4.1: `POE_REPOS`, `POE_LIVE_REPOS`, `POE_MAX_BUILDS_PER_RUN`.
- §7.1 step 4: picking work across repos.
- §9: the live lane.
- §10: the Live view.

---

## Part A: multiple target repositories

### A1. Configuration
- Replace the single `state/target.json` with `state/targets/<name>.json`. Each file is one `Target` with the current schema: `Repository`, `Base`, `EditRoots`, `TestExe`, `TestArgs`, `SetupExe`, `SetupArgs`, `MaxDiffLines`.
  - `<name>` must match `^[a-z0-9][a-z0-9-]{0,40}$`.
  - Each `Repository` must be unique, compared case-insensitively.
- **Migration:** if `state/target.json` exists and `state/targets/` does not, the coordinator treats it as `targets/default.json`. The installer moves it on the next `Enable-Overnight.ps1` run. Never delete it silently; leave `target.json.migrated` behind.
- `Enable-Overnight.ps1` accepts `-TargetFile` (repeatable) **or** `-TargetDir <folder of *.json>`.
  - It validates every file with the existing rules: known fields, `.exe` paths, the `MaxDiffLines` range.
  - It refuses duplicate repositories.
  - It writes all the files atomically: a temp folder, then a rename.
  - It refuses more than 8 targets.
- **Publisher token:** one fine-grained GitHub token covering **all** listed repositories, with Contents and Pull requests set to read/write. Document this.
  - At startup, the coordinator calls `GET /repos/{owner}/{repo}` for each target.
  - If a target is inaccessible, skip that target for the night, alert via Telegram, and record a health issue. The other targets still run.

### A2. Scheduling
- One overnight activation still processes at most **4 units in total**, across all targets. Add `MaxUnitsPerRun` to a new `state/overnight.json` (1-16, default 4) instead of hard-coding it.
- Each unit is chosen globally with this priority:
  1. Publication reconciliation (`building` with `PublishIntent`) in any repo.
  2. A review in any repo, oldest `Updated` first.
  3. Plan-decision application. This runs for **every** target at the start of each unit, so a click is honoured even when that repo gets no unit.
  4. Planning or building: across all targets, `revise` first, then `ready`. Order by priority, then `Created`, then repository name, then spec path.
- A provider stop (`ProviderStop`) blocks that provider for **all** targets, as it does today.
- The `PAUSE` and hard-pause files stop all targets.
- Keep `Pipeline` per target and add a thin `Coordinator` over them. Do not merge the per-target logic.
  - The queue is already keyed `repo:spec`. Keep it.
  - Because the key omits the owner, two targets whose repo names collide (`alice/app` and `bob/app`) must be **refused** at configuration time. Note this ambiguity in the PR.

### A3. Visibility
- The overview export and the dashboard show the repository on every queue card, run row and Needs-you item.
- Add a repo filter to the Runs view.
- The triage digest groups entries by repository.

### A4. Tests (portable)
- Two fake repos in one state directory:
  - their units interleave by the priority rules above;
  - a review in repo B runs before a build in repo A;
  - the 4-unit cap holds across repos;
  - an inaccessible target is skipped and the other proceeds;
  - a colliding repo name is refused;
  - migration from `target.json` works.
- Extend `tests/WindowsOvernight.ps1` with a second offline target, so the native drill covers two.

---

## Part B: interactive live lane (Remote Control)

Goal (Linux §9): Ata can start and steer Claude Code sessions on the box from the Claude app or claude.ai/code, without SSH.

### B1. Identity and isolation
- Use a **dedicated ordinary local account**, `PoeWinLive`.
  - It is a non-administrator and is distinct from the worker, author, reviewer and operator accounts. Extend `Assert-PoeRoles` so it is checked as distinct.
  - Its Claude CLI login is its own, done once interactively by Ata.
- The live account gets **no Poe publishing token** and no access to `Program Files\PoeWin\state`.
  - Its clones live under its own profile: `%USERPROFILE%\poe-live\<target-name>`, each a full `git clone` of the target repo.
  - Any push from a live session uses credentials Ata sets up for that account himself, and is out of Poe's control. Document this plainly.
- No plugins, hooks or MCP servers are installed by Poe for this account. Ata may add his own.

### B2. Supervisor
- `install/Enable-LiveLane.ps1 -Live (Get-Credential) -Repos <target names>` does the following:
  - Creates the clones, owned by the live account.
  - Pre-trusts each folder in the live account's `.claude.json`, using the same mechanism as the Linux installer (§9, "pre-trusts each live directory").
  - Registers the `PoeWin-Live` scheduled task. It runs as the live account at startup, whether or not anyone is signed in, with a password logon type and `MultipleInstances IgnoreNew`.
- The task runs `PoeWin.exe live` as the live account. It must:
  - start one `claude.exe remote-control --spawn worktree --capacity 3 --name poe-<target>` per configured repo, in its clone, inside a kill-on-close Job Object (reuse `WindowsJob`);
  - restart an exited child at most five times per repository in a rolling ten-minute window. When the budget is full, report `backoff` and retry as soon as the oldest restart leaves the window. Write `state`-independent status (see B3);
  - stay in the foreground, so Task Scheduler owns the tree, and exit cleanly when the task is stopped.
- First run needs a TTY. `claude remote-control` asks "Enable Remote Control?" once.
  - Document a one-time step: sign in as `PoeWinLive`, run the command in each clone, and answer yes.
  - The supervisor must detect the "Workspace not trusted" or enable-prompt exit and report it as `needs_setup`, not loop on it.

### B3. Status, health and alerts
- `PoeWin.exe live` writes `%ProgramData%\PoeWin\live-status.json` (`{updated, repos:{<name>:{state:"running|backoff|needs_setup|stopped", restarts, last_exit}}}`). The live account can write that file, and SYSTEM can read it.
  - The installer creates the folder with an ACL that gives the live account Modify on that one file only.
  - The coordinator treats the file's content as untrusted and validates it with a strict schema.
- Health reads `live-status.json`. It reports `live` in `health.json` and alerts on change (`running` → `backoff` or `needs_setup`, and recovery).
  - A missing or stale file, older than 5 minutes, reads as `stopped`.
- The dashboard Health strip shows each live repo's state.
- **No pane capture** (Linux `/api/live`) in v1: there is no tmux on Windows. The Claude app shows the session itself.

### B4. Tests
- **Portable:** the backoff schedule (5 in 10 minutes), `needs_setup` detection from stub output, the status-file schema validation (an oversize or malformed file is rejected), and the health transitions.
- **Native drill:** extend `tests/WindowsOvernight.ps1`, or add `tests/WindowsLive.ps1`, to run `PoeWin.exe live` with a stub `claude.exe` that exits twice and then stays up. Assert the restart count, kill-on-close when the task stops, and the status file.

---

## Decisions (Ata delegated these to Claude, 2026-11-27)
1. **Live sessions get no push credentials in v1.** Poe installs no token or git credential for `PoeWinLive`, and the installer refuses to run if one is configured for github.com in that account's Git Credential Manager (`git credential-manager get` returns nothing). Work from a live session reaches GitHub only through Ata. A later item may add a "publish via coordinator" queue command that reuses the secret scan, edit-root checks and draft-PR path. This is the Windows equivalent of Linux's `poe-github` helper, not built here.
2. **One live account for all repos.** Each repo gets its own clone and its own Remote Control session under that account.
3. **No Telegram chat window on Windows v1.** It needs a plugin, which conflicts with the clean-profile rule. Telegram stays alert-only.

## Acceptance
- Every existing test passes, the new portable tests pass, and the PowerShell scripts parse.
- Each PR description lists the checks that actually ran, and the Windows-only parts that did not.
- Gemini 4 Neon reviews the Part A and Part B PRs. Part B also requires an independent Fable review and a security review because it adds a new account and a long-running process.
