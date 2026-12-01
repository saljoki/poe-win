#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Payload,[Parameter(Mandatory)][string]$StubPayload)
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot
$root=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
if (Get-ScheduledTask -TaskName 'PoeWin-OvernightDrill' -ErrorAction SilentlyContinue) { throw 'Drill task name is occupied.' }
$state=Join-Path $root state
if (Test-Path "$state\queue.json") { throw 'Requires disposable fixture machine with no prior workflow queue.' }
$fixtureUsers=@('PoeWinTestAuthor','PoeWinTestReview')
foreach ($name in $fixtureUsers) { if (Get-LocalUser -Name $name -ErrorAction SilentlyContinue) { throw "Fixture user exists: $name" } }
& "$repo\install\Install.ps1" -Payload $Payload -OnDemand
$users=@();$credentials=@();$taskCreated=$false
try {
    foreach ($name in $fixtureUsers) {
        $pass=ConvertTo-SecureString (([guid]::NewGuid().ToString('N'))+'aA1!') -AsPlainText -Force
        $users+=New-LocalUser -Name $name -Password $pass
        $credentials+=[PSCredential]::new("$env:COMPUTERNAME\$name",$pass)
    }
    $stub=Join-Path $root 'offline-stubs'
    [IO.Directory]::CreateDirectory($stub)|Out-Null
    Get-ChildItem -LiteralPath $StubPayload -File|Copy-Item -Destination $stub
    $exe=Join-Path $stub 'PoeWin.Tests.exe'
    # The test publishes and owns this executable. Model the operator's explicit
    # read/execute grant on an installed test tool and its dependencies.
    . (Join-Path $repo 'install/WorkerPackage.ps1')
    $registration=Get-Content -LiteralPath "$state\worker-package.json" -Raw | ConvertFrom-Json
    $package=[Security.Principal.SecurityIdentifier]$registration.PackageSid
    Grant-PoeWorkerRead $stub $package Traverse
    foreach ($inputFile in Get-ChildItem -LiteralPath $stub -File) {
        Grant-PoeWorkerRead $inputFile.FullName $package ReadAndExecute
    }
    $target=@{Repository='sample/demo';Base='main';EditRoots=@('src');TestExe=$exe;TestArgs=@('--native-test');SetupExe=$exe;SetupArgs=@('--native-setup')}
    [IO.File]::WriteAllText("$state\drill-target.json",($target|ConvertTo-Json))
    $target.Repository='sample/second'
    [IO.File]::WriteAllText("$state\drill-second.json",($target|ConvertTo-Json))
    & "$repo\install\Enable-Overnight.ps1" -OnDemand -TargetFile "$state\drill-target.json","$state\drill-second.json" -Author $credentials[0] -Reviewer $credentials[1] -CodexExe $exe -ClaudeExe $exe -GitHubToken (ConvertTo-SecureString 'offline-canary' -AsPlainText -Force)
    [IO.File]::WriteAllText("$state\drill-phase",'awaiting SYSTEM bootstrap')
    $script=@'
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Security
$homeDir=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
[IO.File]::WriteAllText("$homeDir\state\drill-phase",'SYSTEM bootstrap entered')
$bytes=[Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes("$homeDir\state\worker.dpapi"),$null,'LocalMachine')
try {
    [IO.File]::WriteAllText("$homeDir\state\drill-phase",'starting fixture coordinator')
    [Text.Encoding]::UTF8.GetString($bytes) | & "$homeDir\offline-stubs\PoeWin.Tests.exe" --native-overnight
    exit $LASTEXITCODE
}
finally { [Array]::Clear($bytes,0,$bytes.Length) }
'@
    [IO.File]::WriteAllText("$state\drill.ps1",$script)
    $action=New-ScheduledTaskAction -Execute (Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe') -Argument ('-NoProfile -NonInteractive -File "{0}\drill.ps1"' -f $state)
    Register-ScheduledTask -TaskName 'PoeWin-OvernightDrill' -Action $action -User SYSTEM -RunLevel Highest|Out-Null
    $taskCreated=$true
    $started=(Get-Date).AddSeconds(-1)
    Start-ScheduledTask 'PoeWin-OvernightDrill'
    $watch=[Diagnostics.Stopwatch]::StartNew()
    $lastProgress=''
    do {
        Start-Sleep -Seconds 1
        $phase='awaiting SYSTEM bootstrap'
        if ([IO.File]::Exists("$state\drill-phase")) { $phase=[IO.File]::ReadAllText("$state\drill-phase") }
        $facts=@($phase)
        if ([IO.File]::Exists("$state\current.json")) {
            try {
                $journal=Get-Content -Raw -LiteralPath "$state\current.json" -ErrorAction Stop|ConvertFrom-Json -ErrorAction Stop
                $facts+="journal $($journal.job) phase $(@($journal.events)[-1].code)"
            } catch { } # The atomic file can disappear on completion.
        }
        $failedAgent=$false
        foreach ($name in @('PoeWin-Author','PoeWin-Reviewer','PoeWin-OvernightDrill')) {
            $task=Get-ScheduledTask -TaskPath '\' -TaskName $name
            $info=Get-ScheduledTaskInfo -InputObject $task
            $facts+=('{0}={1}/0x{2:X8}' -f $name,$task.State,$info.LastTaskResult)
            if ($name -eq 'PoeWin-OvernightDrill') {
                $pending=($task.State -in @('Running','Queued') -or $info.LastRunTime -lt $started)
                $result=$info.LastTaskResult
            # Get-ScheduledTask and Get-ScheduledTaskInfo are separate snapshots.
            # A transitioning task can report Ready with a success/status code
            # from its running or queued activation.
            } elseif ($task.State -eq 'Ready' -and $info.LastRunTime -ge $started -and
                $info.LastTaskResult -notin @(0,0x41300,0x41301,0x41303,0x41325)) {
                $failedAgent=$true
            }
        }
        $progress=$facts -join ', '
        if ($progress -ne $lastProgress) { Write-Output $progress; $lastProgress=$progress }
        if ($failedAgent) { throw "Offline agent task failed. $progress" }
        if ($watch.Elapsed.TotalMinutes -gt 5) { throw "Offline native integration timed out. $progress" }
    } while ($pending)
    if ($result -ne 0) { throw "Offline native integration exited $result. $progress" }
    Write-Output 'PASS native agent identities, authenticated pipes, restricted repository test, two repositories and independent verdicts'
} catch {
    Write-Output ("Overnight failed: " + $_.Exception.Message)
    throw
} finally {
    if ($taskCreated) {
        Stop-ScheduledTask 'PoeWin-OvernightDrill' -ErrorAction SilentlyContinue
        Unregister-ScheduledTask 'PoeWin-OvernightDrill' -Confirm:$false
    }
    foreach ($name in @('PoeWin-Author','PoeWin-Reviewer')) { Stop-ScheduledTask $name -ErrorAction SilentlyContinue }
    & "$repo\install\Uninstall.ps1"
    foreach ($user in $users) { Remove-LocalUser -SID $user.SID }
}
