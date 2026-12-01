# Overnight build and review

Configure one dedicated Windows 11 Pro machine after completing the native fixture and lifecycle drills. Use a low-risk repository for the first pilot. Source from that repository is sent to the configured Codex and Claude accounts. Poe uses their native subscription logins.

1. Sign in to separate, ordinary local Windows accounts for the author and reviewer. Install the native Codex and Claude executables and complete the provider login as each respective user. Start with clean CLI profiles, without plugins, hooks, custom MCP servers or API keys. Confirm each CLI works in its own profile. The author command requires support for disabling the shell tool; the reviewer requires an empty tool and MCP configuration.
2. As administrator, publish and install Poe as described in the README. Prepare a repository-scoped GitHub token with Contents and Pull requests read/write. Protect the default branch, require a human merge, and keep secrets out of target repositories. Poe publishes draft PRs to version-specific poe/ branches.
3. Save an administrator-controlled target file. EditRoots names allowed files or directories. The optional `SetupExe` and `SetupArgs` run first in the same candidate snapshot, for example `npm ci`. Both executables must be fully qualified `.exe` paths. `.cmd` and `.bat` shims are refused, so no command interpreter parses the arguments. Setup gets its own 15-minute budget on top of the test's 15 minutes. Running over that budget counts as a failed test. A setup failure counts as a failed test, and its output goes to the next attempt. Setup and test both run as the restricted worker, with package caches and temp redirected into the scratch tree. Neither is cut off from the network on Windows, so keep repository tests offline yourself. Select a real installed test executable and its arguments. Repository tests execute as the restricted worker.

```json
{
  "Repository": "OWNER/PROJECT",
  "Base": "main",
  "EditRoots": ["src", "tests"],
  "TestExe": "C:\\Program Files\\dotnet\\dotnet.exe",
  "TestArgs": ["test"],
  "SetupExe": "C:\\Program Files\\nodejs\\node.exe",
  "SetupArgs": ["C:\\Program Files\\nodejs\\node_modules\\npm\\bin\\npm-cli.js", "ci"]
}
```

```powershell
.\install\Enable-Overnight.ps1 -TargetFile .\target.json `
    -Author (Get-Credential -Message 'Windows author account') `
    -Reviewer (Get-Credential -Message 'Windows reviewer account') `
    -CodexExe 'C:\Tools\codex.exe' -ClaudeExe 'C:\Tools\claude.exe' `
    -GitHubToken (Read-Host 'Repository-scoped GitHub token' -AsSecureString)
Start-ScheduledTask PoeWin-Overnight
```

Task Scheduler stores the two agent logons and can start them after sign-out. The GitHub token is machine-DPAPI protected under the supervisor ACL. The agent tasks use separate named pipes with local SID authorization. They receive project text and return edits or a verdict. The coordinator builds immutable Git blobs through the GitHub API. Only the restricted worker executes the configured test against the candidate snapshot. No Git hooks or repository scripts execute with publication authority.

A ready spec is a Markdown file under specs/ with YAML front matter containing `poe: ready`. Add `poe-plan: required` to the front matter to require plan approval. Poe then asks the author for a plan first and waits in `awaiting_plan`. Approve the displayed plan, or request changes with a note (required, up to 4000 characters), from the operator console. From the administrator console, use `PoeWin.exe queue OWNER/PROJECT specs/x.md approve-plan <digest>`, or `reject-plan <digest> <note words>`. The approved plan goes to the author with the build. Console decisions take effect on the next activation. A decision made while the entry is held is discarded, so decide again after resuming. Each nightly activation processes up to four build or review units. A failed PR creation leaves the tested commit in queue.json. The next activation looks up the branch and PR before retrying. Review verifies the open PR head before accepting the verdict. Changes cycle back to the author with the review reason. The operator may request another revision with the local queue command.

This version targets small repositories of regular files (256 files and 2 MiB total). It refuses symlinks, submodules, ambiguous Windows paths, hidden-path edits and changes to the specifications. When a spec is edited while its PR is open, the new version gets a new branch. Once its PR exists, the old PR is closed with a "Superseded by #N" comment. A change larger than `MaxDiffLines` (default 1500 inserted plus deleted lines; optional in target.json) gets the `poe-too-big` label. A `block` verdict adds `poe-hold`. After two failed reviews (invalid output or agent failure, not a moved head or a pause), the entry goes to you instead of retrying forever. The verdict is stored locally and posted as a head-pinned GitHub COMMENT review. The publisher reconciles its own matching review before retrying after a lost response; merge authority stays with the operator. Upgrade the optional tasks by rerunning Enable-Overnight with the matching trusted payload. Uninstall removes the tasks and publishing secret; the operator owns provider accounts and their login profiles.

For Telegram alerts, run `.\install\Enable-Telegram.ps1 -BotToken (Read-Host -AsSecureString 'Bot token') -ChatId <id>` as administrator. The token is machine-DPAPI protected in the SYSTEM/Administrators-only state directory, and the script sends a test message. Any process that can read that file on this machine can decrypt it, so the folder's permissions are the real protection. Poe sends an alert when a plan is ready, approved or rejected, when a review needs you, when a build or plan reaches its attempt limit, when credential-like content is refused, on a sign-in or usage-limit stop, and with each triage digest. Alerts carry only Poe's own text, spec paths and PR links, never plan or agent text. A failed alert never stops a job. `-Disable` removes the token. The health task (every 10 minutes, even while paused) records reachability of GitHub, Anthropic, OpenAI and Telegram, mains power and battery, usage-limit expiry, sign-in state, and the CLI versions read from each binary's version resource, so no CLI runs as SYSTEM. It sends an alert only on a change: power lost or restored, a check failing twice in a row and its recovery, disk under 10 GB, or a new health issue. A native CLI authentication failure preserves the queue entry for retry and appears in health and triage. Sign in again as the affected account, then run `PoeWin.exe login-restored codex` or `PoeWin.exe login-restored claude` from the administrator console. A detected subscription limit defers that provider for one hour. The `poe-hold` and `poe-revise` PR labels and authorized collaborator comments feed subsequent runs. Hold and closure are rechecked before updating an existing remote ref. GitHub ref changes and PR labels use separate API calls, so changes made simultaneously by an operator can still race a write.

The Windows Actions job installs disposable local users and runs the scheduler and pipe integration with local CLI stubs and an in-process GitHub service. Pull requests run portable checks on Linux. Dispatch the native fixture manually from main once the feature set is complete. From main, a manual dispatch may select a clean, ephemeral x64 Windows 11 runner labelled `poe-win11-disposable`. Run that runner service as a local administrator on the test VM. The drill uses on-demand tasks, dummy credentials and local fixtures. Sign-out and reboot evidence uses the separate release drill.

[WhatsApp setup](whatsapp.md) adds a separate creator-only chat and send-only operator alerts. It can operate alongside Telegram or on its own.

Each selected author, reviewer or WhatsApp chat SID must be an ordinary local account. During enrollment Poe verifies a password batch logon and, if needed, adds the single `SeBatchLogonRight` directly to that SID. A deny assignment or governing Group Policy stops enrollment. Poe leaves deny rules and group memberships intact. Removal releases only grants recorded in protected state. The operator retains ownership of these accounts and their existing rights.
