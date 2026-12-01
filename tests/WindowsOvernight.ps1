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
    & "$repo\install\Enable-Overnight.ps1" -OnDemand -TargetFile "$state\drill-target.json" -Author $credentials[0] -Reviewer $credentials[1] -CodexExe $exe -ClaudeExe $exe -GitHubToken (ConvertTo-SecureString 'offline-canary' -AsPlainText -Force)
    $scheduleJson=& "$root\offline-stubs\PoeWin.Tests.exe" --native-schedule-report
    if ($LASTEXITCODE) {throw 'Native task schedule read failed.'}
    $schedule=$scheduleJson | ConvertFrom-Json
    foreach ($label in @('Fixture','Health','Triage','Overnight')) {
        $entry=@($schedule | Where-Object Name -ceq $label)
        if ($entry.Count -ne 1) {throw "Owned $label task is absent from the operator schedule."}
        $next=(Get-ScheduledTaskInfo -TaskName ("PoeWin-"+$label) -TaskPath '\').NextRunTime
        if ($next -and $next.Year -ge 2000) {
            if (!$entry[0].Next -or [Math]::Abs((([DateTimeOffset]$entry[0].Next).UtcDateTime-$next.ToUniversalTime()).TotalSeconds) -gt 1) {
                throw "Incorrect next run time for $label."
            }
        } elseif ($entry[0].Next) {throw "On-demand $label task has an invented run time."}
    }
    Write-Output 'PASS operator schedule agrees with Task Scheduler for four owned tasks'
    $script=@'
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Security
$homeDir=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$bytes=[Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes("$homeDir\state\worker.dpapi"),$null,'LocalMachine')
try { [Text.Encoding]::UTF8.GetString($bytes) | & "$homeDir\offline-stubs\PoeWin.Tests.exe" --native-overnight; exit $LASTEXITCODE }
finally { [Array]::Clear($bytes,0,$bytes.Length) }
'@
    [IO.File]::WriteAllText("$state\drill.ps1",$script)
    $action=New-ScheduledTaskAction -Execute (Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe') -Argument ('-NoProfile -NonInteractive -File "{0}\drill.ps1"' -f $state)
    Register-ScheduledTask -TaskName 'PoeWin-OvernightDrill' -Action $action -User SYSTEM -RunLevel Highest|Out-Null
    $taskCreated=$true
    Start-ScheduledTask 'PoeWin-OvernightDrill'
    $watch=[Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Seconds 1
        $info=Get-ScheduledTaskInfo 'PoeWin-OvernightDrill'
        $running=(Get-ScheduledTask 'PoeWin-OvernightDrill').State
        if ($watch.Elapsed.TotalMinutes -gt 5) { throw 'Offline native integration timed out' }
    } while ($running -eq 'Running' -or $info.LastRunTime.Year -lt 2000)
    if ($info.LastTaskResult -ne 0) { throw "Offline native integration exited $($info.LastTaskResult)" }
    Write-Output 'PASS native agent identities, authenticated pipes, restricted repository test, draft replay and independent verdict'
} finally {
    if ($taskCreated) {
        Stop-ScheduledTask 'PoeWin-OvernightDrill' -ErrorAction SilentlyContinue
        Unregister-ScheduledTask 'PoeWin-OvernightDrill' -Confirm:$false
    }
    foreach ($name in @('PoeWin-Author','PoeWin-Reviewer')) { Stop-ScheduledTask $name -ErrorAction SilentlyContinue }
    & "$repo\install\Uninstall.ps1"
    foreach ($user in $users) { Remove-LocalUser -SID $user.SID }
}
