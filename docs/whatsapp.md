# WhatsApp chat and alerts

This optional integration follows the WhatsApp Agent Platform protocol in [Linux Poe PR 27](https://github.com/Saljoki/poe/pull/27), revision `bab7d7c`. It uses one creator-only WhatsApp agent for chat and outbound operator alerts. Meta processes agent messages in clear and retains updates for up to 30 days. Enabling this sends chat text to the Claude subscription for the chat account.

## Enable on the pilot

1. Create an ordinary local account named **PoeWinChat**. Sign in to it once, use a clean Claude profile, and sign in to the official Claude CLI with the native subscription. Leave Git credentials, API keys, plugins, hooks and other MCP servers out of this profile. Install trusted x64 Node 22+ and a Claude executable supporting development channels. Confirm the development-channel flag on the installed version.
2. Create your private WhatsApp agent in WhatsApp Settings → Agents. Save its key in a password manager. From an administrator PowerShell in the trusted checkout, run the example below. The installer protects the key with machine DPAPI and a directory readable by SYSTEM, administrators and the dedicated chat identity. It registers a limited startup task. After an upgrade rerun this installer with the matching trusted checkout.
3. For first-run trust and consent, stop the scheduled task, sign in as PoeWinChat and start the command below from the installed chat directory. Accept the workspace trust and channel prompts in person. Exit that session, then start the scheduled task as administrator. Verify a message arrives and receives a reply before relying on alerts. The status file records the creator only after Meta accepts the read receipt; before then the notifier has no recipient.

~~~powershell
.\install\Enable-WhatsApp.ps1 -Chat (Get-Credential "$env:COMPUTERNAME\PoeWinChat") `
  -ClaudeExe 'C:\Tools\claude.exe' -NodeExe 'C:\Program Files\nodejs\node.exe' `
  -AgentKey (Read-Host 'Agent key' -AsSecureString)
~~~

From a Command Prompt as PoeWinChat for the interactive enrollment, substitute the same Claude executable used at installation.

~~~bat
cd /d "%ProgramFiles%\PoeWin\whatsapp"
C:\Tools\claude.exe --setting-sources "" --strict-mcp-config --mcp-config mcp.json --tools mcp__whatsapp__send --allowedTools mcp__whatsapp__send --disable-slash-commands --dangerously-load-development-channels server:whatsapp
~~~

The scheduled task opens its own Windows console inside a kill-on-close Job Object. When the Claude process exits on its own, Task Scheduler retries up to five times, two minutes apart. In Task Scheduler history, result 1067 can mean the conversation ended normally while the chat lane was supposed to stay online. Other process failure codes are retained. Use `Stop-ScheduledTask PoeWin-WhatsApp` to stop the lane deliberately. The channel can reply to the verified creator. It has no repository checkout or Poe publishing credential. One poller holds an OS file lock, advances a durable offset, ignores old messages, and records fixed health indicators. Code executing as PoeWinChat is trusted with its own conversation and WhatsApp credential. Keep that account dedicated. The supervisor treats its status file as untrusted.

Telegram and WhatsApp alerts are independent. An unreachable channel cannot prevent the other from being attempted. Rotate a key by stopping the task and running the installer again. A new key starts a fresh cursor and needs a fresh creator message. Disable with `Stop-ScheduledTask PoeWin-WhatsApp` followed by `.\install\Enable-WhatsApp.ps1 -Disable`. Revoke the old key at Meta. Windows operator sign-out, real Claude consent and actual delivery require a pilot with the operator's accounts.
