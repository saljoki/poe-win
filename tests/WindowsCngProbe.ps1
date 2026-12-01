#Requires -RunAsAdministrator
[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot TraceWorkerCrypto.ps1)
$deps=[IO.File]::ReadAllText("$env:RUNNER_TEMP\poe-cng-dependencies.txt")
$hard=(($deps -split '(?i)Image has the following delay load dependencies:')[0] -split '(?i)Image has the following dependencies:')[-1]
$imports=@([regex]::Matches($hard,'(?im)^\s*([a-z0-9_.-]+\.dll)\s*$')|ForEach-Object { $_.Groups[1].Value })
if ($imports.Count -ne 1 -or $imports[0] -ine 'kernel32.dll') { throw ('Unexpected initial imports: '+($imports -join ',')) }
Write-Output 'Verified only kernel32.dll is a static dependency.'
$name='PoeCngDiag'
$task='PoeWin-FixedCngDiagnostic'
$root=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWinCngProbe'
$private=Join-Path $root private
if ((Get-LocalUser -Name $name -ErrorAction SilentlyContinue) -or (Test-Path -LiteralPath $root) -or
    (Get-ScheduledTask -TaskPath '\' -TaskName $task -ErrorAction SilentlyContinue)) { throw 'Refusing nonempty CNG diagnostic fixture.' }
$user=$null; $registered=$false; $tracing=$false; $childIds=@()
function Set-DiagnosticAcl([string]$Path,[string[]]$ReadIds,[string[]]$WriteIds) {
    $acl=New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($id in @('S-1-5-18','S-1-5-32-544')) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$id,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    foreach ($id in $ReadIds) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$id,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
    }
    foreach ($id in $WriteIds) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$id,'Modify','ContainerInherit,ObjectInherit','None','Allow'))
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
}
try {
    $password=[guid]::NewGuid().ToString('N')+'wA1!'
    $user=New-LocalUser -Name $name -Password (ConvertTo-SecureString $password -AsPlainText -Force)
    $sid=$user.SID.Value
    $restrict='S-1-9-'+$sid.Substring('S-1-5-'.Length)
    [void][IO.Directory]::CreateDirectory($root)
    Set-DiagnosticAcl $root @($sid) @()
    [void][IO.Directory]::CreateDirectory($private)
    Set-DiagnosticAcl $private @() @()
    [void][IO.Directory]::CreateDirectory("$root\work")
    Set-DiagnosticAcl "$root\work" @() @($sid,$restrict)
    Copy-Item -LiteralPath "$env:RUNNER_TEMP\poe-cng-probe.exe" -Destination "$root\probe.exe"
    Add-Type -AssemblyName System.Security
    $clear=[Text.Encoding]::Unicode.GetBytes($password+[char]0)
    try {
        $encrypted=[Security.Cryptography.ProtectedData]::Protect($clear,$null,'LocalMachine')
        [IO.File]::WriteAllBytes("$private\credential.dpapi",$encrypted)
    } finally { [Array]::Clear($clear,0,$clear.Length); $password=$null }
    $action=New-ScheduledTaskAction -Execute "$root\probe.exe" -Argument '--matrix' -WorkingDirectory $root
    $principal=New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $settings=New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 5)
    Register-ScheduledTask -TaskName $task -Action $action -Principal $principal -Settings $settings -Description 'Disposable fixed CNG initialization comparison'|Out-Null
    $registered=$true
    Start-PoeCryptoTrace $private
    $tracing=$true
    Start-ScheduledTask -TaskName $task
    $clock=[Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 350
        $info=Get-ScheduledTaskInfo -TaskName $task
        $current=(Get-ScheduledTask -TaskName $task).State
        if ($clock.Elapsed.TotalMinutes -gt 5) { throw 'Diagnostic task timed out.' }
    } while ($info.LastRunTime.Year -lt 2000 -or $current -in @('Running','Queued'))
    $count=0
    $variant='(ordinary|ordinary-private-dacl|disable-privs|disable-privs-private-dacl|write-restricted|write-restricted-private-dacl|write-restricted-disable-privs|production)'
    if ([IO.File]::Exists("$private\results.txt")) {
        foreach ($line in [IO.File]::ReadAllLines("$private\results.txt")) {
            if ($line -cmatch ("\Arow token=$variant image=(bcrypt|bcryptprimitives|cryptbase) pid=([0-9]{1,10}) preloaded=[01] load=[0-9]{1,10}\z")) {
                $childIds+=[int]$Matches[3]; $count++; Write-Output $line
            } elseif ($line -cmatch ("\Aendpoints token=$variant access=(read|write|read-write) CNG=[0-9]{1,10} KsecDD=[0-9]{1,10}\z") -or
                $line -cmatch '\Afailure stage=[a-z-]{1,50} code=[0-9]{1,10}\z') { Write-Output $line }
            else { throw 'Unexpected diagnostic record format.' }
        }
    }
    if ($info.LastTaskResult -ne 0 -or $count -ne 24) { throw "Incomplete diagnostic: $count rows, task result $($info.LastTaskResult)." }
} finally {
    if ($registered) {
        Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $task -Confirm:$false
    }
    if ($tracing) { Stop-PoeCryptoTrace $private $childIds }
    if ($user) {
        $profileRecord=Get-CimInstance Win32_UserProfile -Filter "SID='$($user.SID.Value)'"
        if ($profileRecord -and -not $profileRecord.Loaded) { $profileRecord|Remove-CimInstance }
        Remove-LocalUser -SID $user.SID
    }
    if ([IO.Directory]::Exists($root)) { [IO.Directory]::Delete($root,$true) }
}
