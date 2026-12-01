#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
$state = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin\state'
if (-not [IO.File]::Exists((Join-Path $state 'installation.id'))) { throw 'Missing installation record.' }
$guard = [IO.File]::Open((Join-Path $state 'supervisor.lock'),'OpenOrCreate','ReadWrite','None')
try {
    $user = Get-LocalUser -Name 'PoeWinWorker' -ErrorAction SilentlyContinue
    if ($user -and $user.SID.Value -ne [IO.File]::ReadAllText((Join-Path $state 'worker.sid'))) { throw 'Worker SID changed.' }
    . (Join-Path $PSScriptRoot 'TaskOwnership.ps1')
    $ownerFile = Join-Path $state 'task-owner'
    $taskTag = if ([IO.File]::Exists($ownerFile)) { [IO.File]::ReadAllText($ownerFile) } else { '' }
    $tasks = @('PoeWin-Fixture','PoeWin-Recover','PoeWin-Health','PoeWin-Triage','PoeWin-Author','PoeWin-Reviewer','PoeWin-Overnight','PoeWin-Console','PoeWin-Interactive','PoeWin-Live','PoeWin-LiveSetup','PoeWin-WhatsApp')
    foreach ($name in $tasks) { Assert-PoeTask $name $taskTag }
    foreach ($name in $tasks) {
        if (Get-ScheduledTask -TaskPath '\' -TaskName $name -ErrorAction SilentlyContinue) {
            Unregister-ScheduledTask -TaskPath '\' -TaskName $name -Confirm:$false
        }
    }
    if ([IO.File]::Exists((Join-Path $state 'worker-package.json'))) {
        if (-not $user) {throw 'Worker package owner is missing; preserved its registration and data.'}
        . (Join-Path $PSScriptRoot WorkerPackage.ps1)
        $helper=[IO.File]::ReadAllText((Join-Path $state 'worker-package-version'))
        $record=[IO.File]::ReadAllText((Join-Path $state 'worker-package.json')) | ConvertFrom-Json
        if ($record.WorkerSid -cne $user.SID.Value -or $record.PackageSid -cnotmatch '\AS-1-15-2-(?:[0-9]{1,10}-){6}[0-9]{1,10}\z') {
            throw 'Refused an unexpected worker package during cleanup.'
        }
        $package=[Security.Principal.SecurityIdentifier]$record.PackageSid
        $root=Split-Path $state
        foreach ($marker in @(Get-ChildItem -LiteralPath $state -Filter 'worker-package-grant-*' -File)) {
            if ($marker.Name -cnotmatch '\Aworker-package-grant-([a-fA-F0-9]{64})\z' -or
                [IO.File]::ReadAllText($marker.FullName) -cne $package.Value) {throw 'Unrecognized worker package grant marker.'}
            $app=Join-Path $root $Matches[1]
            Remove-PoeWorkerRead $app $package
            Remove-PoeWorkerRead (Join-Path $app 'PoeWin.exe') $package
            [IO.File]::Delete($marker.FullName)
        }
        Remove-PoeWorkerRead (Join-Path $root 'test-input') $package
        Remove-PoeWorkerRead $root $package
        Invoke-PoeWorkerPackage $state $helper retire
    }
    foreach ($name in @('PoeWin-Console','PoeWin-Interactive')) {
        $rule=Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue
        if ($rule -and $rule.Description -ceq $taskTag) { Remove-NetFirewallRule -Name $name -ErrorAction Stop }
    }
    . (Join-Path $PSScriptRoot BatchLogon.ps1)
    Remove-PoeBatchGrants $state
    $waKey=Join-Path (Split-Path $state) 'whatsapp/key.dpapi'
    if ([IO.File]::Exists($waKey)) { [IO.File]::Delete($waKey) }
    if ([IO.File]::Exists("$state\live.sid")) {
        $root=Split-Path $state
        [IO.File]::Delete("$root\live\config.json")
        [IO.File]::Delete("$root\live\pending.json")
        # Keep the protected ProgramData directory and its ownership record for a reinstall.
        [IO.File]::Delete("$state\live.sid")
    }
    if ($user) { Remove-LocalUser -SID $user.SID }
    foreach ($name in @('worker.sid','worker.dpapi','publisher.dpapi','telegram.dpapi','chat.sid','operator.sid','task-owner','worker-package-version')) { [IO.File]::Delete((Join-Path $state $name)) }
} finally { $guard.Dispose() }
Write-Output 'Tasks and worker removed. Ledger, dashboard, workspace and versioned binaries retained for operator inspection.'
