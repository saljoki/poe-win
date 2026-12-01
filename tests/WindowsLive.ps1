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
if ([IO.File]::Exists($fixture)) { throw 'Live drill target exists.' }
$stub=Join-Path $root ('offline-live-'+[guid]::NewGuid().ToString('N'))
$user=$null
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
    $pidFile="$liveProfile\poe-live\live-drill\live-stub-pids"
    $watch=[Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 400
        try { $data=[IO.File]::ReadAllText($status)|ConvertFrom-Json } catch { $data=$null }
        if ($watch.Elapsed.TotalMinutes -gt 2) {
            $info=Get-ScheduledTaskInfo -TaskName PoeWin-Live
            $taskState=(Get-ScheduledTask -TaskName PoeWin-Live).State
            $summary='no valid fixture heartbeat'
            if ($data -and $data.repos.'live-drill'.state -in @('running','backoff','needs_setup','stopped')) {
                $row=$data.repos.'live-drill'
                $summary="state=$($row.state), restarts=$([int]$row.restarts), exit=$([int]$row.last_exit)"
            }
            throw "Live fixture timed out: scheduler=$taskState, result=$($info.LastTaskResult), $summary."
        }
    } until ($data -and $data.repos.'live-drill'.state -eq 'running' -and
        $data.repos.'live-drill'.restarts -eq 2 -and $data.repos.'live-drill'.last_exit -eq 18 -and [IO.File]::Exists($pidFile))
    $processes=@([IO.File]::ReadAllText($pidFile).Split(' ')|ForEach-Object { Get-Process -Id ([int]$_) -ErrorAction Stop })
    # Open handles while the fixture still lives, so PID reuse cannot affect the stop assertion.
    foreach ($process in $processes) { $null=$process.Handle }
    Stop-ScheduledTask -TaskPath '\' -TaskName PoeWin-Live
    foreach ($process in $processes) {
        if (-not $process.WaitForExit(10000)) { throw 'Task stop left a live CLI or descendant running.' }
        $process.Dispose()
    }
    Write-Output 'PASS native signed-out live task, terminal, two restarts, status and descendant cleanup'
} finally {
    if ($user) {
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
        Remove-LocalUser -SID $user.SID
    }
    [IO.File]::Delete($fixture)
    if ([IO.Directory]::Exists($stub)) { [IO.Directory]::Delete($stub,$true) }
    if ($ownedPilot) { & "$repo\install\Uninstall.ps1" }
}
