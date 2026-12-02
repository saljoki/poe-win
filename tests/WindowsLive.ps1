#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Payload,[Parameter(Mandatory)][string]$StubPayload)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$repo=Split-Path $PSScriptRoot
$root=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$state="$root\state"
$status=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'PoeWin\live-status.json'
if (Get-LocalUser -Name PoeWinLive -ErrorAction SilentlyContinue) { throw 'Drill requires a disposable machine with no PoeWinLive account.' }
if (Get-ScheduledTask -TaskPath '\' -TaskName PoeWin-Live -ErrorAction SilentlyContinue) { throw 'Live task already exists.' }
$installer=Get-Command "$repo\install\Install.ps1"
$ownedPilot=-not [IO.File]::Exists("$state\worker.sid")
if ($ownedPilot -and $installer.Parameters.ContainsKey('OnDemand')) {
    & $installer -Payload $Payload -OnDemand
} elseif (-not [IO.File]::Exists("$state\worker.sid") -or
    @(Get-ScheduledTask -TaskName PoeWin-Health -ErrorAction SilentlyContinue | Where-Object { $_.Triggers }).Count) {
    throw 'Install the offline on-demand pilot first; a recurring network health task is unsuitable for this drill.'
}
$fixture="$state\targets\live-drill.json"
$replacement="$state\targets\live-replacement.json"
$failedClone="$state\targets\live-failed-clone.json"
if ([IO.File]::Exists($fixture) -or [IO.File]::Exists($replacement) -or [IO.File]::Exists($failedClone)) { throw 'Live drill target exists.' }
$stub=Join-Path $root ('offline-live-'+[guid]::NewGuid().ToString('N'))
$user=$null
$uninstalled=$false
try {
    $pw=ConvertTo-SecureString (([guid]::NewGuid().ToString('N'))+'aA1!') -AsPlainText -Force
    $user=New-LocalUser -Name PoeWinLive -Password $pw
    $cred=[PSCredential]::new("$env:COMPUTERNAME\PoeWinLive",$pw)
    [IO.Directory]::CreateDirectory($stub)|Out-Null
    Get-ChildItem -LiteralPath $StubPayload -File|Copy-Item -Destination $stub
    $exe=Join-Path $stub 'PoeWin.Tests.exe'
    $target=@{Repository='sample/live';Base='main';EditRoots=@('src');TestExe=$exe;TestArgs=@('--native-test')}
    [IO.Directory]::CreateDirectory("$state\targets")|Out-Null
    [IO.File]::WriteAllText($fixture,($target|ConvertTo-Json))
    foreach ($name in @('overnight-roles-pending','overnight-rollback')) {
        $path = Join-Path $state $name
        # CreateNew refuses any existing marker. Only this fixture's file is removed.
        try { $marker=[IO.File]::Open($path,'CreateNew','Write','None'); $marker.Dispose() }
        catch { throw "An existing overnight enrollment marker prevents this live drill: $name" }
        try {
            $refused=$false
            try { & "$repo\install\Enable-LiveLane.ps1" -Live $cred -Repos @('live-drill') -ClaudeExe $exe -GitExe $exe }
            catch { if ($_.Exception.Message -notlike 'Incomplete overnight enrollment*') { throw }; $refused=$true }
            if (-not $refused -or [IO.File]::Exists("$state\live.sid") -or
                (Get-ScheduledTask -TaskPath '\' -TaskName PoeWin-Live -ErrorAction SilentlyContinue)) {
                throw 'Live modified enrollment while overnight activation was pending.'
            }
        } finally { [IO.File]::Delete($path) }
    }
    Write-Output 'PASS both pending overnight markers refuse Live before enrollment'
    & "$repo\install\Enable-LiveLane.ps1" -Live $cred -Repos @('live-drill') -ClaudeExe $exe -GitExe $exe -SetupTimeoutMinutes 2
    $task=Get-ScheduledTask -TaskName PoeWin-Live
    if ($task.Principal.LogonType -ne 'Password' -or $task.Principal.RunLevel -ne 'Limited' -or
        $task.Settings.MultipleInstances -ne 'IgnoreNew') { throw 'Wrong scheduled-task principal or settings.' }
    $liveProfile=(Get-CimInstance Win32_UserProfile|Where-Object SID -eq $user.SID.Value).LocalPath
    if ($task.Settings.RestartCount -ne 3 -or [Xml.XmlConvert]::ToTimeSpan($task.Settings.RestartInterval) -ne [TimeSpan]::FromMinutes(1)) {
        throw 'Live supervisor crash retries are not configured.'
    }
    function Wait-LiveProcessTree([string]$Name) {
        $pidFile="$liveProfile\poe-live\$Name\live-stub-pids"
        $watch=[Diagnostics.Stopwatch]::StartNew()
        do {
            Start-Sleep -Milliseconds 400
            try { $data=[IO.File]::ReadAllText($status)|ConvertFrom-Json } catch { $data=$null }
            $row=$null
            if ($data -and $data.repos -and @($data.repos.PSObject.Properties.Name).Count -eq 1) {
                $property=$data.repos.PSObject.Properties[$Name]
                if ($property) { $row=$property.Value }
            }
            if ($watch.Elapsed.TotalMinutes -gt 2) {
                $info=Get-ScheduledTaskInfo -TaskName PoeWin-Live
                $taskState=(Get-ScheduledTask -TaskName PoeWin-Live).State
                $summary=if ($row) { "state=$($row.state), restarts=$($row.restarts), exit=$($row.last_exit)" } else { 'no matching fixture heartbeat' }
                throw "Live fixture timed out: scheduler=$taskState, result=$($info.LastTaskResult), $summary."
            }
        } until ($row -and $row.state -ceq 'running' -and $row.restarts -eq 2 -and $row.last_exit -eq 18 -and [IO.File]::Exists($pidFile))
        # Pin each process handle before the installer stops the task to prevent PID reuse.
        foreach ($idText in [IO.File]::ReadAllText($pidFile).Split(' ')) {
            $process=Get-Process -Id ([int]$idText) -ErrorAction Stop
            $null=$process.Handle
            $process
        }
    }
    function Confirm-LiveTreeExited($Processes) {
        foreach ($process in $Processes) {
            try { if (-not $process.WaitForExit(10000)) {throw 'Live task left a CLI or descendant running.'} }
            finally {$process.Dispose()}
        }
    }
    $firstTree=@(Wait-LiveProcessTree 'live-drill')
    [IO.File]::WriteAllText($failedClone,($target|ConvertTo-Json))
    $previous=[IO.File]::ReadAllText("$root\live\config.json")
    try {
        & "$repo\install\Enable-LiveLane.ps1" -Live $cred -Repos @('live-failed-clone') -ClaudeExe $exe -GitExe $exe -SetupTimeoutMinutes 2
        throw 'A noisy failed clone was activated.'
    } catch { if ($_.Exception.Message -notlike 'Live setup exited *') { throw } }
    if ([IO.File]::ReadAllText("$root\live\config.json") -cne $previous) { throw 'Failed clone replaced the active configuration.' }
    Confirm-LiveTreeExited $firstTree
    $target.Repository='sample/replacement'
    [IO.File]::WriteAllText($replacement,($target|ConvertTo-Json))
    & {
        # Exercise the scheduler retry window deterministically after setup finished.
        $observed=@{restart=$false;stop=$false}
        function Stop-ScheduledTask {
            [CmdletBinding()]param([string]$TaskPath,[string]$TaskName)
            ScheduledTasks\Stop-ScheduledTask @PSBoundParameters
            if ($TaskName -ceq 'PoeWin-Live' -and $observed.restart) { $observed.stop=$true }
        }
        function Unregister-ScheduledTask {
            [CmdletBinding(SupportsShouldProcess)]param([string]$TaskPath,[string]$TaskName)
            ScheduledTasks\Unregister-ScheduledTask @PSBoundParameters
            if ($TaskName -ceq 'PoeWin-LiveSetup') {
                $observed.restart=$true
                Start-ScheduledTask -TaskPath '\' -TaskName 'PoeWin-Live'
                $watch=[Diagnostics.Stopwatch]::StartNew()
                while ((Get-ScheduledTask -TaskPath '\' -TaskName 'PoeWin-Live').State -ne 'Running') {
                    if ($watch.Elapsed.TotalSeconds -gt 20) { throw 'Prior Live task did not restart during re-enrollment.' }
                    Start-Sleep -Milliseconds 100
                }
            }
        }
        & "$repo\install\Enable-LiveLane.ps1" -Live $cred -Repos @('live-replacement') -ClaudeExe $exe -GitExe $exe -SetupTimeoutMinutes 2
        if (-not $observed.stop) { throw 'Re-enrollment did not stop the prior task after it restarted.' }
    }
    $secondTree=@(Wait-LiveProcessTree 'live-replacement')
    Write-Output 'PASS reenrollment stops the old session tree and starts only the replacement repository'
    if ($ownedPilot) {
        & "$repo\install\Uninstall.ps1"
        $uninstalled=$true
        if ([IO.File]::Exists($status)) { throw 'Uninstall left the Live-writable heartbeat.' }
        if (Get-ScheduledTask -TaskPath '\' -TaskName PoeWin-Live -ErrorAction SilentlyContinue) {throw 'Uninstall left the Live task registered.'}
    } else {
        # An existing pilot belongs to the enclosing matrix. Exercise the same owned-stop path.
        . "$repo\install\TaskOwnership.ps1"
        Stop-PoeOwnedLive ([IO.File]::ReadAllText("$state\task-owner"))
        . "$repo\install\LiveEnrollment.ps1"
        Remove-PoeOwnedLiveStatus $state (Split-Path $status)
        if ([IO.File]::Exists($status)) { throw 'Owned status survived Live cleanup.' }
    }
    Confirm-LiveTreeExited $secondTree
    Write-Output 'PASS native Live permissions, task lifecycle, heartbeat and descendant cleanup'
} finally {
    if ($user -and -not $uninstalled) {
        $tag=[IO.File]::ReadAllText("$state\task-owner")
        foreach ($name in @('PoeWin-Live','PoeWin-LiveSetup')) {
            $task=Get-ScheduledTask -TaskPath '\' -TaskName $name -ErrorAction SilentlyContinue
            if ($task -and $task.Description -ceq $tag) {
                Stop-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue
                Unregister-ScheduledTask -TaskName $name -Confirm:$false
            }
        }
        [IO.File]::Delete("$root\live\config.json")
        [IO.File]::Delete("$root\live\pending.json")
        [IO.File]::Delete("$state\live.sid")
    }
    if ($user) {Remove-LocalUser -SID $user.SID}
    [IO.File]::Delete($fixture)
    [IO.File]::Delete($replacement)
    [IO.File]::Delete($failedClone)
    if ([IO.Directory]::Exists($stub)) { [IO.Directory]::Delete($stub,$true) }
    if ($ownedPilot -and -not $uninstalled) { & "$repo\install\Uninstall.ps1" }
}
