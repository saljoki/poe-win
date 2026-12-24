#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Payload,[Parameter(Mandatory)][string]$StubPayload)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
. (Join-Path $PSScriptRoot FixtureProcesses.ps1)
. (Join-Path $PSScriptRoot WorkerPackageEnrollment.ps1)
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
if ((Test-Path -LiteralPath $root) -or (Get-LocalUser -Name PoeWinWorker -ErrorAction SilentlyContinue)) {
    throw 'This drill requires a clean, disposable Windows machine.'
}
$state = Join-Path $root 'state'
function Wait-For([scriptblock]$Probe, [string]$Failure) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $result = & $Probe
        if ($result) { return $result }
        Start-Sleep -Milliseconds 100
    } while ($clock.Elapsed.TotalSeconds -lt 75)
    throw $Failure
}
function Begin-Fixture([int]$Seconds) {
    Wait-For { (Get-ScheduledTask 'PoeWin-Fixture').State -ne 'Running' } 'Previous task is still running' | Out-Null
    [IO.File]::WriteAllText((Join-Path $state 'duration'),[string]$Seconds)
    $ledger=Join-Path $state 'ledger.jsonl'
    $previous=[IO.FileInfo]::new($ledger).Length
    $started = Get-Date
    Start-ScheduledTask 'PoeWin-Fixture'
    $id = Wait-For {
        if ([IO.FileInfo]::new($ledger).Length -gt $previous) {
            $last=Get-Content -LiteralPath $ledger -Tail 1 | ForEach-Object { try { $_ | ConvertFrom-Json } catch { } }
            if ($last -and $last.status -eq 'fail') { throw "Early fixture failure: $($last.summary)" }
        }
        if (Test-Path -LiteralPath "$state\current.json") {
            try {
                $journal=[IO.File]::Open("$state\current.json",'Open','Read',[IO.FileShare]'ReadWrite,Delete')
                try { $reader=New-Object IO.StreamReader($journal); try { ($reader.ReadToEnd() | ConvertFrom-Json).id } finally { $reader.Dispose() } }
                finally { $journal.Dispose() }
            } catch [IO.IOException] { }
        }
    } 'Supervisor did not write journal'
    $fixture = Wait-For {
        # A completed run cannot subsequently produce its readiness marker. Report
        # its coordinator-owned diagnostic while the disposable state still exists.
        $ended=Get-Content -LiteralPath "$state\ledger.jsonl" -Tail 8 | ForEach-Object {
            try { $_ | ConvertFrom-Json } catch { }
        } | Where-Object { $_.id -eq $id }
        if ($ended -and $ended.status -eq 'fail') { throw "Fixture $id failed before readiness: $($ended.summary)" }
        Get-FixtureProcesses $exe $id
    } "Restricted fixture did not start child for $id"
    return @{ Id=$id; Started=$started; Pids=@($fixture.Parent,$fixture.Child) }
}
function Assert-End($Run,[string]$Status,[string]$Reason) {
    Wait-For {
        $rows = @(Get-Content -LiteralPath "$state\ledger.jsonl" | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object id -eq $Run.Id)
        $rows.Count -eq 1 -and $rows[0].status -eq $Status -and $rows[0].summary -like "*$Reason*"
    } "Missing $Status/$Reason for $($Run.Id)" | Out-Null
    foreach ($procId in $Run.Pids) {
        Wait-For { -not (Get-Process -Id $procId -ErrorAction SilentlyContinue) } "Orphaned fixture PID $procId" | Out-Null
    }
    Wait-For {
        (Get-ScheduledTask 'PoeWin-Fixture').State -ne 'Running' -and
        (Get-ScheduledTask 'PoeWin-Recover').State -ne 'Running' -and
        [IO.File]::ReadAllText("$state\dashboard.html").Contains($Run.Id)
    } 'Dashboard or scheduled task did not settle' | Out-Null
}
$priorSid=Test-PoeFailedFreshEnrollment $repo
& "$repo\install\Install.ps1" -Payload $Payload -OnDemand
try {
    Test-PoeRecoveredEnrollment $state $priorSid
    Test-PoePackageReplay $state $StubPayload
    & "$repo\install\Install.ps1" -Payload $Payload -OnDemand
    $exe = Join-Path (Join-Path $root ([IO.File]::ReadAllText("$state\version"))) 'PoeWin.exe'
    $diagnostic=Join-Path $state 'fixture-error.json'
    [IO.File]::WriteAllText((Join-Path $state 'duration'),'invalid')
    Start-ScheduledTask 'PoeWin-Fixture'
    Wait-For { [IO.File]::Exists($diagnostic) -and (Get-ScheduledTask 'PoeWin-Fixture').State -ne 'Running' } 'Failed supervisor did not record its diagnostic' | Out-Null
    $errorRow=[IO.File]::ReadAllText($diagnostic) | ConvertFrom-Json
    if (@($errorRow.PSObject.Properties.Name | Sort-Object) -join ',' -ne 'code,method') {throw 'Unexpected diagnostic fields'}
    $run = Begin-Fixture 3
    # Exercise the release drill's completion check against a real task before reading the result.
    Wait-For { Test-FixtureTaskComplete PoeWin-Fixture $run.Started } 'Scheduled fixture did not complete successfully' | Out-Null
    Assert-End $run 'ok' 'passed access checks'
    if ([IO.File]::Exists($diagnostic)) {throw 'Successful supervision retained a stale error'}
    Write-Output 'PASS successful supervision clears the previous fixture diagnostic'
    $run = Begin-Fixture 60
    & $exe cancel
    if ($LASTEXITCODE) { throw 'Cancellation request failed' }
    Assert-End $run 'fail' 'Cancelled'
    $run = Begin-Fixture 60
    $parent = @(Get-CimInstance Win32_Process -Filter "Name = 'PoeWin.exe'" |
        Where-Object { $_.ExecutablePath -eq $exe -and $_.CommandLine -match '\bsupervise\s*$' })
    if ($parent.Count -ne 1) { throw 'Cannot identify supervisor uniquely' }
    Stop-Process -Id $parent[0].ProcessId -Force
    foreach ($procId in $run.Pids) {
        Wait-For { -not (Get-Process -Id $procId -ErrorAction SilentlyContinue) } 'Child survived supervisor death' | Out-Null
    }
    Start-ScheduledTask 'PoeWin-Recover'
    Assert-End $run 'fail' 'interrupted'
    Write-Output 'PASS scheduled SYSTEM supervisor, worker ACLs, descendants, cancellation, recovery and dashboard'
 } catch {
    Write-Host "Pilot failed: $($_.Exception.Message)"
    foreach ($file in @('fixture-error.json','current.json')) {
        if ([IO.File]::Exists("$state\$file")) {
            try {
                $diag=Get-Content -Raw -LiteralPath "$state\$file" | ConvertFrom-Json
                Write-Host "Fixture evidence $file method=$($diag.method) code=$($diag.code) status=$($diag.status) summary=$($diag.summary)"
            } catch { }
        }
    }
    $info=Get-ScheduledTaskInfo -TaskName PoeWin-Fixture
    Write-Host ("Fixture task last result 0x{0:X8}, start {1}" -f $info.LastTaskResult,$info.LastRunTime)
    Get-Content -LiteralPath "$state\ledger.jsonl" -Tail 3 | ForEach-Object {
        try { $row=$_ | ConvertFrom-Json; if ($row.repo -eq 'fixture') { Write-Host "Fixture ledger: $($row.status) $($row.summary)" } } catch { }
    }
    $tag=[IO.File]::ReadAllText("$state\task-owner")
    foreach ($name in @('PoeWin-Fixture','PoeWin-Recover')) {
        $owned=Get-ScheduledTask -TaskName $name -TaskPath '\' -ErrorAction SilentlyContinue
        if ($owned -and $owned.Description -ceq $tag -and $owned.State -eq 'Running') {
            Stop-ScheduledTask -TaskName $name -TaskPath '\'
        }
    }
    throw
} finally {
    Wait-For { (Get-ScheduledTask 'PoeWin-Fixture').State -ne 'Running' -and (Get-ScheduledTask 'PoeWin-Recover').State -ne 'Running' } 'Pilot tasks did not settle before cleanup' | Out-Null
    & "$repo\install\Uninstall.ps1"
}
if (Get-LocalUser -Name PoeWinWorker -ErrorAction SilentlyContinue) { throw 'Uninstall left worker account' }
if (Get-ScheduledTask -TaskPath '\' -TaskName PoeWin-Fixture -ErrorAction SilentlyContinue) { throw 'Uninstall left task' }
if (-not [IO.File]::Exists("$state\ledger.jsonl")) { throw 'Uninstall lost ledger' }

if (Get-ScheduledTask -TaskPath '\' -TaskName PoeWin-RestoreWorkerRegistry -ErrorAction SilentlyContinue) { throw 'Uninstall left its SYSTEM registry task' }
if ([IO.File]::Exists("$state\worker-package.json") -or @(Get-ChildItem -LiteralPath $state -Filter 'worker-registry-*.json').Count) { throw 'Uninstall left package restoration receipts' }
Write-Output 'PASS elevated uninstall restored the private registry and removed its one-shot task and receipts'
