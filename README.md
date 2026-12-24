# Poe for Windows

Poe runs scheduled build and review work on a single developer's Windows machine. The initial target is Windows 11 Pro x64 on NTFS. The native pilot runs a local fixture with a child process, records the result in a Poe-compatible ledger, and presents the most recent runs to the operator.

Start with the [Windows contract](docs/spec.md). Run installer and lifecycle drills in a disposable Windows VM before using a developer workstation.

## Run the pilot

Use a disposable Windows 11 Pro x64 machine with the x64 .NET 10 SDK. From the checkout, build and run the portable state tests in an ordinary PowerShell window. The SDK is needed only to build: the published payload is a single self-contained `PoeWin.exe`, so the target box needs no installed .NET runtime.

```powershell
dotnet run --project tests/PoeWin.Tests -c Release
dotnet publish src/PoeWin -c Release -r win-x64 -p:NuGetLockFilePath=obj/pilot.packages.lock.json -o out
dotnet publish tests/PoeWin.Tests -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:NuGetLockFilePath=obj/stubs.packages.lock.json -o out/stubs
```

The second publish builds the offline test helper in `out/stubs`. Only the supervisor is installed. The Windows restore files stay under `obj` to preserve the checked-in package locks.

From the checkout in an elevated, 64-bit Windows PowerShell window, run the lifecycle drill on a clean VM. It registers real scheduled tasks and a local worker, exercises them with an offline fixture, and removes the tasks and worker. It retains the ledger and dashboard for inspection.

```powershell
.\tests\WindowsPilot.ps1 -Payload .\out -StubPayload .\out\stubs
```

### Run the drills in Windows Sandbox

On Windows 11 Pro x64, enable **Windows Sandbox** in Windows Features and install the x64 .NET 10 SDK on the host. Run the following from the checkout in an ordinary PowerShell window.

```powershell
.\tests\New-SandboxDrill.ps1 -Drill All
```

The host publishes the supervisor and test executables before launching a disposable Sandbox with networking disabled. To prepare the payload and configuration without launching Windows Sandbox, add `-NoLaunch`. Select an individual lane with `-Drill Pilot`, `Overnight`, `WhatsApp` or `Live`. Every selection checks task ownership first.

| Lane | What the offline drill exercises |
| --- | --- |
| Pilot | Fresh install and rerun, SYSTEM supervisor, worker access, descendant cancellation, interrupted-run recovery and uninstall with the ledger retained. |
| Overnight | Separate author and reviewer logons, named pipes, restricted setup and testing, and draft publication and review against a fake repository service. |
| WhatsApp | Scheduled chat account, private console, denial of access to the worker credential and permission to write chat status. |
| Live | Live task under its own account, stub Remote Control process restarts, status updates and descendant termination when the task stops. |

`All` runs the lanes in table order and stops on the first failure. The fixture installs its pilot tasks on demand, so daily work and periodic health probes stay idle. No live service credentials are needed. The host writes results under `%USERPROFILE%\PoeWin-sandbox-evidence\<timestamp>\out`. Inspect `result.json` for the recorded OS build, payload hash and per-stage result, and `transcript.txt` for the PowerShell transcript.

Keep the separate upgrade, sign-out and reboot evidence from `tests/Windows11Release.ps1` on a disposable Windows 11 Pro VM with two distinct trusted payloads. A real WhatsApp message and Claude Remote Control enrollment also require an operator pilot. Pull requests run portable checks on Linux. To test an integration branch before merging it, manually dispatch the GitHub Actions native workflow and select the hosted `windows-2025` runner. The disposable self-hosted `poe-win11-disposable` runner accepts manual dispatches from `main` only. Both run the same offline lane order.

For a persistent pilot, install it on a clean VM using the following command. A rerun with the same payload keeps the worker SID, credentials and ledger. To upgrade, run the installer with a newly published payload while the fixture is idle. To roll back, rerun it with a previous trusted payload from the same installer generation. This installer generation accepts only the single-file payload and refuses older framework-dependent payloads. The reporting installer requires a payload that supports both health and triage.

```powershell
.\install\Install.ps1 -Payload .\out
Start-ScheduledTask -TaskName PoeWin-Fixture
```

The build runs daily at 01:00 local time. An additional startup task reconciles interrupted runs. Inspect the ledger from an elevated console and copy the static dashboard to your profile to open it in your ordinary browser.

```powershell
$root = Join-Path $env:ProgramFiles 'PoeWin'
$state = Join-Path $root 'state'
Get-Content "$state\ledger.jsonl" -Tail 5
Copy-Item "$state\dashboard.html" "$env:USERPROFILE\PoeWin-dashboard.html"
$runner = Join-Path (Join-Path $root ([IO.File]::ReadAllText("$state\version"))) 'PoeWin.exe'
& $runner cancel
```

### Prove sign-out and reboot on Windows 11 Pro

Start with a fresh disposable Windows 11 Pro x64 VM on NTFS, an interactive administrator logon, and the previous and current compatible payloads in separate directories. Keep the VM on an isolated network and retain the TerminalServices LocalSessionManager operational log. Use elevated 64-bit Windows PowerShell for each phase.

1. Run `.\tests\Windows11Release.ps1 -Phase Prepare -PreviousPayload .\previous -Payload .\out`. It verifies upgrade and rollback, then schedules a fixture three minutes ahead.
2. Sign out of that account before the printed trigger time. Sign back in after the fixture completes. Run `.\tests\Windows11Release.ps1 -Phase ArmReboot -RestartDisposableVM`. It checks the sign-out events, starts a long-running fixture and restarts the VM.
3. After boot, run `.\tests\Windows11Release.ps1 -Phase Verify`. It checks that startup recovered the interrupted run exactly once and that a new fixture completes. Export `%ProgramFiles%\PoeWin\state\release-proof.json` before discarding the VM.

Run `install/Uninstall.ps1` from elevated PowerShell once jobs are idle. It removes the tasks, dedicated worker and encrypted password. It retains state and versioned files. The administrator can discard the disposable VM after exporting evidence.

The pilot runs its bundled fixture under a dedicated local Windows account and a registered least-privileged AppContainer. The launcher grants one Windows capability, `registryRead`, so build tools can start their own child processes. Before resuming the worker it verifies its identity, exact capability and Job Object, and makes the package's private registry read-only. The package directory under the worker profile holds the writable workspace. The fixture checks access to the ledger, the worker credential and a file writable by the ordinary account. This installer generation requires a payload with the worker-package command. Its unattended launcher is under native validation. Run it on a disposable machine until the Pilot and Overnight drills both pass.

The installer refuses an existing task without this installation's ownership tag. For an upgrade from an early, untagged pilot, inspect the task actions first and remove only the old Poe tasks before reinstalling.

## Queue and local reports

The trusted coordinator can persist a tested build head before publication and reconcile the existing PR after restart. The queue interface accepts an owner/repo, a relative spec path and an operation. For example, in an elevated console:

```powershell
& $runner queue example/demo specs/demo.md ready $specCommit
& $runner queue example/demo specs/demo.md claim $runId
& $runner queue example/demo specs/demo.md tested $runId poe/demo $testedHead
# After checking the remote's branch, head and PR number:
& $runner queue example/demo specs/demo.md published $runId poe/demo $testedHead 12
& $runner queue example/demo specs/demo.md verdict $testedHead approve
```

These manual commands record evidence supplied by the operator. When the overnight pipeline is enabled, the coordinator runs the author and reviewer under their own accounts and reconciles pending publications against the remote branch and tested head before retrying.

Health updates the protected health.json every ten minutes, including during pauses. The morning triage task writes triage.txt with pending publications and entries awaiting operator action. It also records network reachability, power, usage limits and CLI versions, and sends alerts through the configured Telegram and WhatsApp channels.

## Overnight and remote operation

Configure the [overnight pipeline](docs/overnight.md) after the native release drills. The [operator guide](docs/operator.md) covers the certificate-authenticated tailnet dashboard, run controls, optional interactive SSH and local recovery.

The [WhatsApp guide](docs/whatsapp.md) covers creator-only chat, the dedicated chat account and outbound operator alerts.

The [live lane guide](docs/live.md) covers independent, signed-out Claude Remote Control sessions in full repository clones under the dedicated PoeWinLive account.

On an explicitly dispatched native run, choose a single offline drill to diagnose a failed lane on a fresh runner. The default **All** runs the complete sequence.

## Collaboration Rooms pilot

A separate, opt-in `PoeWin.exe rooms` process serves the Rooms dashboard over authenticated loopback HTTPS. Its two read-only synthetic participants can complete a roundtable offline. The existing scheduled jobs continue to use their own state and commands. See the [pilot setup, rollback and release gates](docs/collaboration/release.md).

The live pilot puts the official Claude Code and Codex clients in two dedicated seat accounts. Its operator path, from installing the pinned builds to the drill that checks the machine and records the first real turns, is in [release.md: Live pilot](docs/collaboration/release.md#live-pilot-the-operators-path-revision-3-pr-3b-2). It has run only against stand-ins in CI, never against a real client.
