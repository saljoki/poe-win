#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Payload)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not [Environment]::Is64BitProcess -or $env:PROCESSOR_ARCHITECTURE -ne 'AMD64') { throw 'Use x64 Windows PowerShell.' }
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$state = Join-Path $root 'state'
$payloadPath = (Resolve-Path -LiteralPath $Payload).ProviderPath
$files = @('PoeWin.exe')
foreach ($file in $files) {
    if (-not [IO.File]::Exists((Join-Path $payloadPath $file))) { throw "Missing published file $file" }
}
foreach ($file in @('PoeWin.dll', 'PoeWin.runtimeconfig.json')) {
    if ([IO.File]::Exists((Join-Path $payloadPath $file))) {
        throw "Framework-dependent payload refused ($file present). Publish with -r win-x64."
    }
}
$tasks = @('PoeWin-Fixture', 'PoeWin-Recover', 'PoeWin-Health', 'PoeWin-Triage')
$existing = Test-Path -LiteralPath $root
if ($existing -and -not (Test-Path -LiteralPath (Join-Path $state 'installation.id') -PathType Leaf)) {
    throw "Unrecognized installation at $root. Inspect from the console."
}
function Assert-PlainDirectory([string]$Path) {
    [IO.Directory]::CreateDirectory($Path) | Out-Null
    if ((Get-Item -Force -LiteralPath $Path).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Reparse directory refused: $Path"
    }
}
Assert-PlainDirectory $root
Assert-PlainDirectory $state
$systemSid = [Security.Principal.SecurityIdentifier]'S-1-5-18'
$adminSid = [Security.Principal.SecurityIdentifier]'S-1-5-32-544'
function New-PrivateAcl {
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in @($systemSid, $adminSid)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    return $acl
}
Set-Acl -LiteralPath $state -AclObject (New-PrivateAcl)
$guard = [IO.File]::Open((Join-Path $state 'supervisor.lock'),'OpenOrCreate','ReadWrite','None')
try {
    . (Join-Path $PSScriptRoot 'TaskOwnership.ps1')
    $ownerFile = Join-Path $state 'task-owner'
    $taskTag = if ([IO.File]::Exists($ownerFile)) { [IO.File]::ReadAllText($ownerFile) } else { 'PoeWin:' + [guid]::NewGuid() }
    foreach ($name in $tasks) { Assert-PoeTask $name $taskTag }
    [IO.File]::WriteAllText($ownerFile,$taskTag)
    $account = 'PoeWinWorker'
    $sidFile = Join-Path $state 'worker.sid'
    $keyFile = Join-Path $state 'worker.dpapi'
    $user = Get-LocalUser -Name $account -ErrorAction SilentlyContinue
    if ($user) {
        if (-not (Test-Path -LiteralPath $sidFile) -or
            $user.SID.Value -ne [IO.File]::ReadAllText($sidFile) -or -not [IO.File]::Exists($keyFile)) {
            throw 'Worker identity is unrecognized. Refusing to adopt or reset the account.'
        }
    } else {
        if (Test-Path -LiteralPath $sidFile) { throw 'Recorded worker account is missing.' }
        Add-Type -AssemblyName System.Security
        $random = New-Object byte[] 36
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
        try { $rng.GetBytes($random) } finally { $rng.Dispose() }
        $password = [Convert]::ToBase64String($random) + 'aA1!'
        $bytes = [Text.Encoding]::UTF8.GetBytes($password)
        try {
            $cipher = [Security.Cryptography.ProtectedData]::Protect($bytes,$null,'LocalMachine')
            [IO.File]::WriteAllBytes($keyFile, $cipher)
            $user = New-LocalUser -Name $account -Password (ConvertTo-SecureString $password -AsPlainText -Force) -PasswordNeverExpires -UserMayNotChangePassword
            [IO.File]::WriteAllText($sidFile,$user.SID.Value)
        } finally { [Array]::Clear($bytes,0,$bytes.Length); $password = $null }
    }
    if ((Get-LocalGroupMember -SID $adminSid).SID.Value -contains $user.SID.Value) {
        throw 'Refusing an administrator worker.'
    }
    $work = Join-Path $root ('work-' + $user.SID.Value)
    $newWork = -not (Test-Path -LiteralPath $work)
    Assert-PlainDirectory $work
    $acl = New-PrivateAcl
    # Allow creating workspace entries; only the children receive Modify.
    $restrict = [Security.Principal.SecurityIdentifier]('S-1-9-' + $user.SID.Value.Substring('S-1-5-'.Length))
    foreach ($sid in @($user.SID, $restrict)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'ReadAndExecute,WriteData,AppendData','Allow'))
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'Modify','ContainerInherit,ObjectInherit','InheritOnly','Allow'))
    }
    if ($newWork) { Set-Acl -LiteralPath $work -AclObject $acl }
    else {
        $grants = (Get-Acl -LiteralPath $work).GetAccessRules($true,$false,[Security.Principal.SecurityIdentifier])
        if ($restrict.Value -notin @($grants | ForEach-Object { $_.IdentityReference.Value })) {
            throw 'Legacy worker workspace: archive its contents and move the directory aside before upgrading.'
        }
    }
    $probe = Join-Path $root ('write-probe-' + $user.SID.Value + '.dat')
    if (-not [IO.File]::Exists($probe)) {
        [IO.File]::Open($probe, 'CreateNew', 'Write', 'None').Dispose()
        $probeAcl = Get-Acl -LiteralPath $probe
        $probeAcl.SetAccessRule([Security.AccessControl.FileSystemAccessRule]::new($user.SID,'Write','Allow'))
        Set-Acl -LiteralPath $probe -AclObject $probeAcl
    }
    $version = ((@($files | ForEach-Object { (Get-FileHash -LiteralPath (Join-Path $payloadPath $_)).Hash }) +
        (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'Supervise.ps1')).Hash) -join '')
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $key = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::ASCII.GetBytes($version))).Replace('-','') }
    finally { $sha.Dispose() }
    $app = Join-Path $root $key
    Assert-PlainDirectory $app
    foreach ($file in $files) { Copy-Item -LiteralPath (Join-Path $payloadPath $file) -Destination (Join-Path $app $file) -Force }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Supervise.ps1') -Destination $app -Force
    foreach ($entry in @(@('ledger.jsonl',''), @('duration','3'))) {
        $path = Join-Path $state $entry[0]
        if (-not [IO.File]::Exists($path)) { [IO.File]::WriteAllText($path,$entry[1]) }
    }
    $sysPS = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    $run = New-ScheduledTaskAction -Execute $sysPS -Argument ('-NoProfile -NonInteractive -File "{0}\Supervise.ps1"' -f $app)
    $recover = New-ScheduledTaskAction -Execute (Join-Path $app 'PoeWin.exe') -Argument recover
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 10)
    [IO.File]::WriteAllText((Join-Path $state 'installation.id'),'PoeWin-v1')
    Register-ScheduledTask -TaskName $tasks[1] -Action $recover -Trigger (New-ScheduledTaskTrigger -AtStartup) -Principal $principal -Description $taskTag -Settings $settings -Force | Out-Null
    Register-ScheduledTask -TaskName $tasks[0] -Action $run -Trigger (New-ScheduledTaskTrigger -Daily -At '01:00') -Principal $principal -Description $taskTag -Settings $settings -Force | Out-Null
    $health = New-ScheduledTaskAction -Execute (Join-Path $app 'PoeWin.exe') -Argument health
    $triage = New-ScheduledTaskAction -Execute (Join-Path $app 'PoeWin.exe') -Argument triage
    $everyTen = New-ScheduledTaskTrigger -Once -At ((Get-Date).AddMinutes(1)) -RepetitionInterval (New-TimeSpan -Minutes 10)
    Register-ScheduledTask -TaskName $tasks[2] -Action $health -Trigger $everyTen -Principal $principal -Description $taskTag -Settings $settings -Force | Out-Null
    Register-ScheduledTask -TaskName $tasks[3] -Action $triage -Trigger (New-ScheduledTaskTrigger -Daily -At '08:00') -Principal $principal -Description $taskTag -Settings $settings -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $state 'version'),$key)
} finally { $guard.Dispose() }
& (Join-Path $app 'PoeWin.exe') recover
if ($LASTEXITCODE) { throw 'Installed state recovery failed.' }
Write-Output "Installed scheduled fixture. Dashboard: $state\dashboard.html"
