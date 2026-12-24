#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $PSVersionTable.PSEdition -ne 'Desktop') {
    throw 'Only run on a fresh hosted Windows runner.'
}
. (Join-Path $PSScriptRoot 'FixtureProcesses.ps1')
$root = Join-Path $env:ProgramFiles 'PoeWin'
if ((Test-Path $root) -or (Get-LocalUser -Name PoeWinWorker -ErrorAction SilentlyContinue)) { throw 'Expected clean VM.' }
$state = Join-Path $root 'state'
$ledger = Join-Path $state 'ledger.jsonl'
$bundle = Join-Path $env:RUNNER_TEMP 'candidate\verified'
$versions = @{}
$sid = $null
$history = ''
$count = 0
foreach ($name in 'previous','candidate','previous','candidate') {
    $from = Join-Path $env:RUNNER_TEMP "$name\verified"
    $manifest = Get-Content -LiteralPath "$from\release.json" -Raw | ConvertFrom-Json
    & "$bundle\install\Install.ps1" -Payload "$from\payload" -ExpectedSha256 $manifest.payloadSha256 -OnDemand
    $version = [IO.File]::ReadAllText("$state\version")
    $image = Join-Path $root "$version\PoeWin.exe"
    if ((Get-FileHash -LiteralPath $image).Hash -ine $manifest.payloadSha256) { throw 'Installed bytes changed.' }
    if ($versions.ContainsKey($name) -and $versions[$name] -cne $version) { throw 'Unexpected version after rollback or forward install.' }
    $versions[$name] = $version
    if ($versions.Count -eq 2 -and $versions.previous -eq $versions.candidate) { throw 'Same version.' }
    $worker = (Get-LocalUser PoeWinWorker).SID.Value
    if ($sid -and $worker -cne $sid) { throw 'Worker changed.' }
    $sid = $worker
    if ([IO.File]::ReadAllText("$state\worker.sid") -cne $sid -or [IO.File]::ReadAllText($ledger) -cne $history) { throw 'Retained state changed.' }
    if ((Get-ScheduledTask PoeWin-Fixture).Actions.Arguments -notlike "*$version*") { throw 'Wrong scheduled action.' }
    $status = & $image rooms
    if ($LASTEXITCODE -or $status -cne 'Rooms pilot disabled.') { throw 'Expected Rooms disabled.' }
    $started = Get-Date
    Start-ScheduledTask PoeWin-Fixture
    $deadline = (Get-Date).AddSeconds(90)
    do {
        Start-Sleep -Milliseconds 500
        if ((Get-Date) -gt $deadline) { throw "Timed out on $name." }
    } until ((Test-FixtureTaskComplete PoeWin-Fixture $started) -and [IO.File]::ReadAllText($ledger) -cne $history)
    $rows = @(Get-Content -LiteralPath $ledger | ForEach-Object { $_ | ConvertFrom-Json })
    $count++
    if ($rows.Count -ne $count -or $rows[-1].repo -ne 'fixture' -or $rows[-1].status -ne 'ok' -or
        $rows[-1].summary -notlike '*passed access checks*') { throw "Incorrect ledger after $name." }
    $history = [IO.File]::ReadAllText($ledger)
    Write-Host "PASS install $count $name $($manifest.revision), executable, worker, ledger, default-off Rooms, scheduled task and access checks."
}
& "$bundle\install\Uninstall.ps1"
foreach ($name in 'PoeWin-Fixture','PoeWin-Health','PoeWin-Recover','PoeWin-Triage') {
    if (Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue) { throw 'Task retained.' }
}
if ((Get-LocalUser PoeWinWorker -ErrorAction SilentlyContinue) -or (Test-Path "$state\worker.dpapi") -or
    [IO.File]::ReadAllText($ledger) -cne $history -or -not (Test-Path "$state\dashboard.html")) { throw 'Uninstall mismatch.' }
Write-Host 'PASS uninstall removed tasks and worker and retained ledger and dashboard.'
