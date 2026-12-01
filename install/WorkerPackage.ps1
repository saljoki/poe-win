# Sourced under supervisor.lock by the elevated installer or uninstaller.
function Invoke-PoeWorkerPackage([string]$State,[string]$Version,[ValidateSet('provision','prepare-retire','retire')][string]$Operation) {
    if ($Version -cnotmatch '\A[A-Fa-f0-9]{64}\z') { throw 'Invalid package helper version.' }
    Add-Type -AssemblyName System.Security
    $payload=Join-Path (Split-Path $State) "$Version\PoeWin.exe"
    $key=Join-Path $State 'worker.dpapi'
    $clear=[Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($key),$null,'LocalMachine')
    try {
        # The installation generates an ASCII-only password. Set native stdin
        # encoding here so an embedding PowerShell host cannot add a preamble.
        $OutputEncoding=[Text.Encoding]::ASCII
        $result=@([Text.Encoding]::UTF8.GetString($clear) | & $payload worker-package $Operation)
        if ($LASTEXITCODE -ne 0) { throw "Worker package $Operation failed. Worker identity and package data were retained." }
    } finally { [Array]::Clear($clear,0,$clear.Length) }
    if ($Operation -eq 'prepare-retire') {
        if ($result.Count -ne 1 -or $result[0] -cnotin @('restore','ready')) {throw 'Invalid package retirement response.'}
        return $result[0]
    }
    if ($Operation -eq 'provision') {
        if ($result.Count -ne 1 -or $result[0] -cnotmatch '\AS-1-15-2-(?:[0-9]{1,10}-){6}[0-9]{1,10}\z') {
            throw 'Invalid package identity returned by the trusted helper.'
        }
        return [Security.Principal.SecurityIdentifier]$result[0]
    }
}
# Called with supervisor.lock held and a durable restoring phase. The task has
# one fixed action, no trigger, no user input and no credential in its arguments.
function Restore-PoeWorkerRegistry([string]$State,[string]$Version,[string]$Tag) {
    if ($Version -cnotmatch '\A[A-Fa-f0-9]{64}\z' -or $Tag -cnotmatch '\APoeWin:[0-9a-f-]{36}\z') {
        throw 'Invalid registry retirement ownership.'
    }
    $name='PoeWin-RestoreWorkerRegistry'
    Assert-PoeTask $name $Tag
    $app=Join-Path (Split-Path $State) "$Version\PoeWin.exe"
    $action=New-ScheduledTaskAction -Execute $app -Argument 'restore-worker-registry'
    $principal=New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $settings=New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 3)
    Register-ScheduledTask -TaskName $name -TaskPath '\' -Action $action -Principal $principal -Settings $settings -Description $Tag -Force | Out-Null
    $start=(Get-Date).AddSeconds(-1)
    $clock=[Diagnostics.Stopwatch]::StartNew()
    Start-ScheduledTask -TaskName $name -TaskPath '\'
    do {
        Start-Sleep -Milliseconds 250
        $task=Get-ScheduledTask -TaskName $name -TaskPath '\'
        $info=Get-ScheduledTaskInfo -TaskName $name -TaskPath '\'
        if ($task.State -in @('Running','Queued') -or $info.LastRunTime -lt $start -or
            $info.LastTaskResult -in @(0x41300,0x41301,0x41303,0x41325)) {continue}
        $phase=([IO.File]::ReadAllText((Join-Path $State 'worker-package.json')) | ConvertFrom-Json).Phase
        if ($info.LastTaskResult -eq 0 -and $phase -ceq 'restored') {return}
        $detail=Join-Path $State 'worker-retirement-error'
        if ([IO.File]::Exists($detail)) {throw ('Worker registry restore failed. '+[IO.File]::ReadAllText($detail))}
        throw ('Worker registry restore failed or was interrupted (task result 0x{0:X8}).' -f $info.LastTaskResult)
    } while ($clock.Elapsed.TotalMinutes -lt 4)
    throw 'Timed out waiting for worker registry restoration. Worker and data were retained.'
}
function Grant-PoeWorkerRead([string]$Path,[Security.Principal.SecurityIdentifier]$Sid,[string]$Rights) {
    $item=Get-Item -LiteralPath $Path -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {throw 'Refused linked installed package input.'}
    $acl=Get-Acl -LiteralPath $Path
    $acl.SetAccessRule([Security.AccessControl.FileSystemAccessRule]::new($Sid,$Rights,'Allow'))
    Set-Acl -LiteralPath $Path -AclObject $acl
}
function Remove-PoeWorkerRead([string]$Path,[Security.Principal.SecurityIdentifier]$Sid) {
    if (!(Test-Path -LiteralPath $Path)) {return}
    $item=Get-Item -LiteralPath $Path -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {throw 'Refused linked installation path during package cleanup.'}
    $acl=Get-Acl -LiteralPath $Path
    $grants=@($acl.GetAccessRules($true,$false,[Security.Principal.SecurityIdentifier]) | Where-Object { $_.IdentityReference -eq $Sid })
    if ($grants.Count) {
        foreach ($grant in $grants) {[void]$acl.RemoveAccessRuleSpecific($grant)}
        Set-Acl -LiteralPath $Path -AclObject $acl
    }
}
