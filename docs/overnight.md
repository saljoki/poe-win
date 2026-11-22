# Overnight build and review

Configure one dedicated Windows 11 Pro machine after completing the native fixture and lifecycle drills. Use a low-risk repository for the first pilot. Source from that repository is sent to the configured Codex and Claude accounts. Poe uses their native subscription logins.

1. Sign in to separate, ordinary local Windows accounts for the author and reviewer. Install the native Codex and Claude executables and complete the provider login as each respective user. Start with clean CLI profiles, without plugins, hooks, custom MCP servers or API keys. Confirm each CLI works in its own profile. The author command requires support for disabling the shell tool; the reviewer requires an empty tool and MCP configuration.
2. As administrator, publish and install Poe as described in the README. Prepare a repository-scoped GitHub token with Contents and Pull requests read/write. Protect the default branch, require a human merge, and keep secrets out of target repositories. Poe publishes draft PRs to version-specific poe/ branches.
3. Save an administrator-controlled target file. EditRoots names allowed files or directories. Select a real installed test executable and its arguments. Repository tests execute as the restricted worker.

```json
{
  "Repository": "OWNER/PROJECT",
  "Base": "main",
  "EditRoots": ["src", "tests"],
  "TestExe": "C:\\Program Files\\dotnet\\dotnet.exe",
  "TestArgs": ["test"]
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

A ready spec is a Markdown file under specs/ with YAML front matter containing `poe: ready`. Each nightly activation processes up to four build or review units. A failed PR creation leaves the tested commit in queue.json. The next activation looks up the branch and PR before retrying. Review verifies the open PR head before accepting the verdict. Changes cycle back to the author with the review reason. The operator may request another revision with the local queue command.

This version targets small repositories of regular files (256 files and 2 MiB total). It refuses symlinks, submodules, ambiguous Windows paths, hidden-path edits and changes to the specifications. A review verdict is stored locally. Upgrade the optional tasks by rerunning Enable-Overnight with the matching trusted payload. Uninstall removes the tasks and publishing secret; the operator owns provider accounts and their login profiles.
