#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Payload,[Parameter(Mandatory)][string]$StubPayload)
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot
. (Join-Path $PSScriptRoot NativeDrillPlan.ps1)
$root=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
if (Get-ScheduledTask -TaskName 'PoeWin-OvernightDrill' -ErrorAction SilentlyContinue) { throw 'Drill task name is occupied.' }
$state=Join-Path $root state
if (Test-Path "$state\queue.json") { throw 'Requires disposable fixture machine with no prior workflow queue.' }
$fixtureUsers=@('PoeWinTestAuthor','PoeWinTestReview')
foreach ($name in $fixtureUsers) { if (Get-LocalUser -Name $name -ErrorAction SilentlyContinue) { throw "Fixture user exists: $name" } }
& "$repo\install\Install.ps1" -Payload $Payload -OnDemand
$users=@();$credentials=@();$taskCreated=$false
try {
    # Assert the fixture is offline before distributing its fake publisher key.
    if (@((Get-ScheduledTask -TaskPath '\' -TaskName PoeWin-Triage).Triggers | Where-Object {$_}).Count) {
        throw 'Unexpected daily triage trigger during an on-demand fixture.'
    }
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
    $limit=(Get-ScheduledTask -TaskPath '\' -TaskName 'PoeWin-Overnight').Settings.ExecutionTimeLimit
    if ([Xml.XmlConvert]::ToTimeSpan($limit) -ne [TimeSpan]::FromHours(2)) {
        throw 'Overnight task does not enforce the documented two-hour ceiling.'
    }
    Write-Output 'PASS overnight task enforces the two-hour ceiling'
    # Attempt to replace every enrollment input. The second account fails its
    # real Windows password logon before a new generation or task is published.
    function Get-EnrollmentEvidence {
        foreach ($path in @("$state\overnight.json","$state\publisher.dpapi","$root\agent-Author\role.json","$root\agent-Reviewer\role.json") +
                @(Get-ChildItem -LiteralPath "$state\targets" -File | Sort-Object Name | ForEach-Object { $_.FullName })) {
            (Get-FileHash -LiteralPath $path).Hash
        }
        foreach ($name in @('PoeWin-Author','PoeWin-Reviewer','PoeWin-Overnight')) {
            Export-ScheduledTask -TaskPath '\' -TaskName $name
        }
    }
    $before = @(Get-EnrollmentEvidence) -join [Environment]::NewLine
    $target.Repository = 'sample/replacement'
    [IO.File]::WriteAllText("$state\drill-replacement.json",($target | ConvertTo-Json))
    $wrong = [PSCredential]::new($credentials[1].UserName,(ConvertTo-SecureString ([guid]::NewGuid().ToString('N')) -AsPlainText -Force))
    $refused = $false
    try {
        & "$repo\install\Enable-Overnight.ps1" -OnDemand -TargetFile "$state\drill-replacement.json" -MaxUnitsPerRun 9 -Author $credentials[0] -Reviewer $wrong -CodexExe $exe -ClaudeExe $exe -GitHubToken (ConvertTo-SecureString 'different-offline-canary' -AsPlainText -Force)
    } catch {
        if ($_.Exception.Message -notmatch 'Batch logon preflight failed.*Win32 1326') { throw }
        $refused = $true
    }
    if (-not $refused -or (Test-Path -LiteralPath "$state\overnight-roles-pending") -or $before -cne (@(Get-EnrollmentEvidence) -join [Environment]::NewLine)) {
        throw 'Failed reenrollment changed an active target, budget, publisher credential, role or scheduled task.'
    }
    Write-Output 'PASS bad reviewer password preserves the previous enrollment and registered tasks'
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
            $inProgress=Test-PoeDrillTaskPending $task.State $info.LastRunTime $started $info.LastTaskResult
            if ($name -eq 'PoeWin-OvernightDrill') {
                $pending=$inProgress
                $result=$info.LastTaskResult
            } elseif ($task.State -eq 'Ready' -and !$inProgress -and $info.LastTaskResult -ne 0) {
                $failedAgent=$true
            }
        }
        $progress=$facts -join ', '
        if ($progress -ne $lastProgress) { Write-Output $progress; $lastProgress=$progress }
        if ($failedAgent) { throw "Offline agent task failed. $progress" }
        if ($watch.Elapsed.TotalMinutes -gt 5) { throw "Offline native integration timed out. $progress" }
    } while ($pending)
    if ($result -ne 0) { throw "Offline native integration exited $result. $progress" }
    if (-not [IO.File]::Exists("$state\target-access.json")) { throw 'Overnight did not record target diagnostics.' }
    Write-Output 'PASS native agent identities, authenticated pipes, restricted repository test, two repositories, draft and review replay, and independent verdicts'

    # #72: a .env in the Codex author's home is a source its command line cannot switch off. Through the real broker
    # the author refuses before starting the CLI, and the coordinator receives a Codex setup stop naming the source.
    $authorProfile=(Get-CimInstance Win32_UserProfile -Filter "SID='$($users[0].SID.Value)'").LocalPath
    if (-not $authorProfile) { throw 'The Codex author has no profile after the native run.' }
    $launchLog=Join-Path $authorProfile 'AppData\Local\poe-stub-codex-launches.txt'
    $launchesBefore=if (Test-Path -LiteralPath $launchLog) { @(Get-Content -LiteralPath $launchLog).Count } else { 0 }
    if ($launchesBefore -lt 1) { throw 'The native run recorded no Codex author launch, so the refusal check would prove nothing.' }
    $codexHome=Join-Path $authorProfile '.codex'
    $codexHomeExisted=Test-Path -LiteralPath $codexHome
    [IO.Directory]::CreateDirectory($codexHome)|Out-Null
    [IO.File]::WriteAllText((Join-Path $codexHome '.env'),'FIXTURE=1')
    try {
        $previous=(Get-ScheduledTaskInfo 'PoeWin-OvernightDrill').LastRunTime
        [IO.File]::WriteAllText("$state\drill.ps1",@'
$homeDir=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
& "$homeDir\offline-stubs\PoeWin.Tests.exe" --native-codex-policy
exit $LASTEXITCODE
'@)
        $started=(Get-Date).AddSeconds(-1)
        Start-ScheduledTask 'PoeWin-OvernightDrill'
        $watch.Restart()
        do {
            Start-Sleep -Seconds 1
            $task=Get-ScheduledTask -TaskName 'PoeWin-OvernightDrill'
            $info=Get-ScheduledTaskInfo -InputObject $task
            if ($watch.Elapsed.TotalMinutes -gt 3) { throw 'Codex policy refusal fixture timed out' }
        } while ($info.LastRunTime -le $previous -or (Test-PoeDrillTaskPending $task.State $info.LastRunTime $started $info.LastTaskResult))
        if ($info.LastTaskResult -ne 0) { throw "Codex policy refusal fixture exited $($info.LastTaskResult)" }
        $launchesAfter=@(Get-Content -LiteralPath $launchLog).Count
        if ($launchesAfter -ne $launchesBefore) { throw "The Codex CLI started $($launchesAfter-$launchesBefore) time(s) despite the planted .env" }
    } finally {
        Remove-Item -LiteralPath (Join-Path $codexHome '.env') -Force -ErrorAction SilentlyContinue
        if (-not $codexHomeExisted) { Remove-Item -LiteralPath $codexHome -Force -Recurse -ErrorAction SilentlyContinue }
    }
    Write-Output "PASS through the real broker a .env in the Codex author's home is a Codex setup stop (policy:codex.home_env_file) with no CLI launch ($launchesBefore launch(es) before and after)"

    & "$repo\install\Enable-Overnight.ps1" -OnDemand -TargetFile "$state\drill-target.json","$state\drill-second.json" -Author $credentials[0] -Reviewer $credentials[1] -AuthorExe $exe -ReviewerExe $exe -AuthorProvider antigravity -ReviewerProvider antigravity -AllowSameProvider -GitHubToken (ConvertTo-SecureString 'offline-canary' -AsPlainText -Force)
    foreach ($role in @('Author','Reviewer')) {
        $settings=Get-Content -Raw -LiteralPath "$root\agent-$role\role.json" | ConvertFrom-Json
        if ($settings.Provider -cne 'antigravity' -or $settings.Executable -cne $exe) { throw "Incorrect $role provider enrollment" }
    }
    $previous=(Get-ScheduledTaskInfo 'PoeWin-OvernightDrill').LastRunTime
    $script=@'
$homeDir=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
& "$homeDir\offline-stubs\PoeWin.Tests.exe" --native-antigravity-roles
exit $LASTEXITCODE
'@
    [IO.File]::WriteAllText("$state\drill.ps1",$script)
    $started=(Get-Date).AddSeconds(-1)
    Start-ScheduledTask 'PoeWin-OvernightDrill'
    $watch.Restart()
    do {
        Start-Sleep -Seconds 1
        $task=Get-ScheduledTask -TaskName 'PoeWin-OvernightDrill'
        $info=Get-ScheduledTaskInfo -InputObject $task
        if ($watch.Elapsed.TotalMinutes -gt 3) { throw 'Antigravity broker fixture timed out' }
    } while ($info.LastRunTime -le $previous -or (Test-PoeDrillTaskPending $task.State $info.LastRunTime $started $info.LastTaskResult))
    if ($info.LastTaskResult -ne 0) { throw "Antigravity broker fixture exited $($info.LastTaskResult)" }
    Write-Output 'PASS both ordinary agent accounts run the offline Antigravity CLI through their authenticated pipes'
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
if (Test-Path -LiteralPath "$state\target-access.json") { throw 'Uninstall retained stale target diagnostics.' }
Write-Output 'PASS uninstall removes the last overnight target diagnostics'
