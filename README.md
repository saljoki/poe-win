# Poe for Windows

Poe runs scheduled build and review work on a single developer's Windows machine. The initial target is Windows 11 Pro x64 on NTFS. The native pilot runs a local fixture with a child process, records the result in a Poe-compatible ledger, and presents the most recent runs to the operator.

Start with the [Windows contract](docs/spec.md). Run installer and lifecycle drills in a disposable Windows VM before using a developer workstation.

## Run the pilot

Use a disposable Windows 11 Pro x64 machine with the x64 .NET 10 SDK. From the checkout, build and run the portable state tests in an ordinary PowerShell window. The SDK is needed only to build: the published payload is a single self-contained `PoeWin.exe`, so the target box needs no installed .NET runtime.

```powershell
dotnet run --project tests/PoeWin.Tests -c Release
dotnet publish src/PoeWin -c Release -r win-x64 -o out
```

In an elevated, 64-bit Windows PowerShell window, run the lifecycle drill on a clean VM. It registers real scheduled tasks and a local worker, exercises them with an offline fixture, and removes the tasks and worker. It retains the ledger and dashboard for inspection.

```powershell
.\tests\WindowsPilot.ps1 -Payload .\out
```

### Run the drills in Windows Sandbox

On Windows 11 Pro you can run the drills without a separate VM. Enable **Windows Sandbox** in Windows Features, then run the following in an ordinary PowerShell window from the checkout:

```powershell
.\tests\New-SandboxDrill.ps1            # -Drill Pilot | Overnight | All (default)
```

It publishes self-contained payloads, then launches a throwaway Sandbox with networking disabled. The Sandbox runs the task-ownership, pilot lifecycle and offline overnight drills. Evidence goes to `%USERPROFILE%\PoeWin-sandbox-evidence\<timestamp>\out` (`result.json`, `transcript.txt`), outside the checkout. Closing the Sandbox discards everything that was installed. The Sandbox can't sign out or keep state across a reboot, so sign-out and reboot evidence still needs `tests/Windows11Release.ps1` on a Hyper-V VM.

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

For sign-out evidence, leave a daily trigger due in the test window, record the current run IDs, sign out and sign back in after the trigger. Confirm a new completed ID and compare its timestamps with the Task Scheduler operational log. For reboot evidence, set the protected duration file to 60 seconds, trigger the fixture, and reboot the disposable VM once its child is running. After boot, confirm one interrupted row for that ID and a subsequent successful scheduled run. Retain the OS edition/build and evidence with the release. Restore the duration to 3 seconds afterward.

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

A pending publication survives recovery. Reconcile its branch and tested head with the remote before submitting a receipt. These commands record operator-supplied evidence. Autonomous provider execution and credentialed publication require separate integration.

Health updates the protected health.json every ten minutes, including during pauses. The morning triage task writes triage.txt with pending publications and entries awaiting operator action. It also records network reachability, power, usage limits and CLI versions, and sends Telegram alerts on changes (see docs/overnight.md). An alert that fails while Telegram is unreachable is not retried.

## Overnight and remote operation

Configure the [overnight pipeline](docs/overnight.md) after the native release drills. The [operator guide](docs/operator.md) covers the certificate-authenticated tailnet dashboard, run controls, optional interactive SSH and local recovery.

The [live lane guide](docs/live.md) covers independent, signed-out Claude Remote Control sessions in full repository clones under the dedicated PoeWinLive account.
