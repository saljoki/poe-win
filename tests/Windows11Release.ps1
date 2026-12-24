#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Prepare','ArmReboot','Verify')][string]$Phase,
    [string]$Payload,[string]$PreviousPayload,[switch]$RestartDisposableVM
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$os=Get-CimInstance Win32_OperatingSystem
$machine=Get-CimInstance Win32_ComputerSystem
$edition=(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').EditionID
if ($edition -notin @('Professional','ProfessionalN') -or [int]$os.BuildNumber -lt 22000 -or
    $os.ProductType -ne 1 -or -not [Environment]::Is64BitProcess -or $env:PROCESSOR_ARCHITECTURE -ne 'AMD64') {
    throw 'Windows 11 Pro x64 is required for release evidence.'
}
if ($machine.Model -notmatch 'Virtual|VMware|KVM|HVM|QEMU|Standard PC') { throw 'Use a disposable VM for this drill.' }
$root=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$state=Join-Path $root state
$proof=Join-Path $state 'release-proof.json'
$installer=Join-Path (Split-Path $PSScriptRoot) 'install\Install.ps1'
$taskName='PoeWin-ReleaseSignout'
. (Join-Path $PSScriptRoot FixtureProcesses.ps1)
function Save-Proof($Data) {
    $tmp=$proof+'.tmp'
    [IO.File]::WriteAllText($tmp,($Data | ConvertTo-Json -Depth 5))
    Move-Item -LiteralPath $tmp -Destination $proof -Force
}
function Rows {
    foreach ($line in [IO.File]::ReadLines("$state\ledger.jsonl")) {
        try { $line | ConvertFrom-Json } catch { }
    }
}
function Wait-Until([scriptblock]$Probe,[string]$Message) {
    $watch=[Diagnostics.Stopwatch]::StartNew()
    do {
        $value=& $Probe
        if ($value) { return $value }
        Start-Sleep -Milliseconds 250
    } while ($watch.Elapsed.TotalSeconds -lt 90)
    throw $Message
}
if ($Phase -eq 'Prepare') {
    if (-not $Payload -or -not $PreviousPayload) { throw 'Supply two different, trusted compatible published payloads.' }
    if ((Test-Path $root) -or (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue)) { throw 'Prepare requires a clean VM.' }
    if ([Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) { throw 'Prepare from the interactive account you will sign out.' }
    & $installer -Payload $PreviousPayload
    $before=[IO.File]::ReadAllText("$state\version")
    $sid=[IO.File]::ReadAllText("$state\worker.sid")
    $previousStart=Get-Date
    Start-ScheduledTask PoeWin-Fixture
    Wait-Until {
        (Test-FixtureTaskComplete PoeWin-Fixture $previousStart) -and
        @(Rows | Where-Object {$_.job -eq 'build' -and $_.status -eq 'ok'}).Count -eq 1
    } 'Previous payload failed its fixture' | Out-Null
    $history=(Get-FileHash "$state\ledger.jsonl").Hash
    & $installer -Payload $Payload
    $after=[IO.File]::ReadAllText("$state\version")
    if ($before -eq $after) { throw 'Payloads are identical; upgrade was not exercised.' }
    & $installer -Payload $PreviousPayload
    if ([IO.File]::ReadAllText("$state\version") -ne $before) { throw 'Rollback selected wrong version' }
    & $installer -Payload $Payload
    if ([IO.File]::ReadAllText("$state\version") -ne $after -or [IO.File]::ReadAllText("$state\worker.sid") -ne $sid -or
        (Get-FileHash "$state\ledger.jsonl").Hash -ne $history) { throw 'Upgrade/rollback changed preserved state' }
    $script=@'
$ErrorActionPreference='Stop'
$root=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$state="$root\state"
$version=[IO.File]::ReadAllText("$state\version")
$begin=[DateTimeOffset]::UtcNow
& "$root\$version\Supervise.ps1"
if ($LASTEXITCODE) { exit $LASTEXITCODE }
$rows=@(Get-Content -LiteralPath "$state\ledger.jsonl" | ForEach-Object {$_|ConvertFrom-Json} | Where-Object {
    [DateTimeOffset]$_.started -ge $begin -and $_.status -eq 'ok' -and $_.repo -eq 'fixture'
})
if ($rows.Count -ne 1) { throw 'Expected exactly one fixture from the sign-out task' }
[IO.File]::WriteAllText("$state\release-signout-run",$rows[0].id)
'@
    [IO.File]::WriteAllText("$state\release-signout.ps1",$script)
    $trigger=(Get-Date).AddMinutes(3)
    $ps=Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    $action=New-ScheduledTaskAction -Execute $ps -Argument ('-NoProfile -NonInteractive -File "{0}\release-signout.ps1"' -f $state)
    $tag=[IO.File]::ReadAllText("$state\task-owner")
    Register-ScheduledTask -TaskName $taskName -Action $action -Description $tag -Trigger (New-ScheduledTaskTrigger -Once -At $trigger) -User SYSTEM -RunLevel Highest | Out-Null
    Save-Proof ([ordered]@{stage='armed';os=$os.Caption;build=$os.BuildNumber;previous=$before;version=$after;
        account=[Security.Principal.WindowsIdentity]::GetCurrent().Name;session=[Diagnostics.Process]::GetCurrentProcess().SessionId;
        armed=[DateTimeOffset]::UtcNow.ToString('O');signoutId='';interruptedId='';bootBefore='';bootAfter='';postBootId=''})
    Write-Output "Sign out before $trigger and sign back in after the fixture completes. Then run ArmReboot."
    return
}
$data=[IO.File]::ReadAllText($proof) | ConvertFrom-Json
if ($Phase -eq 'ArmReboot') {
    if (-not $RestartDisposableVM -or $data.stage -ne 'armed') { throw 'ArmReboot requires an armed VM and explicit -RestartDisposableVM.' }
    $id=[IO.File]::ReadAllText("$state\release-signout-run")
    $row=@(Rows | Where-Object id -eq $id)
    if ($row.Count -ne 1 -or $row[0].status -ne 'ok') { throw 'Missing signed-out fixture outcome' }
    $started=[DateTimeOffset]$row[0].started; $ended=[DateTimeOffset]$row[0].ended
    $events=@(Get-WinEvent -FilterHashtable @{LogName='Microsoft-Windows-TerminalServices-LocalSessionManager/Operational';Id=@(21,23,25);StartTime=([DateTimeOffset]$data.armed).LocalDateTime} | ForEach-Object {
        $xml=[xml]$_.ToXml()
        $account=$xml.SelectSingleNode("//*[local-name()='User']")
        $session=$xml.SelectSingleNode("//*[local-name()='SessionID']")
        if ($account -and $session -and $account.InnerText -ieq $data.account) {
            [pscustomobject]@{id=$_.Id;time=[DateTimeOffset]$_.TimeCreated;session=$session.InnerText}
        }
    })
    $off=@($events | Where-Object { $_.id -eq 23 -and $_.session -eq $data.session -and $_.time -le $started } | Sort-Object time -Descending | Select-Object -First 1)
    if ($off.Count -ne 1 -or @($events | Where-Object {$_.id -in @(21,25) -and $_.time -gt $off[0].time -and $_.time -le $ended}).Count) { throw 'Session events do not prove sign-out for the entire fixture.' }
    $data.signoutId=$id
    [IO.File]::WriteAllText("$state\duration",'120')
    Start-ScheduledTask PoeWin-Fixture
    $data.interruptedId=Wait-Until {
        if ([IO.File]::Exists("$state\current.json")) {
            $run=Get-Content -Raw -LiteralPath "$state\current.json" | ConvertFrom-Json
            if ($run.status -eq 'running' -and (Get-FixtureProcesses (Join-Path $root "$($data.version)\PoeWin.exe") $run.id)) { $run.id }
        }
    } 'Fixture and descendant did not become ready'
    $data.bootBefore=([DateTimeOffset]$os.LastBootUpTime).ToString('O')
    $data.stage='reboot-armed'; Save-Proof $data
    Restart-Computer -Force
    return
}
if ($data.stage -ne 'reboot-armed' -or ([DateTimeOffset]$os.LastBootUpTime) -le [DateTimeOffset]$data.bootBefore) { throw 'A new Windows boot is required.' }
Wait-Until {
    if (!(Test-FixtureTaskComplete PoeWin-Recover $os.LastBootUpTime)) { return $false }
    $rows=@(Rows | Where-Object id -eq $data.interruptedId)
    $rows.Count -eq 1 -and $rows[0].status -eq 'fail' -and $rows[0].summary -like '*interrupted*'
} 'Startup did not recover the interrupted run exactly once' | Out-Null
[IO.File]::WriteAllText("$state\duration",'3')
$begin=[DateTimeOffset]::UtcNow
Start-ScheduledTask PoeWin-Fixture
$data.postBootId=Wait-Until {
    if (!(Test-FixtureTaskComplete PoeWin-Fixture $begin.LocalDateTime)) { return $false }
    $rows=@(Rows | Where-Object { [DateTimeOffset]$_.started -ge $begin -and $_.repo -eq 'fixture' -and $_.status -eq 'ok' })
    if ($rows.Count -eq 1) { $rows[0].id }
} 'New post-boot fixture did not complete'
$data.stage='passed';$data.bootAfter=([DateTimeOffset]$os.LastBootUpTime).ToString('O');Save-Proof $data
$task=Get-ScheduledTask -TaskName $taskName
if ($task.Description -ceq [IO.File]::ReadAllText("$state\task-owner")) { Unregister-ScheduledTask $taskName -Confirm:$false }
Write-Output "PASS upgrade, rollback, sign-out and reboot. Evidence: $proof"
