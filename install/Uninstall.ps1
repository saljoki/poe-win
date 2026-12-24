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
    $tasks = @('PoeWin-Fixture','PoeWin-Recover','PoeWin-Health','PoeWin-Triage','PoeWin-Author','PoeWin-Reviewer','PoeWin-Overnight','PoeWin-Console','PoeWin-Interactive','PoeWin-Live','PoeWin-LiveSetup','PoeWin-WhatsApp','PoeRooms-Seat-Claude','PoeRooms-Seat-Codex')
    $restoreTask='PoeWin-RestoreWorkerRegistry'
    Assert-PoeTask $restoreTask $taskTag
    foreach ($name in $tasks) { Assert-PoeTask $name $taskTag -AllowRunningLive:($name -ceq 'PoeWin-Live') }
    # Rooms seat folders: refused before anything changes if one is a link or holds a subfolder.
    . (Join-Path $PSScriptRoot RoomSeats.ps1)
    # The seat folders, and rooms-drill with its windows and capture folders (decision 25): every entry
    # goes, links never followed.
    $seatFolders = Get-PoeRoomSeatFolders (Split-Path $state)
    $drillFolder = Get-PoeRoomDrillFolder (Split-Path $state)
    foreach ($folder in $seatFolders) { Assert-PoeRoomSeatDirectoryRemovable $folder }
    Assert-PoeRoomDrillRemovable $drillFolder
    Stop-PoeOwnedLive $taskTag
    foreach ($name in $tasks) {
        if (Get-ScheduledTask -TaskPath '\' -TaskName $name -ErrorAction SilentlyContinue) {
            Unregister-ScheduledTask -TaskPath '\' -TaskName $name -Confirm:$false
        }
    }
    . (Join-Path $PSScriptRoot WorkerPackage.ps1)
    $root=Split-Path $state
    $packageSid=$null
    $markers=@(Get-ChildItem -LiteralPath $state -Filter 'worker-package-grant-*' -File)
    foreach ($marker in $markers) {
        if ($marker.Attributes -band [IO.FileAttributes]::ReparsePoint -or
            $marker.Name -cnotmatch '\Aworker-package-grant-[a-fA-F0-9]{64}\z' -or $marker.Length -gt 256) {
            throw 'Unrecognized worker package grant marker.'
        }
        $sid=[IO.File]::ReadAllText($marker.FullName)
        if ($sid -cnotmatch '\AS-1-15-2-(?:[0-9]{1,10}-){6}[0-9]{1,10}\z' -or ($packageSid -and $packageSid -cne $sid)) {
            throw 'Worker package grant receipts disagree.'
        }
        $packageSid=$sid
    }
    if ([IO.File]::Exists((Join-Path $state 'worker-package.json'))) {
        if (-not $user) {throw 'Worker package owner is missing; preserved its registration and data.'}
        $helper=[IO.File]::ReadAllText((Join-Path $state 'worker-package-version'))
        $record=[IO.File]::ReadAllText((Join-Path $state 'worker-package.json')) | ConvertFrom-Json
        if ($record.WorkerSid -cne $user.SID.Value -or $record.PackageSid -cnotmatch '\AS-1-15-2-(?:[0-9]{1,10}-){6}[0-9]{1,10}\z' -or
            ($packageSid -and $packageSid -cne $record.PackageSid)) {throw 'Refused an unexpected worker package during cleanup.'}
        $packageSid=$record.PackageSid
        # Retirement may require the installed image for a suspended token.
        # Keep the version grants until the protected registration is removed.
        if ((Invoke-PoeWorkerPackage $state $helper prepare-retire) -ceq 'restore') {
            Restore-PoeWorkerRegistry $state $helper $taskTag
        }
        Invoke-PoeWorkerPackage $state $helper retire
    }
    Assert-PoeTask $restoreTask $taskTag
    if (Get-ScheduledTask -TaskPath '\' -TaskName $restoreTask -ErrorAction SilentlyContinue) {
        Unregister-ScheduledTask -TaskPath '\' -TaskName $restoreTask -Confirm:$false
    }
    if ($packageSid) {
        $package=[Security.Principal.SecurityIdentifier]$packageSid
        Remove-PoeWorkerRead (Join-Path $root 'test-input') $package
        Remove-PoeWorkerRead $root $package
        foreach ($marker in $markers) {
            $app=Join-Path $root $marker.Name.Substring('worker-package-grant-'.Length)
            Remove-PoeWorkerRead $app $package
            Remove-PoeWorkerRead (Join-Path $app 'PoeWin.exe') $package
            [IO.File]::Delete($marker.FullName)
        }
    }
    foreach ($name in @('PoeWin-Console','PoeWin-Interactive')) {
        $rule=Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue
        if ($rule -and $rule.Description -ceq $taskTag) { Remove-NetFirewallRule -Name $name -ErrorAction Stop }
    }
    . (Join-Path $PSScriptRoot BatchLogon.ps1)
    Remove-PoeBatchGrants $state
    $waKey=Join-Path (Split-Path $state) 'whatsapp/key.dpapi'
    if ([IO.File]::Exists($waKey)) { [IO.File]::Delete($waKey) }
    . (Join-Path $PSScriptRoot LiveEnrollment.ps1)
    Remove-PoeOwnedLiveStatus $state (Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'PoeWin')
    if ([IO.File]::Exists("$state\live.sid")) {
        $root=Split-Path $state
        [IO.File]::Delete("$root\live\config.json")
        [IO.File]::Delete("$root\live\pending.json")
        # Keep the protected ProgramData directory and its ownership record for a reinstall.
        [IO.File]::Delete("$state\live.sid")
    }
    if ($user) { Remove-LocalUser -SID $user.SID }
    . (Join-Path $PSScriptRoot OvernightTargets.ps1)
    Invoke-PoeEnrollmentUpdate $state {
        Restore-PoeOvernightActivation $state
        foreach ($name in @('worker.sid','worker.dpapi','publisher.dpapi','telegram.dpapi','chat.sid','operator.sid','task-owner','worker-package-version','overnight-roles-pending','target-access.json')) { [IO.File]::Delete((Join-Path $state $name)) }
    }
    # Last, because a process left running as a seat can hold a file in them open: the Rooms seat folders (their
    # tasks went with the list above; each is closed, then every file in it, links removed and never followed,
    # and the folder go; a file the host planted does not stop uninstall), then rooms-drill. A failure here
    # comes after everything else is done, and names what is left. The seats' usage holds in %ProgramData%\PoeWin and
    # their seat-hold-* markers in the state folder stay, so a reinstall cannot clear one.
    $seatFailures = @()
    foreach ($folder in $seatFolders) { try { Remove-PoeRoomSeatDirectory $folder -Everything } catch { $seatFailures += $_.Exception.Message } }
    try { Remove-PoeRoomDrillFolder $drillFolder } catch { $seatFailures += $_.Exception.Message }
    if ($seatFailures.Count) { throw "Uninstall removed everything else. $($seatFailures -join ' ') If a seat holds it, sign the seat account out or end its processes, then run install\Uninstall.ps1 again." }
} finally { $guard.Dispose() }
Write-Output 'Tasks and worker removed. Ledger, dashboard, workspace, seat usage holds and versioned binaries retained for operator inspection.'
