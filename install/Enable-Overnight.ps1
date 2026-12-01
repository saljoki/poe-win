#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$TargetFile,
    [Parameter(Mandatory)][PSCredential]$Author,
    [Parameter(Mandatory)][PSCredential]$Reviewer,
    [Parameter(Mandatory)][string]$CodexExe,
    [Parameter(Mandatory)][string]$ClaudeExe,
    [Parameter(Mandatory)][SecureString]$GitHubToken,
    [switch]$OnDemand
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PoeWin'
$state = Join-Path $root state
$tag = [IO.File]::ReadAllText("$state\task-owner")
$app = Join-Path $root ([IO.File]::ReadAllText("$state\version"))
$worker = [Security.Principal.SecurityIdentifier]([IO.File]::ReadAllText("$state\worker.sid"))
$sysSid = [Security.Principal.SecurityIdentifier]'S-1-5-18'
$adminSid = [Security.Principal.SecurityIdentifier]'S-1-5-32-544'
. (Join-Path $PSScriptRoot TaskOwnership.ps1)
. (Join-Path $PSScriptRoot BatchLogon.ps1)

function Account-Sid([PSCredential]$Credential) {
    $sid = ([Security.Principal.NTAccount]$Credential.UserName).Translate([Security.Principal.SecurityIdentifier])
    $local = Get-LocalUser -SID $sid -ErrorAction Stop
    if (-not $local.Enabled -or $sid -eq $worker -or $sid.Value -in @((Get-LocalGroupMember -SID $adminSid).SID.Value)) {
        throw 'Agent roles require dedicated ordinary local accounts, separate from the test worker.'
    }
    return $sid
}
function Set-ReaderDirectory([string]$Name,[Security.Principal.SecurityIdentifier[]]$Reader) {
    $path = Join-Path $root $Name
    [IO.Directory]::CreateDirectory($path) | Out-Null
    if ((Get-Item -Force -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refused reparse point $path" }
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($sid in @($sysSid,$adminSid)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    foreach ($sid in $Reader) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
    }
    Set-Acl -LiteralPath $path -AclObject $acl
}
$authorSid = Account-Sid $Author
$reviewerSid = Account-Sid $Reviewer
if ($authorSid.Value -eq $reviewerSid.Value) { throw 'Use distinct author and reviewer accounts.' }
$targetText = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $TargetFile).ProviderPath)
$target = $targetText | ConvertFrom-Json
if ($target.Repository -notmatch '^[a-zA-Z0-9_-]+/[a-zA-Z0-9_-]+$' -or
    -not [IO.Path]::IsPathRooted($target.TestExe) -or -not [IO.File]::Exists($target.TestExe)) { throw 'Invalid target or test executable' }
$known = @('Repository','Base','EditRoots','TestExe','TestArgs','SetupExe','SetupArgs','MaxDiffLines')
$unknown = @($target.PSObject.Properties.Name | Where-Object { $known -notcontains $_ })
if ($unknown.Count) { throw ('Unknown target field(s): ' + ($unknown -join ', ')) }
$maxDiff = $target.PSObject.Properties['MaxDiffLines']
if ($maxDiff -and -not ($maxDiff.Value -is [int] -or $maxDiff.Value -is [long]) -or ($maxDiff -and ($maxDiff.Value -lt 1 -or $maxDiff.Value -gt 1000000))) {
    throw 'MaxDiffLines must be an integer from 1 to 1000000'
}
function Test-InstalledExe($Path) { $Path -is [string] -and $Path -match '^[A-Za-z]:\\' -and $Path -match '\.exe$' -and [IO.File]::Exists($Path) }
if (-not (Test-InstalledExe $target.TestExe)) { throw 'TestExe must be a fully qualified path to an installed .exe' }
$setup = $target.PSObject.Properties['SetupExe']
$setupArgs = $target.PSObject.Properties['SetupArgs']
if ($setup -and $null -ne $setup.Value) {
    if (-not (Test-InstalledExe $setup.Value)) { throw 'SetupExe must be a fully qualified path to an installed .exe' }
    if ($setupArgs -and $null -ne $setupArgs.Value -and @($setupArgs.Value | Where-Object { $_ -isnot [string] }).Count) { throw 'SetupArgs must be strings' }
} elseif ($setupArgs -and $null -ne $setupArgs.Value) { throw 'SetupArgs requires SetupExe' }
$guard = [IO.File]::Open("$state\supervisor.lock",'OpenOrCreate','ReadWrite','None')
try {
    . (Join-Path $PSScriptRoot RoleIdentity.ps1)
    Assert-PoeRoles -Root $root -AuthorId $authorSid.Value -ReviewerId $reviewerSid.Value
    foreach ($name in @('PoeWin-Author','PoeWin-Reviewer','PoeWin-Overnight')) { Assert-PoeTask $name $tag }
    Enable-PoeBatchLogon $state $authorSid $Author
    Enable-PoeBatchLogon $state $reviewerSid $Reviewer
    $settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 13)
    foreach ($entry in @(@('Author',$Author,$authorSid,$CodexExe),@('Reviewer',$Reviewer,$reviewerSid,$ClaudeExe))) {
        $role,$credential,$sid,$exe = $entry
        $path = (Resolve-Path -LiteralPath $exe).ProviderPath
        if ([IO.Path]::GetExtension($path) -ne '.exe') { throw 'Use the installed native CLI .exe.' }
        Set-ReaderDirectory "agent-$role" $sid
        [IO.File]::WriteAllText("$root\agent-$role\role.json", (@{Sid=$sid.Value;Executable=$path} | ConvertTo-Json -Compress))
        $action = New-ScheduledTaskAction -Execute "$app\PoeWin.exe" -Argument "agent $role" -WorkingDirectory "$root\agent-$role"
        Register-ScheduledTask -TaskName "PoeWin-$role" -Action $action -User $credential.UserName -Password $credential.GetNetworkCredential().Password -RunLevel Limited -Description $tag -Settings $settings -Force | Out-Null
    }
    $package=[IO.File]::ReadAllText("$state\worker-package.json") | ConvertFrom-Json
    if ($package.Phase -cne 'active' -or $package.WorkerSid -cne $worker.Value -or
        $package.PackageSid -cnotmatch '\AS-1-15-2-(?:[0-9]{1,10}-){6}[0-9]{1,10}\z') {
        throw 'Refusing an invalid repository worker registration.'
    }
    Set-ReaderDirectory 'test-input' @($worker,[Security.Principal.SecurityIdentifier]$package.PackageSid)
    Add-Type -AssemblyName System.Security
    $secret = (New-Object PSCredential 'publisher',$GitHubToken).GetNetworkCredential().Password
    $bytes = [Text.Encoding]::UTF8.GetBytes($secret)
    try { [IO.File]::WriteAllBytes("$state\publisher.dpapi", [Security.Cryptography.ProtectedData]::Protect($bytes,$null,'LocalMachine')) }
    finally { $secret=$null; [Array]::Clear($bytes,0,$bytes.Length) }
    [IO.File]::WriteAllText("$state\target.json",$targetText)
    $ps = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    $run = New-ScheduledTaskAction -Execute $ps -Argument ('-NoProfile -NonInteractive -File "{0}\Supervise.ps1" -Overnight' -f $app)
    $schedule = @{}
    if (-not $OnDemand) { $schedule.Trigger = New-ScheduledTaskTrigger -Daily -At '02:00' }
    $principal = New-ScheduledTaskPrincipal -UserId SYSTEM -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Hours 2)
    Register-ScheduledTask -TaskName PoeWin-Overnight -Action $run -Principal $principal -Description $tag @schedule -Settings $settings -Force | Out-Null
} finally {
    try { Remove-PoeBatchGrants $state -UnusedOnly } finally { $guard.Dispose() }
}
